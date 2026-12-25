using System;
using System.Collections.Generic;
using DiceKingdoms.Game;
using DiceKingdoms.Interface;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using UnityEngine;

namespace DiceModders.ModCore;

public static partial class ModCore {
	/// <summary>
	/// How many buildings of one kind an island may have. A mod that adds a building suggests its default (<see cref="SuggestLimit"/>, e.g. the Casino:
	/// 1); a mod that lets the host change limits in the lobby (the Building limits mod) tells ModCore where its values are (<see cref="SetLimits"/>);
	/// a mod whose limits depend on the island (the Technology limits mod: on its learnt technologies) adds them with <see cref="AddIslandLimits"/>,
	/// and the stricter limit wins (<see cref="LimitOn"/>). ModCore checks the limit where the game checks a building (the same step on every computer), greys out a building at its limit in the build
	/// bar and adds "On this island: n of m" to its tooltip. Computer players' buildings are refused by the same check. An upgraded building (the
	/// upgraded Guard Tower) counts with its base building. When the Satanism disaster turns a house into a Sorcerer Tower too many, random Sorcerer
	/// Towers of that island burn until it keeps to the limit. 0 = no limit, the default of every building.
	/// </summary>
	public static class Buildings {
		private static readonly Dictionary<int, int> Suggested = new();
		private static readonly Dictionary<int, LobbyRule<bool>> SuggestedWhile = new();
		private static Func<BuildingTypeName, int?> _source;

		/// <summary>
		/// Suggests at most <paramref name="limit"/> buildings of <paramref name="type"/> (a base building) per island (0 = no limit). It is the limit
		/// whenever nothing else sets one (with the Building limits mod: its default, which the host can change). Call it in your plugin's Load, for a
		/// building your mod adds: a player without your mod would not keep to a limit on one of the game's buildings, and the computers would disagree.
		/// </summary>
		public static void SuggestLimit(BuildingTypeName type, int limit) => SuggestLimit(type, limit, null);

		/// <summary>
		/// The same, used only while <paramref name="rule"/> (the lobby rule that turns your building on) is on for everybody: ModCore uses a rule only
		/// when every player has its mod, so every computer then keeps to the limit.
		/// </summary>
		public static void SuggestLimit(BuildingTypeName type, int limit, LobbyRule<bool> rule) {
			Core.Ensure();
			Suggested[(int)type] = Math.Max(0, limit);
			if (rule != null) SuggestedWhile[(int)type] = rule; else SuggestedWhile.Remove((int)type);
			BuildingLimitHooks.Install();
			CoreLog.Info("buildings: limit for building " + (int)type + " (" + type + "): " + (limit <= 0 ? "none" : limit.ToString())
			             + (rule != null ? " while the rule '" + rule.Key + "' is on" : ""));
		}

		/// <summary>The limit per island a mod suggested for <paramref name="type"/>, or 0 (no limit) when none did (the default for a lobby rule).</summary>
		public static int SuggestedLimit(BuildingTypeName type) => Suggested.TryGetValue((int)type, out int limit) ? limit : 0;

		/// <summary>The suggested limit in force now: 0 while the rule it was suggested with is off (or not used because a player lacks its mod).</summary>
		private static int SuggestedNow(BuildingTypeName type) {
			int limit = SuggestedLimit(type);
			if (limit <= 0 || !SuggestedWhile.TryGetValue((int)type, out var rule)) return limit;
			// decided once per match, like every other rule gate: a member leaving during the match must not switch the limit on mid-match
			if (!LobbyState.MatchRunning) { SuggestedFrozen.Remove((int)type); return rule.Value && BuiltInChanges.EveryoneHas(rule) ? limit : 0; }
			if (!SuggestedFrozen.TryGetValue((int)type, out bool on)) SuggestedFrozen[(int)type] = on = rule.Value && BuiltInChanges.EveryoneHas(rule);
			return on ? limit : 0;
		}

		private static readonly Dictionary<int, bool> SuggestedFrozen = new();

		/// <summary>Forgets the decisions of the last match (called at match start and end), so the next match decides again.</summary>
		internal static void ClearFrozen() => SuggestedFrozen.Clear();

