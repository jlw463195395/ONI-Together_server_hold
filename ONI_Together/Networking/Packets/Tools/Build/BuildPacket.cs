using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using Steamworks;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.Profiling;
using UnityEngine;
using static PathFinder;
using static STRINGS.MISC;

namespace ONI_Together.Networking.Packets.Tools.Build
{
    public class BuildPacket : IPacket
    {
        private const int MaxMaterialTagCount = 64;

        private string PrefabID;
        private int Cell;
        private Orientation Orientation;
        private List<string> MaterialTags = new List<string>();
        private PrioritySetting Priority;
        private ObjectLayer ObjectLayer;
        private bool InstantBuild;
        private string FacadeID = "DEFAULT_FACADE";

        public BuildPacket()
        {
        }

        public BuildPacket(string prefabID, int cell, Orientation orientation, IEnumerable<Tag> materials, ObjectLayer objectLayer, bool instantBuild = false, string facadeID = "DEFAULT_FACADE")
        {
            using var _ = Profiler.Scope();

            PrefabID = prefabID;
            Cell = cell;
            Orientation = orientation;
            MaterialTags = materials.Select(t => t.ToString()).ToList();
            InstantBuild = instantBuild;
            FacadeID = string.IsNullOrEmpty(facadeID) ? "DEFAULT_FACADE" : facadeID;

            if (PlanScreen.Instance)
                Priority = PlanScreen.Instance.GetBuildingPriority();

            ObjectLayer = objectLayer;
        }

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();

            writer.Write(PrefabID);
            writer.Write(Cell);
            writer.Write((int)Orientation);
            writer.Write(MaterialTags.Count);
            foreach (var tag in MaterialTags)
                writer.Write(tag);

            writer.Write((int)Priority.priority_class);
            writer.Write(Priority.priority_value);

            writer.Write((int)ObjectLayer);
            writer.Write(InstantBuild);
            writer.Write(string.IsNullOrEmpty(FacadeID) ? "DEFAULT_FACADE" : FacadeID);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            PrefabID = reader.ReadString();
            Cell = reader.ReadInt32();
            Orientation = (Orientation)reader.ReadInt32();
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxMaterialTagCount)
            {
                DebugConsole.LogWarning($"[BuildPacket] Invalid material tag count: {count}");
                Cell = Grid.InvalidCell;
                MaterialTags = [];
                return;
            }
            MaterialTags = new List<string>();
            for (int i = 0; i < count; i++)
                MaterialTags.Add(reader.ReadString());

            Priority = new PrioritySetting((PriorityScreen.PriorityClass)reader.ReadInt32(), reader.ReadInt32());
            ObjectLayer = (ObjectLayer)reader.ReadInt32();
            InstantBuild = reader.ReadBoolean();
            FacadeID = reader.ReadString();
            if (string.IsNullOrEmpty(FacadeID))
                FacadeID = "DEFAULT_FACADE";
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();
            using var mirrorScope = ONI_Together.Networking.Synchronization.ClientSimWriteFilter.Enter(Shared.Sync.MirrorWriteScope.HostCells); // Slice 4a: a build the host placed

            if (!Grid.IsValidCell(Cell))
            {
                DebugConsole.LogWarning($"[BuildPacket] Invalid cell: {Cell}");
                return;
            }

            var def = Assets.GetBuildingDef(PrefabID);
            if (def == null)
            {
                DebugConsole.LogWarning($"[BuildPacket] Unknown building def: {PrefabID}");
                return;
            }

            var selected_elements = MaterialTags.Select(t => TagManager.Create(t)).ToList();
            Vector3 pos = Grid.CellToPosCBC(Cell, Grid.SceneLayer.Building);

            GameObject builtItem;
            if (InstantBuild)
                builtItem = InstantBuildBuilding(def, selected_elements, pos);
            else
                builtItem = QueueBuild(def, selected_elements, pos);

            if (builtItem == null && def.ReplacementLayer != ObjectLayer.NumLayers)
                builtItem = HandleReplacementInstant(def, pos, selected_elements) ?? HandleReplacementQueued(def, pos, selected_elements);

