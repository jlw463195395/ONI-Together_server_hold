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
    public class ScheduleAddPacket : IPacket
    {
        public string Name;
        public List<ScheduleBlock> Blocks = new List<ScheduleBlock>();
        public bool AlarmActivated;
        public bool Duplicated;
        /// <summary>M6: owner key of the new schedule ("" = shared). Appended to the wire format (protocol 12).</summary>
        public string OwnerKey = string.Empty;
        /// <summary>Protocol 22: preserves vanilla's isDefaultForBionics flag across peers for 72-block Bionic schedules.</summary>
        public bool IsDefaultForBionics;

        /// <summary>M6: the owner of the schedule being added by <see cref="Apply"/> (read by the AddSchedule/DuplicateSchedule postfix).</summary>
        public static string ApplyingOwner;

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();

            writer.Write(Name ?? string.Empty);
            writer.Write(Blocks.Count);
            foreach (ScheduleBlock block in Blocks)
            {
                writer.Write(block.name ?? string.Empty);
                writer.Write(block.GroupId ?? string.Empty);
            }
            writer.Write(AlarmActivated);
            writer.Write(Duplicated);
            writer.Write(OwnerKey ?? string.Empty);
            writer.Write(IsDefaultForBionics);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            Name = reader.ReadString();
            Blocks.Clear();
            int blocks_count = reader.ReadInt32();
            if (blocks_count < 0 || blocks_count > 256)
                return;
            for(int i = 0; i < blocks_count; i++)
            {
                string blockName = reader.ReadString();
                string groupId = reader.ReadString();
                ScheduleBlock block = new ScheduleBlock(blockName, groupId);
                Blocks.Add(block);
            }
            AlarmActivated = reader.ReadBoolean();
            Duplicated = reader.ReadBoolean();
            OwnerKey = reader.ReadString();
            IsDefaultForBionics = reader.ReadBoolean();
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

            try
            {
                IsApplying = true;
                ApplyingOwner = OwnerKey;
                if (Duplicated)
                {
                    DuplicateSchedule();
                }
                else
                {
                    AddNewSchedule();
                }
            } finally
            {
                IsApplying = false;
                ApplyingOwner = null;
            }
        }

        private void AddNewSchedule()
        {
            using var _ = Profiler.Scope();

            var scheduleGroups = Db.Get().ScheduleGroups;
            List<ScheduleGroup> groups = null;
            if (Blocks != null && Blocks.Count > 0)
            {
                groups = new List<ScheduleGroup>(Blocks.Count);
                for (int i = 0; i < Blocks.Count; i++)
                {
                    var group = scheduleGroups.Get(Blocks[i].GroupId) ?? scheduleGroups.Worktime;
                    groups.Add(group);
                }
            }

            Schedule created = ScheduleManager.Instance.AddSchedule(groups ?? scheduleGroups.allGroups, Name, AlarmActivated);
            if (created != null)
            {
                created.isDefaultForBionics = IsDefaultForBionics;
            }
        }

        private void DuplicateSchedule()
        {
            using var _ = Profiler.Scope();

            Schedule source = new Schedule(Name, Blocks, AlarmActivated);
            source.isDefaultForBionics = IsDefaultForBionics;
            Schedule created = ScheduleManager.Instance.DuplicateSchedule(source);
            if (created != null)
            {
                if (IsDefaultForBionics)
                    created.isDefaultForBionics = true;
                // DuplicateSchedule prefixes "Copy of" to the source's name, but Name already is the sender's final name.
                if (created.name != Name)
                {
                    created.name = Name;
                    ONI_Together.SharedUniverse.PlayerScheduleState.RaiseSchedulesChanged();
                }
            }
        }

        public static bool IsApplying = false;
    }
}
