using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.Profiling;
using UnityEngine;
using ONI_Together.Networking.Components;
using Rendering;

namespace ONI_Together.Networking.Packets.Tools.Build
{
    public class BuildCompletePacket : IPacket, IEventLanePacket
    {
        private const int MaxMaterialTagCount = 64;

        private sealed class PendingReplacementSlot
        {
            public System.Action BuildAction;
        }

        private static readonly Dictionary<(int Cell, int Layer), PendingReplacementSlot> PendingReplacements =
            new Dictionary<(int Cell, int Layer), PendingReplacementSlot>();
        private static int _worldLoadEpoch;

        public static void ResetOnLevelLoad()
        {
            _worldLoadEpoch++;
            PendingReplacements.Clear();
        }

        public int Cell;
        public string PrefabID;
        public Orientation Orientation;
        public List<string> MaterialTags = new List<string>();
        public float Temperature;
        public string FacadeID = "DEFAULT_FACADE";
        public int WorkerNetId;

        // Utility buildings
        public UtilityConnections UtilityConnectionFlags;

        public ObjectLayer ObjectLayer;

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();

            writer.Write(Cell);
            writer.Write(PrefabID);
            writer.Write((int)Orientation);
            writer.Write(Temperature);
            writer.Write(FacadeID);

            writer.Write(MaterialTags.Count);
            foreach (var tag in MaterialTags)
                writer.Write(tag);

            // Write connection flags
            writer.Write((int)UtilityConnectionFlags);

            writer.Write((int)ObjectLayer);

            writer.Write(WorkerNetId);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            Cell = reader.ReadInt32();
            PrefabID = reader.ReadString();
            Orientation = (Orientation)reader.ReadInt32();
            Temperature = reader.ReadSingle();
            FacadeID = reader.ReadString();

            int count = reader.ReadInt32();
            if (count < 0 || count > MaxMaterialTagCount)
            {
                DebugConsole.LogWarning($"[BuildCompletePacket] Invalid material tag count: {count}");
                Cell = Grid.InvalidCell;
                MaterialTags = [];
                return;
            }
            MaterialTags = new List<string>(count);
            for (int i = 0; i < count; i++)
                MaterialTags.Add(reader.ReadString());

            UtilityConnectionFlags = (UtilityConnections)reader.ReadInt32();
            ObjectLayer = (ObjectLayer)reader.ReadInt32();

            WorkerNetId = reader.ReadInt32();
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (!Grid.IsValidCell(Cell))
            {
                DebugConsole.LogWarning($"[BuildCompletePacket] Invalid cell: {Cell}");
                return;
            }

            var def = Assets.GetBuildingDef(PrefabID);
            if (def == null)
            {
                DebugConsole.LogWarning($"[BuildCompletePacket] Unknown building def: {PrefabID}");
                return;
			}

			var rawTags = MaterialTags.Select(t => new Tag(t)).ToList();
			var defaultTags = def.DefaultElements();
			int requiredCount = def.CraftRecipe?.Ingredients != null && def.CraftRecipe.Ingredients.Count > 0
				? def.CraftRecipe.Ingredients.Count
				: (defaultTags != null && defaultTags.Count > 0 ? defaultTags.Count : 1);

			var tags = new List<Tag>(requiredCount);
			for (int i = 0; i < requiredCount; i++)
			{
				Tag candidate = i < rawTags.Count ? rawTags[i] : Tag.Invalid;
				bool valid = candidate.IsValid &&
					(ElementLoader.GetElement(candidate) != null || Assets.TryGetPrefab(candidate) != null);

				if (!valid)
				{
					Tag fallback = (defaultTags != null && i < defaultTags.Count && defaultTags[i].IsValid)
						? defaultTags[i]
						: (defaultTags != null && defaultTags.Count > 0 ? defaultTags[0] : SimHashes.SandStone.CreateTag());
					DebugConsole.LogWarning($"[BuildCompletePacket] Invalid or missing material tag '{candidate}' (index {i}) for {PrefabID} at cell {Cell}, using {fallback} as fallback.");
					candidate = fallback;
				}
				tags.Add(candidate);
			}


