using System.Collections.Generic;
using System.Linq;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Craft identity parity. The host sends every Clustercraft (NetId, name, hex, status, pad, modules, interior) to a client
	/// when it reports Ready, and the crafts whose assembly changed half a second after the change. The client lines each up
	/// with its own (same NetId, else the craft sharing a module cell), takes the host's NetIds for the craft and its modules
	/// and the host's name, and keeps a one-line verdict of what still differs (TestHarness "rockets").
	/// Saves made before this branch have no craft NetIds, so both sides roll fresh ones on load; the roster fixes that.
	/// </summary>
	internal static class RocketCraftStateSync
	{
		private const float UpdateDelaySeconds = 0.5f;

		private static readonly HashSet<Clustercraft> Dirty = new HashSet<Clustercraft>();
		private static float _sendAt;
		private static readonly List<CraftState> LastHost = new List<CraftState>();
		private static bool _haveRoster;
		private static float _recheckAt = -1f;

		internal static int StatesSent, RostersSent, StatesReceived, NameFixes;
		internal static string LastCheck = string.Empty;

		internal static string Describe() =>
			$"states sent={StatesSent} rosters={RostersSent} received={StatesReceived} nameFixes={NameFixes}" + (LastCheck.Length > 0 ? $" check={LastCheck}" : string.Empty);

		internal static void Reset()
		{
			Dirty.Clear();
			LastHost.Clear();
			_haveRoster = false;
			_recheckAt = -1f;
		}

		// --- host ---

		internal static void MarkDirty(Clustercraft craft)
		{
			if (craft == null || !MultiplayerSession.IsHostInSession || !RocketSyncSwitch.On)
				return;
			RocketSyncRunner.Ensure();
			if (Dirty.Count == 0)
				_sendAt = Time.unscaledTime + UpdateDelaySeconds;
			Dirty.Add(craft);
		}

		/// <summary>HOST: a client reported Ready; it gets every craft.</summary>
		internal static void OnClientReady(ulong connectionId)
		{
			if (!MultiplayerSession.IsHost || ClusterManager.Instance == null)
				return;
			RocketSyncRunner.Ensure();
			if (!RocketSyncSwitch.On)
			{
				DebugConsole.Log($"[Rockets] Rocket sync off: no craft roster, flights or space state for {connectionId}");
				return;
			}
			var crafts = Snapshot();
			PacketSender.SendToPlayer(connectionId, new RocketCraftStatePacket { Roster = true, Crafts = crafts });
			RostersSent++;
			DebugConsole.Log($"[Rockets] Sent {crafts.Count} crafts to {connectionId}");
			// Slice 2, after the roster (it lines the NetIds up): flights, fog of war, space POIs.
			RocketFlightSync.OnClientReady(connectionId);
			SpaceStateSync.OnClientReady(connectionId);
		}

		internal static void HostTick()
		{
			if (Dirty.Count == 0 || Time.unscaledTime < _sendAt)
				return;
			var states = new List<CraftState>();
			foreach (var craft in Dirty)
				if (craft != null)
					states.Add(StateOf(craft));
			Dirty.Clear();
			if (states.Count == 0)
				return;
			PacketSender.SendToAllClients(new RocketCraftStatePacket { Crafts = states });
			StatesSent++;
		}

		// --- client ---

		internal static void OnStates(RocketCraftStatePacket packet)
		{
			RocketSyncRunner.Ensure();
			if (!RocketSyncSwitch.On)
				return;
			StatesReceived++;
			if (packet.Roster)
			{
				LastHost.Clear();
				_haveRoster = true;
			}
			foreach (var state in packet.Crafts)
			{
				int index = LastHost.FindIndex(h => h.NetId == state.NetId);
				if (index >= 0)
					LastHost[index] = state;
				else
					LastHost.Add(state);
			}
			LastHost.RemoveAll(h => h.Modules.Count == 0); // emptied crafts are deleted by the game on both sides
			Check(packet.Crafts, packet.Roster);
		}

		/// <summary>Client: something local changed (an interior was created); compare again shortly.</summary>
		internal static void NoteLocalChange()
		{
			if (MultiplayerSession.IsClient)
				_recheckAt = Time.unscaledTime + UpdateDelaySeconds;
		}

		internal static void ClientTick()
		{
			if (_recheckAt < 0f || Time.unscaledTime < _recheckAt)
				return;
			_recheckAt = -1f;
			Recheck();
		}

		/// <summary>Client: compares the local crafts with the last host picture (and takes NetIds again).</summary>
		internal static string Recheck()
		{
			if (!MultiplayerSession.IsClient)
				return "host";
			Check(LastHost, _haveRoster);
			return LastCheck;
		}

		private static void Check(List<CraftState> hostStates, bool complete)
		{
			if (ClusterManager.Instance == null)
				return;
			var crafts = new List<Clustercraft>();
			var locals = new List<CraftState>();
			foreach (var craft in global::Components.Clustercrafts.Items)
			{
				if (craft == null)
					continue;
				crafts.Add(craft);
				locals.Add(StateOf(craft));
			}
			int matched = 0, missing = 0, differing = 0, fixes = 0;
			var seen = new HashSet<int>();
			var notes = new List<string>();
			foreach (var host in hostStates)
			{
				if (host.Modules.Count == 0)
					continue;
				int index = CraftMatcher.FindLocal(host, locals);
				if (index < 0 || seen.Contains(index))
				{
					missing++;
					notes.Add($"c{host.NetId} missing");
					continue;
				}
				seen.Add(index);
				matched++;
				var craft = crafts[index];
				var local = locals[index];
				var match = CraftMatcher.Match(host, local);
				if (match.CraftNetIdDiffers && RocketAssemblySync.TakeNetId(craft.gameObject, host.NetId))
					fixes++;
				if (match.NameDiffers && !string.IsNullOrEmpty(host.Name))
				{
					craft.SetRocketName(host.Name);
					NameFixes++;
				}
				foreach (var change in match.NetIdChanges)
					if (RocketAssemblySync.TakeNetId(ModuleObject(craft, local.Modules[change.Key]), change.Value))
						fixes++;
				if (!match.StructureMatches)
				{
					differing++;
					notes.Add($"c{host.NetId} {match.Describe()}");
				}
			}
			int extra = 0;
			if (complete)
			{
				for (int i = 0; i < locals.Count; i++)
				{
					if (seen.Contains(i) || locals[i].Modules.Count == 0)
						continue;
					extra++;
					notes.Add($"local c{locals[i].NetId} not on the host");
				}
			}
			LastCheck = $"{(complete ? "full" : "update")} host={hostStates.Count} local={locals.Count} matched={matched} missing={missing} differing={differing} extra={extra} netIdFixes={fixes}"
				+ (notes.Count > 0 ? " [" + string.Join("; ", notes.Take(6)) + "]" : string.Empty);
			if (missing + differing + extra > 0)
				DebugConsole.LogWarning("[Rockets] Craft check: " + LastCheck);
		}

		private static GameObject ModuleObject(Clustercraft craft, CraftModuleState state)
		{
			var modules = craft.ModuleInterface != null ? craft.ModuleInterface.ClusterModules : null;
			if (modules == null)
				return null;
			foreach (var reference in modules)
			{
				var module = reference != null ? reference.Get() : null;
				if (module != null && Grid.PosToCell(module) == state.Cell && module.PrefabID().Name == state.Prefab)
					return module.gameObject;
			}
			return null;
		}

		// --- both ---

		internal static List<CraftState> Snapshot()
		{
			var list = new List<CraftState>();
			foreach (var craft in global::Components.Clustercrafts.Items)
				if (craft != null)
					list.Add(StateOf(craft));
			list.Sort((a, b) => a.NetId.CompareTo(b.NetId));
			return list;
		}

		internal static CraftState StateOf(Clustercraft craft)
		{
			var state = new CraftState
			{
				NetId = RocketAssemblySync.NetIdOf(craft.gameObject),
				Name = craft.Name ?? string.Empty,
				Status = (byte)craft.Status,
				Q = craft.Location.Q,
				R = craft.Location.R,
			};
			var modules = craft.ModuleInterface;
			if (modules != null)
			{
				var pad = modules.CurrentPad;
				state.PadNetId = pad != null ? RocketAssemblySync.NetIdOf(pad.gameObject) : 0;
				foreach (var reference in modules.ClusterModules)
				{
					var module = reference != null ? reference.Get() : null;
					if (module == null)
						continue;
					state.Modules.Add(new CraftModuleState
					{
						NetId = RocketAssemblySync.NetIdOf(module.gameObject),
						Cell = Grid.PosToCell(module),
						Prefab = module.PrefabID().Name,
						Complete = module.GetComponent<BuildingComplete>() != null,
					});
				}
				state.Modules.Sort((a, b) => a.Cell.CompareTo(b.Cell));
			}
			var world = craft.GetComponent<WorldContainer>();
			if (world != null && world.IsModuleInterior && ClusterManager.Instance != null && ClusterManager.Instance.WorldContainers.Contains(world))
			{
				var passenger = modules != null ? modules.GetPassengerModule() : null;
				var door = passenger != null ? passenger.GetComponent<ClustercraftExteriorDoor>() : null;
				state.HasInterior = true;
				state.Interior = RocketInteriorSync.SpecOf(world, door != null ? door.interiorTemplateName : string.Empty);
			}
			return state;
		}
	}

	/// <summary>
	/// FeatureFlags.RocketSync (host-authoritative, can flip mid-session), read at every call. Off: each machine runs the
	/// game's own rocket code again (no redirects, skips, broadcasts or host-state application). Interior-world creation by
	/// the host's announcement and the client crash guards stay on either way.
	/// </summary>
	internal static class RocketSyncSwitch
	{
		internal static bool On => ONI_Together.Networking.Synchronization.FeatureFlags.RocketSync;

		internal static string Describe() => On ? "rocketSync=on" : "rocketSync=off";

		/// <summary>Runner, the frame after the switch flipped. Off: the host's and the client's flight / fog / craft
		/// tables go (stale once both sides run their own code). On again: the host resends every craft (empty tables).</summary>
		internal static void Switched(bool on)
		{
			if (!on)
			{
				RocketCraftStateSync.Reset();
				RocketFlightSync.Reset();
				SpaceStateSync.Reset();
			}
			else if (MultiplayerSession.IsHost)
			{
				foreach (var craft in global::Components.Clustercrafts.Items)
					RocketCraftStateSync.MarkDirty(craft);
			}
			DebugConsole.Log($"[Rockets] Rocket sync switched {(on ? "on" : "off")}");
		}
	}

	/// <summary>Per-frame work of the rocket sync (retries, delayed sends), kept off the game's objects.</summary>
	internal sealed class RocketSyncRunner : MonoBehaviour
	{
		private static GameObject _runner;
		private static bool _wasActive;
		private static int _errors;
		private static bool _rocketSyncWas = true;

		internal static void Ensure()
		{
			if (_runner != null)
				return;
			_runner = new GameObject("ONI_Together_RocketSync");
			Object.DontDestroyOnLoad(_runner);
			_runner.AddComponent<RocketSyncRunner>();
		}

		private void Update()
		{
			bool active = MultiplayerSession.InActiveSession && Utils.IsInGame();
			if (!active)
			{
				if (_wasActive)
				{
					RocketCraftStateSync.Reset();
					RocketInteriorSync.Reset();
					RocketFlightSync.Reset();
					SpaceStateSync.Reset();
					InteriorCellResync.Reset();
				}
				_wasActive = false;
				return;
			}
			_wasActive = true;
			// Each tick in its own try (integration audit): one that throws every frame must not starve the others.
			bool rocketSync = RocketSyncSwitch.On;
			if (rocketSync != _rocketSyncWas)
			{
				_rocketSyncWas = rocketSync;
				Run("switch", () => RocketSyncSwitch.Switched(rocketSync));
			}
			if (MultiplayerSession.IsHost)
			{
				if (rocketSync)
					Run("craft host", RocketCraftStateSync.HostTick);
				Run("owned destroys", RocketAssemblySync.PruneOwnedDestroys);
				if (rocketSync)
				{
					Run("flight host", RocketFlightSync.HostTick);
					Run("space host", SpaceStateSync.HostTick);
				}
			}
			else
			{
				Run("interiors", RocketInteriorSync.Tick); // interiors by the host's announcement: always on
				if (rocketSync)
				{
					Run("craft client", RocketCraftStateSync.ClientTick);
					Run("flight client", RocketFlightSync.ClientTick);
				}
				Run("interior cells", InteriorCellResync.ClientTick);
			}
		}

		private static void Run(string what, System.Action tick)
		{
			try
			{
				tick();
			}
			catch (System.Exception ex)
			{
				// DebugConsole.LogError without its second argument is a warning in the log (no crash screen).
				if (_errors++ < 20 || _errors % 1000 == 0)
					DebugConsole.LogError($"[Rockets] Sync tick '{what}' failed (#{_errors}): {ex}");
			}
		}
	}
}
