using System;
using System.Collections.Generic;
using Shared.OxySync;

namespace Shared.Sync
{
    /// <summary>
    /// Order-independent digest of the objects in one chunk: equal object sets give equal digests on
    /// every machine (no string.GetHashCode, only integer mixing).
    /// </summary>
    public struct ChunkDigest : IEquatable<ChunkDigest>
    {
        public ulong Hash;
        public int Count;

        public void Add(ulong entry)
        {
            Hash += EntityDigest.Mix(entry);
            Count++;
        }

        public bool Equals(ChunkDigest other) => Hash == other.Hash && Count == other.Count;
        public override bool Equals(object? obj) => obj is ChunkDigest other && Equals(other);
        public override int GetHashCode() => Hash.GetHashCode() ^ Count;
    }

    /// <summary>
    /// What goes into a chunk digest, shared by host and client. Chunks are the 16x16 squares of ONI's
    /// global grid (aligned to cell 0, not to each world's offset), the same squares as the chunk interest
    /// groups: reconciliation chunk (cx, cy) holds the objects of the groups (w, cx, cy) of every world w
    /// with cells in it (<see cref="InterestGroupIds"/>, <c>WorldChunkHelper</c>). A chunk can straddle two
    /// worlds; its digest then covers both, while each world keeps its own interest group.
    /// </summary>
    public static class EntityDigest
    {
        /// <summary>Also the chunk size of the interest groups (<c>WorldChunkHelper.ChunkSize</c> defaults to it).</summary>
        public const int ChunkSize = 16;

        public static int ChunksPerRow(int gridWidth) => (gridWidth + ChunkSize - 1) / ChunkSize;

        public static int ChunkCount(int gridWidth, int gridHeight) => ChunksPerRow(gridWidth) * ((gridHeight + ChunkSize - 1) / ChunkSize);

        public static int ChunkOf(int cell, int gridWidth) =>
            cell < 0 || gridWidth <= 0 ? -1
                : ChunkIndex(InterestGroupIds.ChunkOf(cell % gridWidth, ChunkSize), InterestGroupIds.ChunkOf(cell / gridWidth, ChunkSize), gridWidth);

        /// <summary>Row-major index of global chunk (cx, cy).</summary>
        public static int ChunkIndex(int chunkX, int chunkY, int gridWidth) => chunkY * ChunksPerRow(gridWidth) + chunkX;

        /// <summary>Global chunk coordinates of a chunk index, as used by the interest groups (inverse of <see cref="ChunkIndex"/>).</summary>
        public static void ChunkXY(int chunk, int gridWidth, out int chunkX, out int chunkY)
        {
            int perRow = Math.Max(1, ChunksPerRow(gridWidth));
            chunkX = chunk % perRow;
            chunkY = chunk / perRow;
        }

        /// <summary>A completed building: anchor cell, prefab tag hash, orientation and object layer.</summary>
        public static ulong Building(int cell, int prefabHash, int orientation, int layer) =>
            Combine(1, cell, prefabHash, orientation * 64 + layer);

        /// <summary>A loose item: NetId, prefab tag hash, cell and a coarse mass step (about 19 %).</summary>
        public static ulong Item(int netId, int prefabHash, int cell, float mass) =>
            Combine(2, netId, prefabHash, cell) ^ Mix((ulong)MassStep(mass));

        /// <summary>Coarse, so mass noise and rounding between the machines do not flag a chunk.</summary>
        public static int MassStep(float mass) => mass <= 0f || float.IsNaN(mass) ? 0 : (int)Math.Floor(Math.Log(mass + 1.0, 2.0) * 4.0) + 1;

        public static ulong Mix(ulong z)
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }

