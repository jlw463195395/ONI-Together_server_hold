using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using System.IO;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Synchronizes DLC5 natural backwall phase transitions / direct backwall data updates
	/// from host to clients (matching SimMessages.SetBackwallData).
	/// </summary>
	public class BackwallSyncPacket : IPacket
	{
		internal static bool IsApplying;

		public int Cell;
		public ushort ElementIdx;
		public float Mass;
		public float Temperature;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(Cell);
			writer.Write(ElementIdx);
			writer.Write(Mass);
			writer.Write(Temperature);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			Cell = reader.ReadInt32();
			ElementIdx = reader.ReadUInt16();
			Mass = reader.ReadSingle();
			Temperature = reader.ReadSingle();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			if (!Grid.IsValidCell(Cell))
				return;
			if (ElementLoader.elements == null || ElementIdx >= ElementLoader.elements.Count)
				return;
			if (Mass < 0f || float.IsNaN(Mass) || float.IsInfinity(Mass))
				return;

			float temp = Temperature;
			if (Mass > 0f)
			{
				if (temp <= 1f || float.IsNaN(temp) || float.IsInfinity(temp))
					temp = 293.15f;
			}
			else
			{
				temp = 0f;
			}

			bool prev = IsApplying;
			IsApplying = true;
			try
			{
				SimMessages.SetBackwallData(Cell, ElementIdx, Mass, temp);
			}
			finally
			{
				IsApplying = prev;
			}
		}
	}
}
