using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    internal static partial class CellDeltaSyncer
    {
        /// <summary>
        /// Integration of m4/rockets-2 with m5/resync: a client that has just created a host-announced rocket interior
        /// asks for its cells (InteriorCellResync). With chunk resync on, the whole interior world is queued as chunk
        /// repairs for that player: same reliable CellChunkResyncPacket path and resync budget, and the player's cell
        /// shadow is rewritten too, so later deltas start from what the client really has (the WorldDataPacket answer
        /// left the shadow claiming cells the client's vacuum init had wiped). Returns the chunks queued; 0 when resync
        /// is off, the player has no resync state yet, or the host's chunk map does not know the world (the caller then
        /// falls back to WorldDataPacket).
        /// </summary>
        internal static int QueueInteriorResync(int world, ulong player)
        {
            if (!HighTickSettings.CellResync || _map == null) return 0;
            if (!Clients.TryGetValue(player, out var client) || client.Resync == null) return 0;
            return QueueWorldResync(client, world, Shared.Sync.CellResyncReason.World, MonotonicClock.Seconds);
        }
    }
}
