using System;
using System.Collections.Generic;
using ONI_Together.Networking;
using Shared.Helpers;
using Shared.OxySync.Attributes;
using Shared.Time;
using UnityEngine;

namespace Shared.OxySync
{
    public class NetworkTransform : NetworkBehaviour
    {
        [SyncVar(Epsilon = 0.01f, Hook = nameof(OnNetPositionChanged), SendMode = (int)(PacketSendMode.Unreliable | PacketSendMode.Immediate))]
        protected Vector3 _netPosition;

        [SyncVar(Epsilon = 0.01f, SendMode = (int) PacketSendMode.Unreliable)]
        protected Quaternion _netRotation;

        [SyncVar(Epsilon = 0.01f, SendMode = (int) PacketSendMode.Unreliable)]
        protected Vector3 _netScale;

        public bool syncPosition = true;
        public bool syncRotation = false;
        public bool syncScale = false;

        public bool interpolatePosition = true;
        public bool interpolateRotation = true;
        public bool interpolateScale = true;

        public enum CoordinateSpace { Local, World }
        public enum UpdateMethod { Update, FixedUpdate, LateUpdate }

        public Transform target;

        public CoordinateSpace coordinateSpace = CoordinateSpace.World;
        public UpdateMethod updateMethod = UpdateMethod.LateUpdate;

        public float snapThreshold = 4.0f;
        /// <summary>Consecutive snapshots farther apart than this (cells) are a teleport: not interpolated across the map.</summary>
        public const float TeleportDistance = 12f;
        /// <summary>
        /// Switch (FeatureFlags.TeleportCut, set by the mod): a teleport is a cut in the buffer, shown at its buffered time.
        /// Off = the behaviour before the rocket branches (interpolated like any other move).
        /// </summary>
        public static bool TeleportCutEnabled = true;
        public float lerpSpeed = 20f;

        public bool useSnapshotInterpolation;
        public double bufferTimeMultiplier = 2.5;

        private struct SnapshotEntry
        {
            public long timestamp;
            public Vector3 position;
            public Quaternion rotation;
            public Vector3 scale;
            /// <summary>A teleport: the entity jumps here at this sample's time instead of moving from the previous one.</summary>
            public bool cut;
        }

        private List<SnapshotEntry> _snapshots;
        private Vector3 _interpolatedPosition;
        private Quaternion _interpolatedRotation;
        private Vector3 _interpolatedScale;
        private bool _hasClockOffset;
        private double _clockOffsetMs;
        private double _jitterEstimateMs;
        private long _lastHostTimestamp;

        // When the last position snapshot was actually accepted into the buffer (MonotonicClock.Seconds).
        // Staleness/resync requests must be based on this, not on "a packet arrived".
        protected double _lastAcceptedSnapshotTime;

        private const long REANCHOR_TOLERANCE_MS = 250L;
        private const double SNAPSHOT_STALE_SECONDS = 0.25;
        
        public int NetPositionHash { get; private set; }
        public int NetRotationHash { get; private set; }
        public int NetScaleHash { get; private set; }

        protected double _lastRequestTime;
        /// <summary>Position requests sent since the last update from the host (ResyncBackoff).</summary>
        protected int _unansweredRequests;
        private const float POSITION_EPSILON_SQR = 1e-8f;

        /// <summary>
        /// Decoupled RTT provider (returns current client RTT in milliseconds), wired by the mod at startup
        /// so <c>Shared</c> stays free of transport dependencies.
        /// </summary>
        public static Func<int>? GetCurrentRttMs;

