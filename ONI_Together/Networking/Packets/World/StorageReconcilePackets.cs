using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using System.Collections.Generic;
using System.IO;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Host -> clients: storage digests of the chunks of the same batch as the EntityDigestPacket sent with it
	/// (StorageReconciler). Kept apart from the entity digest so busy building buffers neither delay the entity
	/// reconciliation nor make its chunk states bigger.
	/// </summary>
	public class StorageDigestPacket : IPacket
	{
		private const int MaxChunks = 1024;
		public int GridWidth;
		public List<int> Chunks = new List<int>();
		public List<ulong> Hashes = new List<ulong>();
		public List<int> Counts = new List<int>();

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(GridWidth);
			writer.Write(Chunks.Count);
			for (int i = 0; i < Chunks.Count; i++)
			{
				writer.Write(Chunks[i]);
				writer.Write(Hashes[i]);
				writer.Write(Counts[i]);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			GridWidth = reader.ReadInt32();
			int count = reader.ReadInt32();
			if (count < 0 || count > MaxChunks) count = 0;
			for (int i = 0; i < count; i++)
			{
				Chunks.Add(reader.ReadInt32());
				Hashes.Add(reader.ReadUInt64());
				Counts.Add(reader.ReadInt32());
			}
		}

		public void OnDispatched() => StorageReconciler.OnDigest(this);
	}

	/// <summary>Client -> host: send me the storage contents of these chunks.</summary>
	public class StorageResyncRequestPacket : IPacket
	{
		private const int MaxChunks = 16;
		public ulong RequesterId;
		public List<int> Chunks = new List<int>();

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(RequesterId);
			writer.Write(Chunks.Count);
			foreach (int chunk in Chunks) writer.Write(chunk);
		}

		public void Deserialize(BinaryReader reader)
		{
			RequesterId = reader.ReadUInt64();
			int count = reader.ReadInt32();
			if (count < 0 || count > MaxChunks) count = 0;
			for (int i = 0; i < count; i++) Chunks.Add(reader.ReadInt32());
		}

		public void OnDispatched() => StorageReconciler.OnResyncRequest(this);
	}

	/// <summary>
	/// Host -> one client: every reconciled storage whose holder stands in one chunk, empty ones included (so a client
	/// item the host does not have is removed), with what a client needs to recreate each item.
	/// </summary>
	public class StorageChunkStatePacket : IPacket
	{
		private const int MaxStorages = 4096;
		private const int MaxItems = 1024;

		public struct ItemEntry
		{
			public int NetId, PrefabHash;
			/// <summary>An element chunk (ore, liquid, gas): recreated from the element, not from a prefab.</summary>
			public bool IsElement;
			public float Mass, Temperature;
			public byte DiseaseIdx;
			public int DiseaseCount;
		}

		public struct StorageEntry
		{
			public int HolderNetId;
			public byte Index;
			public List<ItemEntry> Items;
		}

		public int GridWidth, Chunk;
		public List<StorageEntry> Storages = new List<StorageEntry>();

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(GridWidth);
			writer.Write(Chunk);
			writer.Write(Storages.Count);
			foreach (var s in Storages)
			{
				writer.Write(s.HolderNetId);
				writer.Write(s.Index);
				var items = s.Items ?? new List<ItemEntry>();
				writer.Write((ushort)items.Count);
				foreach (var i in items)
				{
					writer.Write(i.NetId); writer.Write(i.PrefabHash); writer.Write(i.IsElement);
					writer.Write(i.Mass); writer.Write(i.Temperature); writer.Write(i.DiseaseIdx); writer.Write(i.DiseaseCount);
				}
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			GridWidth = reader.ReadInt32();
			Chunk = reader.ReadInt32();
			int storages = reader.ReadInt32();
			if (storages < 0 || storages > MaxStorages) return;
			for (int n = 0; n < storages; n++)
			{
				var s = new StorageEntry { HolderNetId = reader.ReadInt32(), Index = reader.ReadByte() };
				int items = reader.ReadUInt16();
				if (items > MaxItems) return;
				s.Items = new List<ItemEntry>(items);
				for (int k = 0; k < items; k++)
				{
					s.Items.Add(new ItemEntry
					{
						NetId = reader.ReadInt32(), PrefabHash = reader.ReadInt32(), IsElement = reader.ReadBoolean(),
						Mass = reader.ReadSingle(), Temperature = reader.ReadSingle(), DiseaseIdx = reader.ReadByte(), DiseaseCount = reader.ReadInt32(),
					});
				}
				Storages.Add(s);
			}
		}

		public void OnDispatched() => StorageReconciler.OnChunkState(this);
	}
}
