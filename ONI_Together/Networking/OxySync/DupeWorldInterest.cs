using System;
using System.Collections.Generic;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Packets;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using ONI_Together.SharedUniverse;
using Shared.OxySync;
using Shared.Sync;
using Shared.Time;

namespace ONI_Together.Networking.OxySync
{
    /// <summary>
    /// Host (M5 high-tick sync): duplicant state that OxySync broadcasts (interest group -1: the position handler
    /// at 30 Hz and the vitals) goes at full rate only to the players viewing the duplicant's world
    /// (WorldViewRegistry). Players on other worlds get a full snapshot of the behaviour at a low rate instead
    /// (positions DupeOffWorldHz, vitals every 5 s), so UI that lists the duplicants of every world (vitals, the
    /// world selector's counts, "jump to") stays current; a player who switches worlds gets that world's
    /// snapshots at once. A slot only sends when the behaviour changed since the last snapshot (an idle duplicant
    /// sends nothing; its 1 s heartbeat still counts as a change). Players whose world is unknown keep the full rate. Off (DupeWorldInterest=false):
    /// OxySync broadcasts as before.
    /// </summary>
    internal static class DupeWorldInterest
    {
        private sealed class Track
        {
            public ISyncBehaviour Behaviour;
            public long Key;
            public bool IsTransform;
        }

        private static readonly Dictionary<ISyncBehaviour, Track> Tracks = new Dictionary<ISyncBehaviour, Track>();
        private static readonly List<Track> TrackList = new List<Track>();
        private static readonly HashSet<ISyncBehaviour> NotDupes = new HashSet<ISyncBehaviour>();
        private static readonly OffWorldSchedule Schedule = new OffWorldSchedule();
        private static readonly Dictionary<ulong, int> SwitchedTo = new Dictionary<ulong, int>();
        private static readonly Dictionary<(long TrackKey, ulong PlayerId), double> SameWorldOffViewportNextSend = new Dictionary<(long, ulong), double>();
        /// <summary>Off-view position updates that the throttle held back: the latest state goes when the slot frees up.</summary>
        private static readonly HashSet<(long TrackKey, ulong PlayerId)> PendingCatchUp = new HashSet<(long, ulong)>();
        /// <summary>Whether the duplicant was in the player's view at the last tick (entering it sends a full snapshot at once).</summary>
        private static readonly Dictionary<(long TrackKey, ulong PlayerId), bool> InPlayerView = new Dictionary<(long, ulong), bool>();
        private static readonly List<MultiplayerPlayer> Recipients = new List<MultiplayerPlayer>();
        private static double _nextCleanup;

        public static long FullRateSends, SkippedSends, SnapshotsBuilt, SnapshotSends, SwitchSends, UnchangedSlots;

        public static bool Enabled => HighTickSettings.DupeWorldInterest && MultiplayerSession.IsHost;

        private static bool IsRecipient(MultiplayerPlayer player) =>
            player != null
            && player.PlayerId != MultiplayerSession.HostUserID
            && player.Connection != null
            && player.ProtocolVerified
            && player.readyState == ONI_Together.Networking.States.ClientReadyState.Ready;

