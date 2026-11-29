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
