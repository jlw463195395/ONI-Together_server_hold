using System.Collections.Generic;
using LiteNetLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.OxySync.Packets;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Core;
using Shared.OxySync;
using Shared.Perf;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    /// <summary>
    /// perf/net M2 (B-F2, P0-4): chunk subscriptions with margin + retention, and the full SyncVar state of a newly
    /// subscribed chunk sent paced and packed instead of as one reliable burst.
    /// <list type="bullet">
    /// <item>Subscriptions: viewport + one chunk margin; a chunk that left stays subscribed 15 s (deltas keep coming),
    /// so panning back sends nothing (<see cref="ChunkSubscriptionPlanner"/>).</item>
    /// <item>Full state: queued per player, viewport chunks first; at most <see cref="FullStateBytesPerFrame"/> per
    /// player per frame; values are read when they go out (never older than a delta sent before them on the same
    /// ordered channel); each behaviour's fields are one SyncVarBatchPacket and up to ~960 B of them travel in one
    /// BulkSenderPacket (existing wire format), so the 11,400-message burst becomes a few hundred messages.</item>
    /// <item>Priority over bulk: on LiteNetLib the pump waits while channel 0 already has more than
    /// <see cref="ReliableQueueSoftLimit"/> messages queued behind the 64-message reliable window, so positions,
    /// facing, PlayAnim and player actions never wait behind a full-state burst.</item>
    /// </list>
    /// </summary>
    public partial class OxySyncManager
    {
        public const int FullStateBytesPerFrame = 32 * 1024;
        private const int ReliableQueueSoftLimit = 8;

        private sealed class FullStateJob
        {
            public int Group;
            public bool Core;
            public SyncSendReason Reason;
            public bool Started;
            public int Index;
            public readonly List<ISyncBehaviour> Items = new List<ISyncBehaviour>();
        }

        private readonly Dictionary<ulong, List<FullStateJob>> _fullStateJobs = new Dictionary<ulong, List<FullStateJob>>();
        private readonly Stack<FullStateJob> _fullStateJobPool = new Stack<FullStateJob>();
        private readonly List<ulong> _fullStatePlayersScratch = new List<ulong>();
        private readonly List<(int Hash, Variant Value)> _fullStateUpdates = new List<(int Hash, Variant Value)>();
        private readonly BulkPacker _fullStatePacker = new BulkPacker();
        private int _syncVarBatchPacketId;

        private static readonly Dictionary<ulong, ChunkSubscriptionPlanner> SubscriptionPlanners = new Dictionary<ulong, ChunkSubscriptionPlanner>();
        private static readonly List<int> CoreScratch = new List<int>(64);
        private static readonly List<int> MarginScratch = new List<int>(96);
        private static readonly List<int> SubscribeCoreScratch = new List<int>(32);
        private static readonly List<int> SubscribeMarginScratch = new List<int>(32);
        private static readonly List<int> UnsubscribeScratch = new List<int>(32);

        /// <summary>Host: one viewport update of <paramref name="playerId"/> (PlayerCursorPacket, 30 Hz).</summary>
        public static void UpdatePlayerChunkSubscriptions(ulong playerId, int worldId, int minX, int minY, int maxXInclusive, int maxYInclusive,
            int worldMinX, int worldMinY, int worldMaxXInclusive, int worldMaxYInclusive)
        {
            if (!SubscriptionPlanners.TryGetValue(playerId, out var planner))
                SubscriptionPlanners[playerId] = planner = new ChunkSubscriptionPlanner();

            int chunk = WorldChunkHelper.ChunkSize;
            CoreScratch.Clear();
            MarginScratch.Clear();
            int gridW = Grid.WidthInCells, gridH = Grid.HeightInCells;
            InterestGroupIds.CollectRect(worldId, Mathf.Max(0, minX), Mathf.Max(0, minY),
                Mathf.Min(maxXInclusive + 1, gridW), Mathf.Min(maxYInclusive + 1, gridH), chunk, CoreScratch);
            int mMinX = Mathf.Max(worldMinX, minX - chunk), mMinY = Mathf.Max(worldMinY, minY - chunk);
            int mMaxX = Mathf.Min(worldMaxXInclusive, maxXInclusive + chunk), mMaxY = Mathf.Min(worldMaxYInclusive, maxYInclusive + chunk);
            InterestGroupIds.CollectRect(worldId, Mathf.Max(0, mMinX), Mathf.Max(0, mMinY),
                Mathf.Min(mMaxX + 1, gridW), Mathf.Min(mMaxY + 1, gridH), chunk, MarginScratch);

            planner.Plan(CoreScratch, MarginScratch, MonotonicClock.Seconds, SubscribeCoreScratch, SubscribeMarginScratch, UnsubscribeScratch);

            for (int i = 0; i < SubscribeCoreScratch.Count; i++)
            {
                int g = SubscribeCoreScratch[i];
                InterestGroupManager.AddPlayerToGroup(playerId, g);
                QueueFullStateForGroup(playerId, g, core: true);
            }
            for (int i = 0; i < SubscribeMarginScratch.Count; i++)
            {
                int g = SubscribeMarginScratch[i];
                InterestGroupManager.AddPlayerToGroup(playerId, g);
                QueueFullStateForGroup(playerId, g, core: false);
            }
            // A margin chunk whose full state is still queued moves ahead once it scrolls into view.
            for (int i = 0; i < CoreScratch.Count; i++)
                PromoteFullStateJob(playerId, CoreScratch[i]);
            for (int i = 0; i < UnsubscribeScratch.Count; i++)
            {
                InterestGroupManager.RemovePlayerFromGroup(playerId, UnsubscribeScratch[i]);
                CancelFullStateJob(playerId, UnsubscribeScratch[i]);
            }
        }

        /// <summary>InterestGroupManager.ClearPlayer: a player left (LAN ids are reused, so forget everything).</summary>
        internal static void ForgetPlayerInterest(ulong playerId)
        {
            SubscriptionPlanners.Remove(playerId);
            ONI_Together.Networking.Components.PlayAnimInterest.ForgetPlayer(playerId); // perf/net M3
            var inst = Instance;
            if (inst == null) return;
            if (inst._fullStateJobs.TryGetValue(playerId, out var jobs))
            {
                for (int i = 0; i < jobs.Count; i++) inst.RecycleJob(jobs[i]);
                inst._fullStateJobs.Remove(playerId);
            }
            var stale = new List<(ulong, int)>();
            foreach (var key in inst._lastFullStateAt.Keys)
                if (key.Player == playerId) stale.Add(key);
            for (int i = 0; i < stale.Count; i++) inst._lastFullStateAt.Remove(stale[i]);
        }

        /// <summary>InterestGroupManager.Clear (session end).</summary>
        internal static void ClearAllInterest()
        {
            SubscriptionPlanners.Clear();
            ONI_Together.Networking.Components.PlayAnimInterest.ClearAll(); // perf/net M3
            var inst = Instance;
            if (inst == null) return;
            foreach (var jobs in inst._fullStateJobs.Values)
                for (int i = 0; i < jobs.Count; i++) inst.RecycleJob(jobs[i]);
            inst._fullStateJobs.Clear();
            inst._lastFullStateAt.Clear();
        }

        /// <summary>Queues the full state of <paramref name="groupId"/> for one player (paced, see class doc).</summary>
        public static void QueueFullStateForGroup(ulong playerId, int groupId, bool core)
        {
            var inst = Instance;
            if (inst == null || !MultiplayerSession.IsHost)
                return;
            if (!inst._fullStateJobs.TryGetValue(playerId, out var jobs))
                inst._fullStateJobs[playerId] = jobs = new List<FullStateJob>();
            for (int i = 0; i < jobs.Count; i++)
            {
                if (jobs[i].Group != groupId) continue;
                if (core) inst.PromoteAt(jobs, i);
                return; // already pending: it reads current values when it goes out
            }

            double nowSec = MonotonicClock.Seconds;
            var reason = SyncSendReason.FullState;
            if (inst._lastFullStateAt.TryGetValue((playerId, groupId), out double lastFull) && nowSec - lastFull < FullStateRepeatWindowSeconds)
            {
                reason = SyncSendReason.FullStateRepeat;
                NetPerf.FullStateRepeats++;
            }
            inst._lastFullStateAt[(playerId, groupId)] = nowSec;
            NetPerf.FullStateGroups++;

            var job = inst._fullStateJobPool.Count > 0 ? inst._fullStateJobPool.Pop() : new FullStateJob();
            job.Group = groupId;
            job.Core = core;
            job.Reason = reason;
            job.Started = false;
            job.Index = 0;
            job.Items.Clear();
            if (core)
                jobs.Insert(CoreInsertIndex(jobs), job);
            else
                jobs.Add(job);
        }

        private static int CoreInsertIndex(List<FullStateJob> jobs)
        {
            int i = 0;
            // A started job keeps its place so a chunk half sent is finished first.
            while (i < jobs.Count && (jobs[i].Core || jobs[i].Started)) i++;
            return i;
        }

        private static void PromoteFullStateJob(ulong playerId, int groupId)
        {
            var inst = Instance;
            if (inst == null || !inst._fullStateJobs.TryGetValue(playerId, out var jobs))
                return;
            for (int i = 0; i < jobs.Count; i++)
                if (jobs[i].Group == groupId) { inst.PromoteAt(jobs, i); return; }
        }

        private void PromoteAt(List<FullStateJob> jobs, int index)
        {
            var job = jobs[index];
            if (job.Core) return;
            jobs.RemoveAt(index);
            job.Core = true;
            jobs.Insert(CoreInsertIndex(jobs), job);
        }

        private static void CancelFullStateJob(ulong playerId, int groupId)
        {
            var inst = Instance;
            if (inst == null || !inst._fullStateJobs.TryGetValue(playerId, out var jobs))
                return;
            for (int i = 0; i < jobs.Count; i++)
            {
                if (jobs[i].Group != groupId) continue;
                inst.RecycleJob(jobs[i]);
                jobs.RemoveAt(i);
                return;
            }
        }

        private void RecycleJob(FullStateJob job)
        {
            job.Items.Clear();
            if (_fullStateJobPool.Count < 64)
                _fullStateJobPool.Push(job);
        }

        private static bool ReliableLaneBusy(object connection)
        {
            try
            {
                return connection is NetPeer peer && peer.GetPacketsCountInReliableQueue(0, true) > ReliableQueueSoftLimit;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Host, every frame: sends queued full state within the per-player budget.</summary>
        private void PumpFullState()
        {
            if (_fullStateJobs.Count == 0)
                return;

            _fullStatePlayersScratch.Clear();
            foreach (var key in _fullStateJobs.Keys)
                _fullStatePlayersScratch.Add(key);

            for (int p = 0; p < _fullStatePlayersScratch.Count; p++)
            {
                ulong playerId = _fullStatePlayersScratch[p];
                var jobs = _fullStateJobs[playerId];
                if (!MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var player) || player?.Connection == null)
                {
                    for (int i = 0; i < jobs.Count; i++) RecycleJob(jobs[i]);
                    _fullStateJobs.Remove(playerId);
                    continue;
                }
                if (jobs.Count == 0)
                {
                    _fullStateJobs.Remove(playerId);
                    continue;
                }
                if (ReliableLaneBusy(player.Connection))
                {
                    NetPerf.FullStateDeferredFrames++;
                    continue;
                }

                int budget = FullStateBytesPerFrame;
                while (jobs.Count > 0 && budget > 0)
                {
                    var job = jobs[0];
                    if (!InterestGroupManager.IsPlayerInGroup(playerId, job.Group))
                    {
                        NetPerf.FullStateSkipped++;
                        RecycleJob(job);
                        jobs.RemoveAt(0);
                        continue;
                    }
                    if (!job.Started)
                    {
                        job.Started = true;
                        if (_behavioursByGroup.TryGetValue(job.Group, out var members))
                            foreach (var b in members) job.Items.Add(b);
                    }
                    budget -= EmitFullState(playerId, job, budget);
                    if (job.Index >= job.Items.Count)
                    {
                        RecycleJob(job);
                        jobs.RemoveAt(0);
                    }
                }
                FlushFullStatePacker(playerId);
                NetPerf.FullStatePacedBytes += FullStateBytesPerFrame - System.Math.Max(0, budget);
                if (jobs.Count == 0)
                    _fullStateJobs.Remove(playerId);
            }
        }

        /// <summary>Sends behaviours of <paramref name="job"/> until <paramref name="budget"/> bytes went out; returns bytes used.</summary>
        private int EmitFullState(ulong playerId, FullStateJob job, int budget)
        {
            int used = 0;
            long timestamp = System.DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            while (job.Index < job.Items.Count && used < budget)
            {
                var behaviour = job.Items[job.Index++];
                if (behaviour == null || behaviour.IsDestroyed) continue;
                if (ShouldSuppressHostPickupableSync(behaviour)) continue;
                int netId = behaviour.NetId;
                if (netId == 0) continue;
                if (!_behaviourLookup.IsIndexedAt(behaviour, netId))
                    ReindexLookup(behaviour, netId);

                behaviour.RefreshSyncVars();
                int fieldCount = behaviour.SyncVarCount;
                if (fieldCount == 0) continue;

                _fullStateUpdates.Clear();
                var native = behaviour as NativeSyncBehaviour;
                for (int i = 0; i < fieldCount; i++)
                {
                    var field = behaviour.GetSyncVar(i);
                    int fieldGroup = field.InterestGroup;
                    if (fieldGroup == -1) fieldGroup = behaviour.InterestGroup;
                    if (fieldGroup != job.Group) continue;
                    var val = native != null ? native.ReadVariantAt(i) : VariantHelper.ObjectToVariant(field.GetValue());
                    _fullStateUpdates.Add((field.Hash, val));
                }
                if (_fullStateUpdates.Count == 0) continue;

                RecordSyncVarSends(behaviour, _fullStateUpdates, 1, job.Reason);
                var packet = new SyncVarBatchPacket(netId, behaviour.BehaviourId, _fullStateUpdates) { Timestamp = timestamp };
                if (_syncVarBatchPacketId == 0)
                    _syncVarBatchPacketId = PacketRegistry.GetPacketId(packet);
                byte[] body = packet.SerializeToByteArray();
                used += body.Length + BulkPacker.ItemOverhead;
                if (!_fullStatePacker.Add(body, out var flushed))
                {
                    FlushFullStatePacker(playerId);
                    PacketSender.SendToPlayer(playerId, packet, PacketSendMode.Reliable);
                    continue;
                }
                if (flushed != null)
                    SendBulk(playerId, flushed);
            }
            return used;
        }

        private void FlushFullStatePacker(ulong playerId)
        {
            if (_fullStatePacker.IsEmpty) return;
            SendBulk(playerId, _fullStatePacker.TakeCurrent());
        }

        private void SendBulk(ulong playerId, List<byte[]> items)
        {
            if (items == null || items.Count == 0) return;
            if (items.Count > 1)
                NetPerf.SyncFrameMsgsSaved += items.Count - 1;
            PacketSender.SendToPlayer(playerId, new BulkSenderPacket(_syncVarBatchPacketId, items), PacketSendMode.Reliable);
        }

        /// <summary>netstats / tests: queued full-state jobs and planner sizes per player.</summary>
        public static Dictionary<string, object> DescribeInterest()
        {
            var d = new Dictionary<string, object>();
            var inst = Instance;
            foreach (var kv in SubscriptionPlanners)
            {
                int pending = 0;
                if (inst != null && inst._fullStateJobs.TryGetValue(kv.Key, out var jobs)) pending = jobs.Count;
                d[kv.Key.ToString()] = new Dictionary<string, object> { ["subscribed"] = kv.Value.Count, ["fullStatePending"] = pending };
            }
            return d;
        }
    }
}
