using System;
using System.Collections.Generic;
using Il2CppInterop.Runtime;
using Steamworks;
using SteamLobby = Steamworks.Data.Lobby;
using SteamFriend = Steamworks.Friend;

namespace DiceModders.ModCore;

/// <summary>
/// The Steam lobby, as the game's own Facepunch.Steamworks sees it. State comes from <c>SteamMatchmaking</c>'s static events (the game's own subscriptions
/// stay untouched; ours are added next to them), subscribed once when the game starts Steam (<c>SteamClient.Init</c>, see <see cref="LobbyHooks"/>).
/// Steam raises no event when the local player leaves, so the game's only way out, <c>Lobby.Leave</c>, is hooked; an owner change arrives as a lobby
/// data update (Steam sends one when the owner changes) or with the old owner's leave event. Nothing is polled.
/// </summary>
internal static class LobbyState {
	private const string ModsKey = "modcore.mods";
	private const string CivsKey = "modcore.civs";
	private const string BuildsKey = "modcore.builds";
	private static readonly Dictionary<ulong, Dictionary<string, (string Version, string Build)>> MemberBuilds = new();

	/// <summary>The version and DLL fingerprint a member published for a mod, or null when it published none (an older ModCore, or no such mod).</summary>
	public static (string Version, string Build)? MemberBuildOf(ulong steamId, string modId) =>
		MemberBuilds.TryGetValue(steamId, out var map) && map.TryGetValue(LobbyMods.Clean(modId), out var b) ? b : null;

	private static SteamLobby? _lobby;
	private static ulong _owner;
	private static LobbyMember[] _members = Array.Empty<LobbyMember>();
	private static readonly Dictionary<ulong, HashSet<string>> MemberKeys = new();
	private static readonly Dictionary<ulong, HashSet<string>> MemberCivs = new();
	// every member's Steam handle (to read their member data) and this player's own published values (Lobby.PlayerValues)
	private static readonly Dictionary<ulong, SteamFriend> Friends = new();
	private static readonly Dictionary<string, string> OwnValues = new();
	private const string ValuePrefix = "v.";

	public static bool SetOwnValue(string key, string value) {
		if (string.IsNullOrEmpty(key)) return false;
		if (!_lobby.HasValue) { OwnValues[key] = value ?? ""; return false; }   // a game without a Steam lobby: kept for this computer only
		try { _lobby.Value.SetMemberData(ValuePrefix + key, value ?? ""); OwnValues[key] = value ?? ""; return true; }
		catch (Exception e) { CoreLog.Once("lobby:value:set", "lobby: could not publish a player value: " + e.Message); return false; }
	}

	public static string GetMemberValue(ulong steamId, string key) {
		if (string.IsNullOrEmpty(key)) return null;
		if (!_lobby.HasValue) {   // a game without a Steam lobby: only the local player has values
			bool local = steamId != 0 && (steamId == LocalSteamId || steamId == (ModCore.Players.Local?.Id ?? 0));
			return local && OwnValues.TryGetValue(key, out var mine) ? mine : null;
		}
		if (steamId == LocalSteamId) return OwnValues.TryGetValue(key, out var own) ? own : null;
		if (!Friends.TryGetValue(steamId, out var friend)) return null;
		try { string v = _lobby.Value.GetMemberData(friend, ValuePrefix + key); return string.IsNullOrEmpty(v) ? null : v; }
		catch (Exception e) { CoreLog.Once("lobby:value:get", "lobby: could not read a player value: " + e.Message); return null; }
	}
	private static readonly List<object> Keep = new();   // the IL2CPP delegates must outlive the subscription (the whole session)
	private static bool _subscribed;

	public static bool MatchRunning { get; private set; }
	/// <summary>Rule values are fixed for the coming match. Set when the islands start to spawn, which is before <see cref="MatchStarted"/>.</summary>
	public static bool RulesFrozen { get; private set; }
	public static bool InLobby => _lobby.HasValue;
	public static SteamLobby? Current => _lobby;
	public static IReadOnlyList<LobbyMember> Members => _members;
	public static bool IsHost { get { ulong me = LocalSteamId; return _lobby.HasValue && me != 0 && _owner == me; } }

	public static ulong LocalSteamId {
		get {
			try { return SteamClient.IsValid ? SteamClient.SteamId.Value : 0UL; }
			catch { return 0UL; }   // Steam is not running / the interface is not up
		}
	}

	public static string GetLobbyData(string key) {
		try { return _lobby.HasValue ? _lobby.Value.GetData(key) : null; }
		catch (Exception e) { CoreLog.Once("lobby:getdata", "lobby: reading lobby data failed: " + e.Message); return null; }
	}