        // --- motion stats (client, Shared.Sync.MotionStats): per event, no allocation ---
        /// <summary>Index into MotionStats arrays (EntitySyncCategory).</summary>
        protected virtual int MotionCategory => (int)Shared.Sync.EntitySyncCategory.Other;
        /// <summary>Whether the entity is in the local camera view (only in-view entities feed the smoothness stats).</summary>
        protected virtual bool IsInLocalView => true;
        private bool _prevSampleMoved;
        private long _lastMovingHostTs;
        private bool _eventOpen, _eventExtrapolated, _eventHeld;
        private long _eventStartMs, _eventSampleTs = long.MinValue;
        private double _eventOvershoot;
        private Vector3 _eventRestPos;
        private bool _hasWritten;
        private int _lastWriteFrame;
        private Vector3 _lastWrittenPos;
        private long _lastMoveMs;
        private Vector3 _prevInterpolated;
        private long _lastBufferMs = -1;
        private const float MOVED_SQR = 1e-6f;
        private const float LOCAL_WRITE_SQR = 1e-4f;

        public override void OnSpawn()
        {
            base.OnSpawn();
            if (target == null) target = transform;
            _netPosition = target.position;
            _netRotation = target.rotation;
            _netScale = target.localScale;
            SyncInterval = 0.05f;
            _snapshots = new List<SnapshotEntry>(16);
            NetPositionHash = DeterministicHash.Hash32(nameof(_netPosition));
            NetRotationHash = DeterministicHash.Hash32(nameof(_netRotation));
            NetScaleHash = DeterministicHash.Hash32(nameof(_netScale));
            _lastAcceptedSnapshotTime = MonotonicClock.Seconds;
        }

        public override void ApplySyncVar(int fieldHash, object value, long timestamp)
        {
            bool isTransformField = fieldHash == NetPositionHash || fieldHash == NetRotationHash || fieldHash == NetScaleHash;
            if (isTransformField && useSnapshotInterpolation && timestamp != 0
                && timestamp < _lastHostTimestamp && _lastHostTimestamp - timestamp < REANCHOR_TOLERANCE_MS)
            {
                // Reject < 250ms out-of-order UDP transform jitter BEFORE base.ApplySyncVar mutates
                // _netPosition/_netRotation/_netScale so RecoverStaleSnapshotBuffer cannot later snap
                // the entity backwards to an older packet.
                Shared.Sync.EntitySyncCounters.OutOfOrderDrops++;
                return;
            }

            base.ApplySyncVar(fieldHash, value, timestamp);

            if (!useSnapshotInterpolation || timestamp == 0)
            {
                if (isTransformField)
                {
                    _lastAcceptedSnapshotTime = MonotonicClock.Seconds;
                    _unansweredRequests = 0;
                }
                return;
            }

            if (isTransformField)
            {
                if (AddSnapshot(timestamp, fieldHash == NetPositionHash))
                {
                    _lastAcceptedSnapshotTime = MonotonicClock.Seconds;
                    _unansweredRequests = 0;
                }
            }
        }

        private static long GetLocalTimeMs() => MonotonicClock.Milliseconds;

        /// <summary>The local clock the interpolation runs on (Stopwatch, ms).</summary>
        public static long LocalTimeMs => GetLocalTimeMs();

        /// <summary>How far behind the newest sample the entity is drawn: RTT/jitter-adaptive buffer.</summary>
        public long CurrentBufferMs
        {
            get
            {
                int rttMs = GetCurrentRttMs?.Invoke() ?? 0;
                return Shared.Sync.AdaptiveInterpolationBuffer.ComputeBufferMs(
                    SyncInterval,
                    (float)_jitterEstimateMs,
                    rttMs,
                    Shared.Sync.AdaptiveInterpolationBuffer.AdaptiveEnabled);
            }
        }

        /// <summary>
        /// Local time (LocalTimeMs) at which an event the host stamped at <paramref name="hostTimestamp"/> (UTC ms, the
        /// clock of SyncVar and PlayAnimPacket timestamps) lines up with the interpolated position: the host-to-local
        /// offset of this entity plus the current buffer. False while no position sample has set the offset yet.
        /// </summary>
        public bool TryGetPlaybackDue(long hostTimestamp, out long dueLocalMs)
        {
            dueLocalMs = 0;
            if (!useSnapshotInterpolation || !_hasClockOffset || hostTimestamp == 0)
                return false;
            dueLocalMs = hostTimestamp + (long)_clockOffsetMs + CurrentBufferMs;
            return true;
        }

