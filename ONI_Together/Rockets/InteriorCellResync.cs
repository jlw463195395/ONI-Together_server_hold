using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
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
			int chunksX = (world.WorldSize.x + ChunkSize - 1) / ChunkSize;
			int chunksY = (world.WorldSize.y + ChunkSize - 1) / ChunkSize;
			var chunks = Utils.CollectChunks(world.WorldOffset.x, world.WorldOffset.y, ChunkSize, chunksX, chunksY);
			PacketSender.SendToPlayer(requester, new WorldDataPacket { Chunks = chunks });
			Served++;
			DebugConsole.Log($"[Rockets] Sent the cells of interior w{worldId} ({chunks.Count} chunks) to {requester}");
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