        /// <summary>
        /// OxySyncManager: a change set of a group -1 behaviour. Returns true when this sent it (to the players
        /// viewing the duplicant's world); false leaves it to the normal broadcast.
        /// </summary>
        public static bool TrySendDelta(ISyncBehaviour behaviour, IPacket packet, PacketSendMode mode)
        {
            if (!Enabled) return false;
            var track = GetTrack(behaviour);
            if (track == null) return false;
            int world = behaviour.GetMyWorldId();
            if (world < 0) return false;
            bool skipped = false;
            byte[] cachedBytes = null;
            var ws = track.IsTransform ? WorldStateSyncer.Instance : null;
            int entityCell = ws != null && behaviour.GameObject != null
                ? Grid.PosToCell(behaviour.GameObject.transform.position)
                : Grid.InvalidCell;
            double now = track.IsTransform ? MonotonicClock.Seconds : 0.0;

            foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
            {
                if (!IsRecipient(player)) continue;
                if (LiveWorldSwapService.HasAnyPendingClientAcks && LiveWorldSwapService.IsClientPendingSwapForWorld(player.PlayerId, world)) continue;
                if (ViewerTier.FullRate(WorldViewRegistry.GetActiveWorld(player.PlayerId), world))
                {
                    if (track.IsTransform && ws != null && Grid.IsValidCell(entityCell)
                        && (mode & PacketSendMode.Reliable) == 0
                        && ws.ClientViewports.ContainsKey(player.PlayerId)
                        && !MotionViewport.IsCellInPlayerView(ws, player.PlayerId, entityCell))
                    {
                        // Same-world off-viewport duplicants: only the unreliable position stream is throttled to 10 Hz per
                        // viewer (A-F6). Facing and nav type are reliable and always go: dropping them here left a duplicant
                        // walking backwards or offset when it came into view. A held-back position goes out when the slot
                        // frees up (Tick), so the last one before a stop is never lost.
                        var key = (track.Key, player.PlayerId);
                        if (SameWorldOffViewportNextSend.TryGetValue(key, out double nextAllowed) && now < nextAllowed)
                        {
                            SkippedSends++;
                            MotionStats.ThrottledSends++;
                            PendingCatchUp.Add(key);
                            continue;
                        }
                        SameWorldOffViewportNextSend[key] = now + EntitySyncRatePolicy.SameWorldOffViewportInterval10Hz;
                        PendingCatchUp.Remove(key);
                    }

                    PacketSender.SendPreSerializedToPlayer(player, packet, ref cachedBytes, mode);
                    FullRateSends++;
                }
                else
                {
                    SkippedSends++;
                    skipped = true;
                }
            }
            if (skipped) Schedule.MarkChanged(track.Key);
            return true;
        }

        /// <summary>Host: a player reported a new active world; its duplicants get a snapshot at the next tick.</summary>
        public static void OnViewerWorldChanged(ulong playerId, int world)
        {
            if (world >= 0) SwitchedTo[playerId] = world;
        }

        public static void ForgetPlayer(ulong playerId)
        {
            SwitchedTo.Remove(playerId);
            PendingCatchUp.RemoveWhere(k => k.PlayerId == playerId);
            if (InPlayerView.Count > 0)
            {
                var stale = new List<(long, ulong)>();
                foreach (var k in InPlayerView.Keys)
                    if (k.PlayerId == playerId) stale.Add(k);
                for (int i = 0; i < stale.Count; i++)
                    InPlayerView.Remove(stale[i]);
            }
            if (SameWorldOffViewportNextSend.Count > 0)
            {
                var toRemove = new List<(long, ulong)>();
                foreach (var k in SameWorldOffViewportNextSend.Keys)
                    if (k.PlayerId == playerId) toRemove.Add(k);
                for (int i = 0; i < toRemove.Count; i++)
                    SameWorldOffViewportNextSend.Remove(toRemove[i]);
            }
        }

        public static void ResetOnLevelLoad()
        {
            Tracks.Clear();
            TrackList.Clear();
            NotDupes.Clear();
            Schedule.Clear();
            SwitchedTo.Clear();
            SameWorldOffViewportNextSend.Clear();
            PendingCatchUp.Clear();
            InPlayerView.Clear();
            Recipients.Clear();
            _nextCleanup = 0;
        }

