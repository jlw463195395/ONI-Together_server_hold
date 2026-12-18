using System;

namespace Shared.Sync
{
    /// <summary>
    /// Slice 3a, host: the cells that currently need precise, prioritised sync (door cells, dig targets, pump intakes, ...), as
    /// a fixed set with zero allocation after construction. Per cell: the host native step until which it stays hot and its
    /// <see cref="HotClass"/>; per 16x16 chunk (<see cref="EntityDigest.ChunkSize"/>, the cell scan's chunks): how many of its
    /// cells are in the set, so the hot lane skips chunks without one; and a fixed-capacity ring (16384 by default) of the
    /// cells in insertion order for expiry and eviction.
    /// <list type="bullet">
    /// <item><see cref="Promote"/>: O(1). A cell already in the set keeps its ring entry; its class rises to the higher one and
    /// its deadline moves to the later one. A full ring evicts its oldest entry (the cell closest to expiring or least
    /// recently renewed).</item>
    /// <item><see cref="ClassOf"/>: O(1), exact (a cell past its deadline is Normal even before <see cref="Expire"/> reclaims
    /// it).</item>
    /// <item><see cref="Expire"/>: O(1) per examined entry: an expired tail entry leaves the set, a still-hot one (renewed
    /// or long-lived) moves to the head.</item>
    /// </list>
    /// Steps compare with wrap-around (uint), deadlines are exclusive. Not thread-safe: the host's main thread only.
    /// </summary>
    public sealed class HotCellSet
    {
        public const int DefaultCapacity = 16384;
        public const int MaxRadius = 4;

        private uint[] _until = Array.Empty<uint>();   // 0 = not in the set (a real deadline is never 0)
        private byte[] _class = Array.Empty<byte>();
        private ushort[] _chunkCount = Array.Empty<ushort>();
        private readonly int[] _ring;
        private int _head, _count;
        private int _width, _height, _cells;

        public long Promotions, Added, Renewed, Evicted, Expired;

        public HotCellSet(int cellCount, int gridWidth, int capacity = DefaultCapacity)
        {
            _ring = new int[Math.Max(1, capacity)];
            Resize(cellCount, gridWidth);
        }

        public int Capacity => _ring.Length;
        public int Count => _count;
        public int CellCount => _cells;
        public int GridWidth => _width;

        /// <summary>Sizes the set for a grid (a new allocation only when the size changed) and empties it.</summary>
        public void Resize(int cellCount, int gridWidth)
        {
            if (cellCount < 0 || gridWidth <= 0 || (cellCount > 0 && cellCount % gridWidth != 0))
                throw new ArgumentOutOfRangeException(nameof(cellCount), "the cell count must be a multiple of the grid width");
            int height = cellCount / gridWidth;
            int chunks = cellCount == 0 ? 0 : EntityDigest.ChunkCount(gridWidth, height);
            if (_until.Length != cellCount)
            {
                _until = new uint[cellCount];
                _class = new byte[cellCount];
            }
            else
            {
                Array.Clear(_until, 0, _until.Length);
                Array.Clear(_class, 0, _class.Length);
            }
            if (_chunkCount.Length != chunks) _chunkCount = new ushort[chunks];
            else Array.Clear(_chunkCount, 0, _chunkCount.Length);
            _cells = cellCount;
            _width = gridWidth;
            _height = height;
            _head = _count = 0;
        }

        /// <summary>Empties the set (same grid).</summary>
        public void Clear()
        {
            // Only the cells in the ring can be set: clear those instead of the whole grid.
            while (_count > 0) RemoveTail(out _);
            _head = 0;
        }

        public void ResetCounters() => Promotions = Added = Renewed = Evicted = Expired = 0;

        private static bool Active(uint until, uint step) => until != 0 && (int)(until - step) > 0;

        /// <summary>The cell's class at <paramref name="step"/> (Normal when not hot or past its deadline).</summary>
        public HotClass ClassOf(int cell, uint step)
        {
            if ((uint)cell >= (uint)_cells) return HotClass.Normal;
            uint u = _until[cell];
            return Active(u, step) ? (HotClass)_class[cell] : HotClass.Normal;
        }

        public bool IsHot(int cell, uint step) => ClassOf(cell, step) != HotClass.Normal;