	public static bool SetLobbyData(string key, string value) {
		try { return _lobby.HasValue && _lobby.Value.SetData(key, value); }
		catch (Exception e) { CoreLog.Once("lobby:setdata", "lobby: writing lobby data failed: " + e.Message); return false; }
	}

	public static bool MemberHasKey(ulong steamId, string tag) => MemberKeys.TryGetValue(steamId, out var keys) && keys.Contains(tag);

	/// <summary>The version of the mod a member published this rule key with, or null when they do not have it.</summary>
	public static string MemberVersionOf(ulong steamId, string key) {
		if (!MemberKeys.TryGetValue(steamId, out var keys)) return null;
		foreach (var k in keys) if (k.StartsWith(key + "@", StringComparison.Ordinal)) return k.Substring(key.Length + 1);
		return null;
	}

	/// <summary>
	/// True when every other member can play this civilization with us: it is in the host's civilization table (<see cref="CivilizationTable"/>, which
	/// translates the numbers) and every member published the same civilization in the same mod version ("key@version"). A host without ModCore has
	/// no table, so mod civilizations cannot be picked in its lobby.
	/// </summary>
	public static bool EveryoneHasCivilization(ModCivilization civ) {
		if (!_lobby.HasValue) return true;
		if (CivilizationTable.NumberOf(civ) < 0) return false;
		string tag = CivTag(civ);
		ulong me = LocalSteamId;
		foreach (var m in _members) {
			if (m.SteamId == me) continue;
			if (!(MemberCivs.TryGetValue(m.SteamId, out var set) && set.Contains(tag))) return false;
		}
		return true;
	}

	/// <summary>The member published this civilization in the same mod version.</summary>
	public static bool MemberHasCivilization(ulong steamId, ModCivilization civ) =>
		MemberCivs.TryGetValue(steamId, out var set) && set.Contains(CivTag(civ));

	private static string CleanCivKey(string key) => (key ?? "").Replace(',', '_').Replace(';', '_').Replace('@', '_');
	/// <summary>"key@version": the same civilization in the same mod version (another version may play differently); numbers come from the table.</summary>
	private static string CivTag(ModCivilization c) => CleanCivKey(c.Key) + "@" + CleanCivKey(c.ModVersion);

	// ------------------------------------------------------------------ subscription

	/// <summary>The game started Steam (or it was already running when ModCore set up): subscribe to the lobby events once.</summary>
	public static void SteamReady() {
		if (_subscribed) return;
		bool up;
		try { up = SteamClient.IsValid; }
		catch { up = false; }
		if (up) TrySubscribe();
	}

	/// <summary>The game called <c>Lobby.Leave</c> (its only way out of a lobby; Steam sends no event for it).</summary>
	public static void LeftByGame(ulong lobbyId) {
		if (_lobby.HasValue && (lobbyId == 0 || _lobby.Value.Id.Value == lobbyId)) Leave();
	}

	/// <summary>Steam announces an owner change with a lobby data update; the members and rules follow the new host.</summary>
	private static void CheckOwner(SteamLobby lobby) {
		ulong owner = lobby.Owner.Id.Value;
		if (owner == _owner) return;
		CoreLog.Trace("lobby owner changed");
		Reload();
		PublishCivilizationTable();   // the new host keeps the table and adds its own missing civilizations
		LobbyRuleRegistry.ReevaluateAll();
		ModCore.Lobby.RaiseChanged();
	}

	private static int _nextStep;