			bool isBridge = def.BuildingComplete.GetComponent<ConduitBridgeBase>() || def.BuildingComplete.GetComponent<WireUtilityNetworkLink>() || def.BuildingComplete.GetComponent<LogicUtilityNetworkLink>() || PrefabID == ContactConductivePipeBridgeConfig.ID;
			int layerIndex = (int)ObjectLayer;
            // Destroy ghost/constructable if it still exists
            GameObject existing = Grid.Objects[Cell, layerIndex];

			if (existing == null && isBridge)
			{
				bool vertical = Orientation == Orientation.R90 || Orientation == Orientation.R270;
				//todo: account for other width bridges; get the offsets from bridge width instead
				int firstToCheck = vertical ? Grid.CellAbove(Cell) : Grid.CellLeft(Cell);
				int secondToCheck = vertical ? Grid.CellBelow(Cell) : Grid.CellRight(Cell);

				existing = FindMatchingBridgeConstructable(firstToCheck, layerIndex, PrefabID)
					?? FindMatchingBridgeConstructable(secondToCheck, layerIndex, PrefabID);
			}

			// Cross-layer tile replacement (e.g. WireBridgeHighWattage on ObjectLayer.Building replacing
			// a Tile on ObjectLayer.FoundationTile): mirror Constructable.OnCompleteWork via GetReplacementCandidate.
			if (existing == null && def.TileLayer != ObjectLayer.NumLayers)
			{
				GameObject candidate = def.GetReplacementCandidate(Cell);
				if (candidate != null && candidate.GetComponent<BuildingComplete>() != null)
					existing = candidate;
			}

			// Also clean up any replacement Constructable ghost (e.g. WireBridgeHighWattage or Tile replacing an existing tile)
			if (def.ReplacementLayer != ObjectLayer.NumLayers && def.ReplacementLayer != ObjectLayer)
			{
				int replLayer = (int)def.ReplacementLayer;
				GameObject replExisting = Grid.Objects[Cell, replLayer];
				if (replExisting != null && replExisting.TryGetComponent<Constructable>(out var replConstructable) && replConstructable != null)
				{
					DeleteConstructionSite(replExisting);
					Grid.Objects[Cell, replLayer] = null;
				}
			}

            var rocketSite = ONI_Together.Rockets.RocketAssemblySync.SiteOf(existing); // deleted below, but alive this frame

            BuildingComplete existingComplete = null;
            bool shouldUseDeferredReplacement = false;

            if (existing != null)
            {
                // If the exact completed building (same prefab, orientation, primary material, and facade) is already present,
                // just ensure utility connections match without destroying and recreating it.
                if (existing.TryGetComponent<BuildingComplete>(out existingComplete) &&
                    existing.TryGetComponent<KPrefabID>(out var existingKpid) &&
                    existingKpid.PrefabTag.Name == PrefabID &&
                    existingComplete.Orientation == Orientation)
                {
                    bool sameMaterial = true;
                    if (tags != null && tags.Count > 0 && existing.TryGetComponent<PrimaryElement>(out var existingPe) && existingPe != null)
                    {
                        Tag existingTag = existingPe.Element.tag;
                        if (existingTag.GetHash() == (int)SimHashes.StableSnow)
                            existingTag = SimHashes.Snow.CreateTag();
                        sameMaterial = existingTag == tags[0];
                    }

                    string existingFacade = existing.TryGetComponent<BuildingFacade>(out var existingBf) && !string.IsNullOrEmpty(existingBf.CurrentFacade)
                        ? existingBf.CurrentFacade
                        : "DEFAULT_FACADE";
                    string targetFacade = string.IsNullOrEmpty(FacadeID) ? "DEFAULT_FACADE" : FacadeID;
                    bool sameFacade = string.Equals(existingFacade, targetFacade, System.StringComparison.Ordinal);

                    if (sameMaterial && sameFacade)
                    {
                        if ((int)UtilityConnectionFlags != 0)
                            ApplyUtilityConnections(existing, def);
                        return;
                    }
                }

                // Clean up ghost/constructable or replaced building using ONI's proper lifecycle
                // so automation port visualizers are removed synchronously. Only buildings and sites:
                // a plant growing into the cell can hold this layer instead of the site (188: a
                // SeaLettuce under a ladder), and deleting it left the site next to the finished ladder.
                if (existing.GetComponent<Building>() != null)
                {
                    if (existingComplete != null &&
                        (existing.GetComponent<SimCellOccupier>() != null || existing.GetComponent<IHaveUtilityNetworkMgr>() != null))
                    {
                        shouldUseDeferredReplacement = true;
                    }
                    else
                    {
                        DeleteConstructionSite(existing);
                        if (Grid.Objects[Cell, layerIndex] == existing)
                            Grid.Objects[Cell, layerIndex] = null;
                    }
                }
                else existing = null;
            }