        /// <summary>
        /// Called on a client after <see cref="_netPosition"/> has been written for a received
        /// packet, before the value is appended to the interpolation buffer.
        /// </summary>
        protected virtual void OnNetPositionChanged(Vector3 previousPosition, Vector3 newPosition)
        {
        }

        protected void ResetSnapshots(Vector3 position, Quaternion rotation, Vector3 scale)
        {
            _snapshots?.Clear();
            _interpolatedPosition = position;
            _interpolatedRotation = rotation;
            _interpolatedScale = scale;
            _lastHostTimestamp = 0;

            // Playback uses the local Stopwatch while snapshots are stamped with the
            // host's wall clock. A resync / re-anchor has to rebuild that mapping.
            _hasClockOffset = false;
            _clockOffsetMs = 0.0;
            _jitterEstimateMs = 0.0;
        }

        private bool AddSnapshot(long hostTimestamp, bool isPosition)
        {
            // hostTimestamp is DateTimeOffset.UtcNow on the host - a wall clock, not a
            // monotonic clock. A backwards step >= REANCHOR_TOLERANCE_MS must re-anchor on
            // this packet; rejecting forever would freeze the entity until the clock caught up.
            if (hostTimestamp < _lastHostTimestamp)
            {
                if (_lastHostTimestamp - hostTimestamp < REANCHOR_TOLERANCE_MS)
                {
                    Shared.Sync.EntitySyncCounters.OutOfOrderDrops++;
                    return false;
                }

                Shared.Sync.EntitySyncCounters.ClockResets++;
                ResetSnapshots(_netPosition, _netRotation, _netScale);
            }

            // A jump (rocket doors and other NavTeleporters, a rocket interior world) is not interpolated across the map.
            // It is a cut in the buffer rather than a reset: the entity keeps walking to the door and jumps when the
            // playback time reaches the jump, which is also when the anim / facing / nav-type events of the jump play
            // (OxySyncEntityPositionHandler.DeferVisual queues them on the same buffered clock). Resetting the buffer
            // showed the entity at the destination one buffer (150-280 ms) before its door anims.
            bool cut = TeleportCutEnabled && _snapshots.Count > 0
                && (_netPosition - _snapshots[_snapshots.Count - 1].position).sqrMagnitude > TeleportDistance * TeleportDistance;
            if (cut)
            {
                Shared.Sync.EntitySyncCounters.Teleports++;
                Shared.Sync.MotionStats.Teleports[MotionCategory]++;
            }

            long localNow = GetLocalTimeMs();
            if (isPosition)
                RecordSampleStats(hostTimestamp, localNow);
            double measuredOffset = localNow - hostTimestamp;
            if (!_hasClockOffset || Math.Abs(measuredOffset - _clockOffsetMs) > 1000.0)
            {
                if (_hasClockOffset)
                    Shared.Sync.EntitySyncCounters.ClockResets++;
                _clockOffsetMs = measuredOffset;
                _jitterEstimateMs = 0.0;
                _hasClockOffset = true;
            }
            else
            {
                // Minimum-envelope clock tracking: fast drop when a packet arrives with lower RTT,
                // very slow upward drift so Steam P2P latency spikes never shift the playback clock.
                double delta = measuredOffset - _clockOffsetMs;
                if (delta < 0.0)
                {
                    _clockOffsetMs += delta * 0.25;
                }
                else
                {
                    _clockOffsetMs += delta * 0.002;
                    // Track positive arrival jitter to adaptively expand the interpolation buffer.
                    _jitterEstimateMs = Math.Min(130.0, _jitterEstimateMs + (delta - _jitterEstimateMs) * 0.15);
                }
                _jitterEstimateMs *= 0.995;
            }

            Shared.Sync.EntitySyncCounters.LastClockOffsetMs = _clockOffsetMs;
            Shared.Sync.EntitySyncCounters.HasClockOffset = true;

            if (isPosition)
            {
                // Position age without the hosts' wall-clock skew: the offset estimate is the minimum envelope of
                // (local clock - host stamp), i.e. skew plus the fastest one-way trip, so the excess over it is the
                // queueing delay of this sample; adding half the round trip approximates that fastest trip.
                // (Comparing the host's UTC stamp with the client's UTC clock measured clock skew between machines.)
                Shared.Sync.SyncLatency.Positions.Record(Math.Max(0.0, measuredOffset - _clockOffsetMs) + Shared.Sync.EntitySyncCounters.RttHalfMs);
                Shared.Sync.EntitySyncCounters.Samples++;
            }

            long adjustedTimestamp = hostTimestamp + (long)_clockOffsetMs;

            if (_snapshots.Count > 0)
            {
                long prevTs = _snapshots[_snapshots.Count - 1].timestamp;
                if (hostTimestamp == _lastHostTimestamp)
                {
                    _snapshots[_snapshots.Count - 1] = new SnapshotEntry
                    {
                        timestamp = prevTs,
                        position = _netPosition,
                        rotation = _netRotation,
                        scale = _netScale,
                        cut = _snapshots[_snapshots.Count - 1].cut || cut,
                    };
                    return true;
                }
                if (adjustedTimestamp <= prevTs)
                    adjustedTimestamp = prevTs + 1;
            }

            _lastHostTimestamp = hostTimestamp;

            _snapshots.Add(new SnapshotEntry
            {
                timestamp = adjustedTimestamp,
                position = _netPosition,
                rotation = _netRotation,
                scale = _netScale,
                cut = cut,
            });

            while (_snapshots.Count > 16)
                _snapshots.RemoveAt(0);

            return true;
        }

