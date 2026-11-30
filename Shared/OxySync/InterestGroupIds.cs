using System.Collections.Generic;

namespace Shared.OxySync
{
    /// <summary>
    /// Collision-free interest-group ids for (world, chunk) pairs. Pure math, no Unity/ONI types.
    /// <para>
    /// Layout of a chunk group id (always positive):
    /// bit 30 = 1 (marks a world-chunk id), bits 28-29 = 0 (reserved),
    /// bits 20-27 = world id (0-255), bits 10-19 = chunk y (0-1023), bits 0-9 = chunk x (0-1023).
    /// With 16-cell chunks this covers 16384 cells per axis of ONI's global grid, far beyond any cluster
    /// (the old <c>(world+1)*10000 + cy*100 + cx</c> formula collided past 1600 cells per axis).
    /// </para>
    /// <para>
    /// Ids below 2^30 are never produced, so -1 (broadcast) and small custom groups chosen by API mods
    /// through <c>[InterestGroup]</c>/<c>[SyncVar(InterestGroup = n)]</c> cannot collide with chunk groups.
    /// </para>
    /// </summary>
    public static class InterestGroupIds
    {
        public const int Broadcast = -1;

        public const int ChunkBits = 10;
        public const int WorldBits = 8;
        public const int MaxChunksPerAxis = 1 << ChunkBits;   // 1024
        public const int MaxChunkIndex = MaxChunksPerAxis - 1; // 1023
        public const int MaxWorldId = (1 << WorldBits) - 1;    // 255

        /// <summary>Bit 30: set on every world-chunk id.</summary>
        public const int ChunkTag = 1 << 30;

        private const int ChunkMask = MaxChunksPerAxis - 1;
        private const int WorldMask = MaxWorldId;
        private const int YShift = ChunkBits;
        private const int WorldShift = 2 * ChunkBits;
        // Bits 28-30 must read 100 for a chunk id; bit 31 (sign) must be clear.
        private const int TagCheckMask = unchecked((int)0xF0000000);

        /// <summary>Packs a world id and chunk coordinates. Returns false (and -1) when any part is out of range.</summary>
        public static bool TryPack(int worldId, int chunkX, int chunkY, out int groupId)
        {
            if ((uint)worldId > MaxWorldId || (uint)chunkX > MaxChunkIndex || (uint)chunkY > MaxChunkIndex)
            {
                groupId = Broadcast;
                return false;
            }

            groupId = ChunkTag | (worldId << WorldShift) | (chunkY << YShift) | chunkX;
            return true;
        }

        /// <summary>
        /// Packs after clamping the chunk coordinates into 0..1023 and the world id into 0..255.
        /// Total for any input; only out-of-grid coordinates are clamped, valid ONI cells never are.
        /// </summary>
        public static int PackClamped(int worldId, int chunkX, int chunkY)
        {
            TryPack(Clamp(worldId, MaxWorldId), Clamp(chunkX, MaxChunkIndex), Clamp(chunkY, MaxChunkIndex), out int groupId);
            return groupId;
        }

        public static bool IsChunkGroup(int groupId)
        {
            return (groupId & TagCheckMask) == ChunkTag;
        }

        public static bool TryUnpack(int groupId, out int worldId, out int chunkX, out int chunkY)
        {
            if (!IsChunkGroup(groupId))
            {
                worldId = chunkX = chunkY = -1;
                return false;
            }

            worldId = (groupId >> WorldShift) & WorldMask;
            chunkY = (groupId >> YShift) & ChunkMask;
            chunkX = groupId & ChunkMask;
            return true;
        }

        /// <summary>Chunk index of a cell coordinate; negative coordinates map to chunk 0.</summary>
        public static int ChunkOf(int cellCoordinate, int chunkSize)
        {
            if (chunkSize <= 0 || cellCoordinate <= 0)
                return 0;
            return cellCoordinate / chunkSize;
        }

        public static int ForCell(int worldId, int cellX, int cellY, int chunkSize)
        {
            return PackClamped(worldId, ChunkOf(cellX, chunkSize), ChunkOf(cellY, chunkSize));
        }

        /// <summary>
        /// Adds the group ids of every chunk overlapping the cell rectangle [xMin, xMaxExclusive) x [yMin, yMaxExclusive).
        /// Chunk coordinates are clamped to 0..1023; an empty or inverted rectangle adds nothing.
        /// </summary>
        public static void CollectRect(int worldId, int xMin, int yMin, int xMaxExclusive, int yMaxExclusive, int chunkSize, ICollection<int> into)
        {
            if (into == null || xMaxExclusive <= xMin || yMaxExclusive <= yMin || (uint)worldId > MaxWorldId)
                return;

            int scx = Clamp(ChunkOf(xMin, chunkSize), MaxChunkIndex);
            int scy = Clamp(ChunkOf(yMin, chunkSize), MaxChunkIndex);
            int ecx = Clamp(ChunkOf(xMaxExclusive - 1, chunkSize), MaxChunkIndex);
            int ecy = Clamp(ChunkOf(yMaxExclusive - 1, chunkSize), MaxChunkIndex);
            for (int cy = scy; cy <= ecy; cy++)
                for (int cx = scx; cx <= ecx; cx++)
                    into.Add(ChunkTag | (worldId << WorldShift) | (cy << YShift) | cx);
        }

        /// <summary>
        /// True when cell (x, y) lies in one of the chunks <see cref="CollectRect"/> returns for the same rectangle, i.e. in a
        /// chunk group a player whose view is that rectangle is subscribed to (same world assumed).
        /// </summary>
        public static bool ChunkOverlapsRect(int x, int y, int xMin, int yMin, int xMaxExclusive, int yMaxExclusive, int chunkSize)
        {
            if (xMaxExclusive <= xMin || yMaxExclusive <= yMin)
                return false;
            int cx = Clamp(ChunkOf(x, chunkSize), MaxChunkIndex);
            int cy = Clamp(ChunkOf(y, chunkSize), MaxChunkIndex);
            return cx >= Clamp(ChunkOf(xMin, chunkSize), MaxChunkIndex) && cx <= Clamp(ChunkOf(xMaxExclusive - 1, chunkSize), MaxChunkIndex)
                && cy >= Clamp(ChunkOf(yMin, chunkSize), MaxChunkIndex) && cy <= Clamp(ChunkOf(yMaxExclusive - 1, chunkSize), MaxChunkIndex);
        }

        /// <summary>Human-readable form for logs, the dev tools and the network overlay.</summary>
        public static string Describe(int groupId)
        {
            if (groupId == Broadcast)
                return "-1 (broadcast)";
            if (TryUnpack(groupId, out int world, out int cx, out int cy))
                return $"w{world} chunk {cx},{cy}";
            return $"custom {groupId}";
        }

        private static int Clamp(int value, int max)
        {
            if (value < 0) return 0;
            return value > max ? max : value;
        }
    }
}
