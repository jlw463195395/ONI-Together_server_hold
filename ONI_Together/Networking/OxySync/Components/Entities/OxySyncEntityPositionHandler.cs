using System.Collections.Generic;
using KSerialization;
using ONI_Together.Networking.Components;
using ONI_Together.SharedUniverse;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    [SkipSaveFileSerialization]
    public class OxySyncEntityPositionHandler : NetworkTransform
    {
        [MyCmpGet]
        private KBatchedAnimController kbac;
        [MyCmpGet]
        private Navigator navigator;
        [MyCmpGet]
        private Facing facing;

        [SyncVar(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private bool _netFlipX;
        [SyncVar(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private bool _netFlipY;

        // Immediate (B-F6): a nav type change goes out with the position of the same tick, not with the next flush.
        [SyncVar(Hook = nameof(OnNavTypeChanged), SendMode = (int)PacketSendMode.ReliableImmediate)]
        private NavType _netNavType;

        // Resting entities repeat their position every 3 s (B-F6, was 1 s with both facings): the stop sample
        // (NetworkTransform, A-F2) already ends every move, facing and nav type go reliably when they change.
        private const double HEARTBEAT_INTERVAL = 3.0;
        // Above the heartbeat: a resting entity in view is not "stale" between two heartbeats.
        private const double STALE_THRESHOLD = HEARTBEAT_INTERVAL * 1.5;
        // A visual event is never held back longer than this, whatever the buffer estimate says.
        private const long MAX_VISUAL_DELAY_MS = 600;
        private double _lastHeartbeatTime;
        private Vector3 _lastPosition;

        private bool _isMinion;
        public EntitySyncCategory SyncCategory { get; private set; } = EntitySyncCategory.Other;

        private static readonly int FlipXHash = Shared.Helpers.DeterministicHash.Hash32(nameof(_netFlipX));
        private static readonly int FlipYHash = Shared.Helpers.DeterministicHash.Hash32(nameof(_netFlipY));

        // Client: facing, nav type and animation changes arrive on time, but the position is drawn
        // CurrentBufferMs behind the host (snapshot interpolation). Applied at once they ran ahead of the body:
        // a duplicant turned or started its walk / idle / ladder anim 150-300 ms before it moved or stopped
        // (play test 2026-11-30, "twitching" client duplicants). They now wait in this FIFO until the
        // interpolated position reaches their host time.
        private struct PendingVisual
        {
            public long Due;
            public bool Timed;
            public System.Action Apply;
        }
        private readonly Queue<PendingVisual> _pendingVisuals = new Queue<PendingVisual>();
        private long _lastVisualDue;
        private long _applyingTimestamp;
        private bool _shownFlipX;
        private bool _shownFlipY;

        public bool HasPendingVisuals => _pendingVisuals.Count > 0;

        protected override int MotionCategory => (int)SyncCategory;

        private bool _countedInStats;
        private long _viewCheckMs = long.MinValue;
        private bool _inLocalView;

        /// <summary>Client: in the local camera rect on the active world, rechecked every 250 ms (MotionStats only).</summary>
        protected override bool IsInLocalView
        {
            get
            {
                long now = LocalTimeMs;
                if (now - _viewCheckMs < 250) return _inLocalView;
                _viewCheckMs = now;
                _inLocalView = false;
                if (!WorldStateSyncer.TryGetLocalViewport(out var viewport, 0)) return false;
                int cell = Grid.PosToCell(transform.position);
                if (!Grid.IsValidCell(cell) || ClusterManager.Instance == null || Grid.WorldIdx[cell] != ClusterManager.Instance.activeWorldId)
                    return false;
                _inLocalView = WorldStateSyncer.IsCellInRect(cell, viewport, 0);
                return _inLocalView;
            }
        }

        public override void OnSpawn()
        {
            _isMinion = TryGetComponent<MinionIdentity>(out _);
            if (_isMinion)
            {
                SyncCategory = EntitySyncCategory.Duplicant;
                InterestGroup = -1; // Always broadcast duplicant transforms so chunk-edge dropouts never trigger 0.5s resync teleports
            }
            else if (GetComponent<CreatureBrain>() != null || GetComponent<RemoteWorker>() != null || gameObject.HasTag(GameTags.Creature))
            {
                SyncCategory = EntitySyncCategory.Critter;
            }
            else if (GetComponent<Pickupable>() != null)
            {
                SyncCategory = EntitySyncCategory.Pickupable;
            }
            else
            {
                SyncCategory = EntitySyncCategory.Other;
            }

            base.OnSpawn();
            syncRotation = false;
            syncScale = false;
            useSnapshotInterpolation = true;
            updateMethod = UpdateMethod.LateUpdate;
            if (_isMinion)
            {
                SyncInterval = EntitySyncRatePolicy.DuplicantViewportInterval64Hz; // 64 Hz viewport cadence (tiered down off-viewport/off-world)
                InterestGroup = -1;
            }
            else if (SyncCategory == EntitySyncCategory.Critter || SyncCategory == EntitySyncCategory.Pickupable)
            {
                SyncInterval = EntitySyncRatePolicy.CritterViewportInterval32Hz; // 32 Hz viewport cadence
            }
            double now = MonotonicClock.Seconds;
            _lastHeartbeatTime = now;
            _lastAcceptedSnapshotTime = now;
            _lastPosition = transform.position;
            _shownFlipX = _netFlipX;
            _shownFlipY = _netFlipY;
            if (!isServer)
            {
                _countedInStats = true;
                MotionStats.Entities[(int)SyncCategory]++;
            }
        }

        public override void OnCleanUp()
        {
            if (_countedInStats)
            {
                _countedInStats = false;
                MotionStats.Entities[(int)SyncCategory]--;
            }
            EntitySyncCounters.VisualsDropped += _pendingVisuals.Count;
            _pendingVisuals.Clear();
            base.OnCleanUp();
        }

        [Server]
        protected override void ServerUpdate()
        {
            base.ServerUpdate();

            if (facing != null)
            {
                _netFlipX = facing.GetFacing();
                if (kbac != null)
                    _netFlipY = kbac.FlipY;
            }
            else if (kbac != null)
            {
                _netFlipX = kbac.FlipX;
                _netFlipY = kbac.FlipY;
            }

            if (navigator != null && navigator.CurrentNavType != NavType.NumNavTypes)
                _netNavType = navigator.CurrentNavType;

            Vector3 currentPos = transform.position;
            double now = MonotonicClock.Seconds;
            if (Vector3.Distance(currentPos, _lastPosition) >= 0.01f)
            {
                _lastHeartbeatTime = now;
                _lastPosition = currentPos;
            }
            else if (SyncCategory != EntitySyncCategory.Pickupable
                && (!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsGameObjectPaused(gameObject))
                && now - _lastHeartbeatTime >= HEARTBEAT_INTERVAL)
            {
                MarkSyncVarAsDirty(NetPositionHash);
                _lastHeartbeatTime = now;
                MotionStats.HeartbeatsSent++;
            }
        }

        /// <summary>
        /// Host, OxySyncManager pass 1: the timestamp for a transform behaviour's packets this tick, the UTC time its
        /// position was sampled (last LateUpdate) rather than the tick (A-F5). Falls back to the tick for anything else
        /// or a sample that is missing, newer than the tick, or older than 1 s.
        /// </summary>
        internal static long PositionSampleTimestamp(ONI_Together.Networking.OxySync.ISyncBehaviour behaviour, long tickTimestamp)
        {
            if (behaviour is ONI_Together.Networking.OxySync.NativeSyncBehaviour native && native.Native is NetworkTransform transform)
            {
                long sampled = transform.SampleTimestampUtcMs;
                if (sampled > 0 && sampled <= tickTimestamp && tickTimestamp - sampled <= 1000)
                    return sampled;
            }
            return tickTimestamp;
        }

        public override void ApplySyncVar(int fieldHash, object value, long timestamp)
        {
            Vector3 prevNetPos = _netPosition;
            _applyingTimestamp = timestamp;
            try
            {
                base.ApplySyncVar(fieldHash, value, timestamp);
            }
            finally
            {
                _applyingTimestamp = 0;
            }

            if (fieldHash == NetPositionHash && !isServer)
            {
                _lastAnyPositionSample = MonotonicClock.Seconds;
                if (!_isMinion)
                {
                    float movedSqr = (_netPosition - prevNetPos).sqrMagnitude;
                    EnsureClientCritterVisible(_netPosition, movedSqr);
                }
            }

            if (fieldHash == FlipXHash || fieldHash == FlipYHash)
            {
                bool flipX = _netFlipX, flipY = _netFlipY;
                DeferVisual(timestamp, () => ShowFlip(flipX, flipY));
            }
        }

        /// <summary>
        /// Client: run <paramref name="apply"/> when the interpolated position reaches the host time
        /// <paramref name="hostTimestamp"/> (UTC ms; 0 = no stamp: right after the events already waiting).
        /// Events keep their arrival order. Runs at once when nothing is waiting and no delay applies.
        /// </summary>
        public void DeferVisual(long hostTimestamp, System.Action apply)
        {
            if (apply == null) return;
            if (!ONI_Together.Networking.Synchronization.FeatureFlags.AnimEventQueue)
            {
                // Switch off (synccfg animqueue=0): the behaviour before play test 1, every event at once, in order.
                FlushVisuals(all: true);
                _lastVisualDue = 0;
                apply();
                return;
            }
            long now = LocalTimeMs;
            long due = now;
            bool timed = isActiveAndEnabled && TryGetPlaybackDue(hostTimestamp, out due);
            if (!timed)
                due = now;
            if (due < _lastVisualDue) due = _lastVisualDue;
            if (due > now + MAX_VISUAL_DELAY_MS) due = now + MAX_VISUAL_DELAY_MS;

            if (due <= now && _pendingVisuals.Count == 0)
            {
                if (timed) MotionStats.RecordSkew(now - due + EstimateBodyLagMs());
                apply();
                return;
            }

            _lastVisualDue = due;
            _pendingVisuals.Enqueue(new PendingVisual { Due = due, Timed = timed, Apply = apply });
            EntitySyncCounters.VisualsDeferred++;
        }

        private void FlushVisuals(bool all)
        {
            if (_pendingVisuals.Count == 0) return;
            long now = LocalTimeMs;
            while (_pendingVisuals.Count > 0 && (all || _pendingVisuals.Peek().Due <= now))
            {
                var visual = _pendingVisuals.Dequeue();
                EntitySyncCounters.VisualsApplied++;
                if (visual.Timed && !all) MotionStats.RecordSkew(now - visual.Due + EstimateBodyLagMs());
                try
                {
                    visual.Apply();
                }
                catch (System.Exception ex)
                {
                    ONI_Together.DebugTools.DebugConsole.LogWarning($"[OxySyncEntityPositionHandler] deferred visual failed on {name}: {ex.Message}");
                }
            }
        }

        private void ShowFlip(bool flipX, bool flipY)
        {
            _shownFlipX = flipX;
            _shownFlipY = flipY;
        }

        internal static bool IsLivingCritter(GameObject go)
        {
            return go != null
                && !go.IsNullOrDestroyed()
                && go.GetComponent<MinionIdentity>() == null
                && (go.TryGetComponent<CreatureBrain>(out _)
                    || go.TryGetComponent<Baggable>(out _)
                    || go.HasTag(GameTags.Creature));
        }

        internal static void RestoreLivingCritterVisual(GameObject go, Vector3? worldPos = null, bool freeWrangled = false)
        {
            if (!IsLivingCritter(go))
                return;

            if (!go.activeSelf)
                go.SetActive(true);

            if (worldPos.HasValue)
            {
                go.transform.SetPosition(worldPos.Value);
                if (go.TryGetComponent<OxySyncEntityPositionHandler>(out var handler))
                    handler.NoteAuthoritativeWrite();
            }

            if (go.TryGetComponent<Baggable>(out var baggable) && baggable != null)
            {
                if (freeWrangled && (baggable.wrangled || go.HasTag(GameTags.Creatures.Bagged)))
                    baggable.Free();
                baggable.SetVisible(true);
            }

            if (go.TryGetComponent<KAnimControllerBase>(out var animCtrl) && animCtrl != null)
            {
                if (!animCtrl.enabled)
                    animCtrl.enabled = true;
                if (freeWrangled && animCtrl is KBatchedAnimController batched)
                    batched.SetSceneLayer(Grid.SceneLayer.Creatures);
            }

            if (go.TryGetComponent<KSelectable>(out var selectable) && selectable != null && !selectable.enabled)
                selectable.enabled = true;

            if (go.TryGetComponent<KCollider2D>(out var collider) && collider != null)
                collider.MarkDirty(force: true);
        }

        internal void SnapToAuthoritativePosition(Vector3 position)
        {
            _netPosition = position;
            ResetSnapshots(position, _netRotation, _netScale);
            transform.SetPosition(position);
            NoteAuthoritativeWrite();
            _lastAcceptedSnapshotTime = MonotonicClock.Seconds;
        }

        private void EnsureClientCritterVisible(Vector3 authoritativePos, float movedDistSqr)
        {
            if (isServer || _isMinion)
                return;

            bool isCritter = IsLivingCritter(gameObject);
            if (!isCritter)
                return;

            bool animEnabled = kbac == null || kbac.enabled;
            bool selectableEnabled = !TryGetComponent<KSelectable>(out var selectable) || selectable == null || selectable.enabled;
            bool needsRestore = CritterVisibilityRules.NeedsClientCritterVisibilityRestore(
                isServer,
                _isMinion,
                isCritter,
                gameObject.activeSelf,
                animEnabled,
                selectableEnabled);

            bool hasBaggable = TryGetComponent<Baggable>(out var baggable) && baggable != null;
            bool shouldFree = hasBaggable && CritterVisibilityRules.ShouldAutoFreeWrangledCritter(
                baggable.wrangled || gameObject.HasTag(GameTags.Creatures.Bagged),
                movedDistSqr);

            if (!needsRestore && !shouldFree)
                return;

            bool wasInactive = !gameObject.activeSelf;
            RestoreLivingCritterVisual(gameObject, authoritativePos, freeWrangled: shouldFree || needsRestore);
            if (wasInactive)
                ResetSnapshots(authoritativePos, _netRotation, _netScale);
        }

        protected override void OnNetPositionChanged(Vector3 previousPosition, Vector3 newPosition)
        {
            // Safety net: if a living critter was hidden while carried or stored in a trap/container
            // (including activeSelf==true with disabled KAnimControllerBase/KSelectable) and the host
            // resumes broadcasting its position, restore its full visibility on the client.
            EnsureClientCritterVisible(newPosition, (newPosition - previousPosition).sqrMagnitude);
        }

        [Client]
        protected override void ClientUpdate()
        {
            base.ClientUpdate();
            FlushVisuals(all: false);

            if (facing != null && facing.GetFacing() != _shownFlipX)
            {
                facing.SetFacing(_shownFlipX);
            }
            if (kbac != null)
            {
                if (kbac.FlipX != _shownFlipX)
                    kbac.FlipX = _shownFlipX;
                if (kbac.FlipY != _shownFlipY)
                    kbac.FlipY = _shownFlipY;
            }
        }

        /// <summary>Client: when any position sample last arrived (MonotonicClock seconds), for the host-hitch test.</summary>
        private static double _lastAnyPositionSample;
        /// <summary>No position sample of any entity for this long: the host is stalled (a save, a GC), not this entity lost.</summary>
        private const double HOST_STALL_SECONDS = 1.0;

        protected override bool ShouldRequestPosition()
        {
            // A-F7: while the host stands still (QuickCheckpoint save, GC) every entity goes quiet at once; asking for
            // all of them only queued a burst of replies that then yanked every visible duplicant to the host's position.
            if (MonotonicClock.Seconds - _lastAnyPositionSample > HOST_STALL_SECONDS)
                return false;
            // Skip non-minion global interest groups; duplicants intentionally use InterestGroup == -1
            // so chunk-edge dropouts never trigger teleports, and still benefit from stale-position resyncs.
            if (InterestGroup == -1 && !_isMinion)
                return false;
            // Stationary pickupables and entities on frozen worlds intentionally suppress periodic host
            // heartbeats to save bandwidth; do not spam resync RPCs for them.
            if (SyncCategory == EntitySyncCategory.Pickupable)
                return false;
            if (WorldTimelineService.HasAnyPausedWorld && WorldTimelineService.IsGameObjectPaused(gameObject))
                return false;
            if (MonotonicClock.Seconds - _lastAcceptedSnapshotTime <= STALE_THRESHOLD)
                return false;
            if (!WorldStateSyncer.TryGetLocalViewport(out var viewport, 0))
                return false;

            // Only where the host streams to us: it subscribes this client to the chunks its camera rect overlaps, on the
            // world it looks at (PlayerCursorPacket.UpdateChunkSubscriptions; broadcast duplicants also by viewed world,
            // DupeWorldInterest). The old rule asked up to two chunks beyond the view, where no update ever arrives, so
            // every critter there was re-requested every 2 s (play test 1: ~7 requests/s up, ~8 replies/s down).
            int cell = Grid.PosToCell(transform.position);
            if (!Grid.IsValidCell(cell) || ClusterManager.Instance == null || Grid.WorldIdx[cell] != ClusterManager.Instance.activeWorldId)
                return false;
            Grid.CellToXY(cell, out int x, out int y);
            return Shared.OxySync.InterestGroupIds.ChunkOverlapsRect(x, y, viewport.xMin, viewport.yMin, viewport.xMax + 1, viewport.yMax + 1, WorldChunkHelper.ChunkSize);
        }

        protected override void OnServerPositionRequest(ulong requesterId)
        {
            bool flipX = facing != null ? facing.GetFacing() : (kbac != null && kbac.FlipX);
            bool flipY = kbac != null && kbac.FlipY;
            NavType navType = navigator != null && navigator.CurrentNavType != NavType.NumNavTypes ? navigator.CurrentNavType : NavType.Floor;
            EntitySyncCounters.ResyncServed++;
            CallTargetRpc(requesterId, nameof(TargetRpcReceiveFullState), transform.position, flipX, flipY, navType);
        }

        [TargetRpc]
        private void TargetRpcReceiveFullState(Vector3 position, bool flipX, bool flipY, NavType navType)
        {
            EntitySyncCounters.ResyncApplied++;
            MotionStats.Resyncs[(int)SyncCategory]++;
            _unansweredRequests = 0;

            // A-F7: the reply is the host's current state, taken as the newest sample. The buffer restarts there and the
            // drawn body glides over (NetworkTransform's decaying error) instead of being set there; events still held back
            // play at their time, and the reply's facing and nav type queue up behind them (they are newer).
            Vector3 prevPos = _netPosition;
            _netPosition = position;
            _netFlipX = flipX;
            _netFlipY = flipY;
            _netNavType = navType;
            ResetSnapshots(position, _netRotation, _netScale);

            EnsureClientCritterVisible(position, (position - prevPos).sqrMagnitude);

            var nav = navigator;
            DeferVisual(0, () =>
            {
                ShowFlip(flipX, flipY);
                if (nav != null)
                    nav.SetCurrentNavType(navType);
            });

            double now = MonotonicClock.Seconds;
            _lastAcceptedSnapshotTime = now;
            _lastRequestTime = now;
        }

        private void OnNavTypeChanged(NavType old, NavType current)
        {
            if (navigator == null) return;
            var nav = navigator;
            DeferVisual(_applyingTimestamp, () =>
            {
                if (nav != null)
                    nav.SetCurrentNavType(current);
            });
        }
    }
}