        /// <summary>OxySyncManager, every server tick after the change sets: the low-rate snapshots.</summary>
        public static void Tick(double now)
        {
            if (!Enabled)
            {
                SwitchedTo.Clear();
                return;
            }
            if (now >= _nextCleanup)
            {
                _nextCleanup = now + 10.0;
                NotDupes.RemoveWhere(b => b == null || b.IsDestroyed);
            }
            if (TrackList.Count == 0) return;

            Recipients.Clear();
            foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
                if (IsRecipient(player)) Recipients.Add(player);
            if (Recipients.Count == 0)
            {
                SwitchedTo.Clear();
                return;
            }

            var viewports = WorldStateSyncer.Instance;
            if (viewports != null && viewports.ClientViewports.Count == 0)
                viewports = null;
            double fast = 1.0 / HighTickSettings.DupeOffWorldHz;
            for (int i = TrackList.Count - 1; i >= 0; i--)
            {
                var track = TrackList[i];
                var behaviour = track.Behaviour;
                if (behaviour == null || behaviour.IsDestroyed)
                {
                    Tracks.Remove(behaviour);
                    TrackList.RemoveAt(i);
                    Schedule.Forget(track.Key);
                    foreach (var player in Recipients)
                    {
                        var gone = (track.Key, player.PlayerId);
                        PendingCatchUp.Remove(gone);
                        InPlayerView.Remove(gone);
                        SameWorldOffViewportNextSend.Remove(gone);
                    }
                    continue;
                }
                if (track.IsTransform && viewports != null && behaviour.NetId != 0)
                    ViewPass(track, behaviour, now, viewports);
                if (behaviour.NetId == 0) continue;
                int world = behaviour.GetMyWorldId();
                if (world < 0) continue; // between worlds: the broadcast path sends it

                bool worldFrozen = WorldTimelineService.HasAnyPausedWorld && WorldTimelineService.IsWorldPaused(world);
                bool changed = false;
                bool slot = !worldFrozen && Schedule.TakeDue(track.Key, now, track.IsTransform ? fast : HighTickSettings.DupeOffWorldSlowSeconds, out changed);
                bool due = slot && changed;
                if (slot && !changed) UnchangedSlots++;
                if (!due && SwitchedTo.Count == 0) continue;

                IPacket snapshot = null;
                byte[] cachedSnapshotBytes = null;
                foreach (var player in Recipients)
                {
                    if (LiveWorldSwapService.HasAnyPendingClientAcks && LiveWorldSwapService.IsClientPendingSwapForWorld(player.PlayerId, world)) continue;
                    bool offWorld = !ViewerTier.FullRate(WorldViewRegistry.GetActiveWorld(player.PlayerId), world);
                    bool switched = SwitchedTo.TryGetValue(player.PlayerId, out int to) && to == world;
                    if (!(due && offWorld) && !switched) continue;
                    if (snapshot == null)
                    {
                        snapshot = BuildSnapshot(behaviour);
                        if (snapshot == null) break;
                        SnapshotsBuilt++;
                    }
                    // Use Reliable for world-switch catch-up so a dropped UDP packet cannot leave vitals stale for 5 s.
                    var sendMode = switched ? PacketSendMode.Reliable : PacketSendMode.Unreliable;
                    PacketSender.SendPreSerializedToPlayer(player, snapshot, ref cachedSnapshotBytes, sendMode);
                    SnapshotSends++;
                    if (switched) SwitchSends++;
                }
            }
            SwitchedTo.Clear();
        }

        /// <summary>
        /// A transform track against every same-world viewer (A-F6): entering the viewer's view sends the full state
        /// reliably at once; off view, a position the 10 Hz throttle held back goes out as soon as the slot frees up.
        /// </summary>
        private static void ViewPass(Track track, ISyncBehaviour behaviour, double now, WorldStateSyncer ws)
        {
            int world = behaviour.GetMyWorldId();
            var go = behaviour.GameObject;
            if (world < 0 || go == null) return;
            int cell = Grid.PosToCell(go.transform.position);
            if (!Grid.IsValidCell(cell)) return;

            IPacket snapshot = null;
            byte[] reliableBytes = null, unreliableBytes = null;
            foreach (var player in Recipients)
            {
                if (LiveWorldSwapService.HasAnyPendingClientAcks && LiveWorldSwapService.IsClientPendingSwapForWorld(player.PlayerId, world))
                    continue;
                if (!ViewerTier.FullRate(WorldViewRegistry.GetActiveWorld(player.PlayerId), world)
                    || !ws.ClientViewports.ContainsKey(player.PlayerId))
                    continue;
                var key = (track.Key, player.PlayerId);
                bool known = InPlayerView.TryGetValue(key, out bool wasInView);
                bool inView = MotionViewport.IsCellInPlayerView(ws, player.PlayerId, cell);
                if (!known || inView != wasInView)
                    InPlayerView[key] = inView;

                bool enter = inView && !wasInView;
                bool catchUp = !inView && PendingCatchUp.Contains(key)
                    && (!SameWorldOffViewportNextSend.TryGetValue(key, out double next) || now >= next);
                if (!enter && !catchUp) continue;

                if (snapshot == null)
                {
                    snapshot = BuildSnapshot(behaviour);
                    if (snapshot == null) return;
                    SnapshotsBuilt++;
                }
                PendingCatchUp.Remove(key);
                if (enter)
                {
                    SameWorldOffViewportNextSend.Remove(key);
                    PacketSender.SendPreSerializedToPlayer(player, snapshot, ref reliableBytes, PacketSendMode.Reliable);
                    MotionStats.ViewEnterSends++;
                }
                else
                {
                    SameWorldOffViewportNextSend[key] = now + EntitySyncRatePolicy.SameWorldOffViewportInterval10Hz;
                    PacketSender.SendPreSerializedToPlayer(player, snapshot, ref unreliableBytes, PacketSendMode.Unreliable);
                }
                SnapshotSends++;
            }
        }

