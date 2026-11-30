using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>
    /// Host, per player: which chunks of the world the player views to ask digests for next. A batch takes, in this
    /// order, chunks to re-check (a first mismatch waiting for confirmation, at most half the batch), the viewport's
    /// chunks not checked for <c>recheckSeconds</c> (oldest first, leaving a quarter of the batch free), then the
    /// world rotation: a cursor over every chunk of the world that skips chunks checked within <c>recheckSeconds</c>.
    /// The cursor wrapping ends a round (at most one per <c>recheckSeconds</c>), which drives the escalation.
    /// </summary>
    public sealed class CellResyncPlanner
    {
        private readonly ChunkWorldMap _map;
        private readonly double[] _lastChecked;
        private readonly Dictionary<int, List<int>> _worldChunks = new Dictionary<int, List<int>>();
        private readonly Dictionary<int, int> _cursor = new Dictionary<int, int>();
        private readonly Dictionary<int, int> _rounds = new Dictionary<int, int>();
        private readonly Dictionary<int, double> _roundStart = new Dictionary<int, double>();
        private readonly List<int> _viewport = new List<int>();

        public CellResyncPlanner(ChunkWorldMap map)
        {
            _map = map ?? throw new ArgumentNullException(nameof(map));
            _lastChecked = new double[map.Count];
            for (int i = 0; i < _lastChecked.Length; i++) _lastChecked[i] = double.NegativeInfinity;
        }

        /// <summary>The chunk map was refilled (rocket interiors): re-read which chunks each world has.</summary>
        public void InvalidateMap() => _worldChunks.Clear();

        public IReadOnlyList<int> WorldChunks(int world)
        {
            if (_worldChunks.TryGetValue(world, out var list)) return list;
            list = new List<int>();
            if (world >= 0)
                for (int chunk = 0; chunk < _map.Count; chunk++)
                    if (_map.Contains(chunk, world)) list.Add(chunk);
            _worldChunks[world] = list;
            return list;
        }

        public int Rounds(int world) => _rounds.TryGetValue(world, out int n) ? n : 0;

        public double LastChecked(int chunk) => _lastChecked[chunk];

        public int NextBatch(int world, int chunkX0, int chunkY0, int chunkX1, int chunkY1, IReadOnlyList<int> rechecks,
            double now, int batchSize, double recheckSeconds, List<int> into, out bool roundEnded)
        {
            into.Clear();
            roundEnded = false;
            if (world < 0 || batchSize <= 0) return 0;
            var chunks = WorldChunks(world);
            if (chunks.Count == 0) return 0;

            if (rechecks != null)
            {
                int cap = Math.Max(1, batchSize / 2);
                foreach (int chunk in rechecks)
                {
                    if (into.Count >= cap) break;
                    if (chunk >= 0 && chunk < _map.Count && _map.Contains(chunk, world) && !into.Contains(chunk)) into.Add(chunk);
                }
            }

            int viewportCap = batchSize - batchSize / 4;
            int x0 = Math.Max(0, chunkX0), y0 = Math.Max(0, chunkY0);
            int x1 = Math.Min(_map.ChunksPerRow - 1, chunkX1), y1 = Math.Min(_map.ChunkRows - 1, chunkY1);
            if (into.Count < viewportCap && x1 >= x0 && y1 >= y0)
            {
                _viewport.Clear();
                for (int cy = y0; cy <= y1; cy++)
                    for (int cx = x0; cx <= x1; cx++)
                    {
                        int chunk = cy * _map.ChunksPerRow + cx;
                        if (_map.Contains(chunk, world) && now - _lastChecked[chunk] >= recheckSeconds && !into.Contains(chunk))
                            _viewport.Add(chunk);
                    }
                _viewport.Sort((a, b) => a == b ? 0 : _lastChecked[a] != _lastChecked[b] ? _lastChecked[a].CompareTo(_lastChecked[b]) : a.CompareTo(b));
                foreach (int chunk in _viewport)
                {
                    if (into.Count >= viewportCap) break;
                    into.Add(chunk);
                }
            }

            if (!_cursor.TryGetValue(world, out int cursor) || cursor > chunks.Count) cursor = 0;
            if (!_roundStart.ContainsKey(world)) _roundStart[world] = now;
            for (int visited = 0; into.Count < batchSize && visited < chunks.Count; visited++)
            {
                if (cursor >= chunks.Count) { cursor = 0; roundEnded |= EndRound(world, now, recheckSeconds); }
                int chunk = chunks[cursor++];
                if (now - _lastChecked[chunk] < recheckSeconds || into.Contains(chunk)) continue;
                into.Add(chunk);
            }
            if (cursor >= chunks.Count) { cursor = 0; roundEnded |= EndRound(world, now, recheckSeconds); }
            _cursor[world] = cursor;

            foreach (int chunk in into) _lastChecked[chunk] = now;
            return into.Count;
        }

        private bool EndRound(int world, double now, double minSeconds)
        {
            if (now - _roundStart[world] < minSeconds) return false;
            _roundStart[world] = now;
            _rounds[world] = Rounds(world) + 1;
            return true;
        }
    }

    public enum CellResyncVerdict : byte { Match, Recheck, Repair, Cooldown, Queued }

    public struct CellResyncRepair
    {
        public int Chunk, World;
        public CellResyncReason Reasons;
        public double QueuedAt;
    }

    /// <summary>
    /// Host, per player and chunk: confirmation, cooldown and the repair queue. A mismatch has to be seen
    /// <c>confirmRounds</c> times in a row (re-checked in the next batch) before the chunk is queued; after a repair
    /// the chunk rests for the cooldown, doubled for each repair in a row that did not hold (up to 8x), so a chunk the
    /// repair cannot fix (a building tile the client lacks) or plain sim noise costs one chunk per cooldown at most.
    /// A match after the cooldown resets the doubling.
    /// </summary>
    public sealed class CellResyncTracker
    {
        public const int MaxBackoffDoublings = 3;
        public const byte Unknown = 0, Matched = 1, Mismatched = 2;

        private readonly byte[] _strikes, _repairs, _result;
        private readonly double[] _cooldownUntil;
        private readonly bool[] _queued, _recheck;
        private readonly Queue<CellResyncRepair> _queue = new Queue<CellResyncRepair>();
        private readonly List<int> _rechecks = new List<int>();

        public CellResyncTracker(int chunks)
        {
            _strikes = new byte[chunks];
            _repairs = new byte[chunks];
            _result = new byte[chunks];
            _cooldownUntil = new double[chunks];
            _queued = new bool[chunks];
            _recheck = new bool[chunks];
            for (int i = 0; i < chunks; i++) _cooldownUntil[i] = double.NegativeInfinity;
        }

        public int QueueCount => _queue.Count;
        public IReadOnlyList<int> Rechecks => _rechecks;
        public byte Result(int chunk) => _result[chunk];
        public int Repairs(int chunk) => _repairs[chunk];
        public double CooldownUntil(int chunk) => _cooldownUntil[chunk];
        public bool IsQueued(int chunk) => _queued[chunk];

        public CellResyncVerdict Observe(int chunk, int world, CellResyncReason reasons, double now, int confirmRounds)
        {
            ClearRecheck(chunk);
            if (reasons == CellResyncReason.None)
            {
                _result[chunk] = Matched;
                _strikes[chunk] = 0;
                if (!_queued[chunk] && now >= _cooldownUntil[chunk]) _repairs[chunk] = 0;
                return CellResyncVerdict.Match;
            }
            _result[chunk] = Mismatched;
            if (_queued[chunk]) return CellResyncVerdict.Queued;
            if (now < _cooldownUntil[chunk]) return CellResyncVerdict.Cooldown;
            if (_strikes[chunk] < byte.MaxValue) _strikes[chunk]++;
            if (_strikes[chunk] < Math.Max(1, confirmRounds))
            {
                _recheck[chunk] = true;
                _rechecks.Add(chunk);
                return CellResyncVerdict.Recheck;
            }
            _strikes[chunk] = 0;
            Enqueue(chunk, world, reasons, now);
            return CellResyncVerdict.Repair;
        }

        /// <summary>Queues a repair without confirmation or cooldown (world resync, harness). False if already queued.</summary>
        public bool Enqueue(int chunk, int world, CellResyncReason reasons, double now)
        {
            if (chunk < 0 || chunk >= _queued.Length || _queued[chunk]) return false;
            _queued[chunk] = true;
            _queue.Enqueue(new CellResyncRepair { Chunk = chunk, World = world, Reasons = reasons, QueuedAt = now });
            return true;
        }

        public bool TryDequeue(out CellResyncRepair repair)
        {
            if (_queue.Count == 0) { repair = default; return false; }
            repair = _queue.Dequeue();
            return true;
        }

        /// <summary>The repair went out: start the chunk's cooldown (doubled per repair that did not hold).</summary>
        public void OnRepairSent(int chunk, double now, double cooldownSeconds)
        {
            _queued[chunk] = false;
            _strikes[chunk] = 0;
            int doublings = Math.Min((int)_repairs[chunk], MaxBackoffDoublings);
            if (_repairs[chunk] < byte.MaxValue) _repairs[chunk]++;
            _cooldownUntil[chunk] = now + Math.Max(0.0, cooldownSeconds) * (1 << doublings);
        }

        /// <summary>A queued repair was dropped (the chunk left the world): it may be queued again.</summary>
        public void OnRepairDropped(int chunk) => _queued[chunk] = false;

        /// <summary>The player looks at another world: pending confirmations would never be asked for.</summary>
        public void ClearRechecks()
        {
            foreach (int chunk in _rechecks) { _recheck[chunk] = false; _strikes[chunk] = 0; }
            _rechecks.Clear();
        }

        private void ClearRecheck(int chunk)
        {
            if (!_recheck[chunk]) return;
            _recheck[chunk] = false;
            _rechecks.Remove(chunk);
        }

        /// <summary>Of these chunks: how many have a result, and how many of those mismatched last time.</summary>
        public void Count(IReadOnlyList<int> chunks, out int observed, out int mismatched)
        {
            observed = mismatched = 0;
            foreach (int chunk in chunks)
            {
                if (_result[chunk] == Unknown) continue;
                observed++;
                if (_result[chunk] == Mismatched) mismatched++;
            }
        }
    }

    /// <summary>Fixed-size log of the latest items (the harness's "last repaired chunks").</summary>
    public sealed class RingLog<T>
    {
        private readonly T[] _items;
        private int _next;

        public RingLog(int capacity) => _items = new T[Math.Max(1, capacity)];

        public int Count { get; private set; }

        public void Add(T item)
        {
            _items[_next] = item;
            _next = (_next + 1) % _items.Length;
            if (Count < _items.Length) Count++;
        }

        /// <summary>Newest first.</summary>
        public List<T> Latest(int n)
        {
            var list = new List<T>();
            for (int i = 1; i <= Math.Min(n, Count); i++)
                list.Add(_items[(_next - i + _items.Length) % _items.Length]);
            return list;
        }

        public void Clear()
        {
            Array.Clear(_items, 0, _items.Length);
            _next = 0;
            Count = 0;
        }
    }
}