            if (existing == null || existing.GetComponent<Constructable>() == null)
                RemoveShadowedConstructionSite(def);

            // Always build the completed building even if the ghost Constructable was missing on the client.
            float safeTemp = Temperature > 1f && !float.IsNaN(Temperature) && !float.IsInfinity(Temperature)
                ? Temperature
                : def.Temperature;
            string safeFacade = string.IsNullOrEmpty(FacadeID) ? "DEFAULT_FACADE" : FacadeID;

            int replacementKeyLayer = def.TileLayer != ObjectLayer.NumLayers ? (int)def.TileLayer : layerIndex;
            var replacementKey = (Cell, replacementKeyLayer);
            int targetCell = Cell;
            Orientation targetOrientation = Orientation;
            UtilityConnections targetFlags = UtilityConnectionFlags;
            string targetPrefabId = PrefabID;
            int epoch = _worldLoadEpoch;
            System.Action buildAction = () =>
            {
                if (epoch != _worldLoadEpoch || !ONI_Together.Misc.Utils.IsInGame() || !Grid.IsValidCell(targetCell))
                    return;
                BuildFinalizedObject(def, targetCell, targetOrientation, tags, safeTemp, safeFacade, rocketSite, targetFlags, targetPrefabId);
            };

            // If a replacement SimCellOccupier Vacuum callback is already in flight for this slot (rapid upgrade
            // or EntityReconciler firing mid-callback), supersede its pending buildAction so ONLY the latest
            // target building spawns once after the old tile's Vacuum callback finishes!
            if (existing == null && PendingReplacements.TryGetValue(replacementKey, out var pendingSlot))
            {
                pendingSlot.BuildAction = buildAction;
                return;
            }

            if (shouldUseDeferredReplacement && existing != null && existingComplete != null)
            {
                if (TryReplaceExistingBuilding(existing, existingComplete, def, targetCell, layerIndex, replacementKey, epoch, buildAction))
                {
                    return;
                }
            }

            BuildFinalizedObject(def, Cell, Orientation, tags, safeTemp, safeFacade, rocketSite, UtilityConnectionFlags, PrefabID);
        }