        private bool _hasLastSample;
        private Vector3 _lastSamplePos;

        /// <summary>
        /// Stats for an accepted position sample (_netPosition, before it joins the buffer): moving-sample rate and gaps,
        /// and the end of an open "ran past the newest sample" event: the stream went on (underrun) or the entity
        /// stopped there (stop, with how far the drawn body overshot).
        /// </summary>
        private void RecordSampleStats(long hostTimestamp, long localNow)
        {
            int c = MotionCategory;
            Shared.Sync.MotionStats.Samples[c]++;
            bool moved = _hasLastSample && (_netPosition - _lastSamplePos).sqrMagnitude > MOVED_SQR;
            bool inView = IsInLocalView;
            if (moved && inView)
            {
                Shared.Sync.MotionStats.RxMoving[c]++;
                if (_prevSampleMoved && _lastMovingHostTs != 0 && hostTimestamp > _lastMovingHostTs)
                    Shared.Sync.MotionStats.RecordGap(c, hostTimestamp - _lastMovingHostTs, SyncInterval * 1000.0);
            }
            if (_eventOpen)
            {
                if (moved)
                {
                    Shared.Sync.MotionStats.Underruns[c]++;
                    Shared.Sync.MotionStats.UnderrunWaitMs[c] += localNow - _eventStartMs;
                }
                else
                {
                    Shared.Sync.MotionStats.RecordStop(c, _eventOvershoot);
                }
                _eventOpen = false;
            }
            else if (!moved && _prevSampleMoved && inView)
            {
                Shared.Sync.MotionStats.RecordStop(c, 0.0);
            }
            _lastMovingHostTs = moved ? hostTimestamp : 0;
            _prevSampleMoved = moved;
            _lastSamplePos = _netPosition;
            _hasLastSample = true;
        }

