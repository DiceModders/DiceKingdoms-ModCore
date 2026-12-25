using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using GameLobbySettings = DiceKingdoms.Game.LobbySettings;

namespace DiceModders.ModCore;

public static partial class ModCore {
	public static partial class Lobby {
		/// <summary>
		/// Lobby settings presets: every lobby rule and the game's own match settings in one short code, so the host does not set everything again
		/// before each match. The code is <c>"DKP1:" + Base64(raw DEFLATE(UTF-8 text))</c>; the text is one <c>key=value</c> line per setting
		/// ('\n' after every line), keys sorted ordinal. Keys: every registered lobby rule with its lobby-data text (Toggle 1/0, Number and Choice an
		/// invariant integer, Text the raw text), the game's settings as <c>game.timer</c> (0 fast, 1 slow, 2 unlimited), <c>game.multiMeteor</c>,
		/// <c>game.teams</c>, <c>game.wonderVictory</c> (1/0). In every value '\' is written "\\" and a line break "\n". Importing ignores unknown keys,
		/// leaves missing keys unchanged and reads values like the lobby data (numbers clamped); only the host, and only while the rules are not fixed.
		/// Saved presets are files in <c>BepInEx\config\DiceModders.Presets\&lt;name&gt;.txt</c> holding the code; the settings of the last match the
		/// local player hosted are <c>_last.txt</c>, put back once when the local player opens a new lobby (<see cref="RestoreLast"/>).
		/// </summary>
		public static class Presets {
			/// <summary>The code's prefix (the format version).</summary>
			public const string Prefix = "DKP1:";
			internal const string LastName = "_last";

			/// <summary>The local player may load or import now: the host of a lobby whose rules are not fixed (or a local game before the match).</summary>
			public static bool CanApply { get { Core.Ensure(); return !LobbyState.RulesFrozen && (LobbyState.IsHost || !LobbyState.InLobby); } }

			/// <summary>Saved presets changed (saved, deleted).</summary>
			public static event Action Changed;

			/// <summary>
			/// Put the settings of the last hosted match back once when the local player opens a new lobby (default on). Kept in ModCore's config
			/// ([Presets] RestoreLast).
			/// </summary>
			public static bool RestoreLast {
				get => Plugin.RestoreLastPreset?.Value ?? _restoreLast;
				set { _restoreLast = value; if (Plugin.RestoreLastPreset != null) Plugin.RestoreLastPreset.Value = value; }
			}
			private static bool _restoreLast = true;

			// ------------------------------------------------------------------ the code

			/// <summary>The current settings as a code (lobby values: the host's; game settings when the game's lobby is loaded).</summary>
			public static string Export() {
				Core.Ensure();
				var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
				foreach (var rule in LobbyRuleRegistry.Internal) {
					try { values[rule.Key] = rule.LiveRaw ?? ""; }
					catch (Exception e) { CoreLog.Once("presets:export:" + rule.Key, "presets: rule '" + rule.Key + "': " + e.Message); }
				}
				ReadGame(values);
				var sb = new StringBuilder();
				foreach (var kv in values) sb.Append(kv.Key).Append('=').Append(Escape(kv.Value)).Append('\n');
				return Encode(sb.ToString());
			}

			/// <summary>
			/// Applies a code: every known key is set (unknown keys ignored, missing keys unchanged). Returns how many settings were read, or -1 when
			/// the code cannot be read or the local player cannot change the settings now (<see cref="CanApply"/>).
			/// </summary>
			public static int Import(string code) {
				Core.Ensure();
				if (!CanApply) return -1;
				var values = Decode(code);
				if (values == null) return -1;
				int n = 0;
				foreach (var kv in values) {
					try {
						if (kv.Key.StartsWith("game.", StringComparison.Ordinal)) { if (WriteGame(kv.Key, kv.Value)) n++; continue; }
						var rule = LobbyRuleRegistry.Find(kv.Key);
						if (rule != null && rule.TrySetRaw(kv.Value)) n++;
					}
					catch (Exception e) { CoreLog.Once("presets:import:" + kv.Key, "presets: '" + kv.Key + "': " + e.Message); }
				}
				CoreLog.Info($"presets: {n} of {values.Count} setting(s) applied");
				return n;
			}

			/// <summary>The settings in a code (key -> unescaped value), or null when it is not a DKP1 code.</summary>
			public static IReadOnlyDictionary<string, string> Read(string code) => Decode(code);

			internal static string Encode(string text) {
				using var output = new MemoryStream();
				using (var deflate = new DeflateStream(output, CompressionLevel.Optimal, true)) {
					var bytes = new UTF8Encoding(false).GetBytes(text);
					deflate.Write(bytes, 0, bytes.Length);
				}
				return Prefix + Convert.ToBase64String(output.ToArray());
			}

