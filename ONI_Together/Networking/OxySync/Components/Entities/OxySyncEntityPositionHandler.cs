using System.Collections.Generic;
using KSerialization;
using ONI_Together.Networking.Components;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Sync;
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

        [SyncVar(SendMode = (int)PacketSendMode.Reliable)]
        private bool _netFlipX;
        [SyncVar(SendMode = (int)PacketSendMode.Reliable)]
        private bool _netFlipY;

        [SyncVar(Hook = nameof(OnNavTypeChanged), SendMode = (int)PacketSendMode.Reliable)]
        private NavType _netNavType;

        private const int VIEWPORT_MARGIN = 2;
        private const float STALE_THRESHOLD = 2f;
        private const float HEARTBEAT_INTERVAL = 1f;
        // A visual event is never held back longer than this, whatever the buffer estimate says.
        private const long MAX_VISUAL_DELAY_MS = 600;
        private float _lastSyncReceivedTime;
        private float _lastHeartbeatTime;
        private Vector3 _lastPosition;

        private bool _isMinion;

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
            public System.Action Apply;
        }
        private readonly Queue<PendingVisual> _pendingVisuals = new Queue<PendingVisual>();
        private long _lastVisualDue;
        private long _applyingTimestamp;
        private bool _shownFlipX;
        private bool _shownFlipY;

        public bool HasPendingVisuals => _pendingVisuals.Count > 0;

        public override void OnSpawn()
        {
            _isMinion = TryGetComponent<MinionIdentity>(out _);
            if (_isMinion)
                InterestGroup = -1; // Always broadcast duplicant transforms so chunk-edge dropouts never trigger 0.5s resync teleports
            base.OnSpawn();
            syncRotation = false;
            syncScale = false;
            useSnapshotInterpolation = true;
            updateMethod = UpdateMethod.LateUpdate;
            if (_isMinion)
            {
                SyncInterval = 0.033f; // 30 Hz for duplicants
                InterestGroup = -1;
            }
            _lastHeartbeatTime = Time.unscaledTime;
            _lastSyncReceivedTime = Time.unscaledTime;
            _lastPosition = transform.position;
            _shownFlipX = _netFlipX;
            _shownFlipY = _netFlipY;
        }

        public override void OnCleanUp()
        {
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
            if (Vector3.Distance(currentPos, _lastPosition) >= 0.01f)
            {
                _lastHeartbeatTime = Time.unscaledTime;
                _lastPosition = currentPos;
            }
            else if (Time.unscaledTime - _lastHeartbeatTime >= HEARTBEAT_INTERVAL)
            {
                //MarkAllDirty();
                MarkSyncVarAsDirty(NetPositionHash);
                _lastHeartbeatTime = Time.unscaledTime;
            }
        }

        public override void ApplySyncVar(int fieldHash, object value, long timestamp)
        {
            _applyingTimestamp = timestamp;
            try
            {
                base.ApplySyncVar(fieldHash, value, timestamp);
            }
            finally
            {
                _applyingTimestamp = 0;
            }
            _lastSyncReceivedTime = Time.unscaledTime;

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
            if (!isActiveAndEnabled || !TryGetPlaybackDue(hostTimestamp, out long due))
                due = now;
            if (due < _lastVisualDue) due = _lastVisualDue;
            if (due > now + MAX_VISUAL_DELAY_MS) due = now + MAX_VISUAL_DELAY_MS;

            if (due <= now && _pendingVisuals.Count == 0)
            {
                apply();
                return;
            }

            _lastVisualDue = due;
            _pendingVisuals.Enqueue(new PendingVisual { Due = due, Apply = apply });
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

        protected override bool ShouldRequestPosition()
        {
            if (Time.unscaledTime - _lastSyncReceivedTime <= STALE_THRESHOLD)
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
            bool flipX = kbac != null && kbac.FlipX;
            bool flipY = kbac != null && kbac.FlipY;
            NavType navType = navigator != null && navigator.CurrentNavType != NavType.NumNavTypes ? navigator.CurrentNavType : NavType.Floor;
            EntitySyncCounters.ResyncServed++;
            CallTargetRpc(requesterId, nameof(TargetRpcReceiveFullState), transform.position, flipX, flipY, navType);
        }

        [TargetRpc]
        private void TargetRpcReceiveFullState(Vector3 position, bool flipX, bool flipY, NavType navType)
        {
            EntitySyncCounters.ResyncApplied++;
            _unansweredRequests = 0;
            // The reply is the host's current state: whatever was still held back is older.
            FlushVisuals(all: true);
            _lastVisualDue = 0;

            // Keep cached sync fields and snapshot buffer in sync so ClientUpdate
            // does not snap the entity right back to the stale pre-resync position.
            _netPosition = position;
            _netFlipX = flipX;
            _netFlipY = flipY;
            _netNavType = navType;
            ShowFlip(flipX, flipY);
            ResetSnapshots(position, _netRotation, _netScale);

            transform.SetPosition(position);
            if (facing != null)
            {
                facing.SetFacing(flipX);
            }
            if (kbac != null)
            {
                kbac.FlipX = flipX;
                kbac.FlipY = flipY;
            }

            if (navigator != null)
                navigator.SetCurrentNavType(navType);

            _lastSyncReceivedTime = Time.unscaledTime;
            _lastRequestTime = Time.unscaledTime;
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
