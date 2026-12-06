using UnityEngine;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	public class UprootHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = new int[]
		{
			Shared.Helpers.DeterministicHash.Hash32("UprootPlant"),
			Shared.Helpers.DeterministicHash.Hash32("CancelUprootPlant"),
		};

		public int[] SupportedConfigHashes => _hashes;

		public static Uprootable FindUprootableAtCell(int cell)
		{
			if (!Grid.IsValidCell(cell)) return null;

			var plantObj = Grid.Objects[cell, (int)ObjectLayer.Plants];
			if (plantObj != null && plantObj.TryGetComponent<Uprootable>(out var plantUprootable))
				return plantUprootable;

			for (int layer = 0; layer < (int)ObjectLayer.NumLayers; layer++)
			{
				var obj = Grid.Objects[cell, layer];
				if (obj != null && obj.TryGetComponent<Uprootable>(out var uprootable))
					return uprootable;
			}
			return null;
		}

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			int hash = packet.ConfigHash;

			// The packet uses Cell to find the plant since plants don't have NetworkIdentity on the building
			// We need to find the Uprootable at the cell
			if (!Grid.IsValidCell(packet.Cell)) return false;

			// Find the plant at the cell - check the go first, then search grid objects
			Uprootable uprootable = go != null ? go.GetComponent<Uprootable>() : null;

			if (uprootable == null)
				uprootable = FindUprootableAtCell(packet.Cell);

			if (uprootable == null) return false;

			if (hash == Shared.Helpers.DeterministicHash.Hash32("UprootPlant"))
			{
				uprootable.MarkForUproot();
				return true;
			}

			if (hash == Shared.Helpers.DeterministicHash.Hash32("CancelUprootPlant"))
			{
				uprootable.OnClickCancelUproot();
				return true;
			}

			return false;
		}
	}
}
