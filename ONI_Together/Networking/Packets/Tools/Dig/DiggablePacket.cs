using ONI_Together.Networking.Packets.Architecture;
using System.IO;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Tools.Dig
{
    public class DiggablePacket : IPacket
    {
        /// <summary>
        /// Gets a value indicating whether incoming messages are currently being processed.
        /// Use in patches to prevent recursion when applying tool changes.
        /// </summary>
        public static bool ProcessingIncoming { get; private set; }

        private int             Cell;
        private int             AnimationDelay;
        private PrioritySetting Priority;
        private int             DigTypeFlags;

        public DiggablePacket()
        {
        }

        public DiggablePacket(int cell, int animationDelay, int digTypeFlags = 0)
        {
            using var _ = Profiler.Scope();

            Cell           = cell;
            AnimationDelay = animationDelay;
            DigTypeFlags   = digTypeFlags;

            // Captured once where the dig was placed. Reading it in Serialize replaced the
            // player's priority with the host's own tool priority whenever the host forwarded it.
            if (ToolMenu.Instance?.PriorityScreen != null)
                Priority = ToolMenu.Instance.PriorityScreen.GetLastSelectedPriority();
        }

        public DiggablePacket(int cell, int animationDelay, PrioritySetting priority, int digTypeFlags = 0)
        {
            using var _ = Profiler.Scope();

            Cell           = cell;
            AnimationDelay = animationDelay;
            Priority       = priority;
            DigTypeFlags   = digTypeFlags;
        }

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();

            writer.Write(Cell);
            writer.Write(AnimationDelay);
            writer.Write((int)Priority.priority_class);
            writer.Write(Priority.priority_value);
            writer.Write(DigTypeFlags);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            Cell           = reader.ReadInt32();
            AnimationDelay = reader.ReadInt32();
            Priority       = new PrioritySetting((PriorityScreen.PriorityClass)reader.ReadInt32(), reader.ReadInt32());
            DigTypeFlags   = reader.ReadInt32();
        }

        private static System.Collections.Generic.List<string> FiltersFromDigFlags(int flags)
        {
            if (flags == 0)
                return null;
            var list = new System.Collections.Generic.List<string>(2);
            if ((flags & 1) != 0)
                list.Add("TILES");
            if ((flags & 2) != 0)
                list.Add("NATURALBACKWALL");
            return list.Count > 0 ? list : null;
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            ProcessingIncoming = true;
            try
            {
                GameObject game_object;
                var filterList = FiltersFromDigFlags(DigTypeFlags);
                using (filterList != null ? ONI_Together.Commands.ToolScopes.Filters(DigTool.Instance, filterList) : null)
                    game_object = DigTool.PlaceDig(Cell, AnimationDelay);

                if (game_object == null && Grid.IsValidCell(Cell))
                    game_object = Grid.Objects[Cell, (int)ObjectLayer.DigPlacer];

                if (game_object != null && DigTypeFlags != 0 && game_object.TryGetComponent<Diggable>(out var existingDig) && existingDig.digTypeFlags != DigTypeFlags)
                    existingDig.SetDigTypeFlags(DigTypeFlags, resetChore: true);
                if (game_object == null && Grid.IsValidCell(Cell) && Grid.Solid[Cell] && Grid.Objects[Cell, (int)ObjectLayer.DigPlacer] == null)
                {
                    // DigTool.PlaceDig returns null when a Constructable occupies the cell, but host
                    // Constructable.PlaceDiggables spawns a BuildDig DigPlacer there once materials arrive.
                    bool hasConstructable = false;
                    for (int layer = 0; layer < (int)ObjectLayer.NumLayers; layer++)
                    {
                        var occ = Grid.Objects[Cell, layer];
                        if (occ != null && occ.GetComponent<Constructable>() != null)
                        {
                            hasConstructable = true;
                            break;
                        }
                    }
                    if (hasConstructable)
                    {
                        var prefab = Assets.GetPrefab(new Tag("DigPlacer"));
                        if (prefab != null)
                        {
                            Vector3 pos = Grid.CellToPosCBC(Cell, Grid.SceneLayer.Move);
                            game_object = Util.KInstantiate(prefab, pos);
                            var diggable = game_object.GetComponent<Diggable>();
                            if (diggable != null)
                            {
                                diggable.choreTypeIdHash = Db.Get().ChoreTypes.BuildDig.IdHash;
                                diggable.digTypeFlags = 1;
                            }
                            game_object.SetActive(true);
                        }
                    }
                }
                if (game_object != null)
                {
                    Prioritizable prioritizable = game_object.GetComponent<Prioritizable>();
                    // Inside the guard so PrioritizablePatch does not echo the priority back.
                    if (prioritizable != null)
                        prioritizable.SetMasterPriority(Priority);
                }
            }
            finally
            {
                ProcessingIncoming = false;
            }
        }
    }
}