	private static void TrySubscribe() {
		// each subscription is done exactly once; a failed step is retried on the next SteamReady without repeating the ones before it
		Action[] steps = {
			() => SteamMatchmaking.add_OnLobbyEntered(Wrap<Il2CppSystem.Action<SteamLobby>>(new Action<SteamLobby>(OnEntered))),
			() => SteamMatchmaking.add_OnLobbyDataChanged(Wrap<Il2CppSystem.Action<SteamLobby>>(new Action<SteamLobby>(OnDataChanged))),
			() => SteamMatchmaking.add_OnLobbyMemberDataChanged(Wrap<Il2CppSystem.Action<SteamLobby, SteamFriend>>(new Action<SteamLobby, SteamFriend>(OnMemberDataChanged))),
			() => SteamMatchmaking.add_OnLobbyMemberJoined(Wrap<Il2CppSystem.Action<SteamLobby, SteamFriend>>(new Action<SteamLobby, SteamFriend>((l, f) => OnMemberChange(l, f, false)))),
			() => SteamMatchmaking.add_OnLobbyMemberLeave(Wrap<Il2CppSystem.Action<SteamLobby, SteamFriend>>(new Action<SteamLobby, SteamFriend>((l, f) => OnMemberChange(l, f, true)))),
			() => SteamMatchmaking.add_OnLobbyMemberDisconnected(Wrap<Il2CppSystem.Action<SteamLobby, SteamFriend>>(new Action<SteamLobby, SteamFriend>((l, f) => OnMemberChange(l, f, true)))),
			() => SteamMatchmaking.add_OnLobbyMemberKicked(Wrap<Il2CppSystem.Action<SteamLobby, SteamFriend, SteamFriend>>(new Action<SteamLobby, SteamFriend, SteamFriend>((l, f, admin) => OnMemberChange(l, f, true)))),
			() => SteamMatchmaking.add_OnLobbyMemberBanned(Wrap<Il2CppSystem.Action<SteamLobby, SteamFriend, SteamFriend>>(new Action<SteamLobby, SteamFriend, SteamFriend>((l, f, admin) => OnMemberChange(l, f, true)))),
		};
		try {
			for (; _nextStep < steps.Length; _nextStep++) steps[_nextStep]();
			_subscribed = true;
			CoreLog.Info("lobby: listening to the game's Steam lobby events");
		}
		catch (Exception e) { CoreLog.Once("lobby:subscribe", $"lobby: could not subscribe to Steam lobby event {_nextStep + 1}/{steps.Length}: {e}"); }
	}

	private static T Wrap<T>(Delegate managed) where T : Il2CppSystem.Delegate {
		var native = DelegateSupport.ConvertDelegate<T>(managed);
		Keep.Add(managed);
		Keep.Add(native);
		return native;
	}

	// ------------------------------------------------------------------ events

	private static bool IsCurrent(SteamLobby lobby) => _lobby.HasValue && _lobby.Value.Id.Value == lobby.Id.Value;

	private static int _dataEvents;   // lobby/member data events since the last summary line (they are far too frequent to log one by one)

	private static void TraceDataEvents(string when) {
		if (_dataEvents > 0) CoreLog.Trace($"{_dataEvents} lobby/member data event(s) until {when}");
		_dataEvents = 0;
	}

	private static void OnEntered(SteamLobby lobby) {
		try {
			_lobby = lobby;
			MemberKeys.Clear();
			MemberCivs.Clear();
			Reload();
			CoreLog.Trace($"lobby entered: id={lobby.Id.Value} members={_members.Length} host={(IsHost ? "me" : _owner.ToString())}");
			CivilizationTable.Clear();
			ReadCivilizationTable(lobby);
			PublishMods();
			LobbyRuleRegistry.ReevaluateAll();
			ModCore.Lobby.RaiseChanged();
			ModCore.Lobby.Presets.EnteredLobby();   // a new lobby of ours: the last hosted match's settings come back once its scene is there
		}
		catch (Exception e) { CoreLog.Once("lobby:entered", "lobby: entered handler: " + e); }
	}

	private static void OnDataChanged(SteamLobby lobby) {
		using var slow = CoreLog.Slow("lobby data event");
		try {
			// The game rewrites its own lobby data several times a second, so this must stay cheap: no member reload, no Changed event.
			// Members are tracked by the member events; the owner check is one id compare. Rule values are re-read here and raise their own Changed.
			if (!IsCurrent(lobby)) return;
			_dataEvents++;
			CheckOwner(lobby);
			ReadCivilizationTable(lobby);   // one string compare when it did not change
			LobbyRuleRegistry.ReevaluateAll();
		}
		catch (Exception e) { CoreLog.Once("lobby:data", "lobby: data handler: " + e); }
	}

	private static void OnMemberDataChanged(SteamLobby lobby, SteamFriend member) {
		try {
			if (!IsCurrent(lobby)) return;
			_dataEvents++;
			// someone published their rule keys: the "may desync" warning may change; the guard only matters when their civilizations changed
			if (ReadMemberMods(lobby, member)) CivilizationGuard.Run();
			GameBalance.Recompute("member mods");   // who has which mod decides which balance mods apply (cheap when nothing changed)
			Friends[member.Id.Value] = member;
			ModCore.Lobby.PlayerValues.RaiseChanged(member.Id.Value);
		}
		catch (Exception e) { CoreLog.Once("lobby:memberdata", "lobby: member data handler: " + e); }
	}

