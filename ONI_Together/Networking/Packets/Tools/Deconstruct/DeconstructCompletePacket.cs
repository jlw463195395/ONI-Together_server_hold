using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using System.IO;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Tools.Deconstruct
{
	public class DeconstructCompletePacket : IPacket, IEventLanePacket
	{
		internal static bool IsApplying;

		public int Cell, ObjectLayer;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(Cell);
			writer.Write(ObjectLayer);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			Cell = reader.ReadInt32();
			ObjectLayer = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!Grid.IsValidCell(Cell))
				return;

			GameObject go = Grid.Objects[Cell, ObjectLayer];
			if (go == null)
			{
				// Bridges (WireBridge, ConduitBridge, LogicBridge, etc.) do not occupy their natural center cell
				// on Def.ObjectLayer; probe the 4 cardinal endpoint neighbors for a Building whose NaturalBuildingCell() == Cell.
				go = FindBridgeAtNeighbor(Grid.CellLeft(Cell), ObjectLayer, Cell)
					?? FindBridgeAtNeighbor(Grid.CellRight(Cell), ObjectLayer, Cell)
					?? FindBridgeAtNeighbor(Grid.CellAbove(Cell), ObjectLayer, Cell)
					?? FindBridgeAtNeighbor(Grid.CellBelow(Cell), ObjectLayer, Cell);
			}
			if (go == null)
				return;

			if (go.TryGetComponent<Deconstructable>(out var deconstructable))
			{
				if (!deconstructable.HasBeenDestroyed)
				{
					DebugConsole.Log($"[DeconstructCompletePacket] Removing deconstructed object at cell {Cell} on objectlayer {ObjectLayer} on client.");
					// Material drops are host authoritative. Running the full deconstruction
					// path again can access storage after cleanup (the coat rack crash).
					DeleteAuthoritative(go);
				}
			}
			else if (go.GetComponent<BuildingComplete>() != null || go.GetComponent<Constructable>() != null)
			{
				DebugConsole.Log($"[DeconstructCompletePacket] Removing destroyed building at cell {Cell} on objectlayer {ObjectLayer} on client.");
				DeleteAuthoritative(go);
			}
		}

		private static GameObject FindBridgeAtNeighbor(int neighborCell, int layer, int centerCell)
		{
			if (!Grid.IsValidCell(neighborCell))
				return null;
			var candidate = Grid.Objects[neighborCell, layer];
			if (candidate == null)
				return null;
			var building = candidate.GetComponent<Building>();
			return building != null && building.NaturalBuildingCell() == centerCell ? candidate : null;
		}

		private void DeleteAuthoritative(GameObject go)
		{
			bool prevApplying = IsApplying;
			bool prevConfig = BuildingConfigPacket.IsApplyingPacket;
			IsApplying = true;
			BuildingConfigPacket.IsApplyingPacket = true;
			try
			{
				using (CommandGuards.Apply())
				{
					go.DeleteObject();
					if (Grid.Objects[Cell, ObjectLayer] == go)
						Grid.Objects[Cell, ObjectLayer] = null;
				}
			}
			finally
			{
				BuildingConfigPacket.IsApplyingPacket = prevConfig;
				IsApplying = prevApplying;
			}
		}
	}
}
