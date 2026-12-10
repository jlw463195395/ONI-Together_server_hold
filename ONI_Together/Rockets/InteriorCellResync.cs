using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Misc.World;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Slice 1 left a gap (its doc §3.4): cell deltas the host sent for an interior's area before this client created that
	/// world are wiped by the creation's vacuum init, and nothing resends them until those cells change again. A client
	/// that has just created a host-announced interior asks for the area's cells a few seconds later (after the template
	/// stamp). Integration (m5/resync): with chunk resync on, the host queues the whole interior world as chunk repairs for
	/// that player (CellDeltaSyncer.QueueInteriorResync), which also rewrites the player's cell shadow; otherwise (resync
	/// off, legacy scan mode, or the host's chunk map does not know the world yet) it answers with the ordinary
	/// WorldDataPacket chunks of that rectangle.
	/// </summary>
	internal static class InteriorCellResync
	{
		private const float DelaySeconds = 3f;
		private const int ChunkSize = 32;

		private static readonly Dictionary<int, float> Due = new Dictionary<int, float>();

		internal static int Requested, Served, ServedByResync;

		internal static string Describe() => $"interiorCells requested={Requested} served={Served} viaResync={ServedByResync}";

		internal static void Reset() => Due.Clear();

		/// <summary>Client: the host's interior <paramref name="worldId"/> was created here.</summary>
		internal static void Schedule(int worldId)
		{
			if (!MultiplayerSession.IsClient)
				return;
			Due[worldId] = Time.unscaledTime + DelaySeconds;
		}

		internal static void ClientTick()
		{
			if (Due.Count == 0)
				return;
			float now = Time.unscaledTime;
			List<int> ready = null;
			foreach (var entry in Due)
				if (entry.Value <= now)
					(ready ??= new List<int>()).Add(entry.Key);
			if (ready == null)
				return;
			foreach (int worldId in ready)
			{
				Due.Remove(worldId);
				PacketSender.SendToHost(new RocketInteriorCellsRequestPacket { RequesterId = MultiplayerSession.LocalUserID, WorldId = worldId });
				Requested++;
			}
		}

		/// <summary>Host: the interior's rectangle as WorldDataPacket chunks to the requester.</summary>
		internal static void Serve(ulong requester, int worldId)
		{
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (world == null || !world.IsModuleInterior)
				return;
			int repairs = Networking.Synchronization.CellDeltaSyncer.QueueInteriorResync(worldId, requester);
			if (repairs > 0)
			{
				Served++;
				ServedByResync++;
				DebugConsole.Log($"[Rockets] Queued the cells of interior w{worldId} ({repairs} chunk repairs) for {requester}");
				return;
			}
			var chunks = CollectInteriorChunks(world, worldId);
			if (chunks.Count == 0)
				return;
			PacketSender.SendToPlayer(requester, new WorldDataPacket { Chunks = chunks });
			Served++;
			DebugConsole.Log($"[Rockets] Sent the cells of interior w{worldId} ({chunks.Count} chunks) to {requester}");
		}

		private static List<ChunkData> CollectInteriorChunks(WorldContainer world, int worldId)
		{
			var chunks = new List<ChunkData>();
			int gridW = Grid.WidthInCells;
			int gridH = Grid.HeightInCells;
			if (gridW <= 0 || gridH <= 0)
				return chunks;

			int startX = Mathf.Max(0, world.WorldOffset.x);
			int startY = Mathf.Max(0, world.WorldOffset.y);
			int endX = Mathf.Min(gridW, world.WorldOffset.x + world.WorldSize.x);
			int endY = Mathf.Min(gridH, world.WorldOffset.y + world.WorldSize.y);
			if (endX <= startX || endY <= startY)
				return chunks;

			for (int y0 = startY; y0 < endY; y0 += ChunkSize)
			{
				int h = Mathf.Min(ChunkSize, endY - y0);
				for (int x0 = startX; x0 < endX; x0 += ChunkSize)
				{
					int w = Mathf.Min(ChunkSize, endX - x0);
					int len = w * h;
					var chunk = new ChunkData
					{
						TileX = x0,
						TileY = y0,
						Width = w,
						Height = h,
						Tiles = new ushort[len],
						Temperatures = new float[len],
						Masses = new float[len],
						DiseaseIdx = new byte[len],
						DiseaseCount = new int[len],
					};

					bool anyInWorld = false;
					for (int j = 0; j < h; j++)
					{
						int y = y0 + j;
						int row = y * gridW;
						int chunkRow = j * w;
						for (int i = 0; i < w; i++)
						{
							int x = x0 + i;
							int idx = chunkRow + i;
							int cell = row + x;
							if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] != worldId)
							{
								// ChunkData.Apply skips cells with negative mass, preventing any bleed into adjacent worlds.
								chunk.Masses[idx] = -1f;
								continue;
							}

							anyInWorld = true;
							chunk.Tiles[idx] = Grid.ElementIdx[cell];
							chunk.Temperatures[idx] = Grid.Temperature[cell];
							chunk.Masses[idx] = Grid.Mass[cell];
							chunk.DiseaseIdx[idx] = Grid.DiseaseIdx[cell];
							chunk.DiseaseCount[idx] = Grid.DiseaseCount[cell];
						}
					}

					if (anyInWorld)
						chunks.Add(chunk);
				}
			}

			return chunks;
		}
	}

	/// <summary>Client -> host: send me the cells of rocket interior <see cref="WorldId"/> (see <see cref="InteriorCellResync"/>).</summary>
	public class RocketInteriorCellsRequestPacket : IPacket
	{
		public ulong RequesterId;
		public int WorldId = -1;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(RequesterId);
			writer.Write(WorldId);
		}

		public void Deserialize(BinaryReader reader)
		{
			RequesterId = reader.ReadUInt64();
			WorldId = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			InteriorCellResync.Serve(RequesterId, WorldId);
		}
	}
}