        private static Track GetTrack(ISyncBehaviour behaviour)
        {
            if (behaviour == null) return null;
            if (Tracks.TryGetValue(behaviour, out var track)) return track;
            if (NotDupes.Contains(behaviour)) return null;
            var go = behaviour.GameObject;
            if (go == null || !go.TryGetComponent<MinionIdentity>(out _)
                || (behaviour is NativeSyncBehaviour ns && ns.Native is Components.StatusItemsSyncer))
            {
                NotDupes.Add(behaviour);
                return null;
            }
            track = new Track
            {
                Behaviour = behaviour,
                Key = ((long)(uint)behaviour.NetId << 32) | (uint)behaviour.BehaviourId,
                IsTransform = behaviour is NativeSyncBehaviour native && native.Native is NetworkTransform,
            };
            Tracks[behaviour] = track;
            TrackList.Add(track);
            return track;
        }

        /// <summary>Every broadcast SyncVar of the behaviour, as one packet (a field with its own interest group is left out).</summary>
        private static IPacket BuildSnapshot(ISyncBehaviour behaviour)
        {
            behaviour.RefreshSyncVars();
            int count = behaviour.SyncVarCount;
            if (count == 0) return null;
            var updates = new List<(int Hash, Variant Value)>(count);
            var native = behaviour as NativeSyncBehaviour;
            for (int i = 0; i < count; i++)
            {
                var field = behaviour.GetSyncVar(i);
                int group = field.InterestGroup == -1 ? behaviour.InterestGroup : field.InterestGroup;
                if (group != -1) continue;
                var val = native != null
                    ? native.ReadVariantAt(i)
                    : VariantHelper.ObjectToVariant(field.GetValue());
                updates.Add((field.Hash, val));
            }
            if (updates.Count == 0) return null;
            // A transform's fields carry the time its position was sampled, like its deltas (A-F5).
            long timestamp = Components.OxySyncEntityPositionHandler.PositionSampleTimestamp(behaviour, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (updates.Count == 1)
            {
                return new SyncVarPacket
                {
                    NetId = behaviour.NetId,
                    BehaviourId = behaviour.BehaviourId,
                    FieldHash = updates[0].Hash,
                    Value = updates[0].Value,
                    Timestamp = timestamp,
                };
            }
            return new SyncVarBatchPacket(behaviour.NetId, behaviour.BehaviourId, updates) { Timestamp = timestamp };
        }

        public static void ResetCounters()
        {
            FullRateSends = SkippedSends = SnapshotsBuilt = SnapshotSends = SwitchSends = UnchangedSlots = 0;
        }

        public static Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["enabled"] = Enabled,
            ["tracked"] = TrackList.Count,
            ["fullRateSends"] = FullRateSends,
            ["skippedSends"] = SkippedSends,
            ["snapshotsBuilt"] = SnapshotsBuilt,
            ["snapshotSends"] = SnapshotSends,
            ["switchSends"] = SwitchSends,
            ["unchangedSlots"] = UnchangedSlots,
            ["views"] = WorldViewRegistry.Describe(),
        };
    }
}
