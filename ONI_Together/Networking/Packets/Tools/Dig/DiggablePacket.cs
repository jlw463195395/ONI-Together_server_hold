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

        public DiggablePacket()
        {
        }

        public DiggablePacket(int cell, int animationDelay)
        {
            using var _ = Profiler.Scope();

            Cell           = cell;
            AnimationDelay = animationDelay;

            // Captured once where the dig was placed. Reading it in Serialize replaced the
            // player's priority with the host's own tool priority whenever the host forwarded it.
            if (ToolMenu.Instance?.PriorityScreen != null)
                Priority = ToolMenu.Instance.PriorityScreen.GetLastSelectedPriority();
        }

        public DiggablePacket(int cell, int animationDelay, PrioritySetting priority)
        {
            using var _ = Profiler.Scope();

            Cell           = cell;
            AnimationDelay = animationDelay;
            Priority       = priority;
        }

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();

            writer.Write(Cell);
            writer.Write(AnimationDelay);
            writer.Write((int)Priority.priority_class);
            writer.Write(Priority.priority_value);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            Cell           = reader.ReadInt32();
            AnimationDelay = reader.ReadInt32();
            Priority       = new PrioritySetting((PriorityScreen.PriorityClass)reader.ReadInt32(), reader.ReadInt32());
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            ProcessingIncoming = true;
            try
            {
                GameObject game_object = DigTool.PlaceDig(Cell, AnimationDelay);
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
                Prioritizable prioritizable = game_object?.GetComponent<Prioritizable>();
                // Inside the guard so PrioritizablePatch does not echo the priority back.
                prioritizable?.SetMasterPriority(Priority);
            }
            finally
            {
                ProcessingIncoming = false;
            }
        }
    }
}
