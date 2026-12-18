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
			ApplyParticle(Cell, ElementIndex, Mass, Temperature, DiseaseIndex, DiseaseCount);
		}

		/// <summary>Shows one host droplet on this client (also used by FallingParticlesBatchPacket); false when invalid.</summary>
		public static bool ApplyParticle(int cell, ushort elementIndex, float mass, float temperature, byte diseaseIndex, int diseaseCount)
		{
			if (!Grid.IsValidCell(cell))
				return false;
			if (ElementLoader.elements == null || elementIndex >= ElementLoader.elements.Count)
				return false;
			if (mass <= 0f || float.IsNaN(mass) || float.IsInfinity(mass))
				return false;
			if (temperature <= 1f || float.IsNaN(temperature) || float.IsInfinity(temperature))
				temperature = 293.15f;

			IsApplying = true;
			try
			{
				if (FallingWater.instance == null)
					return false;
				FallingWater.instance.AddParticle(cell, elementIndex, mass, temperature, diseaseIndex, diseaseCount, true, false, false, false);
				return true;
			}
			finally
			{
				IsApplying = false;
			}
		}

		public static bool IsApplying = false;
	}
}
