using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using System.IO;
using Shared.Profiling;
using UnityEngine;

public class DigCompletePacket : IPacket, ONI_Together.Networking.Packets.Architecture.IEventLanePacket
{
	public int Cell;
	public float Mass;
	public float Temperature;
	public ushort ElementIdx;
	public byte DiseaseIdx;
	public int DiseaseCount;
	public bool Backwall;
	/// <summary>Protocol 39: the host's native frame number when the dig completed (SimEdge.HostFrame); host cell data
	/// that cannot contain the dig yet is dropped on the client (CellOrderFilter.MarkEvent).</summary>
	public uint HostFrame = ONI_Together.Networking.Synchronization.SimEdge.HostFrame;

	public void Serialize(BinaryWriter writer)
	{
		using var _ = Profiler.Scope();

		writer.Write(Cell);
		writer.Write(Mass);
		writer.Write(Temperature);
		writer.Write(ElementIdx);
		writer.Write(DiseaseIdx);
		writer.Write(DiseaseCount);
		writer.Write(Backwall);
		writer.Write(HostFrame);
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
		Backwall = reader.ReadBoolean();
		HostFrame = reader.ReadUInt32();
	}

	public void OnDispatched()
	{
		using var _ = Profiler.Scope();

		if (MultiplayerSession.IsHost)
			return;
		using var mirrorScope = ONI_Together.Networking.Synchronization.ClientSimWriteFilter.Enter(Shared.Sync.MirrorWriteScope.HostCells); // Slice 4a: the host's dig

		if (!Grid.IsValidCell(Cell))
			return;

		bool hasBackwall = BackwallManager.HasBackwall(Cell);

		// Destroy dig placers or tile visuals unless a foreground-only dig finished and the placer
		// still intends to dig an underlying DLC5 natural backwall in this cell.
		for (int i = 0; i < (int)ObjectLayer.NumLayers; i++)
		{
			GameObject obj = Grid.Objects[Cell, i];
			if (obj != null && obj.HasTag(new Tag("DigPlacer")))
			{
				if (!Backwall && hasBackwall && obj.TryGetComponent<Diggable>(out var diggable) && diggable.WillDigBackwall())
					continue;
				obj.DeleteObject();
			}
		}

		// Protocol 39: host cell data from before the dig (an out-of-order unreliable delta) can no longer restore
		// the just-destroyed solid tile onto the client grid.
		ONI_Together.Networking.Packets.World.WorldUpdatePacket.MarkCellEvent(Cell, HostFrame);

		if (Backwall)
		{
			// Destroy DLC5 natural backwall via sim without firing a duplicate client OnDigComplete/drop.
			if (hasBackwall)
			{
				SimMessages.Dig(Cell, -1, skipEvent: true, backwall: true);
			}
			else if (Grid.Solid[Cell])
			{
				WorldDamage.Instance.DestroyCell(Cell);
				WorldDamage.Instance.OnSolidStateChanged(Cell);
			}
		}
		else if (Grid.Solid[Cell])
		{
			// Destroy foreground solid cell via sim (idempotent if already opened)
			WorldDamage.Instance.DestroyCell(Cell);
			// Trigger on solid state changed
			WorldDamage.Instance.OnSolidStateChanged(Cell);
		}
	}
}
