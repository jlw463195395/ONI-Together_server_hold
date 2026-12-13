#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>
    /// Identity key for completed building reconciliation in <c>EntityReconcilerState</c>.
    /// Includes <see cref="Orientation"/> to match <see cref="EntityDigest.Building"/> so rotated
    /// bridges/buildings with diverged orientation are cleanly reconciled instead of looping.
    /// </summary>
    public readonly struct BuildingReconcileKey : IEquatable<BuildingReconcileKey>
    {
        public readonly int Cell;
        public readonly int ObjectLayer;
        public readonly string PrefabId;
        public readonly int Orientation;

        public BuildingReconcileKey(int cell, int objectLayer, string? prefabId, int orientation)
        {
            Cell = cell;
            ObjectLayer = objectLayer;
            PrefabId = prefabId ?? string.Empty;
            Orientation = orientation;
        }

        public bool Equals(BuildingReconcileKey other)
        {
            return Cell == other.Cell
                && ObjectLayer == other.ObjectLayer
                && Orientation == other.Orientation
                && string.Equals(PrefabId, other.PrefabId, StringComparison.Ordinal);
        }

        public override bool Equals(object? obj) => obj is BuildingReconcileKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int hash = Cell;
                hash = (hash * 397) ^ ObjectLayer;
                hash = (hash * 397) ^ Orientation;
                hash = (hash * 397) ^ StringComparer.Ordinal.GetHashCode(PrefabId ?? string.Empty);
                return hash;
            }
        }

        public static void ComputeDiff(
            IReadOnlyList<BuildingReconcileKey> hostBuildings,
            IReadOnlyList<BuildingReconcileKey> localBuildings,
            List<BuildingReconcileKey> toRemove,
            List<BuildingReconcileKey> toBuild)
        {
            toRemove.Clear();
            toBuild.Clear();

            var hostSet = new HashSet<BuildingReconcileKey>(hostBuildings);
            var localSet = new HashSet<BuildingReconcileKey>(localBuildings);

            for (int i = 0; i < localBuildings.Count; i++)
            {
                var k = localBuildings[i];
                if (!hostSet.Contains(k))
                    toRemove.Add(k);
            }

            for (int i = 0; i < hostBuildings.Count; i++)
            {
                var k = hostBuildings[i];
                if (!localSet.Contains(k))
                    toBuild.Add(k);
            }
        }
    }
}
