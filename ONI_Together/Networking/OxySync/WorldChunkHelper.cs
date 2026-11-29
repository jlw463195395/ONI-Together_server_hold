using Shared.OxySync;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.OxySync
{
	/// <summary>
	/// Maps cells to chunk interest groups. The id packing lives in <see cref="InterestGroupIds"/>
	/// (pure, covered by core tests): world in the high bits, 10 bits per chunk axis, so ids stay unique
	/// across ONI's whole global grid (the old (world+1)*10000 + cy*100 + cx formula collided past 1600 cells).
	/// Chunk coordinates are those of the global grid, shared with the entity reconciliation's digests
	/// (<see cref="Shared.Sync.EntityDigest"/>): group (w, cx, cy) is world w's part of reconciliation chunk (cx, cy).
	/// </summary>
	public static class WorldChunkHelper
	{
		public static int ChunkSize { get; set; } = Shared.Sync.EntityDigest.ChunkSize;

		public static (int cx, int cy) CellToChunk(int cell)
		{
			Grid.CellToXY(cell, out int x, out int y);
			return (InterestGroupIds.ChunkOf(x, ChunkSize), InterestGroupIds.ChunkOf(y, ChunkSize));
		}

		public static (int cx, int cy) PosToChunk(Vector3 pos)
		{
			Grid.PosToXY(pos, out int x, out int y);
			return (InterestGroupIds.ChunkOf(x, ChunkSize), InterestGroupIds.ChunkOf(y, ChunkSize));
		}

		/// <summary>Out-of-range chunk coordinates (only possible outside the grid) are clamped.</summary>
		public static int GetGroupId(int worldId, int cx, int cy)
		{
			return InterestGroupIds.PackClamped(worldId, cx, cy);
		}

		public static int GetGroupId(int worldId, int cell)
		{
			Grid.CellToXY(cell, out int x, out int y);
			return InterestGroupIds.ForCell(worldId, x, y, ChunkSize);
		}

		public static int GetGroupId(int worldId, Vector3 pos)
		{
			Grid.PosToXY(pos, out int x, out int y);
			return InterestGroupIds.ForCell(worldId, x, y, ChunkSize);
		}

		/// <summary>Chunk groups overlapping [xMin, xMax) x [yMin, yMax), clipped to the grid.</summary>
		public static IEnumerable<int> GetChunkGroupIdsInRect(int worldId, int xMin, int yMin, int xMax, int yMax)
		{
			var ids = new List<int>();
			InterestGroupIds.CollectRect(worldId,
				Mathf.Max(0, xMin), Mathf.Max(0, yMin),
				Mathf.Min(xMax, Grid.WidthInCells), Mathf.Min(yMax, Grid.HeightInCells),
				ChunkSize, ids);
			return ids;
		}

		public static string DescribeGroup(int groupId) => InterestGroupIds.Describe(groupId);
	}
}
