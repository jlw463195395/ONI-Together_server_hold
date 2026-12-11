using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Patches;
using ONI_Together.ServerMode;
using Shared.ServerMode;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Runtime fast-path registry, native conduit temperature freeze manager, unfreeze/rollback timestamp compensator,
	/// Spacebar / offline auto-freeze controller, and TestHarness command handler for per-planet pause &amp; timeline.
	/// </summary>
	internal static class WorldTimelineService
	{
		private const int MaxWorldSlots = 256;

		// Hot-path zero-allocation lookup tables (indexed by worldId 0..255).
		private static readonly bool[] _pausedWorlds = new bool[MaxWorldSlots];
		private static volatile bool _hasAnyPausedWorld;
		private static volatile bool _featureActive;

		// Saved native ConduitTemperatureManager masses while a world is paused: handleIndex -> (handle, elementIdx, mass, temp, contentsMass).
		private struct FrozenConduitPipe
		{
			public HandleVector<int>.Handle Handle;
			public int WorldId;
			public ConduitType Type;
			public int Cell;
			public float Mass;
			public float Temperature;
			public SimHashes Element;
		}

		private static readonly Dictionary<int, List<FrozenConduitPipe>> _frozenConduitsByWorld = new Dictionary<int, List<FrozenConduitPipe>>();
		private static bool _conduitsTemporarilyRestoredForSave;

		// Suspended GameScheduler entries belonging to paused worlds, restored with +elapsedPausedSeconds on unfreeze.
		private sealed class SuspendedSchedulerItem
		{
			public SchedulerEntry Entry;
			public double OriginalTime;
		}

		private static readonly Dictionary<int, List<SuspendedSchedulerItem>> _suspendedSchedulerByWorld = new Dictionary<int, List<SuspendedSchedulerItem>>();

		// Tracks whether global pause was auto-engaged solely because every discovered world became paused.
		private static bool _autoGlobalPauseFromAllWorlds;

		public static bool HasAnyPausedWorld => _hasAnyPausedWorld;

		public static bool IsPerWorldPauseActive => _featureActive && MultiplayerSession.InActiveSession;

		public static void ResetRuntimeCaches()
		{
			Array.Clear(_pausedWorlds, 0, _pausedWorlds.Length);
			_hasAnyPausedWorld = false;
			_featureActive = false;
			_frozenConduitsByWorld.Clear();
			_suspendedSchedulerByWorld.Clear();
			_conduitsTemporarilyRestoredForSave = false;
			_autoGlobalPauseFromAllWorlds = false;
		}

		public static void RebuildFastLookupFromModel(WorldTimelineModel model, bool enabled)
		{
			Array.Clear(_pausedWorlds, 0, _pausedWorlds.Length);
			bool any = false;
			_featureActive = enabled;
			if (enabled && model != null)
			{
				var paused = model.GetPausedWorldIds();
				for (int i = 0; i < paused.Count; i++)
				{
					int id = paused[i];
					if (id >= 0 && id < MaxWorldSlots)
					{
						_pausedWorlds[id] = true;
						any = true;
					}
				}
			}
			_hasAnyPausedWorld = any;
		}

		public static bool IsWorldPaused(int worldId)
		{
			if (!_hasAnyPausedWorld)
				return false;
			if (worldId < 0 || worldId >= MaxWorldSlots)
				return false;
			if (_pausedWorlds[worldId])
				return true;
			// Docked rocket interior inherits pause state of its parent landed asteroid.
			var cm = ClusterManager.Instance;
			if (cm != null)
			{
				var w = cm.GetWorld(worldId);
				if (w != null && w.IsModuleInterior && w.ParentWorldId >= 0 && w.ParentWorldId < MaxWorldSlots && w.ParentWorldId != worldId)
					return _pausedWorlds[w.ParentWorldId];
			}
			return false;
		}

		public static bool IsCellPaused(int cell)
		{
			if (!_hasAnyPausedWorld || !Grid.IsValidCell(cell))
				return false;
			int wid = Grid.WorldIdx[cell];
			return wid != ClusterManager.INVALID_WORLD_IDX && IsWorldPaused(wid);
		}

		public static bool IsPositionPaused(Vector2 pos)
		{
			if (!_hasAnyPausedWorld)
				return false;
			int cell = Grid.PosToCell(pos);
			return IsCellPaused(cell);
		}

		public static bool IsPositionPaused(Vector3 pos)
		{
			if (!_hasAnyPausedWorld)
				return false;
			int cell = Grid.PosToCell(pos);
			return IsCellPaused(cell);
		}

		private static bool IsGlobalManagerObject(GameObject go)
		{
			if (go == null)
				return true;
			if (Game.Instance != null && ReferenceEquals(go, Game.Instance.gameObject))
				return true;
			if (SaveGame.Instance != null && ReferenceEquals(go, SaveGame.Instance.gameObject))
				return true;
			if (GameClock.Instance != null && ReferenceEquals(go, GameClock.Instance.gameObject))
				return true;
			if (ClusterManager.Instance != null && ReferenceEquals(go, ClusterManager.Instance.gameObject))
				return true;
			if (global::World.Instance != null && ReferenceEquals(go, global::World.Instance.gameObject))
				return true;
			if (SpeedControlScreen.Instance != null && ReferenceEquals(go, SpeedControlScreen.Instance.gameObject))
				return true;
			return false;
		}

		public static bool IsComponentPaused(Component component)
		{
			if (!_hasAnyPausedWorld || component == null)
				return false;
			if (component is GameClock || component is Game || component is Immigration || component is SaveGame
				|| component is ClusterManager || component is ScheduleManager || component is Research
				|| component is GlobalChoreProvider || component is FetchManager || component is TimeOfDay
				|| component is GameplayEventManager || component is ColonyDiagnosticUtility || component is ReportManager
				|| component is WorldInventory || component is ClusterGrid || component is GameScheduler
				|| component is WorldTimelineState || component is PodMailState || component is WorldImmigrationState)
				return false;
			var go = component.gameObject;
			if (IsGlobalManagerObject(go))
				return false;
			int wid = go.GetMyWorldId();
			return wid != ClusterManager.INVALID_WORLD_IDX && IsWorldPaused(wid);
		}

		public static bool IsGameObjectPaused(GameObject go)
		{
			if (!_hasAnyPausedWorld || IsGlobalManagerObject(go))
				return false;
			int wid = go.GetMyWorldId();
			return wid != ClusterManager.INVALID_WORLD_IDX && IsWorldPaused(wid);
		}

		public static bool IsObjectPaused(object obj)
		{
			if (!_hasAnyPausedWorld || obj == null)
				return false;
			if (obj is RoomProber || obj is ScenePartitioner || obj is SpaceScannerNetworkManager)
				return false;
			if (obj is Component comp)
				return IsComponentPaused(comp);
			if (obj is GameObject go)
				return IsGameObjectPaused(go);
			if (obj is StateMachine.Instance smi)
				return IsStateMachinePaused(smi);
			if (obj is AmountInstance ai)
				return ai.gameObject != null && IsGameObjectPaused(ai.gameObject);
			return false;
		}

		public static bool IsStateMachinePaused(StateMachine.Instance smi)
		{
			if (!_hasAnyPausedWorld || smi == null)
				return false;
			// Special global masters that target a specific world:
			if (smi is ClusterMapMeteorShower.Instance meteor)
				return IsWorldPaused(meteor.DestinationWorldID);

			int wid = smi.GetMyWorldId();
			return wid != ClusterManager.INVALID_WORLD_IDX && IsWorldPaused(wid);
		}

		public static int TryResolveWorldId(object obj)
		{
			if (obj == null)
				return -1;
			if (obj is Component comp && comp != null && comp.gameObject != null)
			{
				int wid = comp.gameObject.GetMyWorldId();
				return wid == ClusterManager.INVALID_WORLD_IDX ? -1 : wid;
			}
			if (obj is GameObject go && go != null)
			{
				int wid = go.GetMyWorldId();
				return wid == ClusterManager.INVALID_WORLD_IDX ? -1 : wid;
			}
			if (obj is StateMachine.Instance smi)
			{
				if (smi is ClusterMapMeteorShower.Instance meteor)
					return meteor.DestinationWorldID;
				int wid = smi.GetMyWorldId();
				return wid == ClusterManager.INVALID_WORLD_IDX ? -1 : wid;
			}
			return -1;
		}

		public static int TryResolveSchedulerEntryWorldId(SchedulerEntry entry)
		{
			if (entry.details == null)
				return -1;
			int wid = TryResolveWorldId(entry.details.callbackData);
			if (wid >= 0)
				return wid;
			var cb = entry.details.callback;
			if (cb != null && cb.Target != null)
				return TryResolveWorldId(cb.Target);
			return -1;
		}

		public static void SuspendSchedulerEntry(int worldId, SchedulerEntry entry, double originalTime)
		{
			if (!_suspendedSchedulerByWorld.TryGetValue(worldId, out var list))
			{
				list = new List<SuspendedSchedulerItem>();
				_suspendedSchedulerByWorld[worldId] = list;
			}
			list.Add(new SuspendedSchedulerItem { Entry = entry, OriginalTime = originalTime });
		}

		// ---- Ownership helpers (home + secondary asteroids) ------------------------------------------------

		public static List<int> GetOwnedWorldIds(string playerKey)
		{
			var result = new List<int>();
			if (string.IsNullOrEmpty(playerKey))
				return result;

			if (!WorldImmigrationState.IsClientRoleNow())
			{
				var claims = SharedUniverseState.Instance?.Model.Claims;
				if (claims != null && claims.TryGetHome(playerKey, out int home) && home >= 0)
					result.Add(home);
			}
			else
			{
				var info = HomeClaimClient.State.Info;
				if (info != null)
				{
					foreach (var h in info.Homes)
					{
						if (h.IsClaimed && string.Equals(h.OwnerKey, playerKey, StringComparison.Ordinal))
						{
							result.Add(h.WorldId);
							break;
						}
					}
				}
			}

			var timeline = WorldTimelineState.Instance;
			if (timeline != null)
			{
				foreach (int sec in timeline.Model.SecondaryClaims.GetWorldsOwnedBy(playerKey))
				{
					if (!result.Contains(sec))
						result.Add(sec);
				}
			}
			result.Sort();
			return result;
		}

		public static string TryGetSecondaryOwner(int worldId)
		{
			var timeline = WorldTimelineState.Instance;
			if (timeline == null)
				return null;
			return timeline.Model.SecondaryClaims.TryGetOwner(worldId, out string owner) ? owner : null;
		}

		public static bool IsClaimableHomeWorld(int worldId)
		{
			if (!WorldImmigrationState.IsClientRoleNow())
			{
				var claims = SharedUniverseState.Instance?.Model.Claims;
				return claims != null && claims.IsClaimable(worldId);
			}
			var info = HomeClaimClient.State.Info;
			return info?.Find(worldId) != null;
		}

		// ---- Native ConduitTemperatureManager freeze/unfreeze ----------------------------------------------

		public static void SyncNativeConduitFreezeState()
		{
			if (_conduitsTemporarilyRestoredForSave)
				return;

			var game = Game.Instance;
			if (game == null || game.conduitTemperatureManager == null)
				return;

			// Unfreeze any world that is no longer paused.
			var toUnfreeze = new List<int>();
			foreach (int wid in _frozenConduitsByWorld.Keys)
			{
				if (!IsWorldPaused(wid))
					toUnfreeze.Add(wid);
			}
			for (int i = 0; i < toUnfreeze.Count; i++)
				RestoreConduitsForWorld(toUnfreeze[i]);

			// Freeze any newly paused world.
			if (!_hasAnyPausedWorld)
				return;
			for (int wid = 0; wid < MaxWorldSlots; wid++)
			{
				if (_pausedWorlds[wid] && !_frozenConduitsByWorld.ContainsKey(wid))
					FreezeConduitsForWorld(wid);
			}
		}

		public static void BeginSaveRestoreConduits()
		{
			if (_conduitsTemporarilyRestoredForSave || _frozenConduitsByWorld.Count == 0)
				return;
			_conduitsTemporarilyRestoredForSave = true;
			var worlds = new List<int>(_frozenConduitsByWorld.Keys);
			for (int i = 0; i < worlds.Count; i++)
				RestoreConduitsForWorld(worlds[i], keepKey: true);
		}

		public static void EndSaveRefreezeConduits()
		{
			if (!_conduitsTemporarilyRestoredForSave)
				return;
			_conduitsTemporarilyRestoredForSave = false;
			_frozenConduitsByWorld.Clear();
			SyncNativeConduitFreezeState();
		}

		private static void FreezeConduitsForWorld(int worldId)
		{
			var game = Game.Instance;
			var ctm = game?.conduitTemperatureManager;
			if (ctm == null)
				return;

			var list = new List<FrozenConduitPipe>();
			FreezeFlowConduits(game.gasConduitFlow, ConduitType.Gas, ctm, worldId, list);
			FreezeFlowConduits(game.liquidConduitFlow, ConduitType.Liquid, ctm, worldId, list);
			_frozenConduitsByWorld[worldId] = list;
		}

		private static void FreezeFlowConduits(ConduitFlow flow, ConduitType type, ConduitTemperatureManager ctm, int worldId, List<FrozenConduitPipe> dest)
		{
			if (flow == null)
				return;
			var soa = flow.soaInfo;
			if (soa == null)
				return;
			int count = soa.NumEntries;
			for (int i = 0; i < count; i++)
			{
				int cell = soa.GetCell(i);
				if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] != worldId)
					continue;
				var contents = flow.GetContents(cell);
				if (contents.mass <= 0f)
					continue;
				var tempHandle = soa.temperatureHandles[i];
				if (!tempHandle.IsValid())
					continue;
				dest.Add(new FrozenConduitPipe
				{
					Handle = tempHandle,
					WorldId = worldId,
					Type = type,
					Cell = cell,
					Mass = contents.mass,
					Temperature = contents.temperature,
					Element = contents.element,
				});
				// Setting empty contents (mass = 0) causes SimDLL ConduitTemperatureManager_Update (0x3996) to skip thermal exchange & freezing/melting!
				var zeroed = ConduitFlow.ConduitContents.Empty;
				ctm.SetData(tempHandle, ref zeroed);
			}
		}

		private static void RestoreConduitsForWorld(int worldId, bool keepKey = false)
		{
			if (!_frozenConduitsByWorld.TryGetValue(worldId, out var list))
				return;
			var game = Game.Instance;
			var ctm = game?.conduitTemperatureManager;
			if (ctm != null)
			{
				for (int i = 0; i < list.Count; i++)
				{
					var item = list[i];
					if (!item.Handle.IsValid())
						continue;
					var flow = item.Type == ConduitType.Gas ? game.gasConduitFlow : game.liquidConduitFlow;
					if (flow == null)
						continue;
					var contents = flow.GetContents(item.Cell);
					if (contents.mass > 0f)
						ctm.SetData(item.Handle, ref contents);
				}
			}
			if (!keepKey)
				_frozenConduitsByWorld.Remove(worldId);
		}

		// ---- Complete Unfreeze / Rollback Timestamp Compensation (~10 absolute-GameClock consumers) --------

		public static void ApplyTimeShiftToWorld(int worldId, double deltaSeconds)
		{
			if (worldId < 0 || deltaSeconds <= 0.01 || double.IsNaN(deltaSeconds) || double.IsInfinity(deltaSeconds))
				return;

			float deltaF = (float)deltaSeconds;
			float deltaCycles = (float)(deltaSeconds / WorldTimelineModel.SecondsPerCycle);
			int shiftedSuits = 0, shiftedGeysers = 0, shiftedCritters = 0, shiftedScheduler = 0, shiftedSeasons = 0;

			try
			{
				// 1. Durability (Atmo Suits, Jet Suits, Lead Suits, Oxygen Masks) — prevents instant 0% shatter!
				foreach (var durable in UnityEngine.Object.FindObjectsByType<Durability>(FindObjectsSortMode.None))
				{
					if (durable == null || durable.GetMyWorldId() != worldId)
						continue;
					if (durable.TimeEquipped > 0f)
					{
						durable.TimeEquipped += deltaCycles;
						shiftedSuits++;
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Durability shift error on w{worldId}: {ex.Message}"); }

			try
			{
				// 2. Geysers — keeps eruption / dormancy cycle phase exact.
				foreach (var geyser in UnityEngine.Object.FindObjectsByType<Geyser>(FindObjectsSortMode.None))
				{
					if (geyser == null || geyser.GetMyWorldId() != worldId)
						continue;
					geyser.AlterTime(-deltaF);
					shiftedGeysers++;
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Geyser shift error on w{worldId}: {ex.Message}"); }

			try
			{
				// 3. Critters: CreatureCalorieMonitor starvation & meal timestamps + BaggedStates escape timer.
				foreach (var brain in global::Components.Brains.Items)
				{
					if (brain == null || brain.GetMyWorldId() != worldId)
						continue;
					var calSmi = brain.GetSMI<CreatureCalorieMonitor.Instance>();
					if (calSmi != null)
					{
						calSmi.lastMealOrPoopTime += deltaF;
						if (calSmi.sm?.starvationStartTime != null)
						{
							float starv = calSmi.sm.starvationStartTime.Get(calSmi);
							if (starv > 0f)
								calSmi.sm.starvationStartTime.Set(starv + deltaF, calSmi);
						}
						shiftedCritters++;
					}
					var bagSmi = brain.GetSMI<BaggedStates.Instance>();
					if (bagSmi != null && bagSmi.baggedTime > 0f)
					{
						bagSmi.baggedTime += deltaF;
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Critter shift error on w{worldId}: {ex.Message}"); }

			try
			{
				// 4. Duplicants: RecreationTimeMonitor morale bonus timestamps & GermExposureMonitor.
				var dupes = global::Components.LiveMinionIdentities.GetWorldItems(worldId);
				if (dupes != null)
				{
					for (int i = 0; i < dupes.Count; i++)
					{
						var mi = dupes[i];
						if (mi == null)
							continue;
						var recSmi = mi.GetSMI<RecreationTimeMonitor.Instance>();
						if (recSmi?.moraleAddedTimes != null)
						{
							for (int k = 0; k < recSmi.moraleAddedTimes.Count; k++)
								recSmi.moraleAddedTimes[k] += deltaF;
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Dupe morale shift error on w{worldId}: {ex.Message}"); }

			try
			{
				// 5. GameScheduler: re-insert suspended entries AND shift remaining live entries for worldId by +deltaSeconds.
				var scheduler = GameScheduler.Instance?.GetScheduler();
				if (scheduler != null)
				{
					if (_suspendedSchedulerByWorld.TryGetValue(worldId, out var held))
					{
						for (int i = 0; i < held.Count; i++)
						{
							var item = held[i];
							if (item.Entry.details == null || item.Entry.details.callback == null)
								continue;
							var shifted = item.Entry;
							shifted.time = item.OriginalTime + deltaSeconds;
							scheduler.entries.Enqueue(shifted.time, shifted);
							shiftedScheduler++;
						}
						_suspendedSchedulerByWorld.Remove(worldId);
					}

					// Shift any still-queued future entries belonging to worldId.
					if (scheduler.entries != null && scheduler.entries.Count > 0)
					{
						var temp = new List<KeyValuePair<double, SchedulerEntry>>(scheduler.entries.Count);
						while (scheduler.entries.Count > 0)
							temp.Add(scheduler.entries.Dequeue());
						for (int i = 0; i < temp.Count; i++)
						{
							var kv = temp[i];
							double key = kv.Key;
							var entry = kv.Value;
							if (TryResolveSchedulerEntryWorldId(entry) == worldId)
							{
								key += deltaSeconds;
								entry.time += deltaSeconds;
								shiftedScheduler++;
							}
							scheduler.entries.Enqueue(key, entry);
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Scheduler shift error on w{worldId}: {ex.Message}"); }

			try
			{
				// 6. GameplaySeasonInstance (meteor seasons on WorldContainer) & ClusterMapMeteorShower targeting worldId.
				var cm = ClusterManager.Instance;
				var world = cm != null ? cm.GetWorld(worldId) : null;
				if (world != null)
				{
					var seasonsSmi = world.GetSMI<GameplaySeasonManager.Instance>();
					if (seasonsSmi?.activeSeasons != null)
					{
						for (int i = 0; i < seasonsSmi.activeSeasons.Count; i++)
						{
							var s = seasonsSmi.activeSeasons[i];
							if (s == null)
								continue;
							if (s.nextPeriodTime > 0f) s.nextPeriodTime += deltaCycles;
							if (s.randomizedNextTime > 0f) s.randomizedNextTime += deltaCycles;
							shiftedSeasons++;
						}
					}
				}

				// Shift incoming ClusterMapMeteorShower arrival time for showers targeting worldId.
				if (ClusterGrid.Instance?.cellContents != null)
				{
					foreach (var list in ClusterGrid.Instance.cellContents.Values)
					{
						if (list == null)
							continue;
						for (int i = 0; i < list.Count; i++)
						{
							var entity = list[i];
							if (entity == null)
								continue;
							var shower = entity.GetSMI<ClusterMapMeteorShower.Instance>();
							if (shower != null && shower.DestinationWorldID == worldId)
							{
								shower.ArrivalTime += deltaF;
								shiftedSeasons++;
							}
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Season/Meteor shift error on w{worldId}: {ex.Message}"); }

			DebugConsole.Log($"[WorldTimeline] Shifted w{worldId} timestamps by +{deltaSeconds:F1}s (suits={shiftedSuits}, geysers={shiftedGeysers}, critters={shiftedCritters}, sched={shiftedScheduler}, seasons={shiftedSeasons}).");
		}

		// ---- High-level User / Network / Offline Actions ---------------------------------------------------

		/// <summary>
		/// Handles Spacebar / SpeedControlScreen.TogglePause when Per-Planet Pause is active.
		/// Returns true if intercepted as a per-planet pause toggle (suppresses vanilla global TogglePause).
		/// </summary>
		public static bool TryInterceptSpacebarToggle()
		{
			if (!IsPerWorldPauseActive)
				return false;
			if (SpeedControlScreen_SendSpeedPacketPatch.IsSyncing)
				return false;
			if (MultiplayerSession.IsClient && GameClient.State != Networking.States.ClientState.InGame)
				return false;

			// Ctrl+Space always executes Global Server Pause (Host only; clients get toast if they try).
			bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
			if (ctrl)
				return false;

			// If the entire server is currently globally paused (e.g. startup/load or manual global pause)
			// and NOT auto-paused solely because all worlds are paused, let Spacebar unpause global first!
			var speed = SpeedControlScreen.Instance;
			if (speed != null && speed.IsPaused && !_autoGlobalPauseFromAllWorlds)
				return false;

			int activeWorld = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1;
			activeWorld = PerPlayerOwnership.HomeWorldOf(activeWorld);
			string localKey = PerPlayerOwnership.LocalKey;
			string owner = PerPlayerOwnership.OwnerOfWorld(activeWorld);

			int targetWorld = activeWorld;
			if (!WorldTimelineModel.CanControlWorldPause(localKey, owner, MultiplayerSession.IsHost))
			{
				// Fall back to player's own homeworld if they are spectating another player's planet.
				var owned = GetOwnedWorldIds(localKey);
				if (owned.Count > 0)
				{
					targetWorld = owned[0];
				}
				else
				{
					ShowLocalToast("你尚未认领星球，无法单独暂停当前视角星球。");
					return true;
				}
			}

			RequestWorldOp(WorldPauseOpKind.ToggleWorld, targetWorld);
			return true;
		}

		public static void RequestWorldOp(WorldPauseOpKind op, int worldId = -1)
		{
			if (!MultiplayerSession.InActiveSession)
				return;

			if (MultiplayerSession.IsHost)
			{
				ExecuteHostOp(MultiplayerSession.HostUserID, PerPlayerOwnership.LocalKey, Utils.GetLocalPlayerName(), op, worldId, isHost: true);
			}
			else
			{
				PacketSender.SendToHost(new WorldPauseRequestPacket
				{
					SenderId = MultiplayerSession.LocalUserID,
					Op = op,
					WorldId = worldId,
				});
			}
		}

		public static void OnHostReceivedPauseRequest(WorldPauseRequestPacket packet)
		{
			if (!MultiplayerSession.IsHost || packet == null)
				return;

			PlayerIdentityService.TryGetPlayerKey(packet.SenderId, out string key);
			string name = Utils.GetPlayerDisplayName(packet.SenderId);
			bool isHost = packet.SenderId == MultiplayerSession.HostUserID;
			ExecuteHostOp(packet.SenderId, key, name, packet.Op, packet.WorldId, isHost);
		}

		public static string ExecuteHostOp(ulong requesterConnId, string requesterKey, string requesterName, WorldPauseOpKind op, int worldId, bool isHost)
		{
			var state = WorldTimelineState.Instance;
			if (state == null || !state.IsEnabled)
				return "per-world pause disabled";

			state.EnsureDiscoveredWorldsTracked();
			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var model = state.Model;

			switch (op)
			{
				case WorldPauseOpKind.ToggleGlobalPause:
				{
					if (!isHost)
						return "only host can toggle global pause";
					_autoGlobalPauseFromAllWorlds = false;
					var speed = SpeedControlScreen.Instance;
					if (speed != null)
					{
						speed.TogglePause();
						var newState = speed.IsPaused ? (int)GameSpeedSyncer.SpeedState.Paused : speed.GetSpeed();
						GameSpeedSyncer.Instance?.RequestSetSpeed(newState);
					}
					return "global toggled";
				}
				case WorldPauseOpKind.ClaimSecondary:
				{
					var w = ClusterManager.Instance?.GetWorld(worldId);
					if (w == null)
						return "world not found";
					bool ok = model.SecondaryClaims.TryClaim(requesterKey, worldId, IsClaimableHomeWorld(worldId), w.IsModuleInterior, out string reason);
					if (!ok)
					{
						SendToast(requesterConnId, $"无法认领分星：{reason}");
						return $"claim refused: {reason}";
					}
					PerPlayerOwnership.NotifyOwnershipChanged();
					state.BroadcastNow();
					WorldTimelineUi.MarkDirty();
					OxySyncChat.AddSystemMessage($"{requesterName} 认领了分星 {PodMailState.WorldName(worldId)}。");
					return $"claimed secondary w{worldId}";
				}
				case WorldPauseOpKind.ReleaseSecondary:
				{
					if (!model.SecondaryClaims.Release(requesterKey, worldId, isHost, out _))
					{
						SendToast(requesterConnId, "无法放弃此分星（非你所有）。");
						return "release refused";
					}
					// If it was paused, unfreeze it cleanly when released.
					if (model.ResumeWorld(worldId, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, now, out double shift))
					{
						RebuildFastLookupFromModel(model, true);
						SyncNativeConduitFreezeState();
						ApplyTimeShiftToWorld(worldId, shift);
						PodMailState.Instance?.DeliverDue("world released");
					}
					PerPlayerOwnership.NotifyOwnershipChanged();
					state.BroadcastNow();
					WorldTimelineUi.MarkDirty();
					OxySyncChat.AddSystemMessage($"{requesterName} 放弃了分星 {PodMailState.WorldName(worldId)}。");
					return $"released secondary w{worldId}";
				}
				case WorldPauseOpKind.PauseAllMine:
				case WorldPauseOpKind.ResumeAllMine:
				{
					var owned = GetOwnedWorldIds(requesterKey);
					if (owned.Count == 0)
					{
						SendToast(requesterConnId, "你尚未认领任何星球。");
						return "no owned worlds";
					}
					bool doPause = op == WorldPauseOpKind.PauseAllMine;
					int changed = 0;
					for (int i = 0; i < owned.Count; i++)
					{
						if (ApplySingleWorldPauseHost(model, owned[i], doPause, isHost ? WorldPauseReason.Host : WorldPauseReason.Player, now))
							changed++;
					}
					AfterHostPauseMutation(state, model);
					SendToast(requesterConnId, doPause ? $"已暂停你的全部 {owned.Count} 颗星球。" : $"已恢复你的全部 {owned.Count} 颗星球。");
					return $"{op} changed={changed}/{owned.Count}";
				}
				case WorldPauseOpKind.ToggleWorld:
				case WorldPauseOpKind.PauseWorld:
				case WorldPauseOpKind.ResumeWorld:
				{
					int resolvedWorld = PerPlayerOwnership.HomeWorldOf(worldId);
					string owner = PerPlayerOwnership.OwnerOfWorld(resolvedWorld);
					if (!WorldTimelineModel.CanControlWorldPause(requesterKey, owner, isHost))
					{
						SendToast(requesterConnId, "只能暂停/恢复自己所属的星球。");
						return $"forbidden w{resolvedWorld}";
					}
					bool currentlyPaused = model.IsWorldPaused(resolvedWorld);
					bool targetPaused = op == WorldPauseOpKind.ToggleWorld ? !currentlyPaused : op == WorldPauseOpKind.PauseWorld;
					var reasonFlag = isHost && !string.Equals(requesterKey, owner, StringComparison.Ordinal)
						? WorldPauseReason.Host
						: WorldPauseReason.Player;
					ApplySingleWorldPauseHost(model, resolvedWorld, targetPaused, reasonFlag, now);
					AfterHostPauseMutation(state, model);

					string wName = PodMailState.WorldName(resolvedWorld);
					string msg = targetPaused
						? $"已暂停星球「{wName}」（其他星球与全局时钟继续运行）"
						: $"已恢复星球「{wName}」运行";
					SendToast(requesterConnId, msg);
					DebugConsole.Log($"[WorldTimeline] {requesterName} set w{resolvedWorld} paused={targetPaused} (allPaused={_autoGlobalPauseFromAllWorlds})");
					return $"w{resolvedWorld} paused={targetPaused}";
				}
				default:
					return "unknown op";
			}
		}

		private static bool ApplySingleWorldPauseHost(WorldTimelineModel model, int worldId, bool targetPaused, WorldPauseReason flag, double now)
		{
			if (targetPaused)
			{
				return model.PauseWorld(worldId, flag, now, now);
			}
			else
			{
				// Manual resume clears Player + Offline + Host flags on that world.
				if (model.ResumeWorld(worldId, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, now, out double shift))
				{
					RebuildFastLookupFromModel(model, true);
					SyncNativeConduitFreezeState();
					if (shift > 0.01)
						ApplyTimeShiftToWorld(worldId, shift);
					// Deliver any PodMail shipments that arrived while this world was frozen!
					PodMailState.Instance?.DeliverDue("world resumed");
					return true;
				}
				return false;
			}
		}

		private static void AfterHostPauseMutation(WorldTimelineState state, WorldTimelineModel model)
		{
			RebuildFastLookupFromModel(model, true);
			SyncNativeConduitFreezeState();
			SyncAutoGlobalPauseWhenAllWorldsFrozen(model);
			state.BroadcastNow();
			WorldTimelineUi.MarkDirty();
		}

		/// <summary>
		/// Guards ONI's SimMessages.NewGameFrame assertion (<c>activeRegions.Count &gt; 0</c>):
		/// if every discovered world is paused simultaneously, pause global SpeedControlScreen automatically;
		/// as soon as any world resumes, lift that automatic global pause.
		/// </summary>
		private static void SyncAutoGlobalPauseWhenAllWorldsFrozen(WorldTimelineModel model)
		{
			if (!MultiplayerSession.IsHost)
				return;
			var cm = ClusterManager.Instance;
			var speed = SpeedControlScreen.Instance;
			if (cm == null || speed == null || cm.WorldContainers == null)
				return;

			var discovered = new List<int>(cm.WorldContainers.Count);
			for (int i = 0; i < cm.WorldContainers.Count; i++)
			{
				var w = cm.WorldContainers[i];
				if (w != null && !w.IsModuleInterior && w.IsDiscovered)
					discovered.Add(w.id);
			}

			bool allFrozen = model.ShouldPauseGlobalSim(discovered);
			if (allFrozen && !speed.IsPaused)
			{
				_autoGlobalPauseFromAllWorlds = true;
				SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
				try { speed.Pause(false); }
				finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
				GameSpeedSyncer.Instance?.RequestSetSpeed((int)GameSpeedSyncer.SpeedState.Paused);
				DebugConsole.Log("[WorldTimeline] All discovered worlds paused -> auto-engaged global sim pause.");
			}
			else if (!allFrozen && _autoGlobalPauseFromAllWorlds)
			{
				_autoGlobalPauseFromAllWorlds = false;
				if (speed.IsPaused)
				{
					SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
					try { speed.Unpause(false); }
					finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
					GameSpeedSyncer.Instance?.RequestSetSpeed(speed.GetSpeed());
					DebugConsole.Log("[WorldTimeline] At least one world resumed -> released auto global sim pause.");
				}
			}
		}

		/// <summary>
		/// HOST: called when a remote player disconnects mid-game.
		/// In Per-Planet Pause mode, freezes ONLY that player's owned planets instead of pausing the entire server!
		/// Returns true if handled via per-planet offline freeze (so caller skips global PauseSimOnPlayerLeft).
		/// </summary>
		public static bool TryFreezeDisconnectedPlayer(string playerKey, string playerName)
		{
			var state = WorldTimelineState.Instance;
			if (!MultiplayerSession.IsHost || state == null || !state.IsEnabled)
				return false;

			string who = string.IsNullOrWhiteSpace(playerName) ? "玩家" : playerName.Trim();
			var owned = GetOwnedWorldIds(playerKey);
			if (owned.Count == 0)
			{
				DebugConsole.Log($"[WorldTimeline] Player '{who}' ({playerKey}) disconnected with no owned worlds; server keeps running.");
				return true;
			}

			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var newlyPaused = state.Model.FreezePlayerOffline(owned, now, now);
			AfterHostPauseMutation(state, state.Model);

			var names = new List<string>(owned.Count);
			for (int i = 0; i < owned.Count; i++)
				names.Add(PodMailState.WorldName(owned[i]));

			string msg = $"玩家 {who} 已离线，已自动冻结其星球（{string.Join("、", names)}），其他星球继续运行。";
			DebugConsole.Log($"[WorldTimeline] {msg} (newlyPaused={newlyPaused.Count})");
			try { OxySyncChat.AddSystemMessage(msg); }
			catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Offline freeze chat failed: {ex.Message}"); }
			return true;
		}

		public static void SendToast(ulong connId, string text)
		{
			if (string.IsNullOrEmpty(text))
				return;
			if (!MultiplayerSession.IsHost || connId == MultiplayerSession.HostUserID)
			{
				ShowLocalToast(text);
				return;
			}
			try
			{
				PacketSender.SendToPlayer(connId, new WorldTimelineNoticePacket { Message = text });
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimeline] SendToast failed: {ex.Message}");
			}
		}

		public static void ShowLocalToast(string text)
		{
			if (string.IsNullOrEmpty(text))
				return;
			try
			{
				OxySyncChat.AddSystemMessage(text);
			}
			catch
			{
				DebugConsole.Log($"[WorldTimeline] {text}");
			}
		}

		// ---- TestHarness: worldpause [status|pause W|resume W|toggle W|claim W|release W|pauseall|resumeall|offline KEY] ----

		public static string Command(string[] a, Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "status";
			var state = WorldTimelineState.Instance;
			if (state == null)
				return "no WorldTimelineState";

			switch (sub)
			{
				case "status":
				{
					var entries = state.Model.GetAllEntries();
					var sb = new StringBuilder();
					sb.Append($"enabled={state.IsEnabled} active={IsPerWorldPauseActive} anyPaused={HasAnyPausedWorld} autoGlobal={_autoGlobalPauseFromAllWorlds} worlds=[");
					for (int i = 0; i < entries.Count; i++)
					{
						if (i > 0) sb.Append(',');
						var e = entries[i];
						sb.Append(string.Format(CultureInfo.InvariantCulture, "w{0}:p={1}({2})/t={3:F1}/c={4}.{5:D2}",
							e.WorldId, e.IsPaused, e.PauseReason, e.ActiveSeconds, e.ActiveCycle, e.ActiveCyclePercent));
					}
					sb.Append(']');
					return sb.ToString();
				}
				case "pause":
				case "resume":
				case "toggle":
				case "claim":
				case "release":
				{
					int wid = a.Length > 2 && int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed)
						? parsed
						: (ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : 0);
					var op = sub switch
					{
						"pause" => WorldPauseOpKind.PauseWorld,
						"resume" => WorldPauseOpKind.ResumeWorld,
						"claim" => WorldPauseOpKind.ClaimSecondary,
						"release" => WorldPauseOpKind.ReleaseSecondary,
						_ => WorldPauseOpKind.ToggleWorld,
					};
					RequestWorldOp(op, wid);
					return $"requested {op} w{wid} pausedNow={IsWorldPaused(wid)}";
				}
				case "pauseall":
					RequestWorldOp(WorldPauseOpKind.PauseAllMine, -1);
					return "requested PauseAllMine";
				case "resumeall":
					RequestWorldOp(WorldPauseOpKind.ResumeAllMine, -1);
					return "requested ResumeAllMine";
				default:
					return "usage: worldpause [status|pause W|resume W|toggle W|claim W|release W|pauseall|resumeall]";
			}
		}
	}
}
