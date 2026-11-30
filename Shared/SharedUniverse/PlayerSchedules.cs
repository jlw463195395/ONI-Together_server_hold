using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>Shared: vanilla, everybody sees every schedule. PerPlayer: schedules have owners and the screen filters.</summary>
    public enum ScheduleMode
    {
        Shared = 0,
        PerPlayer = 1,
    }

    /// <summary>One schedule as the migration sees it: its owner (if any) and the owner of each assigned duplicant's world.</summary>
    public sealed class ScheduleFacts
    {
        public string? Owner;
        /// <summary>Per assigned duplicant: the owner of the world it is on (null: unclaimed world or unknown).</summary>
        public List<string?> DupeOwners = new List<string?>();
    }

    /// <summary>Copy schedule <see cref="SourceIndex"/> for <see cref="NewOwner"/> and move the listed duplicants into it.</summary>
    public sealed class ScheduleSplit
    {
        public int SourceIndex;
        public string NewOwner = string.Empty;
        /// <summary>Positions in the source's <see cref="ScheduleFacts.DupeOwners"/> list.</summary>
        public List<int> Dupes = new List<int>();
    }

    public sealed class ScheduleMigrationPlan
    {
        /// <summary>Owner per existing schedule index after the plan (null: shared).</summary>
        public List<string?> Owners = new List<string?>();
        public List<ScheduleSplit> Splits = new List<ScheduleSplit>();
    }

    public sealed class ScheduleSaveData
    {
        public const int CurrentVersion = 1;

        public int Version;
        public int Mode;
        /// <summary>Owner per schedule index at save time ("" = shared).</summary>
        public List<string> OwnerKeys = new List<string>();
        /// <summary>Schedule names at save time, to re-align when the list changed outside the mod.</summary>
        public List<string> ScheduleNames = new List<string>();

        public bool HasData => Version > 0;
    }

    /// <summary>Per-player schedules (pure): visibility, home schedule, view cycling, save alignment and old-save migration.</summary>
    public static class ScheduleRules
    {
        /// <summary>The view that shows every schedule (vanilla).</summary>
        public const string ViewAll = "*";

        public static ScheduleMode ConfiguredMode(bool sharedUniverse, bool perPlayerSetting)
        {
            return sharedUniverse && perPlayerSetting ? ScheduleMode.PerPlayer : ScheduleMode.Shared;
        }

        /// <summary>Authority: configured mode, migrating when the save has no per-player data or ran shared. Client: the host's.</summary>
        public static bool PlanLoad(bool authority, ScheduleSaveData? saved, ScheduleMode configured, out ScheduleMode mode)
        {
            bool hasData = saved != null && saved.HasData;
            if (!authority)
            {
                mode = hasData && saved!.Mode == (int)ScheduleMode.PerPlayer ? ScheduleMode.PerPlayer : ScheduleMode.Shared;
                return false;
            }
            mode = configured;
            return configured == ScheduleMode.PerPlayer && (!hasData || saved!.Mode != (int)ScheduleMode.PerPlayer);
        }

        /// <summary>
        /// Whether the screen shows a schedule in <paramref name="view"/>: everything in shared mode or the "all" view;
        /// otherwise the viewed player's schedules, shared (ownerless) ones, and any schedule holding a duplicant of theirs.
        /// </summary>
        public static bool IsVisible(ScheduleMode mode, string? view, string? scheduleOwner, bool holdsViewedPlayersDupe)
        {
            if (mode != ScheduleMode.PerPlayer || string.IsNullOrEmpty(view) || view == ViewAll)
                return true;
            if (string.IsNullOrEmpty(scheduleOwner))
                return true;
            return scheduleOwner == view || holdsViewedPlayersDupe;
        }

        /// <summary>The owner's home schedule: their lowest-index schedule, or -1.</summary>
        public static int HomeSchedule(IReadOnlyList<string?> ownersByIndex, string? owner)
        {
            if (ownersByIndex == null || string.IsNullOrEmpty(owner))
                return -1;
            for (int i = 0; i < ownersByIndex.Count; i++)
                if (ownersByIndex[i] == owner)
                    return i;
            return -1;
        }

        /// <summary>Next view after <paramref name="current"/>: each owner in order, then "all", then the first owner again.</summary>
        public static string NextView(IReadOnlyList<string> owners, string? current)
        {
            if (owners == null || owners.Count == 0)
                return ViewAll;
            if (string.IsNullOrEmpty(current) || current == ViewAll)
                return owners[0];
            for (int i = 0; i < owners.Count; i++)
                if (owners[i] == current)
                    return i + 1 < owners.Count ? owners[i + 1] : ViewAll;
            return owners[0];
        }

        /// <summary>
        /// Owners for the schedules as they are now, from what was saved: by index when the count matches, otherwise by
        /// name (each saved entry used once). Unmatched schedules are shared.
        /// </summary>
        public static List<string?> AlignSaved(IReadOnlyList<string> currentNames, ScheduleSaveData? saved)
        {
            var result = new List<string?>();
            int n = currentNames?.Count ?? 0;
            for (int i = 0; i < n; i++)
                result.Add(null);
            if (saved == null || !saved.HasData || n == 0)
                return result;
            var owners = saved.OwnerKeys ?? new List<string>();
            var names = saved.ScheduleNames ?? new List<string>();
            if (owners.Count == n)
            {
                for (int i = 0; i < n; i++)
                    result[i] = Clean(owners[i]);
                return result;
            }
            var used = new bool[owners.Count];
            for (int i = 0; i < n; i++)
            {
                for (int j = 0; j < owners.Count && j < names.Count; j++)
                {
                    if (used[j] || names[j] != currentNames![i])
                        continue;
                    used[j] = true;
                    result[i] = Clean(owners[j]);
                    break;
                }
            }
            return result;
        }

        /// <summary>
        /// First per-player run of a save: an ownerless schedule goes to the player with most duplicants in it (ties: the
        /// lower key); every other player with duplicants in it gets a copy of it (same timetable) and their duplicants move.
        /// Schedules that already have an owner keep it; duplicants on unclaimed worlds stay where they are.
        /// </summary>
        public static ScheduleMigrationPlan PlanMigration(IReadOnlyList<ScheduleFacts> schedules)
        {
            var plan = new ScheduleMigrationPlan();
            if (schedules == null)
                return plan;
            for (int index = 0; index < schedules.Count; index++)
            {
                var facts = schedules[index];
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                var dupes = facts?.DupeOwners ?? new List<string?>();
                foreach (string? o in dupes)
                {
                    string? key = Clean(o);
                    if (key != null)
                        counts[key] = counts.TryGetValue(key, out int c) ? c + 1 : 1;
                }
                string? owner = Clean(facts?.Owner);
                if (owner == null)
                {
                    foreach (var pair in counts)
                        if (owner == null || pair.Value > counts[owner] || (pair.Value == counts[owner] && string.CompareOrdinal(pair.Key, owner) < 0))
                            owner = pair.Key;
                }
                plan.Owners.Add(owner);

                var splits = new Dictionary<string, ScheduleSplit>(StringComparer.Ordinal);
                for (int d = 0; d < dupes.Count; d++)
                {
                    string? key = Clean(dupes[d]);
                    if (key == null || key == owner)
                        continue;
                    if (!splits.TryGetValue(key, out var split))
                    {
                        split = new ScheduleSplit { SourceIndex = index, NewOwner = key };
                        splits[key] = split;
                    }
                    split.Dupes.Add(d);
                }
                var ordered = new List<string>(splits.Keys);
                ordered.Sort(string.CompareOrdinal);
                foreach (string key in ordered)
                    plan.Splits.Add(splits[key]);
            }
            return plan;
        }

        public static ScheduleSaveData Capture(ScheduleMode mode, IReadOnlyList<string?> ownersByIndex, IReadOnlyList<string> names)
        {
            var data = new ScheduleSaveData { Version = ScheduleSaveData.CurrentVersion, Mode = (int)mode };
            int n = Math.Min(ownersByIndex?.Count ?? 0, names?.Count ?? 0);
            for (int i = 0; i < n; i++)
            {
                data.OwnerKeys.Add(Clean(ownersByIndex![i]) ?? string.Empty);
                data.ScheduleNames.Add(names![i] ?? string.Empty);
            }
            return data;
        }

        /// <summary>A player key, or null for empty/malformed (shared).</summary>
        public static string? Clean(string? key) => PlayerKey.TryNormalize(key, out string? k) ? k : null;
    }

    /// <summary>
    /// Schedule owners on the wire (pure payload of <c>ScheduleOwnershipPacket</c>): the mode and owner per schedule
    /// index with the schedule's name as a check. <see cref="Full"/>: the whole list (unlisted indices become shared).
    /// </summary>
    public sealed class ScheduleOwnershipSnapshot
    {
        public const byte FormatVersion = 1;
        public const int MaxSchedules = 256;

        public sealed class Entry
        {
            public int Index;
            public string OwnerKey = string.Empty;
            public string Name = string.Empty;
        }

        public ScheduleMode Mode = ScheduleMode.Shared;
        public bool Full;
        public List<Entry> Entries = new List<Entry>();

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write((int)Mode);
            writer.Write(Full);
            int n = Math.Min(Entries.Count, MaxSchedules);
            writer.Write(n);
            for (int i = 0; i < n; i++)
            {
                writer.Write(Entries[i].Index);
                writer.Write(Entries[i].OwnerKey ?? string.Empty);
                writer.Write(UniverseInfo.Clip(Entries[i].Name));
            }
        }

        public static ScheduleOwnershipSnapshot Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"schedule ownership format {version}, expected {FormatVersion}");
            var s = new ScheduleOwnershipSnapshot
            {
                Mode = reader.ReadInt32() == (int)ScheduleMode.PerPlayer ? ScheduleMode.PerPlayer : ScheduleMode.Shared,
                Full = reader.ReadBoolean(),
            };
            int n = reader.ReadInt32();
            if (n < 0 || n > MaxSchedules)
                throw new InvalidDataException($"schedule ownership lists {n} schedules (max {MaxSchedules})");
            for (int i = 0; i < n; i++)
            {
                var e = new Entry { Index = reader.ReadInt32(), OwnerKey = ScheduleRules.Clean(reader.ReadString()) ?? string.Empty, Name = UniverseInfo.Clip(reader.ReadString()) };
                if (e.Index >= 0)
                    s.Entries.Add(e);
            }
            return s;
        }

        public string Describe()
        {
            var sb = new StringBuilder();
            sb.Append("mode=").Append(Mode).Append(Full ? " full [" : " partial [");
            for (int i = 0; i < Entries.Count; i++)
            {
                if (i > 0) sb.Append("; ");
                sb.Append('#').Append(Entries[i].Index).Append(' ').Append(Entries[i].Name).Append('=')
                  .Append(Entries[i].OwnerKey.Length == 0 ? "shared" : PlayerKey.Abbreviate(Entries[i].OwnerKey));
            }
            return sb.Append(']').ToString();
        }
    }
}