        /// <summary>Playback ran past the newest sample (rest = its position): open or advance the event.</summary>
        private void TrackPastNewest(long now, Vector3 rest, long newestTimestamp, bool segmentMoving, bool extrapolating)
        {
            int c = MotionCategory;
            if (!_eventOpen)
            {
                if (!segmentMoving || newestTimestamp == _eventSampleTs || !IsInLocalView)
                    return;
                _eventOpen = true;
                _eventExtrapolated = _eventHeld = false;
                _eventStartMs = now;
                _eventSampleTs = newestTimestamp;
                _eventOvershoot = 0.0;
                _eventRestPos = rest;
            }
            if (extrapolating && !_eventExtrapolated)
            {
                _eventExtrapolated = true;
                Shared.Sync.MotionStats.Extrapolations[c]++;
            }
            long waited = now - _eventStartMs;
            if (waited > 100 && !_eventHeld)
            {
                _eventHeld = true;
                Shared.Sync.MotionStats.HoldEvents[c]++;
            }
            if (waited > 1000)
            {
                // No continuation within 1 s: the stream ended without a resting sample (old host, or no heartbeat).
                Shared.Sync.MotionStats.RecordStop(c, _eventOvershoot);
                _eventOpen = false;
                _prevSampleMoved = false;
            }
        }

        /// <summary>Per drawn frame: moving time, overshoot of an open event, local writes between our frames.</summary>
        private void TrackDrawnFrame(long now, Vector3 drawn)
        {
            int c = MotionCategory;
            if (_eventOpen)
            {
                double d = (drawn - _eventRestPos).magnitude;
                if (d > _eventOvershoot) _eventOvershoot = d;
            }
            if (IsInLocalView)
            {
                if ((_interpolatedPosition - _prevInterpolated).sqrMagnitude > POSITION_EPSILON_SQR)
                    _lastMoveMs = now;
                if (now - _lastMoveMs <= 100)
                    Shared.Sync.MotionStats.MovingSeconds[c] += UnityEngine.Time.unscaledDeltaTime;
            }
            _prevInterpolated = _interpolatedPosition;
            _lastWrittenPos = drawn;
            _lastWriteFrame = UnityEngine.Time.frameCount;
            _hasWritten = true;
        }

        private Vector3 CurrentTargetPosition() => coordinateSpace == CoordinateSpace.Local ? target.localPosition : target.position;

        /// <summary>The sync itself moved the transform outside ClientUpdate (resync reply, re-shown critter): not a local write.</summary>
        protected void NoteAuthoritativeWrite()
        {
            if (target == null) return;
            _lastWrittenPos = CurrentTargetPosition();
            _lastWriteFrame = UnityEngine.Time.frameCount;
            _hasWritten = true;
        }

        /// <summary>
        /// How far (ms) the drawn body trails the interpolated playback position at the current speed of the stream
        /// (0 when the entity is not moving): part of the visual-to-body skew in MotionStats.
        /// </summary>
        public double EstimateBodyLagMs()
        {
            if (_snapshots == null || _snapshots.Count < 2 || target == null) return 0.0;
            var last = _snapshots[_snapshots.Count - 1];
            var prev = _snapshots[_snapshots.Count - 2];
            long dt = last.timestamp - prev.timestamp;
            if (dt <= 0) return 0.0;
            double speed = (last.position - prev.position).magnitude / dt; // cells per ms
            if (speed < 1e-4) return 0.0;
            return (_interpolatedPosition - CurrentTargetPosition()).magnitude / speed;
        }

        private void LateUpdate()
        {
            Poll();
        }

        private void Poll()
        {
            if (NetId == 0 || !inSession) return;

            // Every synced entity, every frame: an exception here would reach the game's log handler as an error
            // (crash screen). Integration audit: log a warning instead, rate-limited.
            try
            {
                if (isServer)
                    ServerUpdate();
                else
                    ClientUpdate();
            }
            catch (Exception ex)
            {
                if (++_pollErrors <= 5 || _pollErrors % 1000 == 0)
                    UnityEngine.Debug.LogWarning($"[NetworkTransform] {name} update failed (#{_pollErrors}): {ex}");
            }
        }

        private static long _pollErrors;

