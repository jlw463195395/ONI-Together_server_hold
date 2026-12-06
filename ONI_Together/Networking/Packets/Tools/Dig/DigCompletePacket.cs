using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using System.IO;
using Shared.Profiling;
using UnityEngine;

public class DigCompletePacket : IPacket
{
	public int Cell;
	public float Mass;
	public float Temperature;
	public ushort ElementIdx;
	public byte DiseaseIdx;
	public int DiseaseCount;

	public void Serialize(BinaryWriter writer)
	{
		using var _ = Profiler.Scope();

		writer.Write(Cell);
		writer.Write(Mass);
		writer.Write(Temperature);
		writer.Write(ElementIdx);
		writer.Write(DiseaseIdx);
		writer.Write(DiseaseCount);
	}

	public void Deserialize(BinaryReader reader)
	{
		using var _ = Profiler.Scope();

		Cell = reader.ReadInt32();
		Mass = reader.ReadSingle();
		Temperature = reader.ReadSingle();
		ElementIdx = reader.ReadUInt16();
		DiseaseIdx = reader.ReadByte();
		DiseaseCount = reader.ReadInt32();
	}

	public void OnDispatched()
	{
		using var _ = Profiler.Scope();

		if (MultiplayerSession.IsHost)
			return;

		if (!Grid.IsValidCell(Cell))
			return;

		// Destroy dig placers or tile visuals
		for (int i = 0; i < (int)ObjectLayer.NumLayers; i++)
		{
			GameObject obj = Grid.Objects[Cell, i];
			if (obj != null && obj.HasTag(new Tag("DigPlacer")))
			{
				obj.DeleteObject();
			}
		}

		// Bump the reliable element-change guard so an out-of-order unreliable mass delta
		// cannot restore the just-destroyed solid tile back onto the client grid.
		ONI_Together.Networking.Packets.World.WorldUpdatePacket.MarkReliableElementChange(Cell);

		// Destroy cell via sim (idempotent if already opened)
		if (Grid.Solid[Cell])
		{
			WorldDamage.Instance.DestroyCell(Cell);
			// Trigger on solid state changed
			WorldDamage.Instance.OnSolidStateChanged(Cell);
		}
	}
}
