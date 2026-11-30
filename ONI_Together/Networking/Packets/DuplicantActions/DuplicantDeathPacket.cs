using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using Shared.Profiling;
using System.Collections.Generic;
using System.IO;

namespace ONI_Together.Networking.Packets.DuplicantActions
{
	public class DuplicantDeathPacket : IPacket
	{
		public List<int> NetIds = new List<int>();
		public List<string> DeathIds = new List<string>();

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			int count = NetIds != null ? NetIds.Count : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
			{
				writer.Write(NetIds[i]);
				string deathId = (DeathIds != null && i < DeathIds.Count) ? (DeathIds[i] ?? string.Empty) : string.Empty;
				writer.Write(deathId);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			int count = reader.ReadInt32();
			if (count < 0 || count > 4096)
				count = 0;

			NetIds = new List<int>(count);
			DeathIds = new List<string>(count);
			for (int i = 0; i < count; i++)
			{
				NetIds.Add(reader.ReadInt32());
				DeathIds.Add(reader.ReadString());
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			DuplicantDeathSync.ApplyOnClient(this);
		}
	}
}
