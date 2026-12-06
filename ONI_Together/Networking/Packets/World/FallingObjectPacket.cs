using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using System;
using System.IO;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	public class FallingObjectPacket : IPacket
	{
		public int Cell;
		public ushort ElementIndex;
		public float Mass;
		public float Temperature;
		public byte DiseaseIndex;
		public int DiseaseCount;
		public bool IsLiquid; // Helper to distinguish or debug

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(Cell);
			writer.Write(ElementIndex);
			writer.Write(Mass);
			writer.Write(Temperature);
			writer.Write(DiseaseIndex);
			writer.Write(DiseaseCount);
			writer.Write(IsLiquid);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			Cell = reader.ReadInt32();
			ElementIndex = reader.ReadUInt16();
			Mass = reader.ReadSingle();
			Temperature = reader.ReadSingle();
			DiseaseIndex = reader.ReadByte();
			DiseaseCount = reader.ReadInt32();
			IsLiquid = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
			{
				// Host logic (send to others)
				PacketSender.SendToAllClients(this);
			}
			else
			{
				// Client logic (apply)
				Apply();
			}
		}

		private void Apply()
		{
			using var _ = Profiler.Scope();

			if (!Grid.IsValidCell(Cell))
				return;
			if (ElementLoader.elements == null || ElementIndex >= ElementLoader.elements.Count)
				return;
			if (Mass <= 0f || float.IsNaN(Mass) || float.IsInfinity(Mass))
				return;
			float temperature = Temperature;
			if (temperature <= 1f || float.IsNaN(temperature) || float.IsInfinity(temperature))
				temperature = 293.15f;

			IsApplying = true;
			try
			{
				if (FallingWater.instance != null)
				{
					FallingWater.instance.AddParticle(Cell, ElementIndex, Mass, temperature, DiseaseIndex, DiseaseCount, true, false, false, false);
				}
			}
			finally
			{
				IsApplying = false;
			}
		}

		public static bool IsApplying = false;
	}
}
