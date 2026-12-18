#nullable enable
using System;

namespace Shared.Sync
{
    /// <summary>
    /// Slice 2 (protocol 39), client: the order of the host's cell data. Every ordered WorldUpdatePacket carries the
    /// host's native frame number (HostFrame: native calls since the host process started, 200 ms steps and 0 s frames
    /// alike, since each one rebinds the Grid; finer than the step number, so changes made while paused stay ordered)
    /// and the epoch of its one world (changes with each live swap of that world).
    /// <list type="bullet">
    /// <item>An update older than what its cell already holds is dropped (<see cref="Accept"/>).</item>
    /// <item>A whole packet from before the client's last swap of its world is dropped (<see cref="AcceptPacket"/>).</item>
    /// <item>A reliable event (a dig completed) makes every host frame that cannot contain it stale (<see cref="MarkEvent"/>).</item>
    /// </list>
    /// This replaces the 2 s ReliableElemGuard: an out-of-order mass delta can no longer roll back a newer element change,
    /// and genuine drift heals with the next update instead of after a timer.
    /// </summary>
    public sealed class CellOrderFilter
    {
        /// <summary>A packet epoch that differs from the known one for this long, with no packet of the known epoch in
        /// between, is adopted (a swap the client never applied); until then such packets are dropped.</summary>
        public const double EpochAdoptSeconds = 3.0;
        public const int WorldSlots = 256;

        private uint[] _frame = Array.Empty<uint>();
        private readonly byte[] _epoch = new byte[WorldSlots];
        private readonly bool[] _known = new bool[WorldSlots];
        private readonly byte[] _otherEpoch = new byte[WorldSlots];
        private readonly double[] _otherSince = new double[WorldSlots];

        public long StaleCells, StalePackets, AdoptedEpochs, Events;

        public CellOrderFilter() => ClearWorlds();

        public int CellCount => _frame.Length;

        /// <summary>Starts over for a grid of <paramref name="cellCount"/> cells (level load, join, hard sync).</summary>
        public void Reset(int cellCount)
        {
            _frame = cellCount > 0 ? new uint[cellCount] : Array.Empty<uint>();
            ClearWorlds();
            StaleCells = StalePackets = AdoptedEpochs = Events = 0;
        }

        /// <summary>Resets when the grid size changed (a different save); cheap otherwise.</summary>
        public void EnsureSize(int cellCount)
        {
            if (_frame.Length != cellCount)
                Reset(cellCount);
        }

        private void ClearWorlds()
        {
            for (int i = 0; i < WorldSlots; i++)
            {
                _known[i] = false;
                _epoch[i] = 0;
                _otherEpoch[i] = 0;
                _otherSince[i] = double.NaN;
            }
        }

        public bool IsKnown(int world) => world >= 0 && world < WorldSlots && _known[world];

        public byte EpochOf(int world) => world >= 0 && world < WorldSlots ? _epoch[world] : (byte)0;

        /// <summary>The newest host frame applied to <paramref name="cell"/> (0 = none since the reset).</summary>
        public uint FrameOf(int cell) => (uint)cell < (uint)_frame.Length ? _frame[cell] : 0u;

        /// <summary>
        /// Packet level: false drops the whole packet. The first packet of a world sets its epoch (a client that joined
        /// after the world's last swap); afterwards only that epoch passes, until <see cref="OnWorldSwapped"/> or the
        /// <see cref="EpochAdoptSeconds"/> fallback.
        /// </summary>
        public bool AcceptPacket(int world, byte epoch, double now)
        {
            if (world < 0 || world >= WorldSlots)
                return true;
            if (!_known[world])
            {
                _known[world] = true;
                _epoch[world] = epoch;
                _otherSince[world] = double.NaN;
                return true;
            }
            if (_epoch[world] == epoch)
            {
                _otherSince[world] = double.NaN;
                return true;
            }
            if (double.IsNaN(_otherSince[world]) || _otherEpoch[world] != epoch)
            {
                _otherEpoch[world] = epoch;
                _otherSince[world] = now;
            }
            else if (now - _otherSince[world] >= EpochAdoptSeconds)
            {
                _epoch[world] = epoch;
                _otherSince[world] = double.NaN;
                AdoptedEpochs++;
                return true;
            }
            StalePackets++;
            return false;
        }

        /// <summary>Cell level: data of host frame <paramref name="frame"/> is applied unless the cell holds newer data.
        /// Equal frames carry equal values (one host Grid), so they pass.</summary>
        public bool Accept(int cell, uint frame)
        {
            if ((uint)cell >= (uint)_frame.Length)
                return true;
            if (frame < _frame[cell])
            {
                StaleCells++;
                return false;
            }
            _frame[cell] = frame;
            return true;
        }

        /// <summary>
        /// A reliable event changed <paramref name="cell"/> while the host was at native frame <paramref name="hostFrame"/>
        /// (the count after the native call in progress started). Its sim messages run in the next native frame, which the
        /// double-buffered sim returns one call later, so host data up to <paramref name="hostFrame"/> + 1 predates it.
        /// </summary>
        public void MarkEvent(int cell, uint hostFrame)
        {
            if ((uint)cell >= (uint)_frame.Length)
                return;
            uint first = hostFrame >= uint.MaxValue - 2u ? uint.MaxValue : hostFrame + 2u;
            if (first > _frame[cell])
                _frame[cell] = first;
            Events++;
        }

        /// <summary>
        /// The client applied a live swap of <paramref name="world"/> with the epoch the host now stamps on it: packets of
        /// the old epoch are dropped, and the cells of the swapped rectangle [x0, x1) x [y0, y1) start over.
        /// </summary>
        public void OnWorldSwapped(int world, byte epoch, int x0, int y0, int x1, int y1, int gridWidth)
        {
            if (world >= 0 && world < WorldSlots)
            {
                _known[world] = true;
                _epoch[world] = epoch;
                _otherSince[world] = double.NaN;
            }
            if (gridWidth <= 0)
                return;
            int xa = Math.Max(0, x0), xb = Math.Min(gridWidth, x1);
            for (int y = Math.Max(0, y0); y < y1; y++)
            {
                int row = y * gridWidth;
                for (int x = xa; x < xb; x++)
                {
                    int cell = row + x;
                    if ((uint)cell < (uint)_frame.Length)
                        _frame[cell] = 0;
                }
            }
        }
    }
}
