using ONI_Together.DebugTools;
using Shared.Helpers;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking
{
	public static class NetIdHelper
	{
		/// <summary>
		/// Generates a deterministic NetID for a building based on its location and object layer.
		/// Range: 1,000,000,000+
		/// </summary>
		public static int GetDeterministicBuildingId(GameObject go)
		{
			using var _ = Profiler.Scope();

			if (go == null) return 0;

			int cell = Grid.PosToCell(go);
			if (!Grid.IsValidCell(cell)) return 0;

			if (!go.TryGetComponent<Building>(out var building))
				return cell.GetHashCode() ^ go.PrefabID().GetHashCode();

			return cell.GetHashCode() ^ go.PrefabID().GetHashCode() ^ building.Def.ObjectLayer.GetHashCode();
		}
		public static int GetDeterministicWorkableId(GameObject go)
		{
			using var _ = Profiler.Scope();

			if (go == null) return 0;

			int cell = Grid.PosToCell(go);
			if (!Grid.IsValidCell(cell)) return 0;

			if (!go.TryGetComponent<Workable>(out var workable))
				return 0;

			// Include cell, PrefabID, PrimaryElement.ElementID, and stable Workable metadata directly.
			// Do NOT XOR with GetDeterministicEntityId() (which also XORs PrefabID, cancelling PrefabID to 0!)
			// and do NOT include workable.workTime (changes from 0 in OnPrefabInit to 12.5 in Uprootable.OnSpawn).
			int elementHash = go.TryGetComponent<PrimaryElement>(out var pe) ? pe.ElementID.GetHashCode() : 0;
			int hash = cell.GetHashCode()
				^ go.PrefabID().GetHashCode()
				^ elementHash
				^ DeterministicHash.Hash32(workable.GetType().Name)
				^ workable.multitoolHitEffectTag.GetHashCode()
				^ workable.multitoolContext.GetHashCode();
			int breakoff = 0;
			while (NetworkIdentityRegistry.Exists(hash + breakoff))
			{
				breakoff++;
			}
			hash += breakoff;
			return hash;
		}


		public static int GetDeterministicEntityId(GameObject go, bool useBreakOff = true, bool useCell = true)
		{
			using var _ = Profiler.Scope();

			if (go == null || !go.TryGetComponent<PrimaryElement>(out var primaryElement))
				return 0;

			int cell = Grid.PosToCell(go);
			if (!Grid.IsValidCell(cell))
				return 0;

			int hash = go.PrefabID().GetHashCode();
			if (useCell)
				hash = hash ^ cell.GetHashCode();
			// Protocol 22: omit localized GetProperName() and IEEE-754 float Mass/Temperature bits
			// so cross-language peers and tiny sim-drift differences always derive identical IDs.
			hash = hash ^ primaryElement.ElementID.GetHashCode();

			int breakoff = 0;
			if (useBreakOff)
			{
				while (NetworkIdentityRegistry.Exists(hash + breakoff))
				{
					breakoff++;
				}
			}
			hash += breakoff;
			if (useBreakOff && DebugConsole.VerboseEnabled)
				DebugConsole.LogVerbose($"Registered entity {go.PrefabID().ToString()} with id: {hash}");
			return hash;
		}
	}
}