        /// <summary>Cells of the chunk in the set (expired ones count until <see cref="Expire"/> reclaims them).</summary>
        public int ChunkCount(int chunk) => (uint)chunk < (uint)_chunkCount.Length ? _chunkCount[chunk] : 0;

        /// <summary>
        /// Makes <paramref name="cell"/> hot as <paramref name="cls"/> for <paramref name="steps"/> native steps from
        /// <paramref name="step"/>. True when the cell entered the set (false: renewed, invalid, or Normal).
        /// </summary>
        public bool Promote(int cell, HotClass cls, uint step, uint steps)
        {
            if ((uint)cell >= (uint)_cells || cls == HotClass.Normal || steps == 0)
                return false;
            Promotions++;
            uint until = step + steps;
            if (until == 0) until = 1;
            uint current = _until[cell];
            if (current != 0)
            {
                if (!Active(current, step))
                {
                    _class[cell] = (byte)cls;
                    _until[cell] = until;
                }
                else
                {
                    if ((byte)cls > _class[cell]) _class[cell] = (byte)cls;
                    if ((int)(until - current) > 0) _until[cell] = until;
                }
                Renewed++;
                return false;
            }
            if (_count == _ring.Length)
            {
                RemoveTail(out _);
                Evicted++;
            }
            _ring[_head] = cell;
            _head = (_head + 1) % _ring.Length;
            _count++;
            _until[cell] = until;
            _class[cell] = (byte)cls;
            int chunk = EntityDigest.ChunkOf(cell, _width);
            if (_chunkCount[chunk] < ushort.MaxValue) _chunkCount[chunk]++;
            Added++;
            return true;
        }

        /// <summary>Promotes the square of <paramref name="radius"/> (0..<see cref="MaxRadius"/>) around the cell, clipped to the grid.</summary>
        public int PromoteRadius(int cell, int radius, HotClass cls, uint step, uint steps)
        {
            if ((uint)cell >= (uint)_cells) return 0;
            radius = Math.Max(0, Math.Min(MaxRadius, radius));
            int x = cell % _width, y = cell / _width, added = 0;
            int y0 = Math.Max(0, y - radius), y1 = Math.Min(_height - 1, y + radius);
            int x0 = Math.Max(0, x - radius), x1 = Math.Min(_width - 1, x + radius);
            for (int yy = y0; yy <= y1; yy++)
            {
                int row = yy * _width;
                for (int xx = x0; xx <= x1; xx++)
                    if (Promote(row + xx, cls, step, steps)) added++;
            }
            return added;
        }

        /// <summary>
        /// Examines up to <paramref name="maxChecks"/> entries from the ring's tail: expired ones leave the set, the others
        /// move to the head. Returns how many left.
        /// </summary>
        public int Expire(uint step, int maxChecks)
        {
            int checks = Math.Min(Math.Max(0, maxChecks), _count), removed = 0;
            for (int k = 0; k < checks; k++)
            {
                int tail = Tail();
                int cell = _ring[tail];
                if (!Active(_until[cell], step))
                {
                    RemoveTail(out _);
                    Expired++;
                    removed++;
                    continue;
                }
                // Still hot: rotate to the head (the slot the tail frees is the head's when the ring is full).
                _count--;
                _ring[_head] = cell;
                _head = (_head + 1) % _ring.Length;
                _count++;
            }
            return removed;
        }

        /// <summary>Counts the active cells per class (index = (int)HotClass) into <paramref name="counts"/>; O(ring).</summary>
        public void CountByClass(uint step, int[] counts)
        {
            if (counts == null || counts.Length < 4) throw new ArgumentException("four slots", nameof(counts));
            Array.Clear(counts, 0, 4);
            for (int i = 0, slot = Tail(); i < _count; i++, slot = (slot + 1) % _ring.Length)
                counts[(int)ClassOf(_ring[slot], step)]++;
        }

        private int Tail() => ((_head - _count) % _ring.Length + _ring.Length) % _ring.Length;

        private void RemoveTail(out int cell)
        {
            int tail = Tail();
            cell = _ring[tail];
            _count--;
            if ((uint)cell < (uint)_cells && _until[cell] != 0)
            {
                _until[cell] = 0;
                _class[cell] = 0;
                int chunk = EntityDigest.ChunkOf(cell, _width);
                if (_chunkCount[chunk] > 0) _chunkCount[chunk]--;
            }
        }
    }
}