			private static Dictionary<string, string> Decode(string code) {
				if (string.IsNullOrWhiteSpace(code)) return null;
				code = code.Trim();
				if (!code.StartsWith(Prefix, StringComparison.Ordinal)) return null;
				string text;
				try {
					var bytes = Convert.FromBase64String(code.Substring(Prefix.Length).Trim());
					using var input = new DeflateStream(new MemoryStream(bytes), CompressionMode.Decompress);
					using var reader = new StreamReader(input, new UTF8Encoding(false));
					text = reader.ReadToEnd();
				}
				catch (Exception e) { CoreLog.Warn("presets: the code cannot be read: " + e.Message); return null; }
				var map = new Dictionary<string, string>(StringComparer.Ordinal);
				foreach (var line in text.Split('\n')) {
					int eq = line.IndexOf('=');
					if (eq <= 0) continue;
					map[line.Substring(0, eq)] = Unescape(line.Substring(eq + 1).TrimEnd('\r'));
				}
				return map;
			}

			private static string Escape(string value) => (value ?? "").Replace("\\", "\\\\").Replace("\n", "\\n");

			private static string Unescape(string value) {
				if (value.IndexOf('\\') < 0) return value;
				var sb = new StringBuilder(value.Length);
				for (int i = 0; i < value.Length; i++) {
					char c = value[i];
					if (c == '\\' && i + 1 < value.Length) {
						char next = value[i + 1];
						if (next == 'n') { sb.Append('\n'); i++; continue; }
						if (next == '\\') { sb.Append('\\'); i++; continue; }
					}
					sb.Append(c);
				}
				return sb.ToString();
			}

			// ------------------------------------------------------------------ the game's own settings

			private static GameLobbySettings GameSettings {
				get {
					try { var gs = MatchState.Game; return gs != null ? gs.LobbySettings : null; }
					catch { return null; }
				}
			}

			private static void ReadGame(SortedDictionary<string, string> values) {
				var s = GameSettings;
				if (s == null) return;
				try {
					int timer = (int)s.timerSpeed.Value;
					if (timer == (int)MatchTimerSpeed.Unlimited && _chosenTimer >= 0) timer = _chosenTimer;   // forced by the game for a match with fewer than two humans
					values["game.timer"] = timer.ToString(CultureInfo.InvariantCulture);
					values["game.multiMeteor"] = s.multiMeteor.Value ? "1" : "0";
					values["game.teams"] = s.teams.Value ? "1" : "0";
					values["game.wonderVictory"] = s.wonderVictory.Value ? "1" : "0";
				}
				catch (Exception e) { CoreLog.Once("presets:readgame", "presets: could not read the game's lobby settings: " + e.Message); }
			}

			/// <summary>
			/// Sets one of the game's lobby settings. <c>Setting.Value</c> raises the set's OnChange, on which the game's lobby (<c>GameState</c>,
			/// as owner) marks its networked copy dirty, so the clients get it the game's own way; the lobby screen follows OnValueChanged.
			/// </summary>
			private static bool WriteGame(string key, string raw) {
				var s = GameSettings;
				if (s == null) return false;
				if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v)) {
					if (raw.Equals("true", StringComparison.OrdinalIgnoreCase)) v = 1;
					else if (raw.Equals("false", StringComparison.OrdinalIgnoreCase)) v = 0;
					else return false;
				}
				switch (key) {
					case "game.timer": {
						var speed = (GameLobbySettings.TimerSpeed)Math.Clamp(v, 0, 2);
						if (s.timerSpeed.Value != speed) s.timerSpeed.Value = speed;
						return true;
					}
					case "game.multiMeteor": if (s.multiMeteor.Value != (v != 0)) s.multiMeteor.Value = v != 0; return true;
					case "game.teams": if (s.teams.Value != (v != 0)) s.teams.Value = v != 0; return true;
					case "game.wonderVictory": if (s.wonderVictory.Value != (v != 0)) s.wonderVictory.Value = v != 0; return true;
					default: return false;
				}
			}

			// ------------------------------------------------------------------ saved presets

			/// <summary>BepInEx\config\DiceModders.Presets.</summary>
			public static string Folder => Path.Combine(BepInEx.Paths.ConfigPath, "DiceModders.Presets");

			/// <summary>The names of the saved presets, sorted (the last-used file "_last" is not listed).</summary>
			public static IReadOnlyList<string> Names() {
				var list = new List<string>();
				try {
					if (!Directory.Exists(Folder)) return list;
					foreach (var file in Directory.GetFiles(Folder, "*.txt")) {
						string name = Path.GetFileNameWithoutExtension(file);
						if (!name.StartsWith("_", StringComparison.Ordinal)) list.Add(name);
					}
				}
				catch (Exception e) { CoreLog.Once("presets:list", "presets: could not list the saved presets: " + e.Message); }
				list.Sort(StringComparer.OrdinalIgnoreCase);
				return list;
			}

