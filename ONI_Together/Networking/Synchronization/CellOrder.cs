using System;
using Shared.SharedUniverse;
using Shared.Sync;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Slice 2 (protocol 39): the order of host cell data, both roles. The host stamps every cell packet with its native
    /// frame number (<see cref="SimEdge.HostFrame"/>) and the epoch of the packet's one world; the client drops what
    /// is older than the cell already holds, and whole packets from before its last live swap of that world
    /// (<see cref="CellOrderFilter"/>).
    /// </summary>
    internal static class CellOrder
    {
        private static readonly byte[] HostEpochs = new byte[CellOrderFilter.WorldSlots];

        /// <summary>Client: per-cell host frame and per-world epoch of the applied host data.</summary>
        public static readonly CellOrderFilter Client = new CellOrderFilter();

        /// <summary>Client: which cell packets arrived (sent back on PlayerCursorPacket for the host's reliable latest).</summary>
        public static readonly CellAckState Ack = new CellAckState();

        /// <summary>Client: acknowledgements attached to cursor packets.</summary>
        public static long AcksSent;

        /// <summary>Host: the epoch stamped on packets of <paramref name="world"/> (0 until its first live swap).</summary>
        public static byte HostEpoch(int world) => world >= 0 && world < HostEpochs.Length ? HostEpochs[world] : (byte)0;

        /// <summary>
        /// The epoch of a live swap: 1..255 from the swap id, which the host allocates and both roles get in the payload,
        /// so no counter can drift; 0 stays "never swapped". Two swaps of one world collide only 255 swaps apart.
        /// </summary>
        public static byte EpochOfSwap(int swapId) => (byte)(((swapId % 255) + 255) % 255 + 1);

        /// <summary>LiveWorldSwapService phase 5, both roles, after the swapped world is in place.</summary>
        internal static void OnWorldLiveSwapped(int worldId, int swapId, WorldRect rect, bool isHost)
        {
            byte epoch = EpochOfSwap(swapId);
            if (isHost)
            {
                if (worldId >= 0 && worldId < HostEpochs.Length)
                    HostEpochs[worldId] = epoch;
                return;
            }
            Client.EnsureSize(Grid.CellCount);
            Client.OnWorldSwapped(worldId, epoch, rect.OffsetX, rect.OffsetY, rect.MaxXExclusive, rect.MaxYExclusive, Grid.WidthInCells);
        }

        /// <summary>netstats "cellOrder": the host frame and, on a client, what the order filter dropped.</summary>
        public static System.Collections.Generic.Dictionary<string, object> Describe() => new System.Collections.Generic.Dictionary<string, object>
        {
            ["hostFrame"] = SimEdge.HostFrame,
            ["staleCells"] = Client.StaleCells,
            ["stalePackets"] = Client.StalePackets,
            ["adoptedEpochs"] = Client.AdoptedEpochs,
            ["events"] = Client.Events,
            ["acksReceived"] = Ack.Received,
            ["ackDuplicates"] = Ack.Duplicates,
            ["ackNewStreams"] = Ack.NewStreams,
            ["acksSent"] = AcksSent,
        };

        /// <summary>Level load (both roles): the client starts over with the new grid; host epochs restart at 0.</summary>
        public static void ResetOnLevelLoad()
        {
            Array.Clear(HostEpochs, 0, HostEpochs.Length);
            Client.Reset(0);
            Ack.Reset();
        }
    }
}
