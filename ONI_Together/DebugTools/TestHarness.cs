using HarmonyLib;
using Newtonsoft.Json;
using ONI_Together.Misc;
using ONI_Together.Misc.World;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.ServerMode;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using UnityEngine;

namespace ONI_Together.DebugTools
{
	/// <summary>
	/// Scripted test rig, inactive unless the process was started with the environment
	/// variable ONI_TOGETHER_TEST_DIR. It exists so that a host and a client can run on
	/// one machine, be driven from a script and compared without anyone clicking:
	///  - ONI_TOGETHER_KLEI_ROOT: replaces Documents\Klei for save files, prefs and mods,
	///    so a second game instance never touches the real profile.
	///  - ONI_TOGETHER_AUTO: "host:<save path>[:<ip>:<port>]" loads that save and starts a
	///    LAN server from the main menu; "join:<ip>:<port>" connects as a client.
	///    "new|<seed>|<ip>|<port>[|<colony>[|<cluster id>]]" generates a new universe (default: the
	///    shared-universe cluster), embarks with the default crew and hosts it (SharedUniverse.NewUniverseFlow).
	///  - ONI_TOGETHER_AUTO_CLAIM: "first" or a world id [",random"]; a client claims a home by itself
	///    once the host sent the universe info (SharedUniverse.HomeClaimClient).
	///  - <TEST_DIR>\commands.txt is polled twice a second; every new line is a command
	///    (see Execute) and its result is appended to <TEST_DIR>\results.txt. Dumps of a
	///    world region go to <TEST_DIR>\dump_<name>.json so the two sides can be diffed.
	/// Nothing here runs for ordinary players.
	/// </summary>
	internal static class TestHarness
	{
		internal static readonly string Dir = Environment.GetEnvironmentVariable("ONI_TOGETHER_TEST_DIR");
		internal static readonly string KleiRoot = Environment.GetEnvironmentVariable("ONI_TOGETHER_KLEI_ROOT");
		internal static readonly string Auto = Environment.GetEnvironmentVariable("ONI_TOGETHER_AUTO");
		internal static bool Enabled => !string.IsNullOrEmpty(Dir);

		/// <summary>ONI_TOGETHER_TEST_LOSS: share (0..1) of outgoing unreliable datagrams to drop; simulates a lossy link.</summary>
		internal static readonly float DropUnreliableChance = ParseLoss(Environment.GetEnvironmentVariable("ONI_TOGETHER_TEST_LOSS"));
		private static int _droppedUnreliable;
		internal static void CountDroppedUnreliable() => _droppedUnreliable++;

		private static float ParseLoss(string text)
		{
			return float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) ? Mathf.Clamp01(value) : 0f;
		}

		private static long _consumed;
		private static float _nextPoll;
		private static bool _autoDone;

		/// <summary>
		/// The profile redirect starts at the main menu, not at mod load: KMod.Manager
		/// clears mods.json's mod_load_in_progress flag right after the mods loaded, and
		/// with the redirect already active that write landed in the test profile while
		/// the real file kept "true", so the next instance booted in mod safe mode.
		/// </summary>
		internal static bool RedirectActive;
		private static string CommandsPath => Path.Combine(Dir, "commands.txt");
		private static string ResultsPath => Path.Combine(Dir, "results.txt");

		internal static void Init(GameObject modules)
		{
			if (!Enabled) return;
			try
			{
				Directory.CreateDirectory(Dir);
				_consumed = StaleCommandBytes();
				modules.AddComponent<TestHarnessBehaviour>();
				try { EntityJournal.Install(MultiplayerMod.Harmony); }
				catch (Exception ex) { DebugConsole.LogError($"[TestHarness] entity journal not installed: {ex}"); }
				Result($"harness ready; kleiRoot={KleiRoot}; auto={Auto}" + (_consumed > 0 ? $"; skipped {_consumed} bytes of commands written before this process started" : string.Empty));
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[TestHarness] Init failed: {ex}");
			}
		}

		/// <summary>
		/// Commands an earlier process left in commands.txt are not replayed: on 188 a folder that a scenario failed to clear
		/// made the next client run the previous run's last commands, "quit" included, right after the main menu. Lines
		/// written after this process started still run (the file's last write is later than the process start).
		/// </summary>
		private static long StaleCommandBytes()
		{
			try
			{
				var info = new FileInfo(CommandsPath);
				if (!info.Exists)
					return 0;
				System.DateTime started = System.Diagnostics.Process.GetCurrentProcess().StartTime;
				return info.LastWriteTime < started ? info.Length : 0;
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[TestHarness] Could not check commands.txt for stale commands: {ex.Message}");
				return 0;
			}
		}

		internal static void OnMainMenu()
		{
			if (!Enabled) return;
			RedirectActive = !string.IsNullOrEmpty(KleiRoot);
			if (_autoDone || string.IsNullOrEmpty(Auto)) return;
			_autoDone = true;
			try
			{
				// One frame later: MainMenu.OnSpawn is still on the stack.
				CoroutineRunner.RunOne(AutoFlow());
			}
			catch (Exception ex)
			{
				Result($"auto failed: {ex}");
			}
		}

		private static System.Collections.IEnumerator AutoFlow()
		{
			yield return new WaitForSecondsRealtime(2f);
			// host|<save path>|<ip>|<port>   or   join|<ip>|<port>
			var parts = Auto.Split('|');
			if (parts[0] == "host" && parts.Length >= 2)
			{
				string save = parts[1];
				string ip = parts.Length >= 3 ? parts[2] : "127.0.0.1";
				int port = parts.Length >= 4 ? int.Parse(parts[3]) : 8090;
				Configuration.Instance.Host.LanSettings.Ip = ip;
				Configuration.Instance.Host.LanSettings.Port = port;
				Configuration.Instance.Host.LanSettings.Transport = LanTransportType.LiteNetLib;
				NetworkConfig.UpdateLanTransport();
				MultiplayerSession.ShouldHostAfterLoad = true;
				KCrashReporter.MOST_RECENT_SAVEFILE = save;
				SaveLoader.SetActiveSaveFilePath(save);
				Result($"auto host: loading {save}, will listen on {ip}:{port}");
				App.LoadScene("backend");
			}
			else if (parts[0] == "join" && parts.Length >= 3)
			{
				string ip = parts[1];
				int port = int.Parse(parts[2]);
				Configuration.Instance.Host.LanSettings.Transport = LanTransportType.LiteNetLib;
				NetworkConfig.UpdateLanTransport();
				Configuration.Instance.Client.LanSettings.Ip = ip;
				Configuration.Instance.Client.LanSettings.Port = port;
				Result($"auto join: {ip}:{port}");
				GameClient.ConnectToHost(ip: ip, port: port);
			}
			else if (parts[0] == Shared.SharedUniverse.NewUniverseRequest.Mode)
			{
				if (Shared.SharedUniverse.NewUniverseRequest.TryParse(Auto, out var request, out string error))
				{
					Result($"auto new: {request}");
					ONI_Together.SharedUniverse.NewUniverseFlow.Start(request, Result);
				}
				else
				{
					Result($"auto new FAILED at parse: {error}");
				}
			}
			else
			{
				Result($"auto: unrecognised '{Auto}'");
			}
		}