		/// <summary>
		/// Where the limits come from instead of the suggested ones: <paramref name="limits"/> gives the limit of a base building (0 = no limit), or null
		/// for the suggested one. Its answer must be the same on every computer during a match (a lobby rule's <c>Value</c> is). One source; a second
		/// call replaces the first.
		/// </summary>
		public static void SetLimits(string owner, Func<BuildingTypeName, int?> limits) {
			Core.Ensure();
			_source = limits;
			BuildingLimitHooks.Install();
			CoreLog.Info("buildings: limits set by " + (owner ?? "?"));
		}

		/// <summary>
		/// The limit per island in force for <paramref name="type"/> (for an upgraded building: its base building's), the same for every island: the
		/// <see cref="SetLimits"/> source's or the suggested one. 0 = no limit. Limits that depend on the island are in <see cref="LimitOn"/>.
		/// </summary>
		public static int LimitOf(BuildingTypeName type) {
			var baseType = BaseOf(type);
			int? value = null;
			try { value = _source?.Invoke(baseType); }
			catch (Exception e) { CoreLog.Once("buildings:source", "buildings: the limits source failed: " + e.Message); }
			return Math.Max(0, value ?? SuggestedNow(baseType));
		}

		private static readonly Dictionary<string, Func<Island, BuildingTypeName, int>> IslandSources = new();
		private static Func<Island, BuildingTypeName, int>[] _islandSources = Array.Empty<Func<Island, BuildingTypeName, int>>();
		private static readonly Dictionary<string, Func<BuildingTypeName, bool>> Owners = new();
		private static KeyValuePair<string, Func<BuildingTypeName, bool>>[] _owners = Array.Empty<KeyValuePair<string, Func<BuildingTypeName, bool>>>();

		/// <summary>
		/// The same as <see cref="AddIslandLimits(string, Func{Island, BuildingTypeName, int})"/>, and the source "owns" every building for which
		/// <paramref name="owns"/> answers true: for such a building the limit that is the same for every island (<see cref="LimitOf"/>: the Building
		/// limits mod's number or the suggested limit) is not used, only the island sources (the stricter of them wins; 0 = no limit). The Technology
		/// limits mod owns every building that has at least one pair. <paramref name="owns"/> must give the same answer on every computer at the same
		/// step (read frozen rule values only). Screens can ask <see cref="OwnerOf"/> to show such a building's own setting as locked.
		/// </summary>
		public static void AddIslandLimits(string owner, Func<Island, BuildingTypeName, int> limits, Func<BuildingTypeName, bool> owns) {
			AddIslandLimits(owner, limits);
			owner ??= "?";
			if (limits != null && owns != null) Owners[owner] = owns; else Owners.Remove(owner);
			_owners = new List<KeyValuePair<string, Func<BuildingTypeName, bool>>>(Owners).ToArray();
		}

		/// <summary>
		/// The owner (as given to <see cref="AddIslandLimits(string, Func{Island, BuildingTypeName, int}, Func{BuildingTypeName, bool})"/>) of the
		/// island source that owns <paramref name="type"/>'s base building now, or null when none does. While a building is owned, its
		/// <see cref="LimitOf"/> value is ignored. The first owner in registration order answers.
		/// </summary>
		public static string OwnerOf(BuildingTypeName type) {
			var owners = _owners;
			if (owners.Length == 0) return null;
			var baseType = BaseOf(type);
			foreach (var o in owners) {
				try { if (o.Value(baseType)) return o.Key; }
				catch (Exception e) { CoreLog.Once("buildings:owner:" + o.Key, "buildings: the owner check of '" + o.Key + "' failed: " + e.Message); }
			}
			return null;
		}