        /// <summary>
        /// Mirrors ONI's <c>Constructable.OnCompleteWork</c> replacement lifecycle for completed buildings with a
        /// <see cref="SimCellOccupier"/> (solid/mesh/airflow tiles, doors, joint plates) or <see cref="IHaveUtilityNetworkMgr"/>
        /// (wires, conduits, logic wires):
        /// 1) Fires replacement event <c>1606648047</c> so <see cref="BuildingComplete.replacingTileLayer"/> is set and
        ///    <c>OnCleanUp</c> never clears <c>Grid.Foundation</c> or unmarks the newly built tile.
        /// 2) Calls <see cref="SimCellOccupier.DestroySelf"/> (setting <c>callDestroy = false</c>) and defers
        ///    <paramref name="buildAction"/> until the old tile's Sim Vacuum callback completes (or until
        ///    <c>OnCleanUp</c> event <c>-21016276</c> when <c>DestroySelf</c> completes synchronously), preventing
        ///    both Vacuum self-destruction and end-of-frame <c>OnCleanUp</c> clobbering of <c>Grid.Foundation</c>.
        /// </summary>
        internal static bool TryReplaceExistingBuilding(
            GameObject existing,
            BuildingComplete existingComplete,
            BuildingDef newDef,
            int cell,
            int layerIndex,
            (int Cell, int Layer) replacementKey,
            int epoch,
            System.Action buildAction)
        {
            if (existing == null || existingComplete == null || newDef == null || buildAction == null)
                return false;

            bool hasOccupier = existing.TryGetComponent<SimCellOccupier>(out var oldOcc) && oldOcc != null;
            bool hasUtility = existing.GetComponent<IHaveUtilityNetworkMgr>() != null;
            if (!hasOccupier && !hasUtility)
                return false;

            if (existing.TryGetComponent<Conduit>(out var oldConduit) && oldConduit != null)
                oldConduit.GetFlowManager()?.MarkForReplacement(cell);
            else if (existing.GetComponent<SolidConduit>() != null)
                SolidConduit.GetFlowManager()?.MarkForReplacement(cell);

            if (existing.TryGetComponent<KAnimGraphTileVisualizer>(out var oldVis) && oldVis != null)
                oldVis.skipCleanup = true;

            // Notify BuildingComplete.OnObjectReplaced (1606648047) BEFORE DestroySelf / DeleteObject so
            // replacingTileLayer is set even when DestroySelf invokes its callback synchronously (e.g. MeshTile).
            var replaceParams = new Constructable.ReplaceCallbackParameters
            {
                TileLayer = newDef.TileLayer,
                Worker = null,
            };
            var boxed = Boxed<Constructable.ReplaceCallbackParameters>.Get(replaceParams);
            try
            {
                existing.Trigger(1606648047, (object)boxed);
            }
            finally
            {
                Boxed<Constructable.ReplaceCallbackParameters>.Release(boxed);
            }

            if (Grid.IsValidCell(cell))
            {
                if (Grid.Objects[cell, layerIndex] == existing)
                    Grid.Objects[cell, layerIndex] = null;
                if (existingComplete.Def != null)
                {
                    int oldObjLayer = (int)existingComplete.Def.ObjectLayer;
                    if (Grid.Objects[cell, oldObjLayer] == existing)
                        Grid.Objects[cell, oldObjLayer] = null;
                    if (existingComplete.Def.TileLayer != ObjectLayer.NumLayers)
                    {
                        int oldTileLayer = (int)existingComplete.Def.TileLayer;
                        if (Grid.Objects[cell, oldTileLayer] == existing)
                            Grid.Objects[cell, oldTileLayer] = null;
                    }
                }
            }

            var slot = new PendingReplacementSlot { BuildAction = buildAction };
            PendingReplacements[replacementKey] = slot;

            bool invoked = false;
            System.Action runOnce = () =>
            {
                if (invoked)
                    return;
                invoked = true;
                if (PendingReplacements.TryGetValue(replacementKey, out var currentSlot) && ReferenceEquals(currentSlot, slot))
                    PendingReplacements.Remove(replacementKey);
                if (epoch != _worldLoadEpoch)
                    return;
                slot.BuildAction?.Invoke();
            };

            if (hasOccupier)
            {
                bool insideDestroySelf = true;
                bool firedSynchronously = false;
                oldOcc.DestroySelf(() =>
                {
                    if (insideDestroySelf)
                        firedSynchronously = true;
                    else
                        runOnce();
                });
                insideDestroySelf = false;

                // If DestroySelf took its synchronous branch (MeshTile / AirflowTile / element mismatch),
                // wait for BuildingComplete.OnCleanUp (-21016276) so end-of-frame OnCleanUp can never wipe
                // Grid.Foundation or Grid.PreventIdleTraversal after the replacement building spawns.
                if (firedSynchronously)
                    existingComplete.Subscribe(-21016276, _ => runOnce());

                existing.DeleteObject();
                return true;
            }

            existingComplete.Subscribe(-21016276, _ => runOnce());
            existing.DeleteObject();
            return true;
        }

