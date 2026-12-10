using ONI_Together.Misc;
using ONI_Together.Misc.World;
using ONI_Together.Networking.Packets.Architecture;
using System.IO;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World
{
	public class SaveFileChunkPacket : IPacket, IPriorityPacket, IAllowedWithoutWorldPacket
	{
		private const int MaxChunkBytes = 2 * 1024 * 1024;

		public string FileName;
		public int Offset;
		public int TotalSize;
		public byte[] Chunk;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(FileName ?? string.Empty);
			writer.Write(Offset);
			writer.Write(TotalSize);
			var chunk = Chunk ?? System.Array.Empty<byte>();
			writer.Write(chunk.Length);
			writer.Write(chunk);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			FileName = reader.ReadString();
			Offset = reader.ReadInt32();
			TotalSize = reader.ReadInt32();
			int length = reader.ReadInt32();
			if (length < 0 || length > MaxChunkBytes)
				throw new InvalidDataException($"[SaveFileChunkPacket] Invalid chunk length: {length}");
			Chunk = reader.ReadBytes(length);
			if (Chunk.Length != length)
				throw new EndOfStreamException($"[SaveFileChunkPacket] Truncated chunk: expected {length}, got {Chunk.Length}");
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			if (Utils.IsInGame()
				&& !GameClient.IsHardSyncInProgress
				&& !GameClient.IsWaitingForHostReload
				&& !SaveChunkAssembler.IsExpectingTransfer)
			{
				return;
			}

			SaveChunkAssembler.ReceiveChunk(this);
		}
	}
}