        [Server]
        protected virtual void ServerUpdate()
        {
            if (syncPosition)
            {
                _netPosition = coordinateSpace == CoordinateSpace.Local
                    ? target.localPosition
                    : target.position;
            }
            if (syncRotation)
            {
                _netRotation = coordinateSpace == CoordinateSpace.Local
                    ? target.localRotation
                    : target.rotation;
            }
            if (syncScale)
            {
                _netScale = coordinateSpace == CoordinateSpace.Local
                    ? target.localScale
                    : target.lossyScale;
            }
        }

        [Client]
        protected virtual void ClientUpdate()
        {
            if (syncPosition && _hasWritten && UnityEngine.Time.frameCount - _lastWriteFrame <= 1
                && (CurrentTargetPosition() - _lastWrittenPos).sqrMagnitude > LOCAL_WRITE_SQR)
            {
                // Something moved the entity between two of our frames (FallMonitor and other local game code).
                Shared.Sync.MotionStats.LocalWrites[MotionCategory]++;
            }

            if (useSnapshotInterpolation)
            {
                UpdateInterpolation();
            }

            if (syncPosition)
            {
                if (useSnapshotInterpolation)
                    RecoverStaleSnapshotBuffer();

                Vector3 desired = useSnapshotInterpolation ? _interpolatedPosition : _netPosition;
                Vector3 currentPos = coordinateSpace == CoordinateSpace.Local
                    ? target.localPosition
                    : target.position;

                float dist = Vector3.Distance(currentPos, desired);

                if (dist > snapThreshold)
                {
                    Shared.Sync.EntitySyncCounters.Snaps++;
                    Shared.Sync.MotionStats.Snaps[MotionCategory]++;
                    ApplyTargetPosition(desired);
                }
                else if (interpolatePosition)
                {
                    // Frame-rate independent exponential smoothing eliminates micro-stutter
                    // when unreliable position snapshots arrive with jitter or a dropped packet.
                    float alpha = 1f - Mathf.Exp(-lerpSpeed * UnityEngine.Time.unscaledDeltaTime);
                    ApplyTargetPosition(Vector3.Lerp(currentPos, desired, alpha));
                }
                else
                {
                    ApplyTargetPosition(desired);
                }
                TrackDrawnFrame(GetLocalTimeMs(), CurrentTargetPosition());
            }

            if (syncRotation)
            {
                Quaternion desired = useSnapshotInterpolation ? _interpolatedRotation : _netRotation;
                if (interpolateRotation && !useSnapshotInterpolation)
                {
                    Quaternion currentRot = coordinateSpace == CoordinateSpace.Local
                        ? target.localRotation
                        : target.rotation;
                    Quaternion slerped = Quaternion.Slerp(currentRot, desired, Mathf.Clamp01(lerpSpeed * UnityEngine.Time.unscaledDeltaTime));
                    if (coordinateSpace == CoordinateSpace.Local)
                        target.localRotation = slerped;
                    else
                        target.rotation = slerped;
                }
                else if (coordinateSpace == CoordinateSpace.Local)
                {
                    target.localRotation = desired;
                }
                else
                {
                    target.rotation = desired;
                }
            }

            if (syncScale)
            {
                Vector3 desired = useSnapshotInterpolation ? _interpolatedScale : _netScale;
                if (interpolateScale && !useSnapshotInterpolation)
                {
                    Vector3 currentScale = coordinateSpace == CoordinateSpace.Local
                        ? target.localScale
                        : target.lossyScale;
                    Vector3 lerped = Vector3.Lerp(currentScale, desired, Mathf.Clamp01(lerpSpeed * UnityEngine.Time.unscaledDeltaTime));
                    if (coordinateSpace == CoordinateSpace.Local)
                        target.localScale = lerped;
                }
                else if (coordinateSpace == CoordinateSpace.Local)
                {
                    target.localScale = desired;
                }
            }

            TryRequestPosition();
        }