		/// <summary>
		/// Adds limits that depend on the island, for example on the technologies its player has learnt (the Technology limits mod):
		/// <paramref name="limits"/> gets the island and a base building and gives its limit there (0 = no limit). It is combined with
		/// <see cref="LimitOf"/> and with every other island source: the stricter (smallest non-zero) limit wins. Read only synced game state (the
		/// island's buildings, its learnt technologies) and frozen rule values, so the answer is the same on every computer at the same step.
		/// One source per <paramref name="owner"/>; a second call with the same owner replaces it, null removes it.
		/// </summary>
		public static void AddIslandLimits(string owner, Func<Island, BuildingTypeName, int> limits) {
			Core.Ensure();
			owner ??= "?";
			if (limits != null) IslandSources[owner] = limits; else IslandSources.Remove(owner);
			_islandSources = new List<Func<Island, BuildingTypeName, int>>(IslandSources.Values).ToArray();
			if (Owners.Remove(owner)) _owners = new List<KeyValuePair<string, Func<BuildingTypeName, bool>>>(Owners).ToArray();   // the 3-argument call adds it again
			BuildingLimitHooks.Install();
			CoreLog.Info("buildings: island limits " + (limits != null ? "set" : "removed") + " by " + owner);
		}

		/// <summary>
		/// The limit in force for <paramref name="type"/> on <paramref name="island"/> (for an upgraded building: its base building's): the stricter of
		/// <see cref="LimitOf"/> and the island sources (<see cref="AddIslandLimits(string, Func{Island, BuildingTypeName, int})"/>). 0 = no limit.
		/// For a building an island source owns (<see cref="OwnerOf"/>) <see cref="LimitOf"/> is left out: only the island sources count.
		/// This is the limit ModCore checks.
		/// </summary>
		public static int LimitOn(Island island, BuildingTypeName type) {
			var baseType = BaseOf(type);
			int limit = OwnerOf(baseType) != null ? 0 : LimitOf(baseType);
			var sources = _islandSources;
			if (island == null || sources.Length == 0) return limit;
			foreach (var source in sources) {
				int value = 0;
				try { value = source(island, baseType); }
				catch (Exception e) { CoreLog.Once("buildings:islandsource", "buildings: an island limits source failed: " + e.Message); }
				if (value > 0 && (limit <= 0 || value < limit)) limit = value;
			}
			return limit;
		}

		/// <summary>How many buildings of <paramref name="type"/>'s kind the island has now (an upgraded building counts with its base).</summary>
		public static int CountOn(Island island, BuildingTypeName type) => BuildingLimitHooks.Count(island?.grid, BaseOf(type));

		/// <summary>The base building of an upgraded one (the upgraded Guard Tower: the Guard Tower), else <paramref name="type"/> itself.</summary>
		public static BuildingTypeName BaseOf(BuildingTypeName type) => BuildingLimitHooks.BaseOf(type);
	}
}

/// <summary>
/// The game's own checks the limits ride on (Harmony; none of them takes a struct by reference):
/// <list type="bullet">
/// <item><c>BuildData.CanBuildType</c> postfix: the check when a building is placed (<c>DoAction</c>), on every computer at the same step, with the
/// buildings placed earlier in the phase already on the island. This is the check that counts.</item>
/// <item><c>BuildData.PlaceBuildingBulk</c> prefix: walls come ten at a time and the game checks the type once per group, so a group that would go
/// over is refused when it is planned (the other computers never get it).</item>
/// <item><c>AIPlay.AssertAction</c> prefix: a computer player whose wall ring was refused by the limit keeps its building without the walls (the game
/// would throw and end its build turn).</item>
/// <item><c>Satanism</c>'s iterator (<c>MoveNext</c>) postfix: the one disaster that adds a building (a house becomes a Sorcerer Tower). Over the
/// limit, random Sorcerer Towers of the island burn until it fits, the same ones on every computer.</item>
/// <item><c>BuildData.CanAfford</c> postfix: placing with Shift held stops at the limit, and a computer player does not pick a building at its limit (the
/// game asks CanAfford in the build bar, its tooltip, OnPlace and the computer players' choice). Not while the build bar is redrawn: there a false CanAfford would make the tooltip say resources are missing.</item>
/// <item><c>BuildData.CanAffordBulk</c> postfix: the wall placer shows red when the walls would go over.</item>
/// <item><c>BuildInterface.RefreshBuildingButtons</c> postfix: a building at its limit is greyed out (the game redraws the bar when resources or
/// technologies change and after every placement).</item>
/// <item><c>BuildInterface.TooltipText</c> postfix: "On this island: n of m".</item>
/// </list>
/// </summary>
internal static class BuildingLimitHooks {
	private static bool _installed;
	private static Dictionary<int, int> _upgrades;   // upgraded building -> base building

	internal static void Install() {
		if (_installed) return;
		_installed = true;
		try {
			var h = new Harmony("DiceModders.ModCore.buildinglimits");
			Patch(h, typeof(BuildData), "CanBuildType", nameof(CanBuildPostfix), false);
			Patch(h, typeof(BuildData), "PlaceBuildingBulk", nameof(BulkPrefix), true);
			Patch(h, typeof(DiceKingdoms.Game.AIPlay), "AssertAction", nameof(AiActionPrefix), true);
			Patch(h, typeof(Satanism._Execute_d__1), "MoveNext", nameof(SatanismPostfix), false);
			Patch(h, typeof(BuildData), "CanAfford", nameof(CanAffordPostfix), false);
			Patch(h, typeof(BuildData), "CanAffordBulk", nameof(CanAffordBulkPostfix), false);
			Patch(h, typeof(BuildInterface), "RefreshBuildingButtons", nameof(ButtonsPrefix), true);
			Patch(h, typeof(BuildInterface), "RefreshBuildingButtons", nameof(ButtonsPostfix), false);
			Patch(h, typeof(BuildInterface), "TooltipText", nameof(TooltipPostfix), false);
			CoreLog.Info("buildings: limits are checked");
		}
		catch (Exception e) { CoreLog.Error("buildings: limit hooks failed, building limits will not work: " + e); }
	}

	private static void Patch(Harmony h, Type type, string method, string patch, bool prefix) {
		var target = AccessTools.Method(type, method);
		if (target == null) { CoreLog.Error("buildings: " + type.Name + "." + method + " not found"); return; }
		var m = new HarmonyMethod(typeof(BuildingLimitHooks), patch);
		if (prefix) h.Patch(target, prefix: m); else h.Patch(target, postfix: m);
	}

	// ------------------------------------------------------------------ kinds and counts

	/// <summary>Upgraded -> base, from the game's ReplaceBuildings technologies; null until the game's data is loaded.</summary>
	private static Dictionary<int, int> Upgrades() {
		if (_upgrades != null) return _upgrades;
		// every technology list there is (a civilization mod may bring its own), so the map is the same on every computer whatever order Unity
		// lists them in; kept only once it has an upgrade in it (before the game fills its tables it may still be empty)
		var map = new Dictionary<int, int>();
		void Take(Technology t) {
			var r = t != null ? t.TryCast<ReplaceBuildings>() : null;
			if (r != null && r.upgradedBuildingType != r.baseBuildingType) map[(int)r.upgradedBuildingType] = (int)r.baseBuildingType;
		}
		foreach (var techs in Resources.FindObjectsOfTypeAll<Technologies>()) {
			Take(techs.upgradeGuardTower);
			var values = techs.Values;
			if (values != null) foreach (var t in values) Take(t);
		}
		if (map.Count == 0) return null;
		return _upgrades = map;
	}

	internal static BuildingTypeName BaseOf(BuildingTypeName type) {
		var map = Upgrades();
		return map != null && map.TryGetValue((int)type, out int b) ? (BuildingTypeName)b : type;
	}

	/// <summary>Buildings of the base kind on the island, counted afresh (the game's check needs the exact number).</summary>
	internal static int Count(IslandGrid grid, BuildingTypeName baseType) {
		if (grid == null) return 0;
		var map = Upgrades();
		int n = 0, want = (int)baseType;
		var e = grid.Buildings.GetEnumerator();
		while (e.MoveNext()) {
			var t = e.Current.type;
			if (t == null) continue;
			int name = (int)t.name;
			if (map != null && map.TryGetValue(name, out int b)) name = b;
			if (name == want) n++;
		}
		return n;
	}

	// the screen asks often (the wall placer every frame): every kind counted once per island and frame, again when the island's building count changes
	private static IntPtr _grid;
	private static int _frame = -1, _total = -1;
	private static readonly Dictionary<int, int> Counted = new();