        private static ulong Combine(int kind, int a, int b, int c)
        {
            ulong h = Mix((ulong)(uint)kind);
            h = Mix(h ^ (uint)a);
            h = Mix(h ^ (uint)b);
            return Mix(h ^ (uint)c);
        }
    }

    /// <summary>
    /// Host: which chunks the next digest covers. Chunks that changed recently come first, once they
    /// have been quiet for <c>settleSeconds</c> (falling items, packets in flight); the rest of the budget
    /// walks every chunk round-robin, so changes made only on the client are found too.
    /// </summary>
    public sealed class DigestSchedule
    {
        private readonly int _chunkCount;
        private readonly double _settleSeconds;
        private readonly Dictionary<int, double> _changedAt = new Dictionary<int, double>();
        private readonly List<int> _due = new List<int>();
        private int _cursor;

        public DigestSchedule(int chunkCount, double settleSeconds)
        {
            if (chunkCount <= 0) throw new ArgumentOutOfRangeException(nameof(chunkCount));
            _chunkCount = chunkCount;
            _settleSeconds = settleSeconds;
        }

        public int Pending => _changedAt.Count + _urgent.Count;

        private readonly SortedSet<int> _urgent = new SortedSet<int>();

        public void MarkChanged(int chunk, double now)
        {
            if (chunk >= 0 && chunk < _chunkCount) _changedAt[chunk] = now;
        }

        /// <summary>
        /// A chunk whose digest is known to have changed already (a stored mass crossed a step): it goes into the next
        /// batch without the settle delay. <see cref="MarkChanged"/> restarts the settle time on every call, so a chunk
        /// with a pump or a farm storing and consuming all the time never settled and waited for the map walk.
        /// </summary>
        public void MarkUrgent(int chunk)
        {
            if (chunk >= 0 && chunk < _chunkCount) _urgent.Add(chunk);
        }

        private void TakeUrgent(List<int> into, int upTo)
        {
            while (_urgent.Count > 0 && into.Count < upTo)
            {
                int chunk = _urgent.Min;
                _urgent.Remove(chunk);
                _changedAt.Remove(chunk);
                if (!into.Contains(chunk)) into.Add(chunk);
            }
        }

        /// <summary>Fills <paramref name="into"/> with at most <paramref name="budget"/> distinct chunks.</summary>
        public void Next(int budget, double now, List<int> into)
        {
            into.Clear();
            _due.Clear();
            int changedBudget = budget - budget / 4; // a quarter always walks the whole map
            // Urgent chunks take at most half of it first, so settled changes (a new building) are not crowded out;
            // whatever room the settled ones leave goes to the urgent rest.
            TakeUrgent(into, Math.Max(1, changedBudget / 2));
            foreach (var entry in _changedAt)
                if (now - entry.Value >= _settleSeconds) _due.Add(entry.Key);
            _due.Sort();
            foreach (int chunk in _due)
            {
                if (into.Count >= changedBudget) break;
                if (into.Contains(chunk)) continue;
                into.Add(chunk);
                _changedAt.Remove(chunk);
            }
            TakeUrgent(into, changedBudget);
            int walked = 0;
            while (into.Count < budget && walked < _chunkCount)
            {
                int chunk = _cursor;
                _cursor = (_cursor + 1) % _chunkCount;
                walked++;
                if (!into.Contains(chunk)) into.Add(chunk);
            }
        }
    }

    /// <summary>Client: which mismatching chunks to ask the host for, with a cooldown per chunk and a cap per request.</summary>
    public sealed class ResyncPlanner
    {
        private readonly double _cooldownSeconds;
        private readonly int _maxPerRequest;
        private readonly Dictionary<int, double> _requestedAt = new Dictionary<int, double>();
        private readonly List<int> _mismatched = new List<int>();

        public ResyncPlanner(double cooldownSeconds, int maxPerRequest)
        {
            if (maxPerRequest <= 0) throw new ArgumentOutOfRangeException(nameof(maxPerRequest));
            _cooldownSeconds = cooldownSeconds;
            _maxPerRequest = maxPerRequest;
        }

        public void Observe(int chunk, bool matches)
        {
            if (!matches && !_mismatched.Contains(chunk)) _mismatched.Add(chunk);
            if (matches) _mismatched.Remove(chunk);
        }

        /// <summary>The chunks to request now (oldest mismatch first); they then wait out the cooldown.</summary>
        public List<int> Take(double now)
        {
            var request = new List<int>(_maxPerRequest);
            for (int i = 0; i < _mismatched.Count && request.Count < _maxPerRequest;)
            {
                int chunk = _mismatched[i];
                if (_requestedAt.TryGetValue(chunk, out double at) && now - at < _cooldownSeconds) { i++; continue; }
                _requestedAt[chunk] = now;
                request.Add(chunk);
                _mismatched.RemoveAt(i);
            }
            return request;
        }

        public void Clear()
        {
            _mismatched.Clear();
            _requestedAt.Clear();
        }
    }
}