        /// <summary>
        /// Moves the target through ONI's transform extensions so CellChangeMonitor is notified.
        /// A plain <c>Transform.position</c> assignment leaves KCollider2D partition entries
        /// (used by SelectTool) and other cell-dependent systems at the stale cell, making
        /// client-side duplicants unselectable where they are actually drawn.
        /// </summary>
        private void ApplyTargetPosition(Vector3 position)
        {
            Vector3 current = coordinateSpace == CoordinateSpace.Local
                ? target.localPosition
                : target.position;

            if ((current - position).sqrMagnitude <= POSITION_EPSILON_SQR)
                return;

            if (coordinateSpace == CoordinateSpace.Local)
                target.SetLocalPosition(position);
            else
                target.SetPosition(position);
        }

        [Client]
        private void UpdateInterpolation()
        {
            long now = GetLocalTimeMs();
            PruneSnapshots(now);

            if (_snapshots.Count == 0)
            {
                _interpolatedPosition = _netPosition;
                _interpolatedRotation = _netRotation;
                _interpolatedScale = _netScale;
                return;
            }

            // Minimum 150ms buffer + adaptive jitter margin (up to 280ms) prevents buffer underruns
            // at 30 Hz (0.033s) when Steam P2P relay jitter spikes.
            long bufferMs = CurrentBufferMs;
            long playbackTime = now - bufferMs;
            Shared.Sync.EntitySyncCounters.BufferMsSum += bufferMs;
            Shared.Sync.EntitySyncCounters.BufferFrames++;
            Shared.Sync.MotionStats.RecordBuffer(bufferMs);
            if (_lastBufferMs >= 0 && Math.Abs(bufferMs - _lastBufferMs) > 10)
                Shared.Sync.MotionStats.BufferSteps++;
            _lastBufferMs = bufferMs;

            int index = -1;
            for (int i = 0; i < _snapshots.Count - 1; i++)
            {
                if (_snapshots[i].timestamp <= playbackTime && _snapshots[i + 1].timestamp > playbackTime)
                {
                    index = i;
                    break;
                }
            }

            if (index == -1)
            {
                if (playbackTime < _snapshots[0].timestamp)
                {
                    _interpolatedPosition = _snapshots[0].position;
                    _interpolatedRotation = _snapshots[0].rotation;
                    _interpolatedScale = _snapshots[0].scale;
                }
                else
                {
                    var last = _snapshots[_snapshots.Count - 1];
                    _interpolatedPosition = last.position;
                    _interpolatedRotation = last.rotation;
                    _interpolatedScale = last.scale;

                    // Short bounded velocity extrapolation (up to 100ms) bridges a late or dropped
                    // unreliable packet without stopping dead and lurching forward on the next one.
                    bool segmentMoving = false, extrapolating = false;
                    if (_snapshots.Count >= 2 && !last.cut)
                    {
                        var prev = _snapshots[_snapshots.Count - 2];
                        long dtMs = last.timestamp - prev.timestamp;
                        long extraMs = playbackTime - last.timestamp;
                        segmentMoving = (last.position - prev.position).sqrMagnitude > MOVED_SQR;
                        if (extraMs > 100 && extraMs <= 1000 && dtMs > 5 && dtMs <= 250)
                            Shared.Sync.EntitySyncCounters.Holds++; // still moving, but the next sample is late
                        if (dtMs > 5 && dtMs <= 250 && extraMs > 0 && extraMs <= 100)
                        {
                            Shared.Sync.EntitySyncCounters.Extrapolations++;
                            float ratio = (float)extraMs / dtMs;
                            Vector3 delta = last.position - prev.position;
                            if (delta.sqrMagnitude < 4f)
                            {
                                _interpolatedPosition = last.position + delta * ratio;
                                extrapolating = segmentMoving;
                            }
                        }
                    }
                    TrackPastNewest(now, last.position, last.timestamp, segmentMoving, extrapolating);
                }
            }
            else
            {
                var from = _snapshots[index];
                var to = _snapshots[index + 1];
                double span = to.timestamp - from.timestamp;
                // Across a cut the entity stays where it was until the playback time reaches the jump.
                double t = to.cut ? 0.0 : span > 0.0 ? (double)(playbackTime - from.timestamp) / span : 1.0;
                t = Math.Clamp(t, 0.0, 1.0);
                float ft = (float)t;

                _interpolatedPosition = Vector3.Lerp(from.position, to.position, ft);
                _interpolatedRotation = Quaternion.Slerp(from.rotation, to.rotation, ft);
                _interpolatedScale = Vector3.Lerp(from.scale, to.scale, ft);
            }
        }