	private static int CountForScreen(IslandGrid grid, BuildingTypeName baseType) {
		if (grid == null) return 0;
		int total = grid.Buildings.Count;
		if (grid.Pointer != _grid || Time.frameCount != _frame || total != _total) {
			_grid = grid.Pointer; _frame = Time.frameCount; _total = total;
			Counted.Clear();
			var map = Upgrades();
			var e = grid.Buildings.GetEnumerator();
			while (e.MoveNext()) {
				var t = e.Current.type;
				if (t == null) continue;
				int name = (int)t.name;
				if (map != null && map.TryGetValue(name, out int b)) name = b;
				Counted[name] = Counted.TryGetValue(name, out int c) ? c + 1 : 1;
			}
		}
		return Counted.TryGetValue((int)baseType, out int n) ? n : 0;
	}

	// ------------------------------------------------------------------ the game's checks

	public static void CanBuildPostfix(BuildData __instance, BuildingType __0, ref bool __result) {
		try {
			if (!__result || __0 == null) return;
			var island = __instance.Island;
			int limit = ModCore.Buildings.LimitOn(island, __0.name);
			if (limit > 0 && Count(island?.grid, BaseOf(__0.name)) >= limit) __result = false;
		}
		catch (Exception e) { CoreLog.Once("buildings:check", "buildings: limit check failed: " + e); }
	}

	/// <summary>
	/// The Satanism disaster has just turned a house into a Sorcerer Tower (its iterator is at state 3 only after that step): towers over the
	/// island's limit burn. The iterator's own random was drawn once, for the house, and is not used again; every computer has it in the same state.
	/// </summary>
	public static void SatanismPostfix(Satanism._Execute_d__1 __instance) {
		try {
			if (__instance.__1__state != 3) return;
			var island = __instance._island_5__2;
			int burnt = BurnOver(island, BuildingTypeName.SORCERER_TOWER, __instance.random.state);
			if (burnt == 0 || !__instance.gameState.IsOwner) return;   // the host writes the log for everybody, as the game does
			for (; burnt > 0; burnt--) PostBurnt(island.Owner);
		}
		catch (Exception e) { CoreLog.Once("buildings:satanism", "buildings: limit check after Satanism failed: " + e); }
	}

	/// <summary>
	/// Burns random buildings of <paramref name="type"/>'s kind (as a player burns one: remains stay) until the island keeps to its limit; returns how
	/// many. Lock-step: candidates sorted by position (x, then y), index = high 32 bits of state * count, then the game's own xorshift step.
	/// <paramref name="random"/> is a copy, so no random of the game moves.
	/// </summary>
	private static int BurnOver(Island island, BuildingTypeName type, uint random) {
		var grid = island?.grid;
		int limit = ModCore.Buildings.LimitOn(island, type);
		if (grid == null || limit <= 0) return 0;
		var baseType = BaseOf(type);
		var found = new List<Unity.Mathematics.int2>();
		var e = grid.Buildings.GetEnumerator();
		while (e.MoveNext()) {
			var b = e.Current;
			if (b.type != null && BaseOf(b.type.name) == baseType) found.Add(b.transform.position);
		}
		found.Sort((a, b) => a.x != b.x ? a.x.CompareTo(b.x) : a.y.CompareTo(b.y));
		int burnt = 0;
		for (; found.Count > limit; burnt++) {
			int i = (int)((ulong)random * (ulong)found.Count >> 32);
			random ^= random << 13;
			random ^= random >> 17;
			random ^= random << 5;
			grid.RemoveBuilding(Building.Id.OfPosition(found[i]), 0f);
			found.RemoveAt(i);
		}
		return burnt;
	}

	/// <summary>A line in the game's log (the host's language), with the player's coloured name where the text has {0}.</summary>
	private static void PostBurnt(Player owner) {
		const string mark = "\u0001";
		string text = ModCore.Texts.ByAssembly.TryGetValue(typeof(Core).Assembly.GetName().Name, out var set) && set.Has("buildings.towerBurnt")
			? set.Get("buildings.towerBurnt", new object[] { mark }) : "Building limit: a Sorcerer Tower of " + mark + " burnt down.";
		var line = new GameText();
		var parts = text.Split(mark);
		for (int i = 0; i < parts.Length; i++) {
			if (i > 0) line.Player(new MatchPlayer(owner));
			line.Text(parts[i]);
		}
		ModCore.Messages.Post(line);
	}

	private static bool _bulkRefused;   // the last PlaceBuildingBulk was refused by a limit

	public static bool BulkPrefix(BuildData __instance, Il2CppReferenceArray<Building> __0, ref bool __result) {
		_bulkRefused = false;
		try {
			if (__0 == null || __0.Length == 0) return true;
			var type = __0[0].type;
			if (type == null) return true;
			var island = __instance.Island;
			int limit = ModCore.Buildings.LimitOn(island, type.name);
			if (limit <= 0 || Count(island?.grid, BaseOf(type.name)) + __0.Length <= limit) return true;
			__result = false;
			_bulkRefused = true;
			return false;
		}
		catch (Exception e) { CoreLog.Once("buildings:bulk", "buildings: wall limit check failed: " + e); return true; }
	}

	/// <summary>A computer player's failed action throws in the game; walls refused by the limit are no error (the game calls this right after the placement).</summary>
	public static bool AiActionPrefix(BuildData.Action.Type __1, bool __2) {
		if (__2 || __1 != BuildData.Action.Type.PLACE_BUILDING_BULK || !_bulkRefused) return true;
		_bulkRefused = false;
		return false;
	}

	public static void CanAffordPostfix(BuildData __instance, BuildingType __0, ref bool __result) {
		try {
			if (!__result || __0 == null) return;
			if (_inBar && _barFrame == Time.frameCount) return;   // the build bar and its tooltips: greyed in ButtonsPostfix instead
			var island = __instance.Island;
			int limit = ModCore.Buildings.LimitOn(island, __0.name);
			if (limit > 0 && CountForScreen(island?.grid, BaseOf(__0.name)) >= limit) __result = false;
		}
		catch (Exception e) { CoreLog.Once("buildings:afford", "buildings: limit check (keep placing) failed: " + e); }
	}

	// while the game redraws the build bar (its tooltips are made there too), CanAfford is left alone: false would add "Missing:" to the tooltip
	private static bool _inBar;
	private static int _barFrame = -1;

	public static void ButtonsPrefix() { _inBar = true; _barFrame = Time.frameCount; }

	public static void CanAffordBulkPostfix(BuildData __instance, BuildingType __0, int __1, ref bool __result) {
		try {
			if (!__result || __0 == null) return;
			var island = __instance.Island;
			int limit = ModCore.Buildings.LimitOn(island, __0.name);
			if (limit > 0 && CountForScreen(island?.grid, BaseOf(__0.name)) + Math.Max(1, __1) > limit) __result = false;
		}
		catch (Exception e) { CoreLog.Once("buildings:affordbulk", "buildings: wall limit check failed: " + e); }
	}

	public static void ButtonsPostfix(BuildInterface __instance) {
		_inBar = false;
		try {
			var island = __instance.Data?.Island;
			var grid = island?.grid;
			var types = __instance.buildableBuildingTypes;
			var buttons = __instance.buildingButtons;
			if (grid == null || types == null || buttons == null) return;
			for (int i = 0; i < types.Length && i < buttons.Length; i++) {
				var t = types[i];
				if (t == null) continue;
				int limit = ModCore.Buildings.LimitOn(island, t.name);
				if (limit <= 0 || CountForScreen(grid, BaseOf(t.name)) < limit) continue;
				var button = buttons[i]?.button;
				if (button != null) button.Interactable = false;
			}
		}
		catch (Exception e) { CoreLog.Once("buildings:bar", "buildings: greying the build bar failed: " + e); }
	}

	public static void TooltipPostfix(BuildInterface __instance, BuildingType __0, ref StructuredText __result) {
		try {
			if (__0 == null || __result == null) return;
			var island = __instance.Data?.Island;
			int limit = ModCore.Buildings.LimitOn(island, __0.name);
			if (limit <= 0) return;
			int count = CountForScreen(island?.grid, BaseOf(__0.name));
			string text = ModCore.Texts.ByAssembly.TryGetValue(typeof(Core).Assembly.GetName().Name, out var set) && set.Has("buildings.limit")
				? set.Get("buildings.limit", count, limit) : "On this island: " + count + " of " + limit;
			StructuredText line = new GameText().Text("\n" + text).ToGame();
			__result = __result + line;
		}
		catch (Exception e) { CoreLog.Once("buildings:tooltip", "buildings: limit tooltip failed: " + e.Message); }
	}
}
