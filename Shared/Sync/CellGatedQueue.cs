using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>
    /// Holds items until their cell opens or their wait runs out, in arrival order, with a fixed
    /// capacity. The client parks drops here that the host spawned in a cell it has already dug: in a
    /// cell the client still sees as solid ONI entombs the drop and folds its mass back into the cell.
    /// </summary>
    public sealed class CellGatedQueue<T>
    {
        private struct Entry
        {
            public T Item;
            public int Cell;
            public double Deadline;
        }

        private readonly List<Entry> _entries = new List<Entry>();
        private readonly int _capacity;
        private readonly double _waitSeconds;

        public CellGatedQueue(int capacity, double waitSeconds)
        {
            if (capacity <= 0) throw new ArgumentOutOfRangeException(nameof(capacity));
            if (!(waitSeconds > 0)) throw new ArgumentOutOfRangeException(nameof(waitSeconds));
            _capacity = capacity;
            _waitSeconds = waitSeconds;
        }

        public int Count => _entries.Count;

        /// <summary>False when the queue is full; the caller then handles the item right away.</summary>
        public bool Enqueue(T item, int cell, double now)
        {
            if (_entries.Count >= _capacity) return false;
            _entries.Add(new Entry { Item = item, Cell = cell, Deadline = now + _waitSeconds });
            return true;
        }

        /// <summary>
        /// Moves every item whose cell is open, or whose wait ran out (Expired), to <paramref name="ready"/>
        /// in arrival order and returns how many moved.
        /// </summary>
        public int Drain(Func<int, bool> isOpen, double now, List<(T Item, int Cell, bool Expired)> ready)
        {
            int moved = 0;
            for (int i = 0; i < _entries.Count;)
            {
                var entry = _entries[i];
                bool open = isOpen(entry.Cell);
                if (!open && now < entry.Deadline)
                {
                    i++;
                    continue;
                }
                ready.Add((entry.Item, entry.Cell, !open));
                _entries.RemoveAt(i);
                moved++;
            }
            return moved;
        }

        /// <summary>True when a parked item matches <paramref name="predicate"/>.</summary>
        public bool Any(Func<T, bool> predicate)
        {
            if (predicate == null) return false;
            for (int i = 0; i < _entries.Count; i++)
                if (predicate(_entries[i].Item))
                    return true;
            return false;
        }

        public void Clear() => _entries.Clear();
    }
}