        /// <summary>
        /// Safety net for a poisoned snapshot buffer: if the host keeps sending accepted positions
        /// while the snapshot buffer fell behind (e.g. across a clock step), re-anchor on _netPosition
        /// instead of playing back a frozen snapshot forever.
        /// </summary>
        private void RecoverStaleSnapshotBuffer()
        {
            if (_snapshots == null || _snapshots.Count == 0)
                return;

            var last = _snapshots[_snapshots.Count - 1];
            if (GetLocalTimeMs() - last.timestamp <= (long)(SNAPSHOT_STALE_SECONDS * 1000f))
                return;

            // No newer authoritative value either: the stream is genuinely quiet
            // (idle entity or packet loss). Keep interpolating what we already have.
            if ((_netPosition - last.position).sqrMagnitude <= POSITION_EPSILON_SQR)
                return;

            ResetSnapshots(_netPosition, _netRotation, _netScale);
            _lastAcceptedSnapshotTime = MonotonicClock.Seconds;
        }

        private void PruneSnapshots(long now)
        {
            long cutoff = now - Math.Max(500L, (long)(SyncInterval * bufferTimeMultiplier * 4 * 1000));

            while (_snapshots.Count > 1 && _snapshots[0].timestamp < cutoff)
                _snapshots.RemoveAt(0);
        }

        [Client]
        private void TryRequestPosition()
        {
            if (!ShouldRequestPosition()) return;

            double now = MonotonicClock.Seconds;
            if (now - _lastRequestTime < Shared.Sync.ResyncBackoff.DelayAfter(_unansweredRequests))
                return;

            _lastRequestTime = now;
            _unansweredRequests++;
            Shared.Sync.EntitySyncCounters.ResyncRequests++;
            Shared.Sync.EntitySyncCounters.RecordTarget(Shared.Sync.EntitySyncCounters.ResyncTargets, NetId, name);
            CallCommand(nameof(CmdRequestPositionSync), LocalUserIdQuery?.Invoke() ?? 0);
        }

        protected virtual bool ShouldRequestPosition()
        {
            return false;
        }

        [Command]
        protected void CmdRequestPositionSync(ulong requesterId)
        {
            OnServerPositionRequest(requesterId);
        }

        protected virtual void OnServerPositionRequest(ulong requesterId)
        {
            CallTargetRpc(requesterId, nameof(TargetReceivePosition),
                target.position, target.rotation, target.localScale);
        }

        [TargetRpc]
        protected void TargetReceivePosition(Vector3 position, Quaternion rotation, Vector3 scale)
        {
            Shared.Sync.EntitySyncCounters.ResyncApplied++;
            Shared.Sync.MotionStats.Resyncs[MotionCategory]++;
            _unansweredRequests = 0;
            _netPosition = position;
            _netRotation = rotation;
            _netScale = scale;
            ResetSnapshots(position, rotation, scale);
            _lastAcceptedSnapshotTime = MonotonicClock.Seconds;
            OnPositionReceived(position, rotation, scale);
            NoteAuthoritativeWrite();
        }

        protected virtual void OnPositionReceived(Vector3 position, Quaternion rotation, Vector3 scale)
        {
            if (syncPosition)
            {
                ApplyTargetPosition(position);
            }
            if (syncRotation)
            {
                if (coordinateSpace == CoordinateSpace.Local)
                    target.localRotation = rotation;
                else
                    target.rotation = rotation;
            }
            if (syncScale)
            {
                if (coordinateSpace == CoordinateSpace.Local)
                    target.localScale = scale;
            }
            _lastRequestTime = MonotonicClock.Seconds;
        }
    }
}