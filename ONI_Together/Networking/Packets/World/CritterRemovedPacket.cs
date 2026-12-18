using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using Shared.Profiling;
using System.Collections.Generic;
using System.IO;

namespace ONI_Together.Networking.Packets.World
{
	public class CritterRemovedPacket : IPacket, IEventLanePacket
	{
		public List<int> NetIds = new List<int>();

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			int count = NetIds != null ? NetIds.Count : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
				writer.Write(NetIds[i]);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			int count = reader.ReadInt32();
			if (count < 0 || count > 4096)
				count = 0;

			NetIds = new List<int>(count);
			for (int i = 0; i < count; i++)
				NetIds.Add(reader.ReadInt32());
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			CritterRemovalSync.ApplyOnClient(this);
		}
	}
}
