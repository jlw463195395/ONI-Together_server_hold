#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>
    /// Bounded, deduplicated delayed vacuum-confirmation queue (Protocol 38).
    /// Breaks the client SimDLL backflow deadlock when a host pumps cells to Vacuum sequentially:
    /// client disables ElementConsumer while SimDLL still diffuses neighbor gas into a newly-emptied
    /// cell; once the neighbor also empties, the host shadow already reads Vacuum on the first cell so
    /// normal delta scanning never re-sends it. Scheduling a short delayed re-confirmation (plus a second
    /// confirmation when the cell still bordered fluid, and refreshing cardinal Vacuum neighbors when a
    /// fluid cell clears) delivers a synchronized Vacuum batch in one frame so client SimDLL backflow is
    /// wiped cleanly.
    /// </summary>
    public sealed class VacuumEchoQueue
    {
        public const double FirstEchoDelaySeconds = 0.6;
        public const double SecondEchoDelaySeconds = 1.2;
        public const int DefaultMaxEntries = 2048;
        public const int DefaultMaxDrainPerTick = 64;

        private struct Entry
        {
            public double DueAt;
            public byte Remaining;
        }

        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private readonly Queue<int> _order = new Queue<int>();
        private readonly List<int> _scratch = new List<int>();
        private readonly int _maxEntries;

        public VacuumEchoQueue(int maxEntries = DefaultMaxEntries)
        {
            _maxEntries = Math.Max(16, maxEntries);
        }

        public int Count => _entries.Count;
        public long Scheduled { get; private set; }
        public long Emitted { get; private set; }
        public long Cancelled { get; private set; }
        public long Evicted { get; private set; }

        /// <summary>
        /// Schedules (or refreshes) a delayed Vacuum confirmation for <paramref name="cell"/>.
        /// Passing <paramref name="echoCount"/> = 2 emits once after <see cref="FirstEchoDelaySeconds"/>
        /// and a second time <see cref="SecondEchoDelaySeconds"/> later if the cell is still Vacuum.
        /// </summary>
        public void Schedule(int cell, double now, int echoCount = 1, double delaySeconds = FirstEchoDelaySeconds)
        {
            if (cell < 0) return;
            byte count = (byte)Math.Max(1, Math.Min(2, echoCount));
            double dueAt = now + Math.Max(0.05, delaySeconds);
            if (_entries.TryGetValue(cell, out var existing))
            {
                existing.DueAt = dueAt;
                if (count > existing.Remaining)
                    existing.Remaining = count;
                _entries[cell] = existing;
                return;
            }

            while (_entries.Count >= _maxEntries && _order.Count > 0)
            {
                int oldest = _order.Dequeue();
                if (_entries.Remove(oldest))
                    Evicted++;
            }

            _entries[cell] = new Entry { DueAt = dueAt, Remaining = count };
            _order.Enqueue(cell);
            Scheduled++;
        }

        /// <summary>Cancels any pending confirmation for <paramref name="cell"/> (e.g. cell became non-Vacuum or was repaired).</summary>
        public bool Cancel(int cell)
        {
            if (!_entries.Remove(cell))
                return false;
            Cancelled++;
            CompactOrderIfNeeded();
            return true;
        }

        /// <summary>Cancels all pending confirmations matching <paramref name="predicate"/> (e.g. a repaired chunk or swapped world).</summary>
        public int CancelWhere(Func<int, bool> predicate)
        {
            if (predicate == null || _entries.Count == 0)
                return 0;
            _scratch.Clear();
            foreach (var kv in _entries)
            {
                if (predicate(kv.Key))
                    _scratch.Add(kv.Key);
            }
            int removed = 0;
            for (int i = 0; i < _scratch.Count; i++)
            {
                if (_entries.Remove(_scratch[i]))
                {
                    Cancelled++;
                    removed++;
                }
            }
            _scratch.Clear();
            CompactOrderIfNeeded();
            return removed;
        }

        /// <summary>Marks pending confirmations matching <paramref name="predicate"/> as immediately due (e.g. before world freeze).</summary>
        public int MarkDueWhere(Func<int, bool> predicate, double now)
        {
            if (predicate == null || _entries.Count == 0)
                return 0;
            _scratch.Clear();
            foreach (var kv in _entries)
            {
                if (predicate(kv.Key))
                    _scratch.Add(kv.Key);
            }
            int updated = 0;
            for (int i = 0; i < _scratch.Count; i++)
            {
                int cell = _scratch[i];
                if (_entries.TryGetValue(cell, out var entry))
                {
                    entry.DueAt = now;
                    entry.Remaining = 1;
                    _entries[cell] = entry;
                    updated++;
                }
            }
            _scratch.Clear();
            return updated;
        }

        /// <summary>
        /// Collects up to <paramref name="maxCells"/> due entries at <paramref name="now"/> into <paramref name="dueCells"/>.
        /// Call <paramref name="isStillVacuum"/> to drop cells that are no longer Vacuum on the host without consuming quota,
        /// and optional <paramref name="isPaused"/> to hold entries belonging to paused/swapping worlds without dropping them.
        /// </summary>
        public int DrainDue(
            double now,
            int maxCells,
            List<int> dueCells,
            Func<int, bool>? isStillVacuum,
            Func<int, bool>? isPaused = null)
        {
            if (dueCells == null || maxCells <= 0 || _entries.Count == 0)
                return 0;

            _scratch.Clear();
            int collected = 0;
            foreach (var kv in _entries)
            {
                if (kv.Value.DueAt > now)
                    continue;
                int cell = kv.Key;
                if (isPaused != null && isPaused(cell))
                    continue;
                _scratch.Add(cell);
            }

            for (int i = 0; i < _scratch.Count; i++)
            {
                int cell = _scratch[i];
                if (!_entries.TryGetValue(cell, out var entry))
                    continue;
                if (isStillVacuum != null && !isStillVacuum(cell))
                {
                    _entries.Remove(cell);
                    Cancelled++;
                    continue;
                }
                if (collected >= maxCells)
                    break;

                dueCells.Add(cell);
                collected++;
                Emitted++;

                if (entry.Remaining > 1)
                {
                    entry.Remaining--;
                    entry.DueAt = now + SecondEchoDelaySeconds;
                    _entries[cell] = entry;
                }
                else
                {
                    _entries.Remove(cell);
                }
            }
            _scratch.Clear();
            CompactOrderIfNeeded();
            return collected;
        }

        public void Clear()
        {
            _entries.Clear();
            _order.Clear();
            _scratch.Clear();
        }

        public void ResetCounters()
        {
            Scheduled = Emitted = Cancelled = Evicted = 0;
        }

        private void CompactOrderIfNeeded()
        {
            if (_order.Count > _maxEntries * 2 && _order.Count > _entries.Count * 2)
            {
                _order.Clear();
                foreach (var kv in _entries)
                    _order.Enqueue(kv.Key);
            }
        }
    }
}
