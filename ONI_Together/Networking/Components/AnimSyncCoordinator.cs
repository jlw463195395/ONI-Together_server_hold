using System.Collections.Generic;
using System.Diagnostics;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Animation;
using ONI_Together.Networking.Synchronization;
using ONI_Together.Patches.KleiPatches;
using ONI_Together.SharedUniverse;
using Shared.Profiling;
using Shared.Time;
using Steamworks;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	internal class AnimSyncCoordinator : MonoBehaviour
	{
		private class SyncState
		{
			public bool HasObservedState;
			public int LastActivityKey;
			public double LastSentTime;
			// perf/net M3 (B-F4): one unreliable confirmation after a change or a new viewer, then silence.
			public double ConfirmAt;
			// 0 unknown, 1 critter (its PlayAnim stream is authoritative), 2 other
			public byte Kind;
			public readonly List<ulong> VisibleTo = new List<ulong>(2);
		}

		private const int ShardCount = 5;
		// Minimum gap between activity-triggered sends per entity. Bounds bandwidth
		// when activity-key quantization (speed / operational bits) flaps at tick rate.
		private const double ActivityChangeMinInterval = 2.0;
		private const int VisibilityMargin = 2;
		private const int PendingUnreliableBackoffBytes = 32768;
		private const long QueueTimeBackoffUsec = 100000;

		private static readonly HashSet<AnimStateSyncer> TrackedSyncers = [];
		private static readonly HashSet<AnimStateSyncer> PendingAnimationChanges = [];

		public static AnimSyncCoordinator Instance { get; private set; }

		private readonly Dictionary<AnimStateSyncer, SyncState> _syncStates = [];
		private readonly Dictionary<ulong, HashSet<int>> _pendingResyncRequests = [];
		private readonly HashSet<ulong> _visibleRecipients = [];
		private double _nextTickTime;
		private int _currentShard;

		// Observability counters (reset on log flush every ~30s).
		private int _sendsActivity;
		private int _sendsEnter;
		private int _sendsConfirm;
		private int _skipsOffscreen;
		private int _skipsPlayAnim;
		private double _lastStatsLogTime;
		private const double StatsLogInterval = 30.0;

		public static void ResetOnLevelLoad()
		{
			TrackedSyncers.Clear();
			PendingAnimationChanges.Clear();
			var inst = Instance;
			if (inst != null)
			{
				inst._syncStates.Clear();
				inst._pendingResyncRequests.Clear();
				inst._visibleRecipients.Clear();
				inst._nextTickTime = 0.0;
				inst._lastStatsLogTime = 0.0;
			}
		}

		private void Awake()
		{
			using var _ = Profiler.Scope();

			Instance = this;
		}

		private void OnDestroy()
		{
			using var _ = Profiler.Scope();

			if (Instance == this)
				Instance = null;
		}

		public static void Register(AnimStateSyncer syncer)
		{
			using var _ = Profiler.Scope();

			if (syncer != null)
				TrackedSyncers.Add(syncer);
		}

		public static void Unregister(AnimStateSyncer syncer)
		{
			using var _ = Profiler.Scope();

			if (syncer != null)
			{
				TrackedSyncers.Remove(syncer);
				PendingAnimationChanges.Remove(syncer);
				Instance?._syncStates.Remove(syncer);
			}
		}

		public static void NotifyAnimationChanged(AnimStateSyncer syncer)
		{
			if (syncer != null)
				PendingAnimationChanges.Add(syncer);
		}

		private readonly List<AnimStateSyncer> _trackedScratch = new List<AnimStateSyncer>(256);
		private readonly List<AnimStateSyncer> _pendingScratch = new List<AnimStateSyncer>(64);
		private readonly List<ulong> _completedRequestersScratch = new List<ulong>(8);

		public static List<AnimStateSyncer> GetTrackedSyncers()
		{
			using var _ = Profiler.Scope();

			var syncers = new List<AnimStateSyncer>(TrackedSyncers.Count);
			foreach (var syncer in TrackedSyncers)
			{
				if (syncer != null)
					syncers.Add(syncer);
			}
			return syncers;
		}

		private void FillTrackedScratch()
		{
			_trackedScratch.Clear();
			foreach (var syncer in TrackedSyncers)
			{
				if (syncer != null)
					_trackedScratch.Add(syncer);
			}
		}

		public void QueueResyncRequest(ulong requesterId, IEnumerable<int> netIds)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;

			if (!MultiplayerSession.ConnectedPlayers.TryGetValue(requesterId, out var player) || player.Connection == null)
				return;

			if (!_pendingResyncRequests.TryGetValue(requesterId, out var requestSet))
			{
				requestSet = [];
				_pendingResyncRequests[requesterId] = requestSet;
			}

			foreach (var netId in netIds)
			{
				if (netId != 0)
					requestSet.Add(netId);
			}
		}

		private void Update()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
				return;

			if (!MultiplayerSession.HasRemotePlayers)
				return;

			double now = MonotonicClock.Seconds;
			if (now < _nextTickTime)
				return;
			_nextTickTime = now + HighTickSettings.AnimTickIntervalSeconds;
			RunTick(now);
		}

		private void LateUpdate()
		{
			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
				return;
			// perf/net M3: a host ClearQueue that no Queue of the same controller picked up this frame.
			KAnimControllerBase_Patches.FlushPendingClears();
		}

		private void RunTick(double now)
		{
			using var _ = Profiler.Scope();

			ProcessPendingRequests(now);
			ProcessPendingAnimationChanges(now);
			PlayAnimInterest.Tick(); // perf/net M3: PlayAnim snapshots for duplicants / critters coming into view

			FillTrackedScratch();
			if (_trackedScratch.Count == 0)
				return;

			bool applyBackoff = ShouldBackOffForSteamQueue();

			// Spread the full scan across five shards to avoid bursty correction traffic.
			for (int i = 0; i < _trackedScratch.Count; i++)
			{
				if (i % ShardCount != _currentShard)
					continue;

				ProcessSyncer(_trackedScratch[i], applyBackoff, now);
			}

			_currentShard = (_currentShard + 1) % ShardCount;

			MaybeLogStats(now);
		}

		private void ProcessPendingAnimationChanges(double now)
		{
			if (PendingAnimationChanges.Count == 0)
				return;

			_pendingScratch.Clear();
			foreach (var s in PendingAnimationChanges)
				_pendingScratch.Add(s);
			PendingAnimationChanges.Clear();

			for (int i = 0; i < _pendingScratch.Count; i++)
			{
				var syncer = _pendingScratch[i];
				if (syncer == null || !syncer.EnsureRegistered())
					continue;
				if (!TryCollectVisibleRecipients(syncer))
					continue;
				if (!syncer.TryBuildSnapshot(out var packet, out var activityKey))
					continue;

				UpdateObservedState(syncer, activityKey, now);
				SendSnapshotToVisibleClients(packet, syncer, now, onlyNewViewers: false);
				_syncStates[syncer].ConfirmAt = now + Shared.Perf.AnimSyncSendRules.ConfirmDelaySeconds;
				_sendsActivity++;
			}
		}

		private void ProcessPendingRequests(double now)
		{
			using var _ = Profiler.Scope();

			if (_pendingResyncRequests.Count == 0)
				return;

			_completedRequestersScratch.Clear();

			foreach (var kvp in _pendingResyncRequests)
			{
				if (!MultiplayerSession.ConnectedPlayers.TryGetValue(kvp.Key, out var player) || player.Connection == null)
				{
					_completedRequestersScratch.Add(kvp.Key);
					continue;
				}

				foreach (var netId in kvp.Value)
				{
					if (!NetworkIdentityRegistry.TryGet(netId, out var identity))
						continue;
					if (!NetworkIdentityRegistry.TryGetComponent<AnimStateSyncer>(identity, out var syncer))
						continue;
					if (!syncer.TryBuildSnapshot(out var packet, out var activityKey))
						continue;

                    PacketSender.SendToPlayer(kvp.Key, packet, PacketSendMode.Reliable);
					UpdateObservedState(syncer, activityKey, now);
					_syncStates[syncer].LastSentTime = now;
				}

				_completedRequestersScratch.Add(kvp.Key);
			}

			for (int i = 0; i < _completedRequestersScratch.Count; i++)
				_pendingResyncRequests.Remove(_completedRequestersScratch[i]);
		}

		private void ProcessSyncer(AnimStateSyncer syncer, bool applyBackoff, double now)
		{
			using var _ = Profiler.Scope();

			if (syncer == null)
				return;

			if (WorldTimelineService.HasAnyPausedWorld && WorldTimelineService.IsGameObjectPaused(syncer.gameObject))
				return;

			if (!_syncStates.TryGetValue(syncer, out var syncState))
			{
				syncState = new SyncState();
				_syncStates[syncer] = syncState;
			}

			// Cull off-screen entities BEFORE building/allocating AnimSyncPacket snapshots.
			if (!TryCollectVisibleRecipients(syncer))
			{
				syncState.VisibleTo.Clear();
				_skipsOffscreen++;
				return;
			}

			if (!syncer.TryReadState(out int netId, out int animHash, out byte animMode, out float animSpeed, out float animElapsed, out var activityKey))
				return;
			AnimSyncPacket packet = null;

			if (syncState.Kind == 0)
				syncState.Kind = AnimSyncEligibility.IsAnimatedCritter(syncer.gameObject) ? (byte)1 : (byte)2;
			bool critter = syncState.Kind == 1;
			// Critters: the reliable PlayAnim stream (and its snapshot when they come into view) is authoritative;
			// AnimSync only fills in after it has been quiet (two sources restarted the same anim twice).
			bool playAnimDriven = critter && PlayAnimInterest.PlayAnimSentWithin(netId, Shared.Perf.AnimSyncSendRules.CritterPlayAnimSilenceSeconds);

			// Activity-triggered fast path: only commit LastActivityKey when we ACTUALLY send so
			// fast transitions (e.g. plant wilt1 -> grow within ActivityChangeMinInterval) are never swallowed.
			bool activityChanged = Shared.Sync.AnimSyncThrottleRules.ShouldSendActivityChange(
				syncState.HasObservedState,
				syncState.LastActivityKey,
				activityKey,
				now,
				syncState.LastSentTime,
				ActivityChangeMinInterval);
			bool newViewers = !critter && HasNewViewers(syncState);
			bool confirmDue = syncState.ConfirmAt > 0 && now >= syncState.ConfirmAt && !applyBackoff;

			var action = Shared.Perf.AnimSyncSendRules.Decide(activityChanged, newViewers, confirmDue, playAnimDriven);
			if (action != Shared.Perf.AnimSyncSendRules.Action.None)
				packet = new AnimSyncPacket { NetId = netId, AnimHash = animHash, Mode = animMode, Speed = animSpeed, ElapsedTime = animElapsed };
			switch (action)
			{
				case Shared.Perf.AnimSyncSendRules.Action.SendAll:
					syncState.HasObservedState = true;
					syncState.LastActivityKey = activityKey;
					SendSnapshotToVisibleClients(packet, syncer, now, onlyNewViewers: false);
					syncState.ConfirmAt = now + Shared.Perf.AnimSyncSendRules.ConfirmDelaySeconds;
					_sendsActivity++;
					break;
				case Shared.Perf.AnimSyncSendRules.Action.SendNewViewers:
					SendSnapshotToVisibleClients(packet, syncer, now, onlyNewViewers: true);
					if (syncState.ConfirmAt <= 0)
						syncState.ConfirmAt = now + Shared.Perf.AnimSyncSendRules.ConfirmDelaySeconds;
					_sendsEnter++;
					break;
				case Shared.Perf.AnimSyncSendRules.Action.Confirm:
					SendSnapshotToVisibleClients(packet, syncer, now, onlyNewViewers: false);
					syncState.ConfirmAt = 0;
					NetPerf.AnimSyncUnchanged += _visibleRecipients.Count;
					_sendsConfirm++;
					break;
				default:
					if (playAnimDriven)
					{
						// Keep the key current so the first quiet change afterwards is measured against now.
						syncState.HasObservedState = true;
						syncState.LastActivityKey = activityKey;
						syncState.ConfirmAt = 0;
						_skipsPlayAnim++;
					}
					break;
			}

			syncState.VisibleTo.Clear();
			foreach (var r in _visibleRecipients)
				syncState.VisibleTo.Add(r);
		}

		private bool HasNewViewers(SyncState state)
		{
			foreach (var r in _visibleRecipients)
				if (!state.VisibleTo.Contains(r))
					return true;
			return false;
		}

		private void MaybeLogStats(double now)
		{
			using var _ = Profiler.Scope();

			if (_lastStatsLogTime == 0.0)
			{
				_lastStatsLogTime = now;
				return;
			}
			if (now - _lastStatsLogTime < StatsLogInterval)
				return;

			DebugConsole.Log($"[AnimSync] window={StatsLogInterval:F0}s sends(activity)={_sendsActivity} sends(enter)={_sendsEnter} sends(confirm)={_sendsConfirm} offscreen-skipped={_skipsOffscreen} playanim-skipped={_skipsPlayAnim} tracked={TrackedSyncers.Count}");
			_sendsActivity = 0;
			_sendsEnter = 0;
			_sendsConfirm = 0;
			_skipsOffscreen = 0;
			_skipsPlayAnim = 0;
			_lastStatsLogTime = now;
		}

		private bool UpdateObservedState(AnimStateSyncer syncer, int activityKey, double now)
		{
			using var _ = Profiler.Scope();

			if (!_syncStates.TryGetValue(syncer, out var syncState))
			{
				syncState = new SyncState();
				_syncStates[syncer] = syncState;
			}

			bool activityChanged = !syncState.HasObservedState || syncState.LastActivityKey != activityKey;
			if (activityChanged)
			{
				syncState.HasObservedState = true;
				syncState.LastActivityKey = activityKey;
			}

			return activityChanged;
		}

		private bool TryCollectVisibleRecipients(AnimStateSyncer syncer)
		{
			using var _ = Profiler.Scope();

			_visibleRecipients.Clear();
			if (WorldStateSyncer.Instance == null)
				return false;

			WorldStateSyncer.Instance.GetClientsViewingCell(syncer.GetGridCell(), _visibleRecipients, VisibilityMargin);
			return _visibleRecipients.Count > 0;
		}

		private void SendSnapshotToVisibleClients(AnimSyncPacket packet, AnimStateSyncer syncer, double now, bool onlyNewViewers)
		{
			using var _ = Profiler.Scope();

			long t0 = Stopwatch.GetTimestamp();
			_syncStates.TryGetValue(syncer, out var state);
			int sent = 0;
			foreach (var recipient in _visibleRecipients)
			{
				if (onlyNewViewers && state != null && state.VisibleTo.Contains(recipient))
					continue;
				PacketSender.SendToPlayer(recipient, packet, PacketSendMode.Unreliable);
				sent++;
			}

			if (state != null)
				state.LastSentTime = now;
			float ms = (float)((Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency);
			SyncStats.RecordSync(SyncStats.AnimSync, sent, sent * 48, ms);
			NetPerf.RecordAnimSend(syncer.gameObject, AnimSendKind.AnimSync, sent, 21);
		}

		private bool ShouldBackOffForSteamQueue()
		{
			using var _ = Profiler.Scope();

			if (!NetworkConfig.IsSteamConfig())
				return false;

			foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (player.PlayerId == MultiplayerSession.HostUserID)
					continue;
				if (player.Connection is not HSteamNetConnection connection)
					continue;

				SteamNetConnectionRealTimeStatus_t status = default;
				SteamNetConnectionRealTimeLaneStatus_t laneStatus = default;
				var result = SteamNetworkingSockets.GetConnectionRealTimeStatus(connection, ref status, 0, ref laneStatus);
				if (result != EResult.k_EResultOK)
					continue;

				// Queue pressure doubles correction intervals before unreliable traffic starts piling up.
				if (status.m_cbPendingUnreliable > PendingUnreliableBackoffBytes || (long)status.m_usecQueueTime > QueueTimeBackoffUsec)
					return true;
			}

			return false;
		}

	}
}
