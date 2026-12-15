using System.Collections;
using System.Collections.Generic;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Persisted per-planet independent pause, active timeline seconds, pending rollback timestamp shift,
	/// and secondary asteroid ownership. Lives on <c>SaveGame</c> alongside <see cref="SharedUniverseState"/>.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class WorldTimelineState : KMonoBehaviour
	{
		public static WorldTimelineState Instance { get; private set; }

		[Serialize] internal int dataVersion = WorldTimelineSaveData.CurrentVersion;
		[Serialize] internal List<int> worldIds = new List<int>();
		[Serialize] internal List<int> pauseReasons = new List<int>();
		[Serialize] internal List<double> activeSeconds = new List<double>();
		[Serialize] internal List<double> totalPausedSeconds = new List<double>();
		[Serialize] internal List<double> pausedSinceGlobalTimes = new List<double>();
		[Serialize] internal List<double> pendingTimeShiftSeconds = new List<double>();
		[Serialize] internal List<int> secondaryWorldIds = new List<int>();
		[Serialize] internal List<string> secondaryOwnerKeys = new List<string>();
		// 0: saved before per-planet day clocks (every phase system read the global clock); 1: migrated, see MigratePhaseClock.
		[Serialize] internal int phaseClockVersion;

		public WorldTimelineModel Model { get; } = new WorldTimelineModel();

		private bool _clientEnabled;
		private bool _clientConduitsSyncedOnce;
		private double _nextHeartbeat;
		private bool _dirty;
		private int _inSessionSub = -1;
		private readonly Dictionary<int, int> _lastTickCycles = new Dictionary<int, int>();

		public bool IsEnabled
		{
			get
			{
				if (WorldImmigrationState.IsClientRoleNow())
					return _clientEnabled;
				var universe = SharedUniverseState.Instance;
				return universe != null && universe.IsSharedUniverse && SharedUniverseSettings.PerWorldPause;
			}
		}

		public bool IsWorldFrozen(int worldId) => WorldTimelineService.IsWorldPaused(worldId);

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			Model.Restore(new WorldTimelineSaveData
			{
				Version = dataVersion,
				WorldIds = worldIds,
				PauseReasons = pauseReasons,
				ActiveSeconds = activeSeconds,
				TotalPausedSeconds = totalPausedSeconds,
				PausedSinceGlobalTimes = pausedSinceGlobalTimes,
				PendingTimeShiftSeconds = pendingTimeShiftSeconds,
				SecondaryWorldIds = secondaryWorldIds,
				SecondaryOwnerKeys = secondaryOwnerKeys,
			});
			DebugConsole.Log($"[WorldTimeline] Deserialized {Model.WorldCount} world entries, {Model.SecondaryClaims.Count} secondary claims.");
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			var data = Model.Capture();
			dataVersion = data.Version;
			worldIds = data.WorldIds;
			pauseReasons = data.PauseReasons;
			activeSeconds = data.ActiveSeconds;
			totalPausedSeconds = data.TotalPausedSeconds;
			pausedSinceGlobalTimes = data.PausedSinceGlobalTimes;
			pendingTimeShiftSeconds = data.PendingTimeShiftSeconds;
			secondaryWorldIds = data.SecondaryWorldIds;
			secondaryOwnerKeys = data.SecondaryOwnerKeys;
		}

		public override void OnSpawn()
		{
			base.OnSpawn();
			_clientConduitsSyncedOnce = false;
			_lastTickCycles.Clear();
			WorldTimelineService.ResetRuntimeCaches();
			WorldClockService.ResetBaselines();
			// P1-13: On clients loading a save that already has paused worlds, pre-enable freeze before first host packet arrives.
			if (WorldImmigrationState.IsClientRoleNow() && Model.HasAnyPausedWorld())
				_clientEnabled = true;
			WorldTimelineService.RebuildFastLookupFromModel(Model, IsEnabled);
			if (MultiplayerSession.InActiveSession && IsEnabled)
				WorldTimelineUi.Ensure();
			if (Game.Instance != null)
				_inSessionSub = Game.Instance.Subscribe(global::Shared.MP_HASHES.OnInSessionChanged, OnInSessionChanged);
			PerPlayerOwnership.NotifyOwnershipChanged();
			StartCoroutine(DeferredPostLoadRoutine());
		}

		private void OnInSessionChanged(object boxed)
		{
			if (!(boxed is bool active) || !active)
				return;
			try
			{
				if (MultiplayerSession.IsHost)
					EnsureDiscoveredWorldsTracked();
				WorldTimelineService.RebuildFastLookupFromModel(Model, IsEnabled);
				WorldTimelineService.SyncNativeConduitFreezeState();
				if (IsEnabled)
					WorldTimelineUi.Ensure();
				if (MultiplayerSession.IsHostInSession)
				{
					WorldTimelineService.EnsureDedicatedColdBootApplied(Model);
					WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(Model);
					BroadcastNow();
				}
				WorldTimelineUi.MarkDirty();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimeline] OnInSessionChanged sync failed: {ex.Message}");
			}
		}

		private IEnumerator DeferredPostLoadRoutine()
		{
			// Wait two frames so all WorldContainers, ConduitFlow, Geysers, Dupes, Critters, and Mod components have spawned.
			yield return null;
			yield return null;
			if (this == null || Instance != this)
				yield break;

			EnsureDiscoveredWorldsTracked();
			WorldTimelineService.RebuildFastLookupFromModel(Model, IsEnabled);

			// Apply any remaining post-rollback timestamp shifts (Geysers & RecreationTimeMonitor already shifted pre-StartSM).
			var entries = Model.GetAllEntries();
			for (int i = 0; i < entries.Count; i++)
			{
				var e = entries[i];
				if (e.PendingTimeShiftSeconds > 0.01)
				{
					double shift = e.PendingTimeShiftSeconds;
					if (Model.TryGetEntry(e.WorldId, out var liveEntry) && liveEntry != null)
						liveEntry.PendingTimeShiftSeconds = 0.0;
					// GameScheduler is never serialized in .sav; load-time ScheduleGoTo callbacks (including pre-shifted
					// Geysers) are already anchored to the live post-reload GameClock, so never shiftScheduler on rollback.
					WorldTimelineService.ApplyTimeShiftToWorld(e.WorldId, shift, shiftScheduler: false, shiftPersisted: true, isRollback: true);
					DebugConsole.Log($"[WorldTimeline] Applied post-rollback timestamp shift +{shift:F1}s to world w{e.WorldId}.");
				}
			}
			WorldTimelineService.ClearPreShiftedOnSpawn();

			// Re-apply stateless ConduitTemperatureManager freeze for any worlds loaded in paused state.
			WorldTimelineService.SyncNativeConduitFreezeState();
			if (MultiplayerSession.IsHostInSession)
			{
				WorldTimelineService.EnsureDedicatedColdBootApplied(Model);
				WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(Model);
				BroadcastNow();
			}
		}

		public override void OnCleanUp()
		{
			if (_inSessionSub >= 0 && Game.Instance != null)
			{
				Game.Instance.Unsubscribe(_inSessionSub);
				_inSessionSub = -1;
			}
			if (Instance == this)
			{
				Instance = null;
				WorldTimelineService.ResetRuntimeCaches();
				WorldClockService.Deactivate();
			}
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			if (_inSessionSub >= 0 && Game.Instance != null)
			{
				Game.Instance.Unsubscribe(_inSessionSub);
				_inSessionSub = -1;
			}
			if (Instance == this)
			{
				Instance = null;
				WorldTimelineService.ResetRuntimeCaches();
				WorldClockService.Deactivate();
			}
			base.OnForcedCleanUp();
		}

		public void MarkDirty() => _dirty = true;

		public void EnsureDiscoveredWorldsTracked()
		{
			var cm = ClusterManager.Instance;
			if (cm == null || cm.WorldContainers == null)
				return;
			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var ids = new List<int>(cm.WorldContainers.Count);
			for (int i = 0; i < cm.WorldContainers.Count; i++)
			{
				var w = cm.WorldContainers[i];
				if (w != null && !w.IsModuleInterior && w.IsDiscovered)
					ids.Add(w.id);
			}
			Model.EnsureWorlds(ids, now);
		}

		public void HostTickClock(double dt)
		{
			if (!IsEnabled || !MultiplayerSession.IsHost)
				return;
			var cm = ClusterManager.Instance;
			if (cm == null || cm.WorldContainers == null)
				return;
			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var discovered = new List<int>(cm.WorldContainers.Count);
			for (int i = 0; i < cm.WorldContainers.Count; i++)
			{
				var w = cm.WorldContainers[i];
				if (w != null && !w.IsModuleInterior && w.IsDiscovered)
					discovered.Add(w.id);
			}
			if (phaseClockVersion < 1)
				MigratePhaseClock(now);
			Model.TickActiveWorlds(dt, discovered, now);
			bool cycleChanged = false;
			for (int i = 0; i < discovered.Count; i++)
			{
				int wid = discovered[i];
				if (Model.TryGetEntry(wid, out var e) && e != null)
				{
					int cyc = e.ActiveCycle;
					if (!_lastTickCycles.TryGetValue(wid, out int prev) || prev != cyc)
					{
						_lastTickCycles[wid] = cyc;
						cycleChanged = true;
					}
				}
			}
			if (cycleChanged)
				WorldTimelineUi.MarkDirty();
		}

		/// <summary>
		/// Host, once per save: before per-planet day clocks every phase system read the global clock, so each planet
		/// keeps its cycle number and takes the global time of day; nothing jumps at the upgrade, and from here on every
		/// planet's day runs (and stops) on its own.
		/// </summary>
		private void MigratePhaseClock(double globalNow)
		{
			EnsureDiscoveredWorldsTracked();
			int moved = Model.AlignAllPhasesOnce(globalNow);
			phaseClockVersion = 1;
			WorldClockService.ResetBaselines();
			_dirty = true;
			DebugConsole.Log($"[WorldClock] Migrated {Model.WorldCount} worlds to independent cycle phase ({moved} moved to the global time of day {globalNow % WorldClockMath.SecondsPerCycle:F1}s; cycles kept).");
		}

		/// <summary>Client: run every running planet's clock locally between host snapshots (smooth clock face and schedule line).</summary>
		public void ClientTickClock(double dt)
		{
			if (MultiplayerSession.IsHost || !IsEnabled)
				return;
			Model.TickAllUnpaused(dt);
		}

		public void Update()
		{
			WorldClockService.RefreshActive();
			if (IsEnabled && MultiplayerSession.InActiveSession && !WorldTimelineUi.IsAlive)
				WorldTimelineUi.Ensure();
			if (!MultiplayerSession.IsHostInSession)
				return;
			double t = MonotonicClock.Seconds;
			if (_dirty || t >= _nextHeartbeat)
			{
				_dirty = false;
				_nextHeartbeat = t + 2.0;
				BroadcastNow();
			}
		}

		public void BroadcastNow()
		{
			if (!MultiplayerSession.IsHostInSession)
				return;
			EnsureDiscoveredWorldsTracked();
			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var snap = Model.BuildSnapshot(IsEnabled, now, WorldTimelineService.AutoGlobalPauseFromAllWorlds);
			PacketSender.SendToAllClients(new WorldTimelineStatePacket { Snapshot = snap });
		}

		public static void OnClientReady(ulong connectionId)
		{
			var state = Instance;
			if (state == null || !MultiplayerSession.IsHostInSession)
				return;

			state.EnsureDiscoveredWorldsTracked();

			// If this returning player had worlds auto-frozen while offline, convert Offline -> Player pause
			// and notify them so they can resume safely when ready.
			if (state.IsEnabled && PlayerIdentityService.TryGetPlayerKey(connectionId, out string playerKey) && !string.IsNullOrEmpty(playerKey))
			{
				var owned = WorldTimelineService.GetOwnedWorldIds(playerKey);
				var stillFrozen = state.Model.MarkPlayerReconnected(owned);
				if (stillFrozen.Count > 0)
				{
					WorldTimelineService.RebuildFastLookupFromModel(state.Model, true);
					WorldTimelineService.SyncNativeConduitFreezeState();
					state.MarkDirty();
					DebugConsole.Log($"[WorldTimeline] Reconnected player {DedicatedDiagnostics.FormatActor(connectionId, null, playerKey)} converted {stillFrozen.Count} offline-frozen world(s) [{string.Join(",", stillFrozen)}] to Player pause.");
					if (MultiplayerSession.IsDedicatedServer)
						WorldTimelineService.SendToast(connectionId, "你的星球当前处于暂停保护状态，按空格键即可恢复运行。");
				}
				WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
				ONI_Together.Networking.OxySync.Components.GameSpeedSyncer.ReevaluateDedicatedSpeed();
			}

			double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var snap = state.Model.BuildSnapshot(state.IsEnabled, now, WorldTimelineService.AutoGlobalPauseFromAllWorlds);
			PacketSender.SendToPlayer(connectionId, new WorldTimelineStatePacket { Snapshot = snap });
		}

		public void ApplyClientSnapshot(WorldTimelineSnapshot snapshot)
		{
			if (snapshot == null || MultiplayerSession.IsHost)
				return;

			bool enabledChanged = _clientEnabled != snapshot.Enabled;
			bool autoGlobalChanged = WorldTimelineService.AutoGlobalPauseFromAllWorlds != snapshot.AutoGlobalPauseFromAllWorlds;
			_clientEnabled = snapshot.Enabled;
			WorldTimelineService.AutoGlobalPauseFromAllWorlds = snapshot.AutoGlobalPauseFromAllWorlds;

			var localBefore = new Dictionary<int, (double Seconds, bool Paused)>(Model.WorldCount);
			foreach (var e in Model.LiveEntries)
				localBefore[e.WorldId] = (e.ActiveSeconds, e.IsPaused);

			var resumed = Model.ApplySnapshot(snapshot, out var flushedWhilePaused, out bool secondaryClaimsChanged, out bool pauseOrCycleChanged);
			BlendClientClocks(snapshot, localBefore);
			WorldTimelineService.RebuildFastLookupFromModel(Model, _clientEnabled);

			if (_clientEnabled && MultiplayerSession.InActiveSession)
				WorldTimelineUi.Ensure();

			if (!_clientConduitsSyncedOnce || enabledChanged || pauseOrCycleChanged || resumed.Count > 0)
			{
				_clientConduitsSyncedOnce = true;
				WorldTimelineService.SyncNativeConduitFreezeState();
			}

			if (secondaryClaimsChanged)
				PerPlayerOwnership.NotifyOwnershipChanged();

			for (int i = 0; i < flushedWhilePaused.Count; i++)
			{
				var (wid, accrued) = flushedWhilePaused[i];
				WorldTimelineService.ApplyClientFlushedPauseDebt(wid, accrued);
			}

			for (int i = 0; i < resumed.Count; i++)
			{
				var (worldId, shift) = resumed[i];
				WorldTimelineService.ApplyTimeShiftToWorld(worldId, shift);
			}

			if (enabledChanged || autoGlobalChanged)
			{
				DebugConsole.Log($"[WorldTimeline] Client timeline state changed: enabled={_clientEnabled} autoGlobalPaused={WorldTimelineService.AutoGlobalPauseFromAllWorlds} pausedWorlds=[{string.Join(",", Model.GetPausedWorldIds())}]");
			}

			if (enabledChanged || autoGlobalChanged || secondaryClaimsChanged || pauseOrCycleChanged || resumed.Count > 0)
				WorldTimelineUi.MarkDirty();
		}

		/// <summary>
		/// Client: the host's values, moved forward by the time since the host sampled them, replace the local clocks
		/// smoothly (WorldClockMath.BlendClient); big errors and pause changes snap.
		/// </summary>
		private void BlendClientClocks(WorldTimelineSnapshot snapshot, Dictionary<int, (double Seconds, bool Paused)> localBefore)
		{
			double localGlobal = GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : snapshot.HostGlobalTime;
			double sinceSample = System.Math.Max(0.0, System.Math.Min(5.0, localGlobal - snapshot.HostGlobalTime));
			foreach (var e in Model.LiveEntries)
			{
				double hostNow = e.ActiveSeconds + (e.IsPaused ? 0.0 : sinceSample);
				double blended = localBefore.TryGetValue(e.WorldId, out var local)
					? WorldClockMath.BlendClient(local.Seconds, hostNow, local.Paused != e.IsPaused)
					: hostNow;
				// A snap (migration, rollback, resume, long lag) is a new baseline, not a day of events in one frame.
				if (!localBefore.ContainsKey(e.WorldId) || System.Math.Abs(blended - local.Seconds) > 1.5)
					WorldClockService.ResetBaselines(e.WorldId);
				e.ActiveSeconds = blended;
			}
		}
	}
}