		internal static void Tick()
		{
			EntityJournal.Tick();
			if (Time.realtimeSinceStartup < _nextPoll) return;
			_nextPoll = Time.realtimeSinceStartup + 0.5f;
			try
			{
				if (!File.Exists(CommandsPath)) return;
				string[] lines;
				using (var fs = new FileStream(CommandsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
				{
					if (fs.Length <= _consumed) return;
					fs.Seek(_consumed, SeekOrigin.Begin);
					using var reader = new StreamReader(fs, Encoding.UTF8);
					string text = reader.ReadToEnd();
					_consumed = fs.Length;
					lines = text.Split('\n');
				}
				foreach (var raw in lines)
				{
					string line = raw.Trim();
					if (line.Length == 0 || line.StartsWith("#")) continue;
					string result;
					try { result = Execute(line); }
					catch (Exception ex) { result = "EXCEPTION " + ex; }
					Result($"{line} => {result}");
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[TestHarness] Tick failed: {ex}");
			}
		}

		internal static void Result(string text)
		{
			string line = $"[{System.DateTime.UtcNow:HH:mm:ss.fff}] {text}";
			DebugConsole.Log("[TestHarness] " + text);
			try { File.AppendAllText(ResultsPath, line + "\n"); } catch { }
		}

		/// <summary>
		/// Commands (cells are Grid cell indices; "x,y" is accepted too):
		///  dig CELL | cancel CELL | deconstruct CELL | sweep CELL | sweepitem CELL | unsweepitem CELL
		///  build PREFAB CELL ELEMENT [ORIENTATION 0-3] | prio CELL VALUE | speed 0-3 | pause | unpause | toggle
		///  camera CELL | dump NAME X0 Y0 X1 Y1 | dupes NAME | hardsync | fps [N [VSYNC]] | hud [on|off|toggle]
		///  log TEXT | status | xy CELL | dumpc NAME CELL RADIUS | items CELL | universe | quit
		///  entities NAME (every live networked object + the entity journal, see EntityDump)
		///  entdiff HOST_JSON CLIENT_JSON NAME [DETAIL] (per-object diff of two entity dumps)
		///  recon [on|off] | recon storage on|off; storages [FILTER]; store CELL ITEM MASS [INDEX] (storage reconciliation, see StorageReconciler)
		///  claims [NAME] | claim WORLD|first [random] [force] | save [PATH]  (shared-universe claim flow)
		///  worlds [NAME] (every world: start, discovered, printing pods, duplicants) | stories (story traits of the game)
		///  dialogs [close] (the game's confirm dialogs; close presses their OK) | resolution [W H] (windowed size)
		///  picker [state NAME|open|menu|close|select W|crew|claim|later|reroll I|rename I NAME|confirm|back|esc|shot NAME]  (home picker UI)
		///  immigration [NAME|time WORLD SECS|open WORLD|cards|pick I|reject|close]  (per-world printing pods)
		///  hostui [state NAME|open|menu|close|set FIELD TEXT|press KEY|esc|embark|welcome]  (Host shared universe dialog)
		///  research [NAME|set WHO TECH|clear WHO|points WHO TYPE N|route WORLD|avail [N]]  (M6 per-player research, see PerPlayerCommands)
		///  schedules [NAME|view me|all|next|WHO|own INDEX WHO|none|migrate|screen]  (M6 per-player schedules)
		///  mail [NAME|fill W TAG N|dest W D|none|next|auto W on|off|send W|ff [ID|all] [S]|list|census NAME TAGS|screen W]  (pod mail, see PodMailCommands)
		///  commands [NAME] | commands mode on|off|config | commands obstacle add CELL.. | clear | list
		///  commands obstacle build PREFAB CELL ELEMENT | commands setting CELL HASHNAME VALUE [NETID]  (command pipeline, see CommandHarness)
		///  netstats [NAME [reset]] | netstats reset (traffic per packet type, channel and peer; RTT; position age; M5 state)
		///  synccfg [legacy|m5] [key=value ...] (M5 switches, live) | world N (look at world N)
		///  simprobe [dump TAG]|on|off|reset|cell CELL|findgas|modify CELL ELEMENT KG [TEMPK] [flush]  (Phase 0 native gates G1-G4)
		///  latprobe on|off|reset|dump TAG|report HOST_TXT CLIENT_TXT NAME  (Phase 1 cell latency, host + client on one machine)
		///  logictick [status]|reset|watch CELL..|unwatch|dump TAG|timer CELL ON OFF|probe CELL  (Slice 3c logic tick bundles)
		///  cells TAG (per-world, per-chunk cell digests) | celldiff HOST_JSON CLIENT_JSON NAME [WORST]
		///  resync [NAME [reset]] | resync reset | resync hold on|off | resync world W [PLAYER] | resync chunk W CX CY [PLAYER] | resync inject heat|mass|solid [CELL]
		///  rockets [NAME] | rocketbuild findpad|pad CELL|above MODULE PREFAB|PAD [ENGINE] [HABITAT] | rocketop base|add|convert|remove|up|down TARGET [PREFAB] | rocketfly ... (rocket sync, see RocketCommands / RocketFlightCommands)
		///  kill NETID|NAME [DEATH_ID] | deaths  (duplicant death sync test and counters)
		///  critters  (host-to-client critter removal counters)
		/// </summary>
		private static string PauseStatus()
		{
			return $"pauses={MultiplayerPauseHold.PauseCount(SpeedControlScreen.Instance)} hold={MultiplayerPauseHold.DescribeReasons()} holdOwned={MultiplayerPauseHold.OwnsPause} playerPaused={MultiplayerPauseHold.PlayerPaused} resumeReady={MultiplayerPauseHold.ResumeWhenAllReady} emptyPause={MultiplayerPauseHold.PauseWhileEmpty}";
		}

		private static string SafeName(string text) => new string(text.Select(ch => char.IsLetterOrDigit(ch) || ch == '-' ? ch : '_').ToArray());

		/// <summary>"store": an item born in a storage, the way building logic makes one (no packet announces it).</summary>
		private static string StoreAt(int cell, string item, float mass, int index)
		{
			if (!Grid.IsValidCell(cell)) return $"invalid cell {cell}";
			GameObject holder = null;
			for (int layer = 0; layer < (int)ObjectLayer.NumLayers && holder == null; layer++)
			{
				var go = Grid.Objects[cell, layer];
				if (go != null && go.GetComponent<Storage>() != null) holder = go;
			}
			if (holder == null) return $"no storage at {cell}";
			var storages = holder.GetComponents<Storage>();
			if (index < 0 || index >= storages.Length) return $"{holder.name} has {storages.Length} storages";
			var storage = storages[index];
			var element = ElementLoader.FindElementByName(item);
			if (element != null)
			{
				storage.AddElement(element.id, mass, element.defaultValues.temperature, byte.MaxValue, 0);
			}
			else
			{
				var prefab = Assets.GetPrefab(new Tag(item));
				if (prefab == null) return $"unknown item {item}";
				var go = GameUtil.KInstantiate(prefab, storage.transform.GetPosition(), Grid.SceneLayer.Ore);
				go.SetActive(true);
				if (mass > 0f && go.TryGetComponent<PrimaryElement>(out var pe)) pe.Mass = mass;
				storage.Store(go, hide_popups: true);
			}
			return $"stored {item} {mass} kg in {EntityDump.PrefabOf(holder)}#{holder.GetExistingNetIdentity()?.NetId}:{index}: items={storage.items.Count} mass={storage.MassStored():0.###}";
		}

		private static string Execute(string line)
		{
			var a = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
			string cmd = a[0].ToLowerInvariant();
			switch (cmd)
			{
				case "seed":
					return $"seed={CustomGameSettings.Instance?.GetCurrentWorldgenSeed()} save={SaveGame.Instance?.BaseName} world={ClusterManager.Instance?.activeWorld?.name} grid={Grid.WidthInCells}x{Grid.HeightInCells}";
				case "status":
					return $"host={MultiplayerSession.IsHost} loss={DropUnreliableChance} dropped={_droppedUnreliable} inSession={MultiplayerSession.InActiveSession} client={GameClient.State} players={MultiplayerSession.PlayerCount} inGame={Utils.IsInGame()} speed={SpeedControlScreen.Instance?.GetSpeed()} paused={SpeedControlScreen.Instance?.IsPaused} {PauseStatus()} cycle={GameClock.Instance?.GetCycle()} time={GameClock.Instance?.GetTime():F1} ids={NetworkIdentityRegistry.Count} grid={Grid.WidthInCells}x{Grid.HeightInCells}";
				case "universe":
					return ONI_Together.SharedUniverse.PlayerIdentityService.Describe();
				case "claims":
					return ONI_Together.SharedUniverse.SharedUniverseCommands.Claims(a, WriteJson);
				case "claim":
					return ONI_Together.SharedUniverse.SharedUniverseCommands.Claim(a);
				case "worlds":
					return ONI_Together.SharedUniverse.SharedUniverseCommands.Worlds(a, WriteJson);
				case "save":
					return ONI_Together.SharedUniverse.SharedUniverseCommands.Save(a);
				case "stories":
					return ONI_Together.SharedUniverse.SharedUniverseCommands.Stories();
				case "dialogs":
					return ONI_Together.SharedUniverse.SharedUniverseCommands.Dialogs(a);
				case "resolution":
					return ONI_Together.SharedUniverse.SharedUniverseCommands.Resolution(a);
				case "picker":
					return ONI_Together.SharedUniverse.SharedUniverseCommands.Picker(a, WriteJson);
				case "hostui":
					return ONI_Together.SharedUniverse.HostUniverseScreen.Command(a, WriteJson);
				case "immigration":
					return ONI_Together.SharedUniverse.WorldImmigrationCommands.Run(a, WriteJson);
				case "commands":
					return ONI_Together.Commands.CommandHarness.Execute(a, WriteJson);
				case "rockets":
					return ONI_Together.Rockets.RocketCommands.Rockets(a, WriteJson);
				case "rocketbuild":
					return ONI_Together.Rockets.RocketCommands.Build(a);
				case "rocketop":
					return ONI_Together.Rockets.RocketCommands.Op(a);
				case "rocketfly":
					return ONI_Together.Rockets.RocketFlightCommands.Fly(a, WriteJson);
				case "research":
					return ONI_Together.SharedUniverse.PerPlayerCommands.Research(a, WriteJson);
				case "schedules":
					return ONI_Together.SharedUniverse.PerPlayerCommands.Schedules(a, WriteJson);
				case "mail":
					return ONI_Together.SharedUniverse.PodMailCommands.Run(a, WriteJson);
				case "sl":
					return ONI_Together.ServerMode.QuickCheckpointService.Command(a, WriteJson);
				case "worldpause":
					return ONI_Together.SharedUniverse.WorldTimelineService.Command(a, WriteJson);
				case "p30":
					return Protocol30Harness.Execute(a);
				case "xy":
				{
					int cell = ParseCell(a[1]);
					Grid.CellToXY(cell, out int x, out int y);
					return $"cell {cell} = {x},{y}";
				}
				case "census":
				{
					var byPrefab = new SortedDictionary<string, int[]>();
					int total = 0, local = 0;
					foreach (var identity in NetworkIdentityRegistry.AllIdentities)
					{
						if (identity == null) continue;
						string prefab;
						bool pickupable;
						try { prefab = identity.gameObject.PrefabID().ToString(); pickupable = identity.GetComponent<Pickupable>() != null; }
						catch { continue; }
						total++;
						if (!byPrefab.TryGetValue(prefab, out var counts)) byPrefab[prefab] = counts = new int[3];
						counts[0]++;
						// the local-vs-host origin column needs NetworkIdentity.HostAssigned (identity PR); left at 0 here
						if (pickupable) counts[2]++;
					}
					return WriteJson("census_" + a[1], new Dictionary<string, object>
					{
						["host"] = MultiplayerSession.IsHost,
						["cycle"] = GameClock.Instance?.GetCycle(),
						["time"] = GameClock.Instance != null ? Math.Round(GameClock.Instance.GetTime(), 1) : 0,
						["ids"] = total,
						["local"] = local,
						["pending"] = 0, // PendingRemovals arrives with the identity PR
						["prefabs"] = byPrefab,
					});
				}
				case "netstats":
				{
					// netstats reset | netstats [NAME [reset]]: per packet type/channel/peer rates since the last reset (NetStats)
					if (a.Length > 1 && a[1] == "reset")
					{
						NetStats.Reset();
						return "netstats reset";
					}
					var report = NetStats.Report();
					string path = WriteJson("netstats_" + (a.Length > 1 ? a[1] : "now"), report);
					string summary = NetStats.Summary(report);
					if (a.Length > 2 && a[2] == "reset") NetStats.Reset();
					return summary + " -> " + path;
				}
				case "synccfg":
					// synccfg [legacy|m5] [key=value ...]: the M5 switches, live, not saved (HighTickSettings.Apply)
					return Networking.Synchronization.HighTickSettings.Apply(a, 1);
				// ---- Slice 3a: hot cells ----
				case "hotcell":
					// hotcell: the host's hot-cell set (classes, sources) | hotcell promote CELL hot|fine|critical [STEPS] [RADIUS]
					return Networking.Synchronization.HotCells.Execute(a);
				case "simprobe":
				{
					// Phase 0 gates: simprobe [dump TAG] (counters -> simprobe_TAG.json) | on | off | reset | cell CELL
					// | modify CELL ELEMENT KG [TEMPK] [flush] (a local ModifyCell, optionally one 0 s native call)
					string text = Networking.Synchronization.SimNativeProbe.Execute(a);
					if (a.Length == 1 || a[1] == "dump")
						return text + " -> " + WriteJson("simprobe_" + (a.Length > 2 ? a[2] : "now"), Networking.Synchronization.SimNativeProbe.Describe());
					return text;
				}
				case "latprobe":
					// Phase 1.8: latprobe on|off|reset|dump TAG|report HOST_TXT CLIENT_TXT NAME (cell latency, host and client on one machine)
					return Networking.Synchronization.SyncLatencyProbe.Execute(a, Dir);
				case "logictick":
					// ---- Slice 3c: logic tick bundle ----
					// logictick [status]|reset|watch CELL..|unwatch|dump TAG|timer CELL ON OFF|probe CELL (edges by host logic tick, door transitions)
					return Networking.Synchronization.LogicTickBundleSync.Command(a, WriteJson);
				// ---- Slice 3b: conduit freeze ----
				case "pipes":
					// pipes [NAME] (freeze counters -> pipes_NAME.json) | pipes find [WORLD] (most moving pipes) | pipes view (camera area)
					return ONI_Together.Networking.Components.ConduitFreezeHarness.Run(a, WriteJson);
				// ---- Slice 4a: native mirror ----
				case "nativemirror":
					// nativemirror [NAME] (B0 frames + write filter -> nativemirror_NAME.json) | nativemirror reset
					return NativeMirrorHarness.Mirror(a, WriteJson);
				// ---- Slice 4b: thermal streams ----
				case "thermal":
					// thermal [TAG]: host / client stream counters; TAG: camera-area buildings, items (+ rot state), radiation -> thermal_TAG.json
					return Networking.Synchronization.ThermalSync.Harness(a, WriteJson);
				case "fields":
					// fields [TAG]: camera-area radiation / sunlight exposure / light sums and hashes (TAG: per cell -> fields_TAG.json)
					return NativeMirrorHarness.Fields(a, WriteJson);
				// ---- Slice 4c: extreme-engineering rigs (RigHarness: sealed box, rig make, rig watch / dump / compare) ----
				case "rig":
					return RigHarness.Command(a, WriteJson);
				case "world":
				{
					// world N: look at world N (ClusterManager.SetActiveWorld), as a player clicking it in the world selector
					int world = int.Parse(a[1]);
					if (ClusterManager.Instance == null || ClusterManager.Instance.GetWorld(world) == null) return $"no world {world}";
					ClusterManager.Instance.SetActiveWorld(world);
					return $"activeWorld={ClusterManager.Instance.activeWorldId}";
				}
				case "cells":
					// cells TAG: per-world, per-chunk cell digests over a few frames -> cells_TAG.json (result line "cells TAG done")
					return CellDigestDump.Start(Path.Combine(Dir, "cells_" + a[1] + ".json"), a[1], Result);
				case "celldiff":
					// celldiff HOST_JSON CLIENT_JSON NAME [WORST]: host vs client cell digests -> celldiff_NAME.json
					return CellDigestDump.Diff(a[1], a[2], Path.Combine(Dir, "celldiff_" + a[3] + ".json"), a.Length > 4 ? int.Parse(a[4]) : 10);
				case "resync":
					// M5 chunk resync: stats and the last repairs (host) / counters (client); queue repairs; inject drift on a client
					return Networking.Synchronization.CellResyncCommands.Execute(a, Dir);
				case "recon":
					// recon on|off: the host's entity reconciliation (off measures the raw event loss)
					// recon storage on|off: the host's storage digests and the client's block on locally created stored chunks
					if (a.Length > 2 && a[1] == "storage")
					{
						Networking.Synchronization.StorageReconciler.Enabled = a[2] != "off";
						Networking.Synchronization.StorageReconciler.BlockLocalCreation = a[2] != "off";
					}
					else if (a.Length > 1) Networking.Synchronization.EntityReconciler.Enabled = a[1] != "off";
					return $"recon enabled={Networking.Synchronization.EntityReconciler.Enabled} {Networking.Synchronization.EntityReconciler.Describe()} deferredDrops={Networking.Synchronization.DeferredDrops.Count}"
						+ $" storage={Networking.Synchronization.StorageReconciler.Enabled}/{Networking.Synchronization.StorageReconciler.BlockLocalCreation} {Networking.Synchronization.StorageReconciler.Describe()}";
				case "storages":
					// storages [filter]: every live storage and its items (harness\storages_<filter>.txt)
					return EntityDump.WriteStorages(Path.Combine(Dir, "storages_" + (a.Length > 1 ? SafeName(a[1]) : "all") + ".txt"), a.Length > 1 ? a[1] : "all");
				case "store":
					// store CELL ITEM MASS [INDEX]: puts an element chunk or a prefab item straight into a storage at CELL (debug spawn)
					return StoreAt(ParseCell(a[1]), a[2], float.Parse(a[3], System.Globalization.CultureInfo.InvariantCulture), a.Length > 4 ? int.Parse(a[4]) : 0);
				case "entities":
					return EntityDump.Write(Path.Combine(Dir, "entities_" + a[1] + ".json"));
				case "snapshot":
					// snapshot start [TAG] [rate=KB] [hold] | cancel | status | list | report TAG | diff TAG (SyncSnapshotService; files in DIR/snapshots/TAG)
					return SyncSnapshot.SyncSnapshotService.HandleCommand(a.Skip(1).ToArray());
				case "entdiff":
					return EntityDump.Diff(a[1], a[2], Path.Combine(Dir, "entdiff_" + a[3] + ".txt"), a.Length > 4 ? int.Parse(a[4]) : 80);
				case "dumpc":
				{
					int cell = ParseCell(a[2]);
					int radius = int.Parse(a[3]);
					Grid.CellToXY(cell, out int x, out int y);
					return WriteJson("dump_" + a[1], DumpRegion(x - radius, y - radius, x + radius, y + radius));
				}
				case "items":
				{
					int cell = ParseCell(a[1]);
					var sb = new StringBuilder();
					foreach (var go in ItemsAt(cell))
					{
						var clearable = go.GetComponent<Clearable>();
						sb.Append(Describe(go)).Append(clearable != null && clearable.isMarkedForClear ? " [sweep]" : "").Append("; ");
					}
					return sb.Length > 0 ? sb.ToString() : "no items";
				}
				case "log":
					return "logged";
				case "quit":
					App.Quit();
					return "quitting";
				case "fps":
					// fps [N [VSYNC]]: set Application.targetFrameRate (and QualitySettings.vSyncCount); always reports the frame caps in force
					if (a.Length > 1)
						Application.targetFrameRate = int.Parse(a[1]);
					if (a.Length > 2)
						QualitySettings.vSyncCount = int.Parse(a[2]);
					return $"targetFrameRate={Application.targetFrameRate} vSyncCount={QualitySettings.vSyncCount} runInBackground={Application.runInBackground} focused={Application.isFocused} refreshRate={Screen.currentResolution.refreshRateRatio.value:F1} fullScreen={Screen.fullScreen} size={Screen.width}x{Screen.height} frameMs={Time.unscaledDeltaTime * 1000f:F1}";
				case "hud":
					// hud [on|off|toggle]: the Sync HUD (Shift+F3); without an argument its visibility and current text
					return a.Length > 1 ? SyncHud.SetVisible(a[1]) : SyncHud.Describe();
				case "speed":
					SpeedControlScreen.Instance.SetSpeed(int.Parse(a[1]));
					return $"speed={SpeedControlScreen.Instance.GetSpeed()}";
				case "pause":
					SpeedControlScreen.Instance.Pause(false);
					return "paused";
				case "unpause":
					SpeedControlScreen.Instance.Unpause(false);
					return "unpaused";
				case "toggle":
					// What the space bar and the pause button do (pause and unpause above are the raw counter calls).
					SpeedControlScreen.Instance.TogglePause(false);
					return $"paused={SpeedControlScreen.Instance.IsPaused} {PauseStatus()}";
				case "camera":
				{
					int cell = ParseCell(a[1]);
					float size = a.Length > 2 ? float.Parse(a[2]) : 12f;
					CameraController.Instance.SetTargetPos(Grid.CellToPosCCC(cell, Grid.SceneLayer.Move), size, false);
					return $"camera -> {cell}";
				}
				case "dig":
				{
					int cell = ParseCell(a[1]);
					var go = DigTool.PlaceDig(cell, 0);
					return go != null ? $"diggable {Describe(go)}" : "nothing placed";
				}
				case "cancel":
					CancelTool.Instance.OnDragTool(ParseCell(a[1]), 0);
					return "cancel sent";
				case "deconstruct":
					DeconstructTool.Instance.OnDragTool(ParseCell(a[1]), 0);
					return "deconstruct sent";
				case "sweep":
					ClearTool.Instance.OnDragTool(ParseCell(a[1]), 0);
					return "sweep sent";
				case "sweepitem":
				case "unsweepitem":
				{
					int cell = ParseCell(a[1]);
					var items = ItemsAt(cell);
					if (items.Count == 0) return "no item at cell";
					var clearable = items[0].GetComponent<Clearable>();
					if (clearable == null) return "first item has no Clearable";
					if (cmd == "sweepitem") clearable.MarkForClear(false, false); else clearable.CancelClearing();
					return $"{cmd} {Describe(items[0])}";
				}
				case "prio":
				{
					int cell = ParseCell(a[1]);
					int value = int.Parse(a[2]);
					var go = Grid.Objects[cell, (int)ObjectLayer.Building] ?? Grid.Objects[cell, (int)ObjectLayer.DigPlacer] ?? Grid.Objects[cell, (int)ObjectLayer.FoundationTile];
					var prioritizable = go != null ? go.GetComponent<Prioritizable>() : null;
					if (prioritizable == null) return "nothing prioritizable at cell";
					prioritizable.SetMasterPriority(new PrioritySetting(PriorityScreen.PriorityClass.basic, value));
					return $"priority {value} on {Describe(go)}";
				}
				case "build":
				{
					// The path a click takes: BuildTool.Activate creates the visualizer and
					// TryBuild places, so whatever the mod patches on the tool runs as well.
					string prefab = a[1];
					int cell = ParseCell(a[2]);
					var def = Assets.GetBuildingDef(prefab);
					if (def == null) return $"unknown def {prefab}";
					var elements = new List<Tag> { TagManager.Create(a[3]) };
					var orientation = a.Length > 4 ? (Orientation)int.Parse(a[4]) : Orientation.Neutral;
					var tool = BuildTool.Instance;
					if (tool == null) return "no BuildTool";
					// BuildTool.PostProcessBuild reads the priority from the product info screen's
					// material panel, which only exists once that screen was shown for a building.
					// CopyBuildingOrder is the game's own "select this building in the menu" path.
					if (!SelectInPlanScreen(def, out string why)) return why;
					tool.Activate(def, elements);
					tool.buildingOrientation = orientation;
					tool.lastDragCell = -1;
					tool.TryBuild(cell);
					var built = Grid.Objects[cell, (int)def.ObjectLayer];
					if (built == null && def.ReplacementLayer != ObjectLayer.NumLayers) built = Grid.Objects[cell, (int)def.ReplacementLayer];
					PlayerController.Instance.ActivateTool(SelectTool.Instance);
					return built != null ? $"placed {Describe(built)}" : "nothing at cell after TryBuild (invalid location?)";
				}
				case "ubuild":
				{
					// ubuild PREFAB ELEMENT CELL CELL ... : a wire/pipe path through the utility build tool.
					var def = Assets.GetBuildingDef(a[1]);
					if (def == null) return $"unknown def {a[1]}";
					var elements = new List<Tag> { TagManager.Create(a[2]) };
					var path = new List<BaseUtilityBuildTool.PathNode>();
					for (int i = 3; i < a.Length; i++) path.Add(new BaseUtilityBuildTool.PathNode { cell = ParseCell(a[i]), valid = true });
					if (path.Count == 0) return "no cells";
					if (!SelectInPlanScreen(def, out string why)) return why;
					BaseUtilityBuildTool tool = def.BuildingComplete.GetComponent<Wire>() != null ? (BaseUtilityBuildTool)WireBuildTool.Instance : UtilityBuildTool.Instance;
					if (tool == null) return "no utility build tool";
					tool.Activate(def, elements);
					var pathCells = path.Select(n => n.cell).ToList(); // BuildPath clears the list it is given
					tool.path = path;
					tool.BuildPath();
					PlayerController.Instance.ActivateTool(SelectTool.Instance);
					var placed = pathCells.Select(c => Grid.Objects[c, (int)def.TileLayer]).Where(g => g != null).ToList();
					return $"path {pathCells.Count} cells -> {placed.Count} objects: {string.Join(", ", placed.Select(Describe))}";
				}
				case "attack":
				case "capture":
				{
					// attack|capture CELL [R]: the drag box a player would draw around the cell.
					int cell = ParseCell(a[1]);
					int r = a.Length > 2 ? int.Parse(a[2]) : 2;
					Grid.CellToXY(cell, out int x, out int y);
					Vector3 down = Grid.CellToPosCCC(Grid.XYToCell(x - r, y - r), Grid.SceneLayer.Move);
					Vector3 up = Grid.CellToPosCCC(Grid.XYToCell(x + r, y + r), Grid.SceneLayer.Move);
					DragTool tool = cmd == "attack" ? FindTool<AttackTool>() : (DragTool)FindTool<CaptureTool>();
					if (tool == null) return $"no {cmd} tool";
					PlayerController.Instance.ActivateTool(tool);
					tool.OnDragComplete(down, up);
					PlayerController.Instance.ActivateTool(SelectTool.Instance);
					return $"{cmd} box {x - r},{y - r}..{x + r},{y + r}: " + Marks(cell, r);
				}
				case "marks":
				{
					int cell = ParseCell(a[1]);
					int r = a.Length > 2 ? int.Parse(a[2]) : 2;
					return Marks(cell, r);
				}
				case "filter":
				{
					int cell = ParseCell(a[1]);
					var go = Grid.Objects[cell, (int)ObjectLayer.Building];
					var filterable = go != null ? go.GetComponent<TreeFilterable>() : null;
					if (filterable == null) return "no TreeFilterable at cell";
					if (a.Length > 2 && a[2] == "clear") filterable.UpdateFilters(new HashSet<Tag>());
					var tags = filterable.AcceptedTags;
					return $"{Describe(go)} filter tags={tags.Count}: {string.Join(",", tags.Take(6).Select(t => t.Name))}";
				}
				case "copysettings":
				{
					// copysettings SRC_CELL DST_CELL: the copy-settings tool from the building at SRC onto DST.
					int src = ParseCell(a[1]);
					int dst = ParseCell(a[2]);
					var source = Grid.Objects[src, (int)ObjectLayer.Building];
					if (source == null) return "no building at source cell";
					var tool = CopySettingsTool.Instance;
					if (tool == null) return "no CopySettingsTool";
					tool.SetSourceObject(source);
					PlayerController.Instance.ActivateTool(tool);
					tool.OnDragTool(dst, 0);
					tool.OnDragComplete(Vector3.zero, Vector3.zero);
					PlayerController.Instance.ActivateTool(SelectTool.Instance);
					return $"copied from {Describe(source)} to {Describe(Grid.Objects[dst, (int)ObjectLayer.Building])}";
				}
				case "sandbox":
				{
					// sandbox on | brush CELL ELEMENT [MASS] | spawn CELL PREFAB | destroy CELL
					switch (a[1])
					{
						case "on":
							SaveGame.Instance.sandboxEnabled = true;
							Game.Instance.SandboxModeActive = true;
							return $"sandbox active={Game.Instance.SandboxModeActive} menu={(SandboxToolParameterMenu.instance != null)} settings={(SandboxToolParameterMenu.instance?.settings != null)}";
						case "brush":
						{
							var settings = SandboxToolParameterMenu.instance?.settings;
							if (settings == null) return "no sandbox settings (sandbox on first)";
							var element = ElementLoader.FindElementByName(a[3]);
							if (element == null) return $"unknown element {a[3]}";
							settings.SetIntSetting(SandboxSettings.KEY_SELECTED_ELEMENT, ElementLoader.GetElementIndex(element.id));
							if (a.Length > 4) settings.SetFloatSetting(SandboxSettings.KEY_MASS, float.Parse(a[4]));
							var tool = SandboxBrushTool.instance;
							if (tool == null) return "no SandboxBrushTool";
							tool.OnPaintCell(ParseCell(a[2]), 0);
							return $"brushed {element.id} at {ParseCell(a[2])}";
						}
						case "spawn":
						{
							var settings = SandboxToolParameterMenu.instance?.settings;
							if (settings == null) return "no sandbox settings (sandbox on first)";
							settings.SetStringSetting(SandboxSettings.KEY_SELECTED_ENTITY, a[3]);
							var spawner = FindTool<SandboxSpawnerTool>();
							if (spawner == null) return "no SandboxSpawnerTool";
							int cell = ParseCell(a[2]);
							spawner.currentCell = cell;
							spawner.Place(cell);
							return $"spawned {a[3]} at {cell}: {string.Join(", ", ItemsAt(cell).Select(Describe))}";
						}
						case "destroy":
						{
							var tool = SandboxDestroyerTool.instance;
							if (tool == null) return "no SandboxDestroyerTool";
							tool.OnPaintCell(ParseCell(a[2]), 0);
							return $"destroyed at {ParseCell(a[2])}";
						}
						default: return "sandbox on|brush|spawn|destroy";
					}
				}
				case "buildraw":
				{
					// Places without the tool and sends the packet by hand; kept for branches where TryBuild is not patched.
					string prefab = a[1];
					int cell = ParseCell(a[2]);
					var def = Assets.GetBuildingDef(prefab);
					if (def == null) return $"unknown def {prefab}";
					var elements = new List<Tag> { TagManager.Create(a[3]) };
					var orientation = a.Length > 4 ? (Orientation)int.Parse(a[4]) : Orientation.Neutral;
					Vector3 pos = Grid.CellToPosCBC(cell, Grid.SceneLayer.Building);
					GameObject built;
					if (def.ReplacementLayer != ObjectLayer.NumLayers && def.GetReplacementCandidate(cell) != null && !def.IsReplacementLayerOccupied(cell))
					{
						var visualizer = Util.KInstantiate(def.BuildingPreview, pos);
						built = def.TryReplaceTile(visualizer, pos, orientation, elements, "DEFAULT_FACADE");
						if (built != null) Grid.Objects[cell, (int)def.ReplacementLayer] = built;
					}
					else
					{
						var visualizer = Util.KInstantiate(def.BuildingPreview, pos);
						built = def.TryPlace(visualizer, pos, orientation, elements, "DEFAULT_FACADE");
					}
					if (built == null) return "TryPlace returned null (invalid location?)";
					// What BuildToolPatch does after BuildTool.TryBuild placed something.
					DebugConsole.Log($"[BuildTool] Placed {def.PrefabID} at cell {cell}");
					PacketSender.SendToAllOtherPeers(new BuildPacket(def.PrefabID, cell, orientation, elements, def.ObjectLayer, false));
					return $"placed {Describe(built)}";
				}
				case "hardsync":
					GameServerHardSync.PerformHardSync();
					return "hard sync requested";
				case "dupes":
					return WriteJson("dupes_" + a[1], DumpDupes());
				case "kill":
					return KillDupe(a);
				case "deaths":
					return Networking.Synchronization.DuplicantDeathSync.Describe();
				case "critters":
					return Networking.Synchronization.CritterRemovalSync.Describe();
				case "dump":
					return WriteJson("dump_" + a[1], DumpRegion(int.Parse(a[2]), int.Parse(a[3]), int.Parse(a[4]), int.Parse(a[5])));
				default:
					return "unknown command";
			}
		}

		private static T FindTool<T>() where T : InterfaceTool
		{
			var tools = PlayerController.Instance != null ? PlayerController.Instance.tools : null;
			if (tools != null)
				foreach (var t in tools)
					if (t is T match) return match;
			return UnityEngine.Object.FindFirstObjectByType<T>(FindObjectsInactive.Include);
		}

		/// <summary>Selects the building in the build menu the way a player does, so the product info screen and its material panel exist.</summary>
		private static bool SelectInPlanScreen(BuildingDef def, out string why)
		{
			why = null;
			if (PlanScreen.Instance == null) { why = "no PlanScreen"; return false; }
			PlanScreen.Instance.CopyBuildingOrder(def, "DEFAULT_FACADE");
			var info = PlanScreen.Instance.ProductInfoScreen;
			if (info == null) { why = "no ProductInfoScreen"; return false; }
			if (info.materialSelectionPanel == null) { why = "no materialSelectionPanel after CopyBuildingOrder"; return false; }
			if (info.materialSelectionPanel.PriorityScreen == null) { why = "no PriorityScreen on the material panel"; return false; }
			return true;
		}

		private static string Marks(int cell, int r)
		{
			Grid.CellToXY(cell, out int x, out int y);
			var rows = new List<string>();
			for (int cy = y - r; cy <= y + r; cy++)
				for (int cx = x - r; cx <= x + r; cx++)
				{
					int c = Grid.XYToCell(cx, cy);
					if (!Grid.IsValidCell(c)) continue;
					foreach (var go in ItemsAt(c))
					{
						var faction = go.GetComponent<FactionAlignment>();
						var capturable = go.GetComponent<Capturable>();
						if (faction == null && capturable == null) continue;
						rows.Add($"{Describe(go)} attack={(faction != null && faction.IsPlayerTargeted() ? "y" : "n")} capture={(capturable != null && capturable.IsMarkedForCapture ? "y" : "n")}");
					}
				}
			return rows.Count == 0 ? "no creatures in box" : string.Join("; ", rows);
		}

		private static int ParseCell(string s)
		{
			if (s.Contains(","))
			{
				var xy = s.Split(',');
				return Grid.XYToCell(int.Parse(xy[0]), int.Parse(xy[1]));
			}
			return int.Parse(s);
		}

		private static string Describe(GameObject go)
		{
			if (go == null) return "null";
			var identity = go.GetExistingNetIdentity();
			return $"{go.name} cell={Grid.PosToCell(go)} netId={(identity != null ? identity.NetId : 0)}";
		}

		private static List<GameObject> ItemsAt(int cell)
		{
			var result = new List<GameObject>();
			var head = Grid.Objects[cell, (int)ObjectLayer.Pickupables];
			var item = head != null ? head.GetComponent<Pickupable>()?.objectLayerListItem : null;
			int guard = 0;
			while (item != null && guard++ < 10000)
			{
				if (item.gameObject != null) result.Add(item.gameObject);
				item = item.nextItem;
			}
			return result;
		}

		private static string WriteJson(string name, object data)
		{
			string path = Path.Combine(Dir, name + ".json");
			File.WriteAllText(path, JsonConvert.SerializeObject(data, Formatting.Indented));
			return path;
		}

		private static readonly ObjectLayer[] DumpLayers = new[]
		{
			ObjectLayer.Building, ObjectLayer.FoundationTile, ObjectLayer.ReplacementTile, ObjectLayer.DigPlacer,
			ObjectLayer.Wire, ObjectLayer.LiquidConduit, ObjectLayer.GasConduit, ObjectLayer.LogicWire,
			ObjectLayer.Backwall, ObjectLayer.Plants, ObjectLayer.MopPlacer,
		}.Concat(new[] { "WireTile", "LiquidConduitTile", "GasConduitTile", "LogicWireTile" }
			.Select(name => Enum.TryParse(name, out ObjectLayer layer) ? layer : ObjectLayer.NumLayers)
			.Where(layer => layer != ObjectLayer.NumLayers)).ToArray(); // utility sites sit on the tile layers

		/// <summary>Per cell: element, mass, the object on each structural layer, the items lying there.</summary>
		private static object DumpRegion(int x0, int y0, int x1, int y1)
		{
			var cells = new List<object>();
			for (int y = Math.Min(y0, y1); y <= Math.Max(y0, y1); y++)
			for (int x = Math.Min(x0, x1); x <= Math.Max(x0, x1); x++)
			{
				int cell = Grid.XYToCell(x, y);
				if (!Grid.IsValidCell(cell)) continue;
				var entry = new Dictionary<string, object>
				{
					["cell"] = cell,
					["el"] = Grid.Element[cell].id.ToString(),
					["mass"] = Math.Round(Grid.Mass[cell], 1),
					["solid"] = Grid.Solid[cell],
				};
				foreach (var layer in DumpLayers)
				{
					var go = Grid.Objects[cell, (int)layer];
					if (go == null) continue;
					var obj = new Dictionary<string, object> { ["prefab"] = go.PrefabID().ToString() };
					var identity = go.GetExistingNetIdentity();
					if (identity != null) obj["netId"] = identity.NetId;
					if (go.GetComponent<Constructable>() != null) obj["state"] = "constructable";
					else if (go.GetComponent<BuildingComplete>() != null) obj["state"] = "complete";
					var prioritizable = go.GetComponent<Prioritizable>();
					if (prioritizable != null) obj["prio"] = prioritizable.GetMasterPriority().priority_value;
					var deconstructable = go.GetComponent<Deconstructable>();
					if (deconstructable != null && deconstructable.IsMarkedForDeconstruction()) obj["deconstruct"] = true;
					var uprootable = go.GetComponent<Uprootable>();
					if (uprootable != null && uprootable.IsMarkedForUproot) obj["uproot"] = true;
					var harvest = go.GetComponent<HarvestDesignatable>();
					if (harvest != null) obj["harvest"] = harvest.HarvestWhenReady;
					// side-screen state the command scenario sets on a storage locker (capacity, filter probe, sweep only)
					var capacity = go.GetComponent<IUserControlledCapacity>();
					if (capacity != null) obj["cap"] = Math.Round(capacity.UserMaxCapacity, 1);
					var filterable = go.GetComponent<TreeFilterable>();
					if (filterable != null)
					{
						obj["water"] = filterable.ContainsTag(new Tag("Water"));
						var storage = go.GetComponent<Storage>();
						if (storage != null) obj["sweepOnly"] = storage.GetOnlyFetchMarkedItems();
					}
					var primary = go.GetComponent<PrimaryElement>();
					if (primary != null) { obj["pel"] = primary.ElementID.ToString(); obj["pmass"] = Math.Round(primary.Mass, 1); }
					entry[layer.ToString()] = obj;
				}
				var items = ItemsAt(cell);
				if (items.Count > 0)
				{
					var list = new List<object>();
					foreach (var go in items)
					{
						var obj = new Dictionary<string, object> { ["prefab"] = go.PrefabID().ToString() };
						var identity = go.GetExistingNetIdentity();
						if (identity != null) obj["netId"] = identity.NetId;
						var primary = go.GetComponent<PrimaryElement>();
						if (primary != null) obj["mass"] = Math.Round(primary.Mass, 2);
						var clearable = go.GetComponent<Clearable>();
						if (clearable != null && clearable.isMarkedForClear) obj["sweep"] = true;
						list.Add(obj);
					}
					entry["items"] = list;
				}
				cells.Add(entry);
			}
			return new Dictionary<string, object>
			{
				["host"] = MultiplayerSession.IsHost,
				["cycle"] = GameClock.Instance?.GetCycle(),
				["time"] = GameClock.Instance != null ? Math.Round(GameClock.Instance.GetTime(), 1) : 0,
				["ids"] = NetworkIdentityRegistry.Count,
				["cells"] = cells,
			};
		}

		private static object DumpDupes()
		{
			var list = new List<object>();
			foreach (var identity in global::Components.MinionIdentities.Items)
			{
				if (identity == null) continue;
				var go = identity.gameObject;
				var netIdentity = go.GetExistingNetIdentity();
				var chore = identity.GetComponent<ChoreDriver>()?.GetCurrentChore();
				list.Add(new Dictionary<string, object>
				{
					["name"] = identity.GetProperName(),
					["netId"] = netIdentity != null ? netIdentity.NetId : 0,
					["cell"] = Grid.PosToCell(go),
					["world"] = identity.GetMyWorldId(),
					["chore"] = chore != null ? chore.GetType().Name : "none",
					["target"] = chore?.target != null ? Grid.PosToCell(chore.target.gameObject) : -1,
					["dead"] = go.HasTag(GameTags.Dead),
					["dying"] = go.HasTag(GameTags.Dying),
					["live"] = global::Components.LiveMinionIdentities.Items.Contains(identity),
				});
			}
			return list;
		}

		private static string KillDupe(string[] a)
		{
			if (a.Length < 2) return "usage: kill NETID|NAME [DEATH_ID]";
			string target = a[1];
			bool byId = int.TryParse(target, out int targetNetId);
			MinionIdentity match = null;
			foreach (var identity in global::Components.MinionIdentities.Items)
			{
				if (identity == null) continue;
				var netIdComp = identity.gameObject.GetExistingNetIdentity();
				if (byId && netIdComp != null && netIdComp.NetId == targetNetId)
				{
					match = identity;
					break;
				}
				if (string.Equals(identity.GetProperName(), target, StringComparison.OrdinalIgnoreCase))
				{
					match = identity;
					break;
				}
			}
			if (match == null) return "no such duplicant";
			var go = match.gameObject;
			var netIdentity = go.GetExistingNetIdentity();
			int id = netIdentity != null ? netIdentity.NetId : 0;
			var smi = go.GetSMI<DeathMonitor.Instance>();
			if (smi == null) return "no DeathMonitor";
			var death = (a.Length > 2 ? Db.Get().Deaths.TryGet(a[2]) : null) ?? Db.Get().Deaths.Generic;
			smi.Kill(death);
			return $"kill {match.GetProperName()} netId={id} host={MultiplayerSession.IsHost} dying={go.HasTag(GameTags.Dying)} dead={go.HasTag(GameTags.Dead)} blocked={Networking.Synchronization.DuplicantDeathSync.Blocked}";
		}
	}

	internal class TestHarnessBehaviour : MonoBehaviour
	{
		private void Update()
		{
			NetStats.RecordFrame(Time.unscaledDeltaTime);
			TestHarness.Tick();
		}
	}

	[HarmonyPatch(typeof(Util), nameof(Util.GetKleiRootPath))]
	internal static class TestHarness_KleiRootPatch
	{
		private static bool Prefix(ref string __result)
		{
			if (!TestHarness.RedirectActive || string.IsNullOrEmpty(TestHarness.KleiRoot)) return true;
			__result = TestHarness.KleiRoot;
			return false;
		}
	}

	[HarmonyPatch(typeof(MainMenu), "OnSpawn")]
	internal static class TestHarness_MainMenuPatch
	{
		private static void Postfix()
		{
			TestHarness.OnMainMenu();
		}
	}
}
