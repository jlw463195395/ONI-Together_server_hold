using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Social
{
    public class ScheduleBlockUpdatePacket : IPacket
    {

        public int ScheduleIndex;
        public int BlockIndex;
        public string GroupId;

        public static bool IsApplying = false;

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();

            writer.Write(ScheduleIndex);
            writer.Write(BlockIndex);
            writer.Write(GroupId);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            ScheduleIndex = reader.ReadInt32();
            BlockIndex = reader.ReadInt32();
            GroupId = reader.ReadString();
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (IsApplying)
                return;

            Apply();
        }

        private void Apply()
        {
            using var _ = Profiler.Scope();

            List<Schedule> schedules = ScheduleManager.Instance?.schedules;
            if (schedules == null) return;

            if (ScheduleIndex < 0 || ScheduleIndex >= schedules.Count)
            {
                ONI_Together.DebugTools.DebugConsole.LogWarning(
                    $"[ScheduleBlockUpdatePacket] Ignoring out-of-range ScheduleIndex={ScheduleIndex} (schedules.Count={schedules.Count}).");
                return;
            }

            var schedule = schedules[ScheduleIndex];
            if (schedule?.blocks == null || BlockIndex < 0 || BlockIndex >= schedule.blocks.Count)
                return;

            IsApplying = true;
            try
            {
                var groups = Db.Get().ScheduleGroups;

                var group = groups.resources.Find(g => g.Id == GroupId);
                if (group != null)
                {
                    schedule.SetBlockGroup(BlockIndex, group);
                }

            } finally
            {
                IsApplying = false;
            }

        }

    }
}