	private static void OnMemberChange(SteamLobby lobby, SteamFriend member, bool gone) {
		try {
			if (!IsCurrent(lobby)) return;
			CoreLog.Trace($"member {(gone ? "left" : "joined")}: {member.Id.Value}");
			if (gone && member.Id.Value == LocalSteamId) { Leave(); return; }
			Reload();
			CivilizationGuard.Run();   // a member without a civilization the host picked must not be sent its number
			LobbyRuleRegistry.ReevaluateAll();
			GameBalance.Recompute("members");
			ModCore.Lobby.RaiseChanged();
		}
		catch (Exception e) { CoreLog.Once("lobby:member", "lobby: member handler: " + e); }
	}

	/// <summary>The local player is no longer in the lobby.</summary>
	private static void Leave() {
		OwnValues.Clear();   // values belong to one lobby
		Friends.Clear();
		ModCore.Lobby.Presets.LeftLobby();
		TraceDataEvents("leaving"); CoreLog.Trace("lobby left");
		_lobby = null;
		_owner = 0;
		_members = Array.Empty<LobbyMember>();
		MemberKeys.Clear();
		MemberCivs.Clear();
		MemberBuilds.Clear();
		CivilizationTable.Clear();   // no lobby: civilization numbers are this computer's own again
		LobbyRuleRegistry.ReevaluateAll();
		ModCore.Lobby.RaiseChanged();
	}

	/// <summary>
	/// The lobby turned into a match: rules freeze first, then mods hear about it. Called from the game's <c>onStartGame</c> event and, as a fallback,
	/// after <c>GameState.StartGame</c>; only the first call per match counts.
	/// </summary>
	public static void MatchStarted() {
		if (MatchRunning) return;
		TraceDataEvents("match start"); CoreLog.Info($"match started (inLobby={InLobby}, host={IsHost}, rules={LobbyRuleRegistry.All.Count})");
		ClearMatchDecisions();   // nothing of an earlier match may be reused: the first lookup in this match decides
		MatchRunning = true;
		FreezeRules("match start");
		GameBalance.Recompute("match started");   // building/technology values are fixed for the whole match from here
		BuildOrders.ResetLoaded();   // the AI reads its build orders again, with the trees active for this match
		ModCore.Match.RaiseStarted();
	}

	/// <summary>
	/// The islands are about to be made: on the host <c>GameState.SpawnIslands</c> (it generates every island and spawns them on the network), on a client the
	/// first island that arrives. Both come before <c>StartGame</c>, so rules that shape the islands (grid size, land radius) must be fixed here, with the
	/// same "a member lacks the mod: default for everyone" decision every computer makes from the same lobby data.
	/// </summary>
	public static void IslandsSpawning() => FreezeRules("islands spawning");

	private static void FreezeRules(string why) {
		if (RulesFrozen) return;
		RulesFrozen = true;
		CoreLog.Info($"lobby rules fixed for the match ({why})");
		CivilizationTable.Freeze();
		LobbyRuleRegistry.FreezeAll();
		// the host's values for this match: clients that freeze later (late lobby data, a rejoin) use them instead of deciding by themselves
		if (IsHost && !SetLobbyData(LobbyRuleRegistry.DecisionKey, LobbyRuleRegistry.DescribeDecision()))
			CoreLog.Warn("lobby rules: could not publish the host's decision");
	}

	/// <summary>The per-match "is this mod's gameplay change used" decisions (unit stats, balance, replaced tech trees, suggested building limits).</summary>
	private static void ClearMatchDecisions() {
		UnitStatsRegistry.ClearFrozen();
		GameBalance.ClearFrozen();
		BuiltInChanges.ClearFrozen();
		ModCore.Buildings.ClearFrozen();
	}

	private static void UnfreezeRules() {
		if (!RulesFrozen) return;
		RulesFrozen = false;
		CivilizationTable.Unfreeze();
		LobbyRuleRegistry.UnfreezeAll();
		if (IsHost) SetLobbyData(LobbyRuleRegistry.DecisionKey, "");   // the next match decides again; an old decision must not be read for it
	}

	/// <summary>Back in the lobby or the menu: rules follow the lobby again (or fall back to their defaults outside one).</summary>
	public static void MatchEnded() {
		MatchState.Clear();
		if (!MatchRunning) { UnfreezeRules(); ModSwitches.MatchEnded(); return; }   // left while the islands were spawning: rules and switches follow the lobby again
		TraceDataEvents("match end"); CoreLog.Info("match ended");
		MatchRunning = false;
		ClearMatchDecisions();   // the next match decides again, even when nothing is looked up between the matches
		UnfreezeRules();
		ModSwitches.MatchEnded();   // mods switched on/off during the match take effect now
		UnitStatsRegistry.MatchEnded();   // unit-stat changes made during the match too
		GameBalance.MatchEnded();
		ModCore.Match.RaiseEnded();
	}