        private void BuildFinalizedObject(
            BuildingDef def,
            int cell,
            Orientation orientation,
            List<Tag> tags,
            float safeTemp,
            string safeFacade,
            Constructable rocketSite,
            UtilityConnections utilityConnectionFlags,
            string prefabId)
        {
            try
            {
                var builtObj = def.Build(
                    cell,
                    orientation,
                    null,
                    tags,
                    safeTemp,
                    safeFacade,
                    playsound: false,
                    GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f
                );

                // Register NetworkIdentity immediately so same-frame AssignmentPacket / BuildingConfigPacket
                // / PrioritizeStatePacket arrivals never miss the registry while OnSpawn is deferred.
                if (builtObj != null)
                {
                    builtObj.AddOrGet<ONI_Together.Networking.Components.NetworkIdentity>().RegisterIdentity();
                }

                // A rocket module joins its site's craft the way FinishConstruction makes it (NewConstruction).
                ONI_Together.Rockets.RocketAssemblySync.AfterClientBuild(builtObj, rocketSite);

                // Apply wire/pipe connections for utility buildings
                if (builtObj != null && (int)utilityConnectionFlags != 0)
                {
                    if (builtObj.TryGetComponent<KAnimGraphTileVisualizer>(out var vis))
                        ApplyUtilityConnections(vis, utilityConnectionFlags);
                }

                // Ensure tile visuals refresh immediately on clients after def.Build
                if (def.TileLayer != ObjectLayer.NumLayers)
                {
                    TileVisualizer.RefreshCell(cell, def.TileLayer, def.ReplacementLayer);
                }
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogError($"[BuildCompletePacket] Failed to build {prefabId} at cell {cell}: {ex}");
            }

            if (DebugConsole.VerboseEnabled)
                DebugConsole.LogVerbose($"[BuildCompletePacket] Finalized {prefabId} at cell {cell}");
        }

        /// <summary>
        /// Mirrors vanilla <c>Constructable.FinishConstruction</c> by setting <c>skipCleanup = true</c>
        /// on non-physical utility construction ghosts before deleting them, so <c>KAnimGraphTileVisualizer.OnCleanUp</c>
        /// does not wipe neighbor visual connections right before the completed building spawns.
        /// </summary>
        private static void DeleteConstructionSite(GameObject site)
        {
            if (site == null)
                return;
            if (site.TryGetComponent<KAnimGraphTileVisualizer>(out var oldVis) && oldVis != null && !oldVis.isPhysicalBuilding)
                oldVis.skipCleanup = true;
            site.DeleteObject();
        }

        /// <summary>The construction site of this building at this cell, when the layer lookup did not find it.</summary>
        private void RemoveShadowedConstructionSite(BuildingDef def)
        {
            foreach (var site in Object.FindObjectsByType<Constructable>(FindObjectsSortMode.None))
            {
                // Replacement sites are removed through the replacement layer above.
                if (site == null || site.IsReplacementTile || Grid.PosToCell(site) != Cell) continue;
                var building = site.GetComponent<Building>();
                if (building == null || building.Def != def) continue;
                DeleteConstructionSite(site.gameObject);
            }
        }

        private static GameObject FindMatchingBridgeConstructable(int checkCell, int layerIndex, string expectedPrefabId)
        {
            if (!Grid.IsValidCell(checkCell))
                return null;

            GameObject candidate = Grid.Objects[checkCell, layerIndex];
            if (candidate == null)
                return null;

            if (candidate.TryGetComponent<Constructable>(out _) &&
                candidate.TryGetComponent<Building>(out var building) &&
                building.Def != null &&
                building.Def.PrefabID == expectedPrefabId)
            {
                return candidate;
            }

            return null;
        }

        private void ApplyUtilityConnections(GameObject go, BuildingDef def)
        {
            // Neighbours are baked into the conduit managers
            if (go.TryGetComponent<KAnimGraphTileVisualizer>(out var vis))
            {
                vis.UpdateConnections(UtilityConnectionFlags);
                vis.Refresh();
            }
        }

        private void ApplyUtilityConnections(KAnimGraphTileVisualizer vis, UtilityConnections flags)
        {
            vis.UpdateConnections(flags);
            vis.Refresh();
        }
    }
}

