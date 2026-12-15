using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;
using System.Collections.Generic;
using System.IO;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Compact wire representation of one solid conveyor rail cell's item and flow state.
	/// Empty cells take 5 bytes; element chunks (ore/minerals/bottles) take 17 bytes without germs.
	/// </summary>
	public struct SolidConduitCellUpdate
	{
		public int Cell;
		public byte Flags;
		public int ElementHash;
		public string PrefabName;
		public float Units;
		public float Temperature;
		public byte DiseaseIdx;
		public int DiseaseCount;

		public bool HasItem => SolidConduitCellFlags.UnpackHasItem(Flags);
		public bool IsElement => SolidConduitCellFlags.UnpackIsElement(Flags);
		public bool HasDisease => SolidConduitCellFlags.UnpackHasDisease(Flags);
		public bool InitialOccupied => SolidConduitCellFlags.UnpackInitialOccupied(Flags);
		public byte FlowDirection => SolidConduitCellFlags.UnpackFlowDirection(Flags);
	}

	/// <summary>
	/// Host -> Client delta/snapshot packet for SolidConduitFlow rail contents, flow directions,
	/// and tick-edge timing so clients render smooth 60 FPS conveyor item motion and F11 overlay baskets.
	/// </summary>
	public class SolidConduitContentsPacket : IPacket
	{
		public bool IsTickEdge;
		public List<SolidConduitCellUpdate> Updates = new List<SolidConduitCellUpdate>();

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(IsTickEdge);
			int count = Updates != null ? Updates.Count : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
			{
				var u = Updates[i];
				writer.Write(u.Cell);
				writer.Write(u.Flags);
				if (u.HasItem)
				{
					if (u.IsElement)
						writer.Write(u.ElementHash);
					else
						writer.Write(u.PrefabName ?? string.Empty);

					writer.Write(u.Units);
					writer.Write(u.Temperature);

					if (u.HasDisease)
					{
						writer.Write(u.DiseaseIdx);
						writer.Write(u.DiseaseCount);
					}
				}
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			IsTickEdge = reader.ReadBoolean();
			int count = reader.ReadInt32();
			if (count < 0 || count > SolidConduitSyncRules.MaxUpdatesPerDeserialize)
			{
				Updates = new List<SolidConduitCellUpdate>();
				return;
			}

			Updates = new List<SolidConduitCellUpdate>(count);
			for (int i = 0; i < count; i++)
			{
				int cell = reader.ReadInt32();
				byte flags = reader.ReadByte();
				var update = new SolidConduitCellUpdate
				{
					Cell = cell,
					Flags = flags,
					DiseaseIdx = byte.MaxValue,
				};

				if (SolidConduitCellFlags.UnpackHasItem(flags))
				{
					if (SolidConduitCellFlags.UnpackIsElement(flags))
						update.ElementHash = reader.ReadInt32();
					else
						update.PrefabName = reader.ReadString();

					update.Units = reader.ReadSingle();
					update.Temperature = reader.ReadSingle();

					if (SolidConduitCellFlags.UnpackHasDisease(flags))
					{
						update.DiseaseIdx = reader.ReadByte();
						update.DiseaseCount = reader.ReadInt32();
					}
				}

				Updates.Add(update);
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			SolidConduitSyncer.Instance?.OnContentsReceived(this);
		}
	}
}
