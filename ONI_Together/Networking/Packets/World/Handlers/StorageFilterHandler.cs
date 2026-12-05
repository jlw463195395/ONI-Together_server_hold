using UnityEngine;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles TreeFilterable buildings (storage bins, refrigerators, critter buildings).
	/// </summary>
	public class StorageFilterHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = new int[]
		{
			Shared.Helpers.DeterministicHash.Hash32("StorageFilterAdd"),
			Shared.Helpers.DeterministicHash.Hash32("StorageFilterRemove"),
			Shared.Helpers.DeterministicHash.Hash32("StorageFilterSet"),
			Shared.Helpers.DeterministicHash.Hash32("StorageSweepOnly"),
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			int hash = packet.ConfigHash;

			// Handle TreeFilterable
			var treeFilterable = go.GetComponent<TreeFilterable>();
			if (treeFilterable != null)
			{
				if (hash == Shared.Helpers.DeterministicHash.Hash32("StorageFilterAdd"))
				{
					if (packet.ConfigType == BuildingConfigType.String && !string.IsNullOrEmpty(packet.StringValue))
					{
						Tag tag = new Tag(packet.StringValue);
						treeFilterable.AddTagToFilter(tag);
						//DebugConsole.Log($"[StorageFilterHandler] Added filter tag {tag} on {go.name}");
						return true;
					}
				}

				if (hash == Shared.Helpers.DeterministicHash.Hash32("StorageFilterRemove"))
				{
					if (packet.ConfigType == BuildingConfigType.String && !string.IsNullOrEmpty(packet.StringValue))
					{
						Tag tag = new Tag(packet.StringValue);
						treeFilterable.RemoveTagFromFilter(tag);
						//DebugConsole.Log($"[StorageFilterHandler] Removed filter tag {tag} on {go.name}");
						return true;
					}
				}
			}

			// Handle Storage sweep-only
			var storage = go.GetComponent<Storage>();
			if (storage != null && hash == Shared.Helpers.DeterministicHash.Hash32("StorageSweepOnly"))
			{
				storage.SetOnlyFetchMarkedItems(packet.Value > 0.5f);
				//DebugConsole.Log($"[StorageFilterHandler] Set SweepOnly={packet.Value > 0.5f} on {go.name}");
				return true;
			}

			return false;
		}
	}
}
