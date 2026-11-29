using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using System.Collections.Generic;
using System.IO;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>Host -> clients: digests of completed buildings and loose items for a batch of chunks (EntityReconciler).</summary>
	public class EntityDigestPacket : IPacket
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

		public void OnDispatched() => EntityReconciler.OnDigest(this);
	}

	/// <summary>Client -> host: send me what is in these chunks.</summary>
	public class EntityResyncRequestPacket : IPacket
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

		public void OnDispatched() => EntityReconciler.OnResyncRequest(this);
	}

	/// <summary>Host -> one client: every completed building and loose item of one chunk, with what is needed to recreate it.</summary>
	public class EntityChunkStatePacket : IPacket
	{
		private const int MaxEntries = 4096;

		public struct BuildingEntry
		{
			public int Cell, Orientation, ObjectLayer, Connections;
			public string PrefabId, Facade;
			public float Temperature;
			public List<string> Materials;
		}

		public struct ItemEntry
		{
			public int NetId, Hash;
			public bool IsElement;
			public string Name;
			public float X, Y, Z, Mass, Temperature;
			public byte DiseaseIdx;
			public int DiseaseCount;
		}

		public int GridWidth, Chunk;
		public List<BuildingEntry> Buildings = new List<BuildingEntry>();
		public List<ItemEntry> Items = new List<ItemEntry>();

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(GridWidth);
			writer.Write(Chunk);
			writer.Write(Buildings.Count);
			foreach (var b in Buildings)
			{
				writer.Write(b.Cell); writer.Write(b.Orientation); writer.Write(b.ObjectLayer); writer.Write(b.Connections);
				writer.Write(b.PrefabId ?? ""); writer.Write(b.Facade ?? ""); writer.Write(b.Temperature);
				var materials = b.Materials ?? new List<string>();
				writer.Write(materials.Count);
				foreach (var m in materials) writer.Write(m ?? "");
			}
			writer.Write(Items.Count);
			foreach (var i in Items)
			{
				writer.Write(i.NetId); writer.Write(i.Hash); writer.Write(i.IsElement); writer.Write(i.Name ?? "");
				writer.Write(i.X); writer.Write(i.Y); writer.Write(i.Z); writer.Write(i.Mass); writer.Write(i.Temperature);
				writer.Write(i.DiseaseIdx); writer.Write(i.DiseaseCount);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			GridWidth = reader.ReadInt32();
			Chunk = reader.ReadInt32();
			int buildings = reader.ReadInt32();
			if (buildings < 0 || buildings > MaxEntries) return;
			for (int n = 0; n < buildings; n++)
			{
				var b = new BuildingEntry
				{
					Cell = reader.ReadInt32(), Orientation = reader.ReadInt32(), ObjectLayer = reader.ReadInt32(), Connections = reader.ReadInt32(),
					PrefabId = reader.ReadString(), Facade = reader.ReadString(), Temperature = reader.ReadSingle(),
				};
				int materials = reader.ReadInt32();
				if (materials < 0 || materials > 64) return;
				b.Materials = new List<string>(materials);
				for (int m = 0; m < materials; m++) b.Materials.Add(reader.ReadString());
				Buildings.Add(b);
			}
			int items = reader.ReadInt32();
			if (items < 0 || items > MaxEntries) return;
			for (int n = 0; n < items; n++)
			{
				Items.Add(new ItemEntry
				{
					NetId = reader.ReadInt32(), Hash = reader.ReadInt32(), IsElement = reader.ReadBoolean(), Name = reader.ReadString(),
					X = reader.ReadSingle(), Y = reader.ReadSingle(), Z = reader.ReadSingle(), Mass = reader.ReadSingle(), Temperature = reader.ReadSingle(),
					DiseaseIdx = reader.ReadByte(), DiseaseCount = reader.ReadInt32(),
				});
			}
		}

		public void OnDispatched() => EntityReconciler.ApplyChunkState(this);
	}
}
