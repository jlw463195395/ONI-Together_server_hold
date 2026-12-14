using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>One item in one storage, as the host lists it or as a client finds it.</summary>
    public struct StoredItemFacts
    {
        public int NetId;
        public int PrefabHash;
        public float Mass;

        public StoredItemFacts(int netId, int prefabHash, float mass)
        {
            NetId = netId;
            PrefabHash = prefabHash;
            Mass = mass;
        }
    }

    public enum StorageStepKind
    {
        /// <summary>Drop a local item the host does not have here (runs first: it may hold a NetId the host's item needs).</summary>
        Remove,
        /// <summary>Same NetId and prefab on both sides: take the host's mass, temperature and germs.</summary>
        Update,
        /// <summary>A local item of the host item's prefab that the host does not list: it takes the host's NetId and values.</summary>
        Adopt,
        /// <summary>The client has the host's NetId outside this storage (lying, or in another storage): store that object here.</summary>
        MoveIn,
        /// <summary>Nothing alike here: create the host's item in this storage under the host's NetId.</summary>
        Spawn,
    }

    /// <summary>One correction. <see cref="Host"/> indexes the host list (-1 for Remove), <see cref="Local"/> the local list (-1 for MoveIn and Spawn).</summary>
    public readonly struct StorageStep
    {
        public readonly StorageStepKind Kind;
        public readonly int Host;
        public readonly int Local;

        public StorageStep(StorageStepKind kind, int host, int local)
        {
            Kind = kind;
            Host = host;
            Local = local;
        }

        /// <summary>Creates, destroys or re-parents an object (the per-frame budget counts these).</summary>
        public bool Heavy => Kind == StorageStepKind.Remove || Kind == StorageStepKind.MoveIn || Kind == StorageStepKind.Spawn;

        public override string ToString() => Kind + "(" + Host + "," + Local + ")";
    }

    /// <summary>
    /// Storage contents in the chunk digests. A storage is its holder's NetId plus its index among the holder's Storage
    /// components (the prefab defines the order, so it is the same on every machine); each stored item adds one entry.
    /// </summary>
    public static class StorageDigest
    {
        /// <summary>Holders with more Storage components than this are not reconciled (none in the game has more than 4).</summary>
        public const int MaxStoragesPerHolder = 16;

        /// <summary>A stored item: holder NetId, storage index, item NetId, prefab tag hash and the coarse mass step (about 19 %).</summary>
        public static ulong Item(int holderNetId, int storageIndex, int itemNetId, int prefabHash, float mass)
        {
            ulong h = EntityDigest.Mix(3UL);
            h = EntityDigest.Mix(h ^ (uint)holderNetId);
            h = EntityDigest.Mix(h ^ (uint)storageIndex);
            h = EntityDigest.Mix(h ^ (uint)itemNetId);
            h = EntityDigest.Mix(h ^ (uint)prefabHash);
            return h ^ EntityDigest.Mix((ulong)EntityDigest.MassStep(mass) + 0x5354UL);
        }

        /// <summary>
        /// Items without mass are left out on both sides: buildings keep empty chunks around for reuse
        /// (PrimaryElement.KeepZeroMassObject) and clients do not need them.
        /// </summary>
        public static bool Counts(float mass) => mass > 0f && !float.IsNaN(mass) && !float.IsInfinity(mass);

        /// <summary>
        /// Client, applying a host state: a local item the digest leaves out (no mass: local flow such as a conduit
        /// dispenser drained it) that still carries a NetId the host lists in this storage takes the host's values back.
        /// Left out of the plan, the host item counted as missing and its creation was refused (the NetId exists), so the
        /// storage stayed empty on the client and the state was skipped every round.
        /// </summary>
        public static bool RefillsDrained(float localMass, int netId, ICollection<int> hostNetIds) =>
            !Counts(localMass) && netId != 0 && hostNetIds != null && hostNetIds.Contains(netId);

        /// <summary>Same coarse mass step: the reconciliation does not chase differences inside one step.</summary>
        public static bool SameStep(float a, float b) => EntityDigest.MassStep(a) == EntityDigest.MassStep(b);

        public static int HeavySteps(List<StorageStep> steps)
        {
            int n = 0;
            foreach (var step in steps)
                if (step.Heavy) n++;
            return n;
        }
    }

    public static class StoragePlanner
    {
        /// <summary>
        /// What a client does to make one storage hold what the host's does.
        /// <paramref name="existsElsewhere"/>: this client has an object with that NetId outside this storage.
        /// <paramref name="claimedElsewhere"/>: the host lists that NetId in another storage of the same state, so a local
        /// item carrying it is neither adopted nor removed here (the other storage moves it). Steps come out Remove first.
        /// </summary>
        public static List<StorageStep> Plan(IReadOnlyList<StoredItemFacts> host, IReadOnlyList<StoredItemFacts> local,
            Func<int, bool> existsElsewhere, Func<int, bool> claimedElsewhere)
        {
            var steps = new List<StorageStep>();
            var used = new bool[local.Count];
            var localById = new Dictionary<int, int>(local.Count);
            for (int l = 0; l < local.Count; l++)
                if (local[l].NetId != 0 && !localById.ContainsKey(local[l].NetId))
                    localById[local[l].NetId] = l;
            var hostIds = new HashSet<int>();
            foreach (var item in host)
                if (item.NetId != 0) hostIds.Add(item.NetId);

            var kept = new List<StorageStep>();
            var missing = new List<int>();
            for (int h = 0; h < host.Count; h++)
            {
                if (host[h].NetId != 0 && localById.TryGetValue(host[h].NetId, out int l) && !used[l] && local[l].PrefabHash == host[h].PrefabHash)
                {
                    used[l] = true;
                    kept.Add(new StorageStep(StorageStepKind.Update, h, l));
                    continue;
                }
                // Not here, or here under the host's NetId but as another prefab (that object goes below).
                missing.Add(h);
            }

            var added = new List<StorageStep>();
            foreach (int h in missing)
            {
                int netId = host[h].NetId;
                if (netId != 0 && !localById.ContainsKey(netId) && existsElsewhere(netId))
                {
                    added.Add(new StorageStep(StorageStepKind.MoveIn, h, -1));
                    continue;
                }
                int adopt = -1;
                for (int l = 0; l < local.Count; l++)
                {
                    if (used[l] || local[l].PrefabHash != host[h].PrefabHash) continue;
                    if (local[l].NetId != 0 && (hostIds.Contains(local[l].NetId) || claimedElsewhere(local[l].NetId))) continue;
                    adopt = l;
                    break;
                }
                if (adopt >= 0)
                {
                    used[adopt] = true;
                    kept.Add(new StorageStep(StorageStepKind.Adopt, h, adopt));
                    continue;
                }
                added.Add(new StorageStep(StorageStepKind.Spawn, h, -1));
            }

            for (int l = 0; l < local.Count; l++)
            {
                if (used[l]) continue;
                if (local[l].NetId != 0 && claimedElsewhere(local[l].NetId) && !hostIds.Contains(local[l].NetId)) continue;
                steps.Add(new StorageStep(StorageStepKind.Remove, -1, l));
            }
            steps.AddRange(kept);
            steps.AddRange(added);
            return steps;
        }
    }

    /// <summary>
    /// Client: how many heavy corrections (spawns, removals, moves) one frame may do. A storage is applied whole; a frame
    /// that has done nothing yet always takes the next one, so a large storage cannot stall the queue.
    /// </summary>
    public sealed class CorrectionBudget
    {
        private readonly int _perFrame;

        public CorrectionBudget(int perFrame)
        {
            if (perFrame <= 0) throw new ArgumentOutOfRangeException(nameof(perFrame));
            _perFrame = perFrame;
        }

        public int Used { get; private set; }

        public void NewFrame() => Used = 0;

        public bool TryTake(int heavySteps)
        {
            if (Used > 0 && Used + heavySteps > _perFrame) return false;
            Used += Math.Max(0, heavySteps);
            return true;
        }
    }

    /// <summary>
    /// Client chunk backoff decision for unresolved storage holders.
    /// Prevents a transient unresolved construction site from blackholing working storages
    /// (e.g. HydroponicFarm tiles) in the same chunk, and resets strike counts after backoff
    /// triggers or expires so recovery is immediate rather than stuck at 1-strike loops.
    /// </summary>
    public static class StorageBackoffRules
    {
        public const int DefaultThreshold = 3;

        public static void EvaluateBatch(
            int previousFails,
            int unresolvedCount,
            bool appliedAnyChange,
            out int nextFails,
            out bool shouldBackoff,
            int threshold = DefaultThreshold)
        {
            if (threshold <= 0) threshold = DefaultThreshold;
            if (unresolvedCount <= 0 || appliedAnyChange)
            {
                nextFails = 0;
                shouldBackoff = false;
                return;
            }

            int fails = Math.Max(0, previousFails) + 1;
            if (fails >= threshold)
            {
                nextFails = 0;
                shouldBackoff = true;
                return;
            }

            nextFails = fails;
            shouldBackoff = false;
        }
    }

    /// <summary>
    /// Throttle decision for AnimSyncCoordinator activity-change sends.
    /// Crucially, lastSentActivityKey must ONLY advance when a snapshot is actually transmitted;
    /// updating it while throttled swallows fast reversals (e.g. plant wilt1 -&gt; grow recovery within 2s).
    /// </summary>
    public static class AnimSyncThrottleRules
    {
        public static bool ShouldSendActivityChange(
            bool hasSentState,
            int lastSentActivityKey,
            int currentActivityKey,
            double now,
            double lastSentTime,
            double minInterval)
        {
            bool changed = !hasSentState || lastSentActivityKey != currentActivityKey;
            if (!changed)
                return false;
            return !hasSentState || (now - lastSentTime >= minInterval);
        }
    }

    /// <summary>
    /// Host: which storages changed their digest contribution (an item's coarse mass step) since the last scan.
    /// Consumption and production change masses in place (a farm eating fertilizer, a distillery's output, a geyser's
    /// buffer) without Storage.Store/Remove, so nothing marked their chunk and only the map walk (a quarter of each
    /// 48-chunk digest, about 9 minutes per pass on a 124x26-chunk universe) found them: snapshot c366 had all 69
    /// hydroponic farms 0.3-3.5 kg off on both clients. A changed storage's chunk is digested right away instead
    /// (<see cref="DigestSchedule.MarkUrgent"/>); the client then asks for it as for any mismatching chunk.
    /// </summary>
    public sealed class StorageStepWatch<TKey> where TKey : notnull
    {
        /// <summary>One storage marks its chunk at most this often; a change in between waits (it is not lost).</summary>
        public const double DefaultMinIntervalSeconds = 20.0;

        private readonly Dictionary<TKey, ulong> _last = new Dictionary<TKey, ulong>();
        private readonly Dictionary<TKey, double> _markedAt = new Dictionary<TKey, double>();
        private readonly HashSet<TKey> _seen = new HashSet<TKey>();
        private readonly double _minInterval;

        public StorageStepWatch(double minIntervalSeconds = DefaultMinIntervalSeconds) => _minInterval = Math.Max(0.0, minIntervalSeconds);

        public int Tracked => _last.Count;
        public long Changes { get; private set; }

        /// <summary>Starts a scan over every storage.</summary>
        public void Begin() => _seen.Clear();

        /// <summary>
        /// A storage's current signature (XOR of its <see cref="StorageDigest.Item"/> entries). True when it differs
        /// from the last signature it was marked with and the storage has not marked within the minimum interval; a
        /// storage seen for the first time counts as unchanged (its chunk had a Store event).
        /// </summary>
        public bool Observe(TKey key, ulong signature, double now)
        {
            _seen.Add(key);
            if (!_last.TryGetValue(key, out var previous))
            {
                _last[key] = signature;
                return false;
            }
            if (previous == signature) return false;
            if (_markedAt.TryGetValue(key, out double at) && now - at < _minInterval) return false; // keeps the old signature
            _last[key] = signature;
            _markedAt[key] = now;
            Changes++;
            return true;
        }

        /// <summary>Ends a scan: storages that were not seen are forgotten.</summary>
        public void End()
        {
            if (_seen.Count == _last.Count) return;
            var gone = new List<TKey>();
            foreach (var key in _last.Keys)
                if (!_seen.Contains(key)) gone.Add(key);
            foreach (var key in gone)
            {
                _last.Remove(key);
                _markedAt.Remove(key);
            }
        }

        public void Clear()
        {
            _last.Clear();
            _markedAt.Clear();
            _seen.Clear();
        }
    }
}