			/// <summary>A name that can be a file name (letters, digits, spaces and - _ . ( )), at most 40 characters; empty when nothing is left.</summary>
			public static string CleanName(string name) {
				var sb = new StringBuilder();
				foreach (char c in (name ?? "").Trim()) {
					if (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '.' || c == '(' || c == ')') sb.Append(c);
					if (sb.Length >= 40) break;
				}
				return sb.ToString().Trim().TrimStart('_', '.').Trim();
			}

			/// <summary>Saves the current settings as <paramref name="name"/> (replaces a preset of the same name). Returns the saved name, or null.</summary>
			public static string Save(string name) {
				string clean = CleanName(name);
				if (clean.Length == 0) return null;
				if (!WriteFile(clean, Export())) return null;
				RaiseChanged();
				return clean;
			}

			/// <summary>Applies a saved preset (see <see cref="Import"/>); -1 when it does not exist or cannot be applied now.</summary>
			public static int Load(string name) {
				string code = ReadFile(CleanName(name));
				return code == null ? -1 : Import(code);
			}

			public static bool Delete(string name) {
				string clean = CleanName(name);
				if (clean.Length == 0) return false;
				try {
					string path = PathOf(clean);
					if (!File.Exists(path)) return false;
					File.Delete(path);
					RaiseChanged();
					return true;
				}
				catch (Exception e) { CoreLog.Warn("presets: could not delete '" + clean + "': " + e.Message); return false; }
			}

			private static string PathOf(string name) => Path.Combine(Folder, name + ".txt");

			private static bool WriteFile(string name, string code) {
				try {
					Directory.CreateDirectory(Folder);
					File.WriteAllText(PathOf(name), code + "\n", new UTF8Encoding(false));
					return true;
				}
				catch (Exception e) { CoreLog.Warn("presets: could not save '" + name + "': " + e.Message); return false; }
			}

			private static string ReadFile(string name) {
				try {
					string path = PathOf(name);
					return name.Length > 0 && File.Exists(path) ? File.ReadAllText(path).Trim() : null;
				}
				catch (Exception e) { CoreLog.Warn("presets: could not read '" + name + "': " + e.Message); return null; }
			}

			private static void RaiseChanged() {
				var handler = Changed;
				if (handler == null) return;
				foreach (Action d in handler.GetInvocationList()) {
					try { d(); } catch (Exception e) { CoreLog.Error("Lobby.Presets.Changed handler failed: " + e); }
				}
			}

			// ------------------------------------------------------------------ the last hosted match

			private static string _pending;      // the last settings, waiting for the new lobby's GameState
			private static int _chosenTimer = -1; // the host's own timer of the running match (-1: none), see SpawningAsServer

			/// <summary>
			/// This computer is about to make the islands (<c>GameState.SpawnIslands</c>, server only): the settings of a match it hosts become the last
			/// used ones. The timer is still the host's own here; <c>GameState.StartGame</c>, which comes later, forces it to Unlimited with fewer than
			/// two humans. A match taken over from another host never comes through here, so somebody else's settings are not kept.
			/// </summary>
			internal static void SpawningAsServer() {
				if (LobbyState.RulesFrozen) return;
				_pending = null;
				_chosenTimer = -1;
				var s = GameSettings;
				if (s != null) _chosenTimer = (int)s.timerSpeed.Value;
				if (LobbyState.IsHost && !IsQuickMatch) WriteFile(LastName, Export());
			}

			/// <summary>A quick-match lobby (the game's own lobby data): its host sets nothing there, so nothing is kept from it or put into it.</summary>
			private static bool IsQuickMatch => string.Equals(LobbyState.GetLobbyData("matchmaking"), "true", StringComparison.OrdinalIgnoreCase);

			/// <summary>
			/// The local player entered a lobby: when it opened a new one (host, alone), the last settings wait for the lobby scene's GameState. The game
			/// loads that scene after the lobby exists, and its Awake resets the game's settings (InitDefault), so earlier writes would be lost.
			/// </summary>
			internal static void EnteredLobby() {
				_pending = RestoreLast && LobbyState.IsHost && !LobbyState.RulesFrozen && LobbyState.Members.Count <= 1 ? ReadFile(LastName) : null;
			}

			/// <summary>The local player left the lobby: nothing waits any more.</summary>
			internal static void LeftLobby() => _pending = null;

			/// <summary>A new GameState woke up (after its InitDefault): the waiting settings are put back, once.</summary>
			internal static void GameReady() {
				_chosenTimer = -1;
				string code = _pending;
				if (code == null) return;
				_pending = null;
				if (!LobbyState.InLobby || !LobbyState.IsHost || LobbyState.RulesFrozen || IsQuickMatch) return;
				CoreLog.Info("presets: new lobby, putting the last hosted match's settings back");
				Import(code);
			}
		}
	}
}