	// ------------------------------------------------------------------ members

	/// <summary>Re-reads owner and members from Steam.</summary>
	private static void Reload() {
		if (!_lobby.HasValue) return;
		var lobby = _lobby.Value;
		_owner = lobby.Owner.Id.Value;
		ulong me = LocalSteamId;
		var list = new List<LobbyMember>();
		Friends.Clear();
		try {
			// The generic enumerator only exposes Current; MoveNext lives on the non-generic interface.
			var members = lobby.Members.GetEnumerator();
			var cursor = members.Cast<Il2CppSystem.Collections.IEnumerator>();
			while (cursor.MoveNext()) {
				SteamFriend friend = members.Current;
				ulong id = friend.Id.Value;
				Friends[id] = friend;
				string name = null;
				try { name = friend.Name; } catch { /* name not cached yet */ }
				list.Add(new LobbyMember(id, string.IsNullOrEmpty(name) ? "Player" : name, id == _owner, id == me, true));
				ReadMemberMods(lobby, friend);
			}
		}
		catch (Exception e) { CoreLog.Once("lobby:members", "lobby: could not list the members: " + e.Message); }
		_members = list.ToArray();
	}

	/// <summary>Reads a member's published rule keys and civilizations; true when the civilizations changed.</summary>
	private static bool ReadMemberMods(SteamLobby lobby, SteamFriend member) {
		ulong id = member.Id.Value;
		if (id == LocalSteamId) return false;   // our own keys are known without asking Steam
		var keys = LobbyRuleRegistry.ParseKeys(lobby.GetMemberData(member, ModsKey));
		if (keys != null) MemberKeys[id] = keys; else MemberKeys.Remove(id);
		var builds = LobbyMods.ParseBuilds(lobby.GetMemberData(member, BuildsKey));
		if (builds != null) MemberBuilds[id] = builds; else MemberBuilds.Remove(id);

		var civs = new HashSet<string>();
		string raw = lobby.GetMemberData(member, CivsKey);   // "v3" + "key@version" list
		if (!string.IsNullOrEmpty(raw) && raw.StartsWith("v3"))
			foreach (var k in raw.Substring(2).Split(',')) if (k.Length > 0) civs.Add(k);
		MemberCivs.TryGetValue(id, out var before);
		bool changed = before == null ? civs.Count > 0 : !before.SetEquals(civs);
		if (civs.Count > 0) MemberCivs[id] = civs; else MemberCivs.Remove(id);
		return changed;
	}

	/// <summary>Tells the other members which rules this client has (Steam member data "modcore.mods").</summary>
	public static void PublishMods() {
		if (!_lobby.HasValue) return;
		try {
			_lobby.Value.SetMemberData(ModsKey, LobbyRuleRegistry.DescribeMods());
			_lobby.Value.SetMemberData(BuildsKey, LobbyMods.DescribeBuilds());
			MemberKeys[LocalSteamId] = LobbyRuleRegistry.ParseKeys(LobbyRuleRegistry.DescribeMods()) ?? new HashSet<string>();
			var civKeys = new List<string>();
			foreach (var c in CivilizationRegistry.All) civKeys.Add(CivTag(c));
			_lobby.Value.SetMemberData(CivsKey, "v3" + string.Join(",", civKeys));
			PublishCivilizationTable();
		}
		catch (Exception e) { CoreLog.Once("lobby:publish", "lobby: could not publish the rule keys: " + e.Message); }
	}

	/// <summary>
	/// Host, before the match: the lobby's civilization table plus this computer's missing civilizations (<see cref="CivilizationTable.Build"/>).
	/// Existing numbers are kept, so a new host after the old one left does not move anybody's numbers.
	/// </summary>
	private static void PublishCivilizationTable() {
		if (!_lobby.HasValue || !IsHost || RulesFrozen || CivilizationRegistry.All.Count == 0) return;
		try {
			string existing = _lobby.Value.GetData(CivilizationTable.Key);
			string table = CivilizationTable.Build(existing);
			if (table != existing) _lobby.Value.SetData(CivilizationTable.Key, table);
			CivilizationTable.Read(table);
		}
		catch (Exception e) { CoreLog.Once("lobby:civtable", "lobby: could not publish the civilization table: " + e.Message); }
	}

	private static void ReadCivilizationTable(SteamLobby lobby) {
		try { CivilizationTable.Read(lobby.GetData(CivilizationTable.Key)); }
		catch (Exception e) { CoreLog.Once("lobby:civtable:read", "lobby: could not read the civilization table: " + e.Message); }
	}
}