            SetPriority(builtItem);
            if (builtItem != null)
            {
                var id = builtItem.AddOrGet<ONI_Together.Networking.Components.NetworkIdentity>();
                if (id.NetId == 0)
                    id.RegisterIdentity();
                DebugConsole.Log("[BuildPacket] Built item " + def);
            }
        }

        private string SafeFacade => string.IsNullOrEmpty(FacadeID) ? "DEFAULT_FACADE" : FacadeID;

        private GameObject QueueBuild(BuildingDef def, List<Tag> selected_elements, Vector3 pos)
        {
            GameObject visualizer = Util.KInstantiate(def.BuildingPreview, pos);
            ONI_Together.Commands.SitePlacer.PreparePreview(visualizer, Orientation);
            // restrictToActiveWorld: false plus ActiveWorldOf(Cell) so remote asteroid placements succeed on clients too.
            GameObject placed;
            using (ONI_Together.Commands.ToolScopes.ActiveWorldOf(Cell))
                placed = def.TryPlace(visualizer, pos, Orientation, selected_elements, SafeFacade, false);
            UnityEngine.Object.Destroy(visualizer);
            return placed;
        }

        private GameObject HandleReplacementQueued(BuildingDef def, Vector3 pos, List<Tag> selected_elements)
        {
            if (InstantBuild)
                return null;

            GameObject replacementCandidate = def.GetReplacementCandidate(Cell);
            if (replacementCandidate == null || def.IsReplacementLayerOccupied(Cell))
                return null;

            BuildingComplete component = replacementCandidate.GetComponent<BuildingComplete>();
            if (component == null || !component.Def.Replaceable || !def.CanReplace(replacementCandidate))
                return null;

            Tag tag = replacementCandidate.GetComponent<PrimaryElement>().Element.tag;
            if (tag.GetHash() == (int)SimHashes.StableSnow)
                tag = SimHashes.Snow.CreateTag();
            string existingFacade = replacementCandidate.TryGetComponent<BuildingFacade>(out var bf) && !string.IsNullOrEmpty(bf.CurrentFacade)
                ? bf.CurrentFacade
                : "DEFAULT_FACADE";
            if (component.Def == def && selected_elements[0] == tag && string.Equals(existingFacade, SafeFacade, System.StringComparison.Ordinal))
                return null;

            GameObject visualizer = Util.KInstantiate(def.BuildingPreview, pos);
            ONI_Together.Commands.SitePlacer.PreparePreview(visualizer, Orientation);
            GameObject builtItem;
            using (ONI_Together.Commands.ToolScopes.ActiveWorldOf(Cell))
                builtItem = def.TryReplaceTile(visualizer, pos, Orientation, selected_elements, SafeFacade);
            UnityEngine.Object.Destroy(visualizer);
            if (builtItem != null)
                Grid.Objects[Cell, (int)def.ReplacementLayer] = builtItem;
            return builtItem;
        }

        private GameObject InstantBuildBuilding(BuildingDef def, List<Tag> selected_elements, Vector3 pos)
        {
            GameObject visualizer = Util.KInstantiate(def.BuildingPreview, pos);
            ONI_Together.Commands.SitePlacer.PreparePreview(visualizer, Orientation);
            try
            {
                using (ONI_Together.Commands.ToolScopes.ActiveWorldOf(Cell))
                {
                    if (!def.IsValidBuildLocation(visualizer, pos, Orientation) || !def.IsValidPlaceLocation(visualizer, pos, Orientation, out _))
                        return null;

                    if (def.ObjectLayer == ObjectLayer.Building)
                    {
                        def.RunOnArea(Cell, Orientation, offset_cell =>
                        {
                            if (Uprootable.CanUproot(Grid.Objects[offset_cell, (int)def.ObjectLayer], out var uprootable))
                                uprootable.CompleteWork(null);
                        });
                    }
                    else if (def.ObjectLayer == ObjectLayer.Backwall)
                    {
                        def.RunOnArea(Cell, Orientation, offset_cell =>
                        {
                            if (BackwallManager.HasBackwall(offset_cell))
                                SimMessages.Dig(offset_cell, -1, skipEvent: true, backwall: true);
                        });
                    }

                    float temp = Mathf.Min(def.Temperature, ElementLoader.GetMinMeltingPointAmongElements(selected_elements) - 10f);
                    return def.Build(Cell, Orientation, null, selected_elements, temp, SafeFacade, playsound: false, GameClock.Instance.GetTime());
                }
            }
            finally
            {
                if (visualizer != null)
                    UnityEngine.Object.Destroy(visualizer);
            }
        }

        private GameObject HandleReplacementInstant(BuildingDef def, Vector3 pos, List<Tag> selected_elements)
        {
            if (!InstantBuild)
                return null;

            GameObject replacementCandidate = def.GetReplacementCandidate(Cell);
            if (replacementCandidate == null || def.IsReplacementLayerOccupied(Cell))
                return null;

            BuildingComplete component = replacementCandidate.GetComponent<BuildingComplete>();
            if (component == null || !component.Def.Replaceable || !def.CanReplace(replacementCandidate))
                return null;

            Tag tag = replacementCandidate.GetComponent<PrimaryElement>().Element.tag;
            if (tag.GetHash() == (int)SimHashes.StableSnow)
                tag = SimHashes.Snow.CreateTag();
            string existingFacade = replacementCandidate.TryGetComponent<BuildingFacade>(out var bf) && !string.IsNullOrEmpty(bf.CurrentFacade)
                ? bf.CurrentFacade
                : "DEFAULT_FACADE";
            if (component.Def == def && selected_elements[0] == tag && string.Equals(existingFacade, SafeFacade, System.StringComparison.Ordinal))
                return null;

            GameObject visualizer = Util.KInstantiate(def.BuildingPreview, pos);
            ONI_Together.Commands.SitePlacer.PreparePreview(visualizer, Orientation);
            try
            {
                using (ONI_Together.Commands.ToolScopes.ActiveWorldOf(Cell))
                {
                    if (!def.IsValidBuildLocation(visualizer, pos, Orientation, replace_tile: true) ||
                        !def.IsValidPlaceLocation(visualizer, pos, Orientation, replace_tile: true, out _))
                        return null;

                    ONI_Together.Commands.SitePlacer.DestroyReplacementCandidates(def, Cell, Orientation, replacementCandidate);
                    float temp = Mathf.Min(def.Temperature, ElementLoader.GetMinMeltingPointAmongElements(selected_elements) - 10f);
                    return def.Build(Cell, Orientation, null, selected_elements, temp, SafeFacade, playsound: false, GameClock.Instance.GetTime());
                }
            }
            finally
            {
                if (visualizer != null)
                    UnityEngine.Object.Destroy(visualizer);
            }
        }

        private void SetPriority(GameObject gameObject)
        {
            if (gameObject == null)
                return;

            Prioritizable prioritizable = gameObject?.GetComponent<Prioritizable>();
            prioritizable?.SetMasterPriority(Priority);
        }

    }
}
