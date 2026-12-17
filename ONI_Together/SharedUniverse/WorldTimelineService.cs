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
using Shared.Time;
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

		// Bypass flag so Host HUD "Global Pause" button / Ctrl+Space does not self-hijack into single-world pause.
		internal static bool SuppressSpacebarIntercept;

		// Pause duration already flushed into persisted components (Geyser/Durability/etc.) during Save-While-Paused,
		// kept purely in RAM so in-memory GameScheduler still receives the full shift on live resume without double-shifting on reload.
		private static readonly Dictionary<int, double> _flushedSchedulerDebtByWorld = new Dictionary<int, double>();

		// Components/SMIs whose rollback shift was already applied pre-StartSM() during OnSpawn/StartSM.
		private static readonly HashSet<object> _preShiftedOnSpawn = new HashSet<object>();

		// Cached FieldInfo[] for compiler-generated closure types inspected by TryResolveSchedulerEntryWorldId.
		private static readonly Dictionary<Type, System.Reflection.FieldInfo[]> _closureFieldCache = new Dictionary<Type, System.Reflection.FieldInfo[]>();

		// Suspended GameScheduler entries belonging to paused worlds, restored cleanly on unfreeze.
		private sealed class SuspendedSchedulerItem
		{
			public SchedulerEntry Entry;
			public double OriginalTime;
			public double RemainingSeconds;
			public bool IsRelativeDelay;
		}

		private static readonly Dictionary<int, List<SuspendedSchedulerItem>> _suspendedSchedulerByWorld = new Dictionary<int, List<SuspendedSchedulerItem>>();

		// Tracks whether global pause was auto-engaged solely because every active world became paused (synced Host -> Clients).
		private static bool _autoGlobalPauseFromAllWorlds;
		private static bool _manualGlobalPauseByOp;
		private static bool _manualGlobalPauseByClient;
		private static bool _coldBootAppliedForCurrentLoad;
		private static bool _isHotReloadTransition;
		private static int _currentTargetFrameRate;
		private static readonly DiagnosticLogRateLimiter<(ulong Peer, WorldPauseOpKind Op, int WorldId)> _opRefusalLogLimiter =
			new DiagnosticLogRateLimiter<(ulong, WorldPauseOpKind, int)>(128);

		public static bool HasAnyPausedWorld => _hasAnyPausedWorld && MultiplayerSession.InActiveSession;

		public static bool IsPerWorldPauseActive => _featureActive && MultiplayerSession.InActiveSession;

		public static bool IsManualGlobalPauseByOp => _manualGlobalPauseByOp;

		public static bool IsManualGlobalPauseByClient => _manualGlobalPauseByClient;

		public static void SetManualGlobalPauseByClient(bool paused)
		{
			_manualGlobalPauseByClient = paused;
		}

		public static int ClaimedHomeCount => SharedUniverseState.Instance?.Model.Claims.GetClaims().Count ?? 0;

		public static bool IsHotReloadTransition => _isHotReloadTransition;

		public static int CurrentTargetFrameRate => _currentTargetFrameRate;

		public static void MarkHotReloadTransition()
		{
			_isHotReloadTransition = true;
		}

		public static void ClearHotReloadTransition()
		{
			_isHotReloadTransition = false;
		}

		public static bool AutoGlobalPauseFromAllWorlds
		{
			get => _autoGlobalPauseFromAllWorlds;
			internal set => _autoGlobalPauseFromAllWorlds = value;
		}

		public static void ResetRuntimeCaches()
		{
			Array.Clear(_pausedWorlds, 0, _pausedWorlds.Length);
			_hasAnyPausedWorld = false;
			_featureActive = false;
			SuppressSpacebarIntercept = false;
			_flushedSchedulerDebtByWorld.Clear();
			_preShiftedOnSpawn.Clear();
			_suspendedSchedulerByWorld.Clear();
			_autoGlobalPauseFromAllWorlds = false;
			_manualGlobalPauseByOp = false;
			_manualGlobalPauseByClient = false;
			_coldBootAppliedForCurrentLoad = false;
			_opRefusalLogLimiter.Clear();
			WorldTimelineSimPatches.ClearStaticBuffers();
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
			if (!HasAnyPausedWorld)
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
			if (!HasAnyPausedWorld || !Grid.IsValidCell(cell))
				return false;
			int wid = Grid.WorldIdx[cell];
			return wid != ClusterManager.INVALID_WORLD_IDX && IsWorldPaused(wid);
		}

		public static bool IsPositionPaused(Vector2 pos)
		{
			if (!HasAnyPausedWorld)
				return false;
			int cell = Grid.PosToCell(pos);
			return IsCellPaused(cell);
		}

		public static bool IsPositionPaused(Vector3 pos)
		{
			if (!HasAnyPausedWorld)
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
			if (GameScheduler.Instance != null && ReferenceEquals(go, GameScheduler.Instance.gameObject))
				return true;
			if (Global.Instance != null && ReferenceEquals(go, Global.Instance.gameObject))
				return true;
			if (CameraController.Instance != null && ReferenceEquals(go, CameraController.Instance.gameObject))
				return true;
			return false;
		}

		/// <summary>
		/// Resolves the true owning worldId of any GameObject, correctly handling ONI's (0,0,0) objects:
		/// Asteroid WorldContainers (W0..W15), ClusterGridEntity (Clustercraft, MeteorShowers, POIs, RailGunPayload),
		/// MinionAssignablesProxy, worn Equippable gear, StoredMinionIdentity, and global singletons.
		/// Returns -1 for global/space/unowned objects so pausing World 0 never freezes them.
		/// </summary>
		public static int TryResolveGameObjectWorldId(GameObject go, int depth = 0)
		{
			if (go == null || depth > 3 || IsGlobalManagerObject(go))
				return -1;

			// 1. Asteroid/Interior WorldContainer GOs all sit at (0,0,0) -> read wc.id directly!
			if (go.TryGetComponent<WorldContainer>(out var wc))
				return wc.id;

			// 2. Starmap ClusterGridEntities (Clustercraft, MeteorShowers, Impactor, POIs, RailGunPayload) sit at (0,0,0).
			if (go.TryGetComponent<ClusterGridEntity>(out var cge))
			{
				if (cge is Clustercraft craft)
				{
					if (craft.Status == Clustercraft.CraftStatus.Grounded)
					{
						var interior = craft.ModuleInterface?.GetInteriorWorld();
						if (interior != null && interior.ParentWorldId >= 0 && interior.ParentWorldId != interior.id && interior.ParentWorldId != ClusterManager.INVALID_WORLD_IDX)
							return interior.ParentWorldId;
						if (ClusterGrid.Instance != null)
						{
							var asteroid = ClusterGrid.Instance.GetVisibleEntityOfLayerAtCell(craft.Location, EntityLayer.Asteroid);
							if (asteroid != null && asteroid.TryGetComponent<WorldContainer>(out var landedWc))
								return landedWc.id;
						}
					}
					// In-flight / launching / landing rockets live in space, never in World 0.
					return -1;
				}

				var meteor = go.GetSMI<ClusterMapMeteorShower.Instance>();
				if (meteor != null)
					return meteor.DestinationWorldID;

				// Non-Clustercraft ClusterTraveler hazards (e.g. Demolior / resource meteor) bind to destination asteroid;
				// RailGunPayload & static POIs stay unpaused in space.
				if (go.TryGetComponent<ClusterTraveler>(out var traveler) && go.GetComponent<RailGunPayload>() == null)
				{
					int destWid = traveler.GetDestinationWorldID();
					if (destWid >= 0 && destWid != ClusterManager.INVALID_WORLD_IDX)
						return destWid;
				}
				return -1;
			}

			// 3. MinionAssignablesProxy sits at (0,0,0) -> delegate to actual duplicant GameObject.
			if (go.TryGetComponent<MinionAssignablesProxy>(out var proxy))
			{
				var target = proxy.GetTargetGameObject();
				if (target != null && !ReferenceEquals(target, go))
					return TryResolveGameObjectWorldId(target, depth + 1);
				return -1;
			}

			// 4. Worn Equippable (Atmo/Jet/Lead suits, masks, clothing) is parented under MinionAssignablesProxy at (0,0,0).
			if (go.TryGetComponent<Equippable>(out var eq) && eq.assignee != null)
			{
				var owner = eq.assignee.GetSoleOwner();
				var ownerGo = owner != null ? owner.gameObject : null;
				if (ownerGo != null && !ReferenceEquals(ownerGo, go))
					return TryResolveGameObjectWorldId(ownerGo, depth + 1);
			}

			// 5. StoredMinionIdentity (cryotank / rocket capsule) sits at (0,0,0) when detached -> never falsely bind to World 0.
			if (go.TryGetComponent<StoredMinionIdentity>(out _))
				return -1;

			int wid = go.GetMyWorldId();
			return wid == ClusterManager.INVALID_WORLD_IDX ? -1 : wid;
		}

		public static bool IsComponentPaused(Component component)
		{
			if (!HasAnyPausedWorld || component == null)
				return false;
			if (component is GameClock || component is Game || component is Immigration || component is SaveGame
				|| component is ClusterManager || component is ScheduleManager || component is Research
				|| component is GlobalChoreProvider || component is FetchManager || component is TimeOfDay
				|| component is GameplayEventManager || component is ColonyDiagnosticUtility || component is ReportManager
				|| component is WorldInventory || component is ClusterGrid || component is GameScheduler
				|| component is WorldTimelineState || component is PodMailState || component is WorldImmigrationState)
				return false;
			int wid = TryResolveGameObjectWorldId(component.gameObject);
			return wid >= 0 && IsWorldPaused(wid);
		}

		public static bool IsGameObjectPaused(GameObject go)
		{
			if (!HasAnyPausedWorld || go == null)
				return false;
			int wid = TryResolveGameObjectWorldId(go);
			return wid >= 0 && IsWorldPaused(wid);
		}

		public static bool IsObjectPaused(object obj)
		{
			if (!HasAnyPausedWorld || obj == null)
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

		private static GameObject SafeGetSmiGameObject(StateMachine.Instance smi)
		{
			if (smi == null)
				return null;
			try
			{
				var master = smi.GetMaster();
				if (master == null || master.isNull)
					return null;
				var go = smi.gameObject;
				return go != null ? go : null;
			}
			catch
			{
				return null;
			}
		}

		public static bool IsStateMachinePaused(StateMachine.Instance smi)
		{
			if (!HasAnyPausedWorld || smi == null)
				return false;
			if (smi is ClusterMapMeteorShower.Instance meteor)
				return IsWorldPaused(meteor.DestinationWorldID);

			var go = SafeGetSmiGameObject(smi);
			if (go == null)
				return false;
			int wid = TryResolveGameObjectWorldId(go);
			return wid >= 0 && IsWorldPaused(wid);
		}

		public static int TryResolveWorldId(object obj)
		{
			if (obj == null)
				return -1;
			if (obj is Component comp)
				return comp != null ? TryResolveGameObjectWorldId(comp.gameObject) : -1;
			if (obj is GameObject go)
				return go != null ? TryResolveGameObjectWorldId(go) : -1;
			if (obj is StateMachine.Instance smi)
			{
				if (smi is ClusterMapMeteorShower.Instance meteor)
					return meteor.DestinationWorldID;
				var smiGo = SafeGetSmiGameObject(smi);
				return smiGo != null ? TryResolveGameObjectWorldId(smiGo) : -1;
			}
			if (obj is AmountInstance ai)
				return ai.gameObject != null ? TryResolveGameObjectWorldId(ai.gameObject) : -1;
			if (obj is IStateMachineTarget target)
				return !target.isNull && target.gameObject != null ? TryResolveGameObjectWorldId(target.gameObject) : -1;
			if (obj is Chore chore)
				return chore.target != null && !chore.target.isNull && chore.gameObject != null ? TryResolveGameObjectWorldId(chore.gameObject) : -1;
			return -1;
		}

		private static int TryResolveClosureWorldId(object target, int depth = 0)
		{
			if (target == null || depth > 2)
				return -1;
			int direct = TryResolveWorldId(target);
			if (direct >= 0)
				return direct;

			var type = target.GetType();
			if (!type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)
				&& !type.Name.Contains("DisplayClass"))
				return -1;

			if (!_closureFieldCache.TryGetValue(type, out var fields))
			{
				var all = type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
				var relevant = new List<System.Reflection.FieldInfo>(all.Length);
				for (int i = 0; i < all.Length; i++)
				{
					var ft = all[i].FieldType;
					if (typeof(Component).IsAssignableFrom(ft)
						|| ft == typeof(GameObject)
						|| typeof(StateMachine.Instance).IsAssignableFrom(ft)
						|| typeof(AmountInstance).IsAssignableFrom(ft)
						|| typeof(IStateMachineTarget).IsAssignableFrom(ft)
						|| typeof(Chore).IsAssignableFrom(ft)
						|| ft.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), false)
						|| ft.Name.Contains("DisplayClass"))
					{
						relevant.Add(all[i]);
					}
				}
				fields = relevant.ToArray();
				_closureFieldCache[type] = fields;
			}

			for (int i = 0; i < fields.Length; i++)
			{
				object val = fields[i].GetValue(target);
				if (val == null)
					continue;
				int wid = TryResolveClosureWorldId(val, depth + 1);
				if (wid >= 0)
					return wid;
			}
			return -1;
		}

		public static int TryResolveSchedulerEntryWorldId(SchedulerEntry entry)
		{
			if (entry.details == null)
				return -1;
			try
			{
				int wid = TryResolveWorldId(entry.details.callbackData);
				if (wid >= 0)
					return wid;
				var cb = entry.details.callback;
				if (cb != null && cb.Target != null)
					return TryResolveClosureWorldId(cb.Target);
			}
			catch
			{
				return -1;
			}
			return -1;
		}

		internal static bool IsCarePackageSchedulerEntry(SchedulerEntry entry)
		{
			if (entry.details == null)
				return false;
			if (entry.details.callbackData is CarePackage || entry.details.callbackData is CarePackage.SMInstance)
				return true;
			var target = entry.details.callback?.Target;
			return target is CarePackage || target is CarePackage.SMInstance;
		}

		public static void SuspendSchedulerEntry(int worldId, SchedulerEntry entry, double originalTime)
		{
			if (!_suspendedSchedulerByWorld.TryGetValue(worldId, out var list))
			{
				list = new List<SuspendedSchedulerItem>();
				_suspendedSchedulerByWorld[worldId] = list;
			}
			list.Add(new SuspendedSchedulerItem
			{
				Entry = entry,
				OriginalTime = originalTime,
				RemainingSeconds = 0.0,
				IsRelativeDelay = false,
			});
		}

		/// <summary>
		/// Parks a newly-scheduled <c>GameScheduler</c> callback targeting an already-paused world
		/// using its relative delay so prior accrued pause debt never shifts it into the far future.
		/// </summary>
		public static void SuspendNewSchedulerEntry(int worldId, SchedulerEntry entry, double remainingSeconds)
		{
			if (!_suspendedSchedulerByWorld.TryGetValue(worldId, out var list))
			{
				list = new List<SuspendedSchedulerItem>();
				_suspendedSchedulerByWorld[worldId] = list;
			}
			list.Add(new SuspendedSchedulerItem
			{
				Entry = entry,
				OriginalTime = entry.time,
				RemainingSeconds = Math.Max(0.0, remainingSeconds),
				IsRelativeDelay = true,
			});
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

		// ---- Stateless Native ConduitTemperatureManager Sync (SimDLL mass=0, T preserved) ------------------

		/// <summary>
		/// Pushes every pipe's current contents through <see cref="ConduitTemperatureManager.SetData"/> so
		/// <see cref="WorldTimelineSimPatches.ConduitTemperatureManager_SetData_Patch"/> atomically writes
		/// (mass=0, T=preserved) for paused cells (including docked rocket interiors) and real (mass, T) for
		/// running cells. Completely stateless: immune to RebuildConnections, EndFrame, SaveLoader.Save, and tooltips.
		/// </summary>
		public static void SyncNativeConduitFreezeState(int onlyWorldId = -1)
		{
			var game = Game.Instance;
			var ctm = game?.conduitTemperatureManager;
			if (ctm == null)
				return;

			HashSet<int> filterWorlds = onlyWorldId >= 0 ? GetWorldWithDockedInteriors(onlyWorldId) : null;
			ResyncFlowConduits(game.gasConduitFlow, ctm, filterWorlds);
			ResyncFlowConduits(game.liquidConduitFlow, ctm, filterWorlds);
		}

		public static void SyncNativeConduitFreezeStateForFlow(ConduitFlow flow)
		{
			var ctm = Game.Instance?.conduitTemperatureManager;
			if (ctm == null || flow == null)
				return;
			ResyncFlowConduits(flow, ctm, null);
		}

		private static void ResyncFlowConduits(ConduitFlow flow, ConduitTemperatureManager ctm, HashSet<int> filterWorlds)
		{
			var soa = flow?.soaInfo;
			if (soa == null || soa.cells == null || soa.temperatureHandles == null)
				return;
			int count = Math.Min(soa.NumEntries, Math.Min(soa.cells.Count, soa.temperatureHandles.Count));
			for (int i = 0; i < count; i++)
			{
				int cell = soa.GetCell(i);
				if (!Grid.IsValidCell(cell))
					continue;
				if (filterWorlds != null && !filterWorlds.Contains(Grid.WorldIdx[cell]))
					continue;
				var tempHandle = soa.temperatureHandles[i];
				if (!tempHandle.IsValid())
					continue;
				var contents = flow.grid[cell].contents;
				if (contents.mass <= 0f)
					continue;
				float cachedTemp = ctm.GetTemperature(tempHandle);
				if (cachedTemp > 0f)
					contents.temperature = cachedTemp;
				if (contents.temperature <= 0f)
					continue;
				// Note: SetData Prefix handles paused cells by writing (mass=0f, temperature=T) to SimDLL without touching contents.mass.
				ctm.SetData(tempHandle, ref contents);
			}
		}

		// ---- Save-While-Paused & Pre-Spawn Rollback Helpers ------------------------------------------------

		public static HashSet<int> GetWorldWithDockedInteriors(int worldId)
		{
			var set = new HashSet<int> { worldId };
			var cm = ClusterManager.Instance;
			if (cm?.WorldContainers != null)
			{
				for (int i = 0; i < cm.WorldContainers.Count; i++)
				{
					var w = cm.WorldContainers[i];
					if (w != null && w.IsModuleInterior && w.ParentWorldId == worldId && w.ParentWorldId != w.id)
						set.Add(w.id);
				}
			}
			return set;
		}

		/// <summary>
		/// Called from SaveLoader.Save Prefix on Host: flushes accrued pause time into persisted fields
		/// (Geyser.serializedTimeShift, Durability, RecreationTimeMonitor, etc.) BEFORE serialization so
		/// reloading a save taken while paused never desyncs Geysers/Morale or double-shifts on resume.
		/// </summary>
		public static void OnBeforeSaveFlushPausedWorlds()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			if (!MultiplayerSession.IsHost || !IsPerWorldPauseActive || !HasAnyPausedWorld)
				return;
			var state = WorldTimelineState.Instance;
			if (state == null || GameClock.Instance == null)
				return;

			double now = GameClock.Instance.GetTime();
			var flushed = state.Model.FlushPausedWorldsAtSave(now);
			if (flushed.Count == 0)
				return;

			for (int i = 0; i < flushed.Count; i++)
			{
				var (wid, accrued) = flushed[i];
				ApplyTimeShiftToWorld(wid, accrued, shiftScheduler: false, shiftPersisted: true, isRollback: false);
				AddFlushedSchedulerDebt(wid, accrued);
				DebugConsole.Log($"[WorldTimeline] Pre-save flushed +{accrued:F1}s paused debt for w{wid}.");
			}
			state.MarkDirty();
		}

		public static void ApplyClientFlushedPauseDebt(int worldId, double accruedSeconds)
		{
			if (worldId < 0 || accruedSeconds <= 0.01)
				return;
			ApplyTimeShiftToWorld(worldId, accruedSeconds, shiftScheduler: false, shiftPersisted: true, isRollback: false);
			AddFlushedSchedulerDebt(worldId, accruedSeconds);
		}

		private static void AddFlushedSchedulerDebt(int worldId, double accrued)
		{
			if (accrued <= 0.0)
				return;
			if (_flushedSchedulerDebtByWorld.TryGetValue(worldId, out double existing))
				_flushedSchedulerDebtByWorld[worldId] = existing + accrued;
			else
				_flushedSchedulerDebtByWorld[worldId] = accrued;
		}

		private static double TakeFlushedSchedulerDebt(int worldId)
		{
			if (_flushedSchedulerDebtByWorld.TryGetValue(worldId, out double debt))
			{
				_flushedSchedulerDebtByWorld.Remove(worldId);
				return debt;
			}
			return 0.0;
		}

		/// <summary>
		/// Allows Geyser.OnSpawn() and RecreationTimeMonitor.Instance.StartSM() Prefixes to apply a pending
		/// single-world rollback time shift BEFORE StartSM()/RefreshTimes() runs, preventing morale purge and
		/// wrong geyser schedules during the initial load frame.
		/// </summary>
		public static bool TryTakePreSpawnRollbackShift(object target, int worldId, out double shiftSeconds)
		{
			shiftSeconds = 0.0;
			if (target == null || worldId < 0)
				return false;
			var state = WorldTimelineState.Instance;
			if (state == null)
				return false;
			int homeOrParent = ResolveParentOrSelfWorldId(worldId);
			if (!state.Model.TryGetEntry(homeOrParent, out var entry) || entry == null || entry.PendingTimeShiftSeconds <= 0.01)
				return false;
			if (!_preShiftedOnSpawn.Add(target))
				return false;
			shiftSeconds = entry.PendingTimeShiftSeconds;
			return true;
		}

		public static void ClearPreShiftedOnSpawn() => _preShiftedOnSpawn.Clear();

		/// <summary>
		/// Purges suspended GameScheduler entries and flushed scheduler debt for a planet undergoing
		/// live in-place rollback so stale T1 timers never fire after T0 entities respawn.
		/// </summary>
		public static void PurgeWorldSchedulerState(int worldId)
		{
			if (worldId < 0)
				return;
			var targetWorlds = GetWorldWithDockedInteriors(worldId);
			foreach (int wid in targetWorlds)
			{
				_suspendedSchedulerByWorld.Remove(wid);
				_flushedSchedulerDebtByWorld.Remove(wid);
			}
			try
			{
				var sched = GameScheduler.Instance?.GetScheduler();
				if (sched != null && sched.entries != null && sched.entries.Count > 0)
				{
					var kept = new List<KeyValuePair<double, SchedulerEntry>>(sched.entries.Count);
					while (sched.entries.Count > 0)
					{
						var top = sched.entries.Dequeue();
						int ew = TryResolveSchedulerEntryWorldId(top.Value);
						if (ew >= 0 && targetWorlds.Contains(ew))
							continue;
						kept.Add(top);
					}
					for (int i = 0; i < kept.Count; i++)
						sched.entries.Enqueue(kept[i].Key, kept[i].Value);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimeline] PurgeWorldSchedulerState for w{worldId} failed: {ex.Message}");
			}
		}

		private static int ResolveParentOrSelfWorldId(int worldId)
		{
			var cm = ClusterManager.Instance;
			var w = cm != null ? cm.GetWorld(worldId) : null;
			if (w != null && w.IsModuleInterior && w.ParentWorldId >= 0 && w.ParentWorldId != w.id && w.ParentWorldId != ClusterManager.INVALID_WORLD_IDX)
				return w.ParentWorldId;
			return worldId;
		}

		private static bool HasSuspendedSchedulerEntries(HashSet<int> targetWorlds)
		{
			foreach (int wid in targetWorlds)
			{
				if (_suspendedSchedulerByWorld.TryGetValue(wid, out var list) && list != null && list.Count > 0)
					return true;
			}
			return false;
		}

		// ---- Complete Unfreeze / Rollback Timestamp Compensation (~10 absolute-GameClock consumers) --------

		public static void ApplyTimeShiftToWorld(
			int worldId,
			double deltaSeconds,
			bool shiftScheduler = true,
			bool shiftPersisted = true,
			bool isRollback = false)
		{
			if (worldId < 0 || double.IsNaN(deltaSeconds) || double.IsInfinity(deltaSeconds))
				return;

			var targetWorlds = GetWorldWithDockedInteriors(worldId);
			bool allowSchedulerShift = shiftScheduler && !isRollback;
			double flushedDebt = allowSchedulerShift ? TakeFlushedSchedulerDebt(worldId) : 0.0;
			double schedDelta = WorldTimelineShiftRules.ComputeSchedulerShiftDelta(deltaSeconds, flushedDebt, shiftScheduler, isRollback);
			bool doPersisted = shiftPersisted && deltaSeconds > 0.01;
			bool doScheduler = WorldTimelineShiftRules.ShouldShiftScheduler(shiftScheduler, isRollback, schedDelta, HasSuspendedSchedulerEntries(targetWorlds));
			if (!doPersisted && !doScheduler)
				return;

			float deltaF = (float)deltaSeconds;
			float deltaCycles = (float)(deltaSeconds / WorldTimelineModel.SecondsPerCycle);
			int shiftedSuits = 0, shiftedGeysers = 0, shiftedCritters = 0, shiftedDupes = 0, shiftedScheduler = 0, shiftedLiveScheduler = 0, resumedSuspendedScheduler = 0, shiftedSeasons = 0;

			if (doPersisted)
			{
				try
				{
					// 1. Durability (Atmo/Jet/Lead Suits, Masks): walk LiveMinionIdentities on targetWorlds (incl. docked interiors)
					//    and check Durability.isEquipped — worn Equippables live at (0,0,0) under MinionAssignablesProxy!
					//    Host is the single authority for Durability.TimeEquipped (pushed via SuitTankSyncPacket); skip on clients
					//    to prevent transient double-shifting when a save-flush packet races with SuitTankSyncPacket.
					if (!MultiplayerSession.IsClient)
					{
						foreach (int wid in targetWorlds)
						{
							var dupes = global::Components.LiveMinionIdentities.GetWorldItems(wid);
							if (dupes == null)
								continue;
							for (int i = 0; i < dupes.Count; i++)
							{
								var mi = dupes[i];
								if (mi == null)
									continue;
								var eq = mi.GetEquipment();
								if (eq?.Slots == null)
									continue;
								for (int s = 0; s < eq.Slots.Count; s++)
								{
									var assignable = eq.Slots[s]?.assignable;
									if (assignable != null && assignable.TryGetComponent<Durability>(out var durable) && durable.isEquipped)
									{
										durable.TimeEquipped += deltaCycles;
										shiftedSuits++;
									}
								}
							}
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Durability shift error on w{worldId}: {ex.Message}"); }

				try
				{
					// 2. Geysers (including buried Uncoverable geysers): directly accumulate timeShift + serializedTimeShift
					//    WITHOUT calling AlterTime() (avoids false erupt.overpressure / post_erupt cascades!).
					float minShift = GameClock.Instance != null ? -GameClock.Instance.GetTime() : float.NegativeInfinity;
					foreach (int wid in targetWorlds)
					{
						var geysers = global::Components.Geysers.GetItems(wid);
						if (geysers == null)
							continue;
						for (int i = 0; i < geysers.Count; i++)
						{
							var geyser = geysers[i];
							if (geyser == null || (isRollback && _preShiftedOnSpawn.Contains(geyser)))
								continue;
							float nextShift = Mathf.Max(geyser.timeShift - deltaF, minShift);
							if (isRollback)
							{
								// Rare fallback if a Geyser somehow spawned before WorldTimelineState deserialized:
								// rollback does not shift load-time GameScheduler entries, so AlterTime reschedules
								// the state machine & ScheduleGoTo timer to match nextShift.
								geyser.AlterTime(nextShift, shouldSurviveSaveLoad: true);
							}
							else
							{
								geyser.timeShift = nextShift;
								geyser.serializedTimeShift = nextShift;
							}
							shiftedGeysers++;
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Geyser shift error on w{worldId}: {ex.Message}"); }

				try
				{
					// 3. Critters: starvationStartTime & BaggedStates escape timer (NOT lastMealOrPoopTime which uses Time.time!).
					foreach (var brain in global::Components.Brains.Items)
					{
						if (brain == null)
							continue;
						int bw = TryResolveGameObjectWorldId(brain.gameObject);
						if (!targetWorlds.Contains(bw))
							continue;
						var calSmi = brain.GetSMI<CreatureCalorieMonitor.Instance>();
						if (calSmi != null)
						{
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
							bagSmi.baggedTime += deltaF;
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Critter shift error on w{worldId}: {ex.Message}"); }

				try
				{
					// 4. Duplicants: RecreationTimeMonitor morale timestamps & GermExposureMonitor.lastExposureTime.
					foreach (int wid in targetWorlds)
					{
						var dupes = global::Components.LiveMinionIdentities.GetWorldItems(wid);
						if (dupes == null)
							continue;
						for (int i = 0; i < dupes.Count; i++)
						{
							var mi = dupes[i];
							if (mi == null)
								continue;
							var recSmi = mi.GetSMI<RecreationTimeMonitor.Instance>();
							if (recSmi?.moraleAddedTimes != null && !(isRollback && _preShiftedOnSpawn.Contains(recSmi)))
							{
								for (int k = 0; k < recSmi.moraleAddedTimes.Count; k++)
									recSmi.moraleAddedTimes[k] += deltaF;
								shiftedDupes++;
							}
							var germSmi = mi.GetSMI<GermExposureMonitor.Instance>();
							if (germSmi?.lastExposureTime != null && germSmi.lastExposureTime.Count > 0)
							{
								var keys = new List<HashedString>(germSmi.lastExposureTime.Keys);
								for (int k = 0; k < keys.Count; k++)
								{
									var key = keys[k];
									if (germSmi.lastExposureTime[key] > 0f)
										germSmi.lastExposureTime[key] += deltaF;
								}
							}
						}
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Dupe morale/germ shift error on w{worldId}: {ex.Message}"); }

				if (!isRollback)
				{
					try
					{
						// 6. GameplaySeasonInstance (ONLY nextPeriodTime — randomizedNextTime is relative jitter!) & incoming meteor showers.
						//    Skipped on single-world rollback because Asteroid/Starmap entities stayed at live T1!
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
									if (s != null && s.nextPeriodTime > 0f)
									{
										s.nextPeriodTime += deltaCycles;
										shiftedSeasons++;
									}
								}
							}
						}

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
				}
			}

			if (doScheduler)
			{
				try
				{
					// 5. GameScheduler (STRICT TWO-PHASE ORDER):
					//    Pass 1: Shift pre-existing live scheduler.entries for targetWorlds by +schedDelta FIRST.
					//    Pass 2: Re-insert _suspendedSchedulerByWorld entries ONCE AFTER Pass 1 so suspended
					//            timers (e.g. Door.Controller.closedelay 0.5s ScheduleGoTo) are NEVER double-shifted!
					var scheduler = GameScheduler.Instance?.GetScheduler();
					if (scheduler != null)
					{
						if (schedDelta > 0.0 && scheduler.entries != null && scheduler.entries.Count > 0)
						{
							var temp = new List<KeyValuePair<double, SchedulerEntry>>(scheduler.entries.Count);
							while (scheduler.entries.Count > 0)
								temp.Add(scheduler.entries.Dequeue());
							int resolveErrors = 0;
							for (int i = 0; i < temp.Count; i++)
							{
								var kv = temp[i];
								double key = kv.Key;
								var entry = kv.Value;
								int entryWid = -1;
								try
								{
									entryWid = TryResolveSchedulerEntryWorldId(entry);
								}
								catch
								{
									resolveErrors++;
								}
								if (entryWid >= 0 && targetWorlds.Contains(entryWid) && !IsCarePackageSchedulerEntry(entry))
								{
									key += schedDelta;
									entry.time += schedDelta;
									shiftedLiveScheduler++;
								}
								scheduler.entries.Enqueue(key, entry);
							}
							if (resolveErrors > 0)
								DebugConsole.LogWarning($"[WorldTimeline] Skipped world-resolve for {resolveErrors} scheduler entries on w{worldId} (all {temp.Count} entries safely preserved).");
						}

						double resumeNow = scheduler.clock != null
							? scheduler.clock.GetTimeAsDouble()
							: (GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0);

						foreach (int wid in targetWorlds)
						{
							if (_suspendedSchedulerByWorld.TryGetValue(wid, out var held))
							{
								for (int i = 0; i < held.Count; i++)
								{
									var item = held[i];
									if (item.Entry.details == null || item.Entry.details.callback == null)
										continue;
									var shifted = item.Entry;
									shifted.time = WorldTimelineShiftRules.ComputeSuspendedResumeTime(
										item.OriginalTime,
										item.RemainingSeconds,
										item.IsRelativeDelay,
										resumeNow,
										schedDelta,
										IsCarePackageSchedulerEntry(shifted));
									scheduler.entries.Enqueue(shifted.time, shifted);
									resumedSuspendedScheduler++;
								}
								_suspendedSchedulerByWorld.Remove(wid);
							}
						}

						shiftedScheduler = shiftedLiveScheduler + resumedSuspendedScheduler;
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[WorldTimeline] Scheduler shift error on w{worldId}: {ex.Message}"); }
			}

			DebugConsole.Log($"[WorldTimeline] Shifted w{worldId} timestamps (persisted={doPersisted}:+{deltaSeconds:F1}s, sched={doScheduler}:+{schedDelta:F1}s, rollback={isRollback}; suits={shiftedSuits}, geysers={shiftedGeysers}, critters={shiftedCritters}, dupes={shiftedDupes}, schedEntries={shiftedScheduler}[live={shiftedLiveScheduler},susp={resumedSuspendedScheduler}], seasons={shiftedSeasons}).");
		}

		// ---- High-level User / Network / Offline Actions ---------------------------------------------------

		/// <summary>
		/// Handles Spacebar / SpeedControlScreen.TogglePause when Per-Planet Pause is active.
		/// Returns true if intercepted as a per-planet pause toggle (suppresses vanilla global TogglePause).
		/// </summary>
		public static bool TryInterceptSpacebarToggle()
		{
			if (!IsPerWorldPauseActive || SuppressSpacebarIntercept)
				return false;
			if (SpeedControlScreen_SendSpeedPacketPatch.IsSyncing)
				return false;
			if (QuickCheckpointScreen.IsOpen)
				return true;
			if (MultiplayerSession.IsClient && GameClient.State != Networking.States.ClientState.InGame)
				return false;

			var speed = SpeedControlScreen.Instance;

			// Ctrl+Space executes Global Server Pause (Host only; clients are blocked with toast).
			bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
			if (ctrl)
			{
				if (!MultiplayerSession.IsHost)
				{
					ShowLocalToast("仅房主可以切换全服总暂停（Ctrl+空格）。");
					return true;
				}
				if (speed != null && speed.IsPaused && _autoGlobalPauseFromAllWorlds)
				{
					ShowLocalToast("所有星球均已暂停，请先按空格恢复本星或点击「恢复我全部星球」。");
					return true;
				}
				_autoGlobalPauseFromAllWorlds = false;
				return false;
			}

			// P0-3 (a): In a 0-claimed-home universe (before any player has claimed a planet), allow Space to pass
			// through to GameSpeedSyncer so players on a dedicated server are not deadlocked by per-world pause
			// (listen servers and OP-paused dedicated servers still enforce global pause authority in CmdSetSpeed).
			if (ClaimedHomeCount == 0)
				return false;

			// If the entire server is currently globally paused (e.g. startup/load or manual global pause)
			// and NOT auto-paused solely because all worlds are paused, let Host unpause global first;
			// clients see a toast instead of accidentally unpausing a Host manual global pause.
			if (speed != null && speed.IsPaused && !_autoGlobalPauseFromAllWorlds)
			{
				if (!MultiplayerSession.IsHost)
				{
					ShowLocalToast("当前为全服暂停状态，仅房主可恢复全服运行。");
					return true;
				}
				return false;
			}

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

			ulong peerId = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : packet.SenderId;
			if (peerId == 0 || peerId == MultiplayerSession.HostUserID)
			{
				DebugConsole.LogWarning($"[WorldTimeline] Rejected spoofed/invalid pause request from peer={NetStats.CurrentRxPeer}, packetSender={packet.SenderId}.");
				return;
			}
			PlayerIdentityService.TryGetPlayerKey(peerId, out string key);
			string name = Utils.GetPlayerDisplayName(peerId);
			ExecuteHostOp(peerId, key, name, packet.Op, packet.WorldId, isHost: false);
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
					{
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, -1), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.LogWarning($"[WorldTimeline] Refused op={op} actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} reason=not_host{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						return "only host can toggle global pause";
					}
					var speed = SpeedControlScreen.Instance;
					if (speed != null && speed.IsPaused && _autoGlobalPauseFromAllWorlds)
					{
						SendToast(requesterConnId, "所有星球均已暂停，请先按空格恢复本星或点击「恢复我全部星球」。");
						return "all worlds paused";
					}
					bool wasPaused = speed != null && speed.IsPaused;
					_autoGlobalPauseFromAllWorlds = false;
					if (speed != null)
					{
						SuppressSpacebarIntercept = true;
						try
						{
							using (DedicatedPauseGuard.AuthorizedScope())
								speed.TogglePause();
						}
						finally { SuppressSpacebarIntercept = false; }
					}
					bool nowPaused = speed != null && speed.IsPaused;
					DebugConsole.Log($"[WorldTimeline] Global pause toggled by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)}: {wasPaused} -> {nowPaused}");
					state.BroadcastNow();
					WorldTimelineUi.MarkDirty();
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
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, worldId), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.Log($"[WorldTimeline] Secondary claim refused: actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} w{worldId} reason={reason}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						SendToast(requesterConnId, $"无法认领分星：{reason}");
						return $"claim refused: {reason}";
					}
					PerPlayerOwnership.NotifyOwnershipChanged();
					state.BroadcastNow();
					WorldTimelineUi.MarkDirty();
					DebugConsole.Log($"[WorldTimeline] Secondary world claimed: w{worldId} ({PodMailState.WorldName(worldId)}) by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)}");
					OxySyncChat.AddSystemMessage($"{requesterName} 认领了分星 {PodMailState.WorldName(worldId)}。");
					return $"claimed secondary w{worldId}";
				}
				case WorldPauseOpKind.ReleaseSecondary:
				{
					if (!model.SecondaryClaims.Release(requesterKey, worldId, isHost, out _))
					{
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, worldId), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.Log($"[WorldTimeline] Secondary release refused: actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} w{worldId} reason=not_owner{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						SendToast(requesterConnId, "无法放弃此分星（非你所有）。");
						return "release refused";
					}
					// If it was paused, unfreeze it cleanly when released.
					bool unfrozen = false;
					if (model.ResumeWorld(worldId, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, now, out double shift))
					{
						unfrozen = true;
						RebuildFastLookupFromModel(model, true);
						SyncNativeConduitFreezeState(worldId);
						ApplyTimeShiftToWorld(worldId, shift);
						ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnWorldUnfrozen(worldId);
						PodMailState.Instance?.DeliverDue("world released");
						SyncAutoGlobalPauseWhenAllWorldsFrozen(model);
						GameSpeedSyncer.ReevaluateDedicatedSpeed();
					}
					PerPlayerOwnership.NotifyOwnershipChanged();
					state.BroadcastNow();
					WorldTimelineUi.MarkDirty();
					DebugConsole.Log($"[WorldTimeline] Secondary world released: w{worldId} ({PodMailState.WorldName(worldId)}) by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} unfrozen={unfrozen}");
					OxySyncChat.AddSystemMessage($"{requesterName} 放弃了分星 {PodMailState.WorldName(worldId)}。");
					return $"released secondary w{worldId}";
				}
				case WorldPauseOpKind.PauseAllMine:
				case WorldPauseOpKind.ResumeAllMine:
				{
					var owned = GetOwnedWorldIds(requesterKey);
					if (owned.Count == 0)
					{
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, -1), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.Log($"[WorldTimeline] Refused op={op} actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} reason=no_owned_worlds{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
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
					if (changed > 0)
						DebugConsole.Log($"[WorldTimeline] Batch transition op={op} by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} changed={changed}/{owned.Count} worlds=[{string.Join(",", owned)}] autoGlobal={_autoGlobalPauseFromAllWorlds}");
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
						if (_opRefusalLogLimiter.ShouldEmit((requesterConnId, op, resolvedWorld), MonotonicClock.Seconds, 5.0, out int sup))
							DebugConsole.Log($"[WorldTimeline] Pause op refused: actor={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} op={op} w{resolvedWorld} owner={(string.IsNullOrEmpty(owner) ? "unowned" : PlayerKey.Abbreviate(owner))} reason=not_owner{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(sup)}");
						SendToast(requesterConnId, "只能暂停/恢复自己所属的星球。");
						return $"forbidden w{resolvedWorld}";
					}
					bool currentlyPaused = model.IsWorldPaused(resolvedWorld);
					bool targetPaused = op == WorldPauseOpKind.ToggleWorld ? !currentlyPaused : op == WorldPauseOpKind.PauseWorld;
					if (!targetPaused && LiveWorldSwapService.IsWorldWaitingForClientAcks(resolvedWorld))
					{
						SendToast(requesterConnId, "星球热回档正在同步给在线队友，请 1 秒后再按空格恢复。");
						return $"swap syncing w{resolvedWorld}";
					}
					var reasonFlag = isHost && !string.Equals(requesterKey, owner, StringComparison.Ordinal)
						? WorldPauseReason.Host
						: WorldPauseReason.Player;
					bool changed = ApplySingleWorldPauseHost(model, resolvedWorld, targetPaused, reasonFlag, now);
					AfterHostPauseMutation(state, model);

					string wName = PodMailState.WorldName(resolvedWorld);
					string msg = targetPaused
						? $"已暂停星球「{wName}」（其他星球与全局时钟继续运行）"
						: $"已恢复星球「{wName}」运行";
					SendToast(requesterConnId, msg);
					if (changed)
						DebugConsole.Log($"[WorldTimeline] State transition w{resolvedWorld} ({wName}): paused {currentlyPaused} -> {targetPaused} by={DedicatedDiagnostics.FormatActor(requesterConnId, requesterName, requesterKey)} flag={reasonFlag} autoGlobal={_autoGlobalPauseFromAllWorlds}");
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
				bool newlyPaused = model.PauseWorld(worldId, flag, now, now);
				if (newlyPaused)
					ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnWorldFrozen(worldId);
				return newlyPaused;
			}
			else
			{
				// Manual resume clears Player + Offline + Host flags on that world.
				if (model.ResumeWorld(worldId, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, now, out double shift))
				{
					RebuildFastLookupFromModel(model, true);
					SyncNativeConduitFreezeState();
					ApplyTimeShiftToWorld(worldId, shift);
					ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnWorldUnfrozen(worldId);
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
			GameSpeedSyncer.ReevaluateDedicatedSpeed();
			state.BroadcastNow();
			WorldTimelineUi.MarkDirty();
		}

		/// <summary>
		/// Called when Dedicated Server starts hosting a loaded world: applies Cold Boot offline-freeze
		/// (unless this load was a Hot Reload / Single-World Rollback / QuickSL transition) and syncs
		/// global pause + adaptive 12/64 FPS sleep.
		/// </summary>
		public static void OnDedicatedServerStarted()
		{
			if (!MultiplayerSession.IsDedicatedServer)
				return;
			var state = WorldTimelineState.Instance;
			if (state == null || !state.IsEnabled)
			{
				PollDedicatedIdleCheck();
				return;
			}

			state.EnsureDiscoveredWorldsTracked();
			EnsureDedicatedColdBootApplied(state.Model);
			RebuildFastLookupFromModel(state.Model, true);
			SyncNativeConduitFreezeState();
			SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
			state.BroadcastNow();
		}

		/// <summary>
		/// Idempotently freezes all claimed homes (and claimed secondary worlds) with <see cref="WorldPauseReason.Offline"/>
		/// on a Cold Boot. Skips freezing on Hot Reload / Single-World Rollback / QuickSL so online players stay running.
		/// </summary>
		public static void EnsureDedicatedColdBootApplied(WorldTimelineModel model)
		{
			if (_coldBootAppliedForCurrentLoad || model == null || !MultiplayerSession.IsDedicatedServer)
				return;

			var state = WorldTimelineState.Instance;
			if (state == null || !state.IsEnabled)
				return;

			_coldBootAppliedForCurrentLoad = true;
			bool wasHotReload = _isHotReloadTransition;
			_isHotReloadTransition = false;

			CollectClaimedWorldIds(model, out var claimedHomes, out var claimedSecondaries);
			var freezeTargets = DedicatedTimelinePolicy.ComputeColdBootFreezeTargets(
				claimedHomes,
				claimedSecondaries,
				isDedicatedServer: true,
				isHotReloadTransition: wasHotReload);

			if (freezeTargets.Count > 0)
			{
				double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
				var newlyPaused = model.FreezePlayerOffline(freezeTargets, now, now);
				RebuildFastLookupFromModel(model, true);
				SyncNativeConduitFreezeState();
				state.MarkDirty();
				DebugConsole.Log($"[WorldTimeline] Dedicated Cold Boot froze {freezeTargets.Count} claimed world(s) with Offline (newlyPaused={newlyPaused.Count}).");
			}
			else if (wasHotReload)
			{
				DebugConsole.Log("[WorldTimeline] Dedicated Hot Reload transition preserved online players' running state.");
			}
		}

		/// <summary>Raises dedicated frame rate to ActiveFrameRate immediately while a transient operational hold or transfer is running.</summary>
		public static void WakeDedicatedForOperationalHold()
		{
			if (!MultiplayerSession.IsDedicatedServer)
				return;
			ApplyDedicatedFrameRate(DedicatedServerConfig.Current.ActiveFrameRate, wakeSleep: true);
		}

		/// <summary>1 Hz check on Dedicated Server so a landing rocket transitions back to 12 FPS idle sleep.</summary>
		public static void PollDedicatedIdleCheck()
		{
			if (!MultiplayerSession.IsDedicatedServer || !MultiplayerSession.IsHostInSession)
				return;
			var state = WorldTimelineState.Instance;
			if (state != null && state.IsEnabled)
			{
				SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
				return;
			}

			// Classic non-Shared-Universe fallback: still apply Idle/Active FPS caps based on pause state.
			var cfg = DedicatedServerConfig.Current;
			bool paused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
			bool busyJoining = MultiplayerPauseHold.HasTransientOperationalHold
				|| ONI_Together.Networking.Packets.World.SaveFileRequestPacket.IsSnapshotInProgress
				|| JoinReplayManager.HasActiveSessions
				|| (NetworkConfig.TransportServer?.HasPendingLoadingClients() ?? false);
			ApplyDedicatedFrameRate((paused && !busyJoining) ? cfg.IdleFrameRate : cfg.ActiveFrameRate, wakeSleep: busyJoining);
		}

		/// <summary>OP <c>/pause</c> / <c>/unpause</c> global pause control.</summary>
		public static void SetManualGlobalPauseByOp(bool paused)
		{
			if (!MultiplayerSession.IsHost)
				return;

			bool prev = _manualGlobalPauseByOp;
			_manualGlobalPauseByOp = paused;
			var speed = SpeedControlScreen.Instance;
			var state = WorldTimelineState.Instance;
			if (paused)
			{
				_autoGlobalPauseFromAllWorlds = false;
				if (speed != null && !speed.IsPaused)
				{
					SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
					try
					{
						using (DedicatedPauseGuard.AuthorizedScope())
							speed.Pause(false);
					}
					finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
				}
				ApplyDedicatedFrameRate(DedicatedServerConfig.Current.IdleFrameRate, wakeSleep: false);
				GameSpeedSyncer.Instance?.ApplyHostSpeed(GameSpeedSyncer.SpeedState.Paused);
				state?.BroadcastNow();
				if (prev != paused)
					DebugConsole.Log($"[WorldTimeline] Manual global pause by OP: {prev} -> true (speedPaused={speed?.IsPaused ?? false}, targetFps={_currentTargetFrameRate})");
				return;
			}

			_manualGlobalPauseByClient = false;
			if (state != null && state.IsEnabled)
			{
				SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
				state.BroadcastNow();
			}
			else if (speed != null && speed.IsPaused && !MultiplayerPauseHold.HasTransientOperationalHold)
			{
				SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
				try
				{
					int guard = 0;
					while (speed.IsPaused && guard++ < DedicatedTimelinePolicy.MaxDrainUnpauseSteps)
						speed.Unpause(false);
				}
				finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
				ApplyDedicatedFrameRate(DedicatedServerConfig.Current.ActiveFrameRate, wakeSleep: true);
				GameSpeedSyncer.ReevaluateDedicatedSpeed(forceBroadcast: true);
			}
			if (prev != paused)
				DebugConsole.Log($"[WorldTimeline] Manual global pause by OP: {prev} -> false (speedPaused={speed?.IsPaused ?? false}, autoGlobal={_autoGlobalPauseFromAllWorlds}, targetFps={_currentTargetFrameRate})");
		}

		/// <summary>OP <c>/unpause all</c>: clears pause flags on all paused worlds.</summary>
		public static int ResumeAllPausedWorldsForOp()
		{
			var state = WorldTimelineState.Instance;
			if (!MultiplayerSession.IsHost || state == null || !state.IsEnabled)
				return 0;

			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var pausedIds = state.Model.GetPausedWorldIds();
			int resumed = 0;
			for (int i = 0; i < pausedIds.Count; i++)
			{
				if (ApplySingleWorldPauseHost(state.Model, pausedIds[i], targetPaused: false, WorldPauseReason.Host, now))
					resumed++;
			}
			if (resumed > 0)
			{
				AfterHostPauseMutation(state, state.Model);
				DebugConsole.Log($"[WorldTimeline] OP resumed all paused worlds: resumed={resumed}/{pausedIds.Count} worlds=[{string.Join(",", pausedIds)}]");
			}
			return resumed;
		}

		private static void CollectClaimedWorldIds(WorldTimelineModel model, out List<int> claimedHomes, out List<int> claimedSecondaries)
		{
			claimedHomes = new List<int>();
			claimedSecondaries = new List<int>();

			var claims = SharedUniverseState.Instance?.Model.Claims;
			if (claims != null)
			{
				foreach (var kv in claims.GetClaims())
				{
					if (kv.Key >= 0)
						claimedHomes.Add(kv.Key);
				}
			}

			if (model != null)
			{
				foreach (var kv in model.SecondaryClaims.GetAll())
				{
					if (kv.Key >= 0)
						claimedSecondaries.Add(kv.Key);
				}
			}
		}

		private static void ApplyDedicatedFrameRate(int targetFps, bool wakeSleep)
		{
			if (!MultiplayerSession.IsDedicatedServer)
				return;

			int clamped = Math.Max(1, targetFps);
			int prev = _currentTargetFrameRate;
			if (_currentTargetFrameRate != clamped || Application.targetFrameRate != clamped)
			{
				QualitySettings.vSyncCount = 0;
				Application.targetFrameRate = clamped;
				_currentTargetFrameRate = clamped;
				if (prev != clamped)
					DebugConsole.Log($"[WorldTimeline] Dedicated targetFps changed: {prev} -> {clamped} (wakeSleep={wakeSleep}, autoGlobalPaused={_autoGlobalPauseFromAllWorlds}, manualOpPause={_manualGlobalPauseByOp})");
			}
			if (wakeSleep)
				MoonoDedicatedBridge.WakeFrameSleep();
		}

		/// <summary>
		/// Guards ONI's SimMessages.NewGameFrame assertion (<c>activeRegions.Count &gt; 0</c>) and
		/// implements Dedicated Server P0-1 (A3 unclaimed-world rule, cold-boot deadlock fix,
		/// clean stacked-pause drain, and adaptive 12/64 FPS sleep/wake).
		/// </summary>
		public static void SyncAutoGlobalPauseWhenAllWorldsFrozen(WorldTimelineModel model)
		{
			if (!MultiplayerSession.IsHost || model == null)
				return;
			var cm = ClusterManager.Instance;
			var speed = SpeedControlScreen.Instance;
			if (cm == null || speed == null || cm.WorldContainers == null)
				return;

			var discovered = new List<int>(cm.WorldContainers.Count);
			bool hasFlyingRocketInterior = false;
			for (int i = 0; i < cm.WorldContainers.Count; i++)
			{
				var w = cm.WorldContainers[i];
				if (w == null || !w.IsDiscovered)
					continue;
				if (w.IsModuleInterior)
				{
					// Flying rocket interior has ParentWorldId == w.id (ClustercraftExteriorDoor.OnLaunch) or INVALID_WORLD_IDX.
					if (w.ParentWorldId == w.id || w.ParentWorldId == ClusterManager.INVALID_WORLD_IDX)
						hasFlyingRocketInterior = true;
					continue;
				}
				discovered.Add(w.id);
			}

			bool dedicated = MultiplayerSession.IsDedicatedServer;
			CollectClaimedWorldIds(model, out var claimedHomes, out var claimedSecondaries);
			int readyRemotePlayers = MultiplayerSession.ReadyRemotePlayerCount;
			if (claimedHomes.Count > 0 || claimedSecondaries.Count > 0 || readyRemotePlayers <= 0)
				_manualGlobalPauseByClient = false;

			bool allFrozen = DedicatedTimelinePolicy.IsAllFrozen(
				model,
				discovered,
				claimedHomes,
				claimedSecondaries,
				hasFlyingRocketInterior,
				dedicated,
				readyRemotePlayers);

			var cfg = DedicatedServerConfig.Current;
			var decision = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
				allFrozen: allFrozen,
				currentlyAutoGlobalPaused: _autoGlobalPauseFromAllWorlds,
				speedCurrentlyPaused: speed.IsPaused,
				hasTransientOperationalHold: MultiplayerPauseHold.HasTransientOperationalHold,
				manualGlobalPauseByOp: _manualGlobalPauseByOp,
				isDedicatedServer: dedicated,
				activeFrameRate: cfg.ActiveFrameRate,
				idleFrameRate: cfg.IdleFrameRate,
				manualGlobalPauseByClient: _manualGlobalPauseByClient);

			bool autoFlagChanged = _autoGlobalPauseFromAllWorlds != decision.NextAutoGlobalPauseFromAllWorlds;
			_autoGlobalPauseFromAllWorlds = decision.NextAutoGlobalPauseFromAllWorlds;

			if (decision.Transition == GlobalPauseTransition.EngageAutoPause)
			{
				SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
				try
				{
					using (DedicatedPauseGuard.AuthorizedScope())
						speed.Pause(false);
				}
				finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
				GameSpeedSyncer.Instance?.ApplyHostSpeed(GameSpeedSyncer.SpeedState.Paused);
				DebugConsole.Log($"[WorldTimeline] All active worlds frozen -> auto-engaged global sim pause (dedicated={dedicated}, targetFps={decision.TargetFrameRate}).");
			}
			else if (decision.Transition == GlobalPauseTransition.ReleaseAutoPauseAndDrain)
			{
				SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
				try
				{
					int guard = 0;
					while (speed.IsPaused && guard++ < DedicatedTimelinePolicy.MaxDrainUnpauseSteps)
						speed.Unpause(false);
				}
				finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }

				ApplyDedicatedFrameRate(decision.TargetFrameRate, decision.ShouldWakeFrameSleep);
				if (dedicated)
					GameSpeedSyncer.ReevaluateDedicatedSpeed(forceBroadcast: true);
				else
					GameSpeedSyncer.Instance?.ApplyHostSpeed((GameSpeedSyncer.SpeedState)speed.GetSpeed());

				DebugConsole.Log($"[WorldTimeline] At least one world resumed -> drained global pause and woke sim (dedicated={dedicated}, targetFps={decision.TargetFrameRate}).");
				return;
			}

			if (dedicated)
			{
				bool busyJoining = ONI_Together.Networking.Packets.World.SaveFileRequestPacket.IsSnapshotInProgress
					|| JoinReplayManager.HasActiveSessions
					|| (NetworkConfig.TransportServer?.HasPendingLoadingClients() ?? false);
				int effectiveTargetFps = (decision.AllFrozen && busyJoining) ? cfg.ActiveFrameRate : decision.TargetFrameRate;
				bool shouldWake = decision.ShouldWakeFrameSleep || (decision.AllFrozen && busyJoining);
				ApplyDedicatedFrameRate(effectiveTargetFps, shouldWake);
				if (autoFlagChanged && decision.AllFrozen)
				{
					WorldTimelineState.Instance?.MarkDirty();
					DebugConsole.Log($"[WorldTimeline] Cold-boot/all-frozen latch set _autoGlobalPauseFromAllWorlds=true (targetFps={effectiveTargetFps}).");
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
				DebugConsole.Log($"[WorldTimeline] Player '{who}' ({playerKey}) disconnected with no owned worlds; re-evaluating idle/speed.");
				SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
				GameSpeedSyncer.ReevaluateDedicatedSpeed();
				return true;
			}

			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var newlyPaused = state.Model.FreezePlayerOffline(owned, now, now);
			for (int i = 0; i < newlyPaused.Count; i++)
				ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnWorldFrozen(newlyPaused[i]);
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
				case "global":
					RequestWorldOp(WorldPauseOpKind.ToggleGlobalPause, -1);
					return $"requested ToggleGlobalPause globalPaused={(SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused)}";
				case "probe":
					return HandleProbeCommand(a);
				default:
					return "usage: worldpause [status|pause W|resume W|toggle W|claim W|release W|pauseall|resumeall|global|probe setup|check|rebuild]";
			}
		}

		private static string HandleProbeCommand(string[] a)
		{
			string action = a.Length > 2 ? a[2].ToLowerInvariant() : "check";
			int wid = a.Length > 3 && int.TryParse(a[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedWid) ? parsedWid : 0;

			if (action == "rebuild")
			{
				Game.Instance?.liquidConduitSystem?.ForceRebuildNetworks();
				Game.Instance?.liquidConduitSystem?.Update();
				Game.Instance?.gasConduitSystem?.ForceRebuildNetworks();
				Game.Instance?.gasConduitSystem?.Update();
				return "rebuilt liquid+gas conduit connections";
			}

			if (action == "setup")
			{
				var dupes = global::Components.LiveMinionIdentities.GetWorldItems(wid);
				if (dupes == null || dupes.Count == 0)
					return $"probe setup failed: no live dupes on w{wid}";
				var dupe = dupes[0];
				int baseCell = Grid.PosToCell(dupe.transform.GetPosition());
				int pipeCell = baseCell;
				if (!Grid.IsValidCell(pipeCell))
					return $"probe setup failed: invalid cell on w{wid}";

				// 1. Build 2-cell connected liquid pipe segment and inject 10kg @ 340K Water.
				var def = Assets.GetBuildingDef("LiquidConduit");
				if (def != null)
				{
					int c2 = Grid.CellRight(pipeCell);
					var mat = new List<Tag> { SimHashes.IgneousRock.CreateTag() };
					if (Grid.Objects[pipeCell, (int)ObjectLayer.LiquidConduit] == null)
						def.Build(pipeCell, Orientation.Neutral, null, mat, 293.15f, playsound: false, GameClock.Instance.GetTime());
					if (Grid.IsValidCell(c2) && Grid.Objects[c2, (int)ObjectLayer.LiquidConduit] == null)
						def.Build(c2, Orientation.Neutral, null, mat, 293.15f, playsound: false, GameClock.Instance.GetTime());
					var sys = Game.Instance.liquidConduitSystem;
					if (sys != null)
					{
						sys.SetConnections(UtilityConnections.Right, pipeCell, is_physical_building: false);
						if (Grid.IsValidCell(c2))
							sys.SetConnections(UtilityConnections.Left, c2, is_physical_building: false);
						sys.ForceRebuildNetworks();
						sys.Update();
					}
					Game.Instance.liquidConduitFlow?.AddElement(pipeCell, SimHashes.Water, 10f, 340f, byte.MaxValue, 0);
				}

				// 2. Equip a fresh Atmo_Suit onto dupe (lives at (0,0,0) under MinionAssignablesProxy!).
				// Call ONLY Equipment.Equip(eq) — calling eq.Assign() beforehand double-adds the OxygenBreather gas provider!
				var suitPrefab = Assets.GetPrefab("Atmo_Suit");
				bool equipped = false;
				var equipment = dupe.GetEquipment();
				if (suitPrefab != null && equipment != null)
				{
					bool alreadyWorn = false;
					if (equipment.Slots != null)
					{
						for (int s = 0; s < equipment.Slots.Count; s++)
						{
							var existing = equipment.Slots[s]?.assignable;
							if (existing != null && existing.TryGetComponent<Durability>(out var exDur) && exDur.isEquipped)
							{
								alreadyWorn = true;
								equipped = true;
								break;
							}
						}
					}
					if (!alreadyWorn)
					{
						var suitGo = Util.KInstantiate(suitPrefab, dupe.transform.GetPosition());
						suitGo.SetActive(true);
						var eq = suitGo.GetComponent<Equippable>();
						if (eq != null)
						{
							equipment.Equip(eq);
							equipped = eq.isEquipped;
						}
					}
				}

				// 3. Ensure at least one Geyser exists on wid so Save-While-Paused & unfreeze shift verify Geyser.serializedTimeShift.
				var geysers = global::Components.Geysers.GetItems(wid);
				if (geysers == null || geysers.Count == 0)
				{
					var geyserPrefab = Assets.GetPrefab("GeyserGeneric_steam") ?? Assets.GetPrefab("GeyserGeneric_hot_water");
					int gCell = Grid.CellLeft(pipeCell);
					if (geyserPrefab != null && Grid.IsValidCell(gCell))
					{
						var gGo = Util.KInstantiate(geyserPrefab, Grid.CellToPosCBC(gCell, Grid.SceneLayer.BuildingBack));
						gGo.SetActive(true);
					}
				}
				return string.Format(CultureInfo.InvariantCulture, "probe setup w{0} pipeCell={1} suitEquipped={2} {3}", wid, pipeCell, equipped, DescribeWorldProbe(wid, pipeCell));
			}

			int checkCell = a.Length > 4 && int.TryParse(a[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int pc) ? pc : -1;
			return DescribeWorldProbe(wid, checkCell);
		}

		private static string DescribeWorldProbe(int wid, int pipeCell)
		{
			float pipeMass = -1f, pipeTemp = -1f;
			if (pipeCell >= 0 && Grid.IsValidCell(pipeCell) && Game.Instance?.liquidConduitFlow != null)
			{
				var c = Game.Instance.liquidConduitFlow.GetContents(pipeCell);
				pipeMass = c.mass;
				pipeTemp = c.temperature;
			}

			int suitCount = 0;
			float suitTimeEq = -1f;
			var dupes = global::Components.LiveMinionIdentities.GetWorldItems(wid);
			if (dupes != null)
			{
				for (int i = 0; i < dupes.Count; i++)
				{
					var eq = dupes[i]?.GetEquipment();
					if (eq?.Slots == null) continue;
					for (int s = 0; s < eq.Slots.Count; s++)
					{
						var a = eq.Slots[s]?.assignable;
						if (a != null && a.TryGetComponent<Durability>(out var d) && d.isEquipped)
						{
							suitCount++;
							if (suitTimeEq < 0f) suitTimeEq = d.TimeEquipped;
						}
					}
				}
			}

			var geysers = global::Components.Geysers.GetItems(wid);
			int geyserCount = geysers != null ? geysers.Count : 0;
			float geyserShift = geyserCount > 0 && geysers[0] != null ? geysers[0].timeShift : 0f;
			float geyserSerShift = geyserCount > 0 && geysers[0] != null ? geysers[0].serializedTimeShift : 0f;

			return string.Format(
				CultureInfo.InvariantCulture,
				"w={0} pipeCell={1} pipeMass={2:F2} pipeTemp={3:F2} suitCount={4} suitTimeEq={5:F4} geyserCount={6} geyserShift={7:F2} geyserSerShift={8:F2}",
				wid, pipeCell, pipeMass, pipeTemp, suitCount, suitTimeEq, geyserCount, geyserShift, geyserSerShift);
		}
	}
}
