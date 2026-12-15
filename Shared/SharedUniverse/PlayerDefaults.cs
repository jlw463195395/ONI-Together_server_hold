using System;
using System.Collections.Generic;
using System.IO;

namespace Shared.SharedUniverse
{
    public enum PlayerDefaultsAction : byte
    {
        SetPersonalPriority = 1,
        ResetPersonalPriorities = 2,
        SetConsumablePermitted = 3,
        SetAdvancedPersonalPriorities = 4,
        SetAutoDisinfect = 5,
        SetWorldPinnedResource = 6,
        SetWorldNotifyResource = 7,
        ClearWorldPinnedResources = 8,
    }

    public sealed class PlayerDefaultsEntry
    {
        public const int DefaultPriorityValue = 3;
        public const int MinPriorityValue = 0;
        public const int MaxPriorityValue = 5;
        public const int DefaultMinGermCount = 10000;
        public const int MaxGermCount = 1000000;

        public string OwnerKey = string.Empty;
        public Dictionary<string, int> PersonalPriorities = new Dictionary<string, int>(StringComparer.Ordinal);
        public HashSet<string> ForbiddenConsumables = new HashSet<string>(StringComparer.Ordinal);
        public bool AdvancedPersonalPriorities;
        public bool EnableAutoDisinfect = true;
        public int MinGermCountForDisinfect = DefaultMinGermCount;

        public PlayerDefaultsEntry Clone()
        {
            return new PlayerDefaultsEntry
            {
                OwnerKey = OwnerKey,
                PersonalPriorities = new Dictionary<string, int>(PersonalPriorities, StringComparer.Ordinal),
                ForbiddenConsumables = new HashSet<string>(ForbiddenConsumables, StringComparer.Ordinal),
                AdvancedPersonalPriorities = AdvancedPersonalPriorities,
                EnableAutoDisinfect = EnableAutoDisinfect,
                MinGermCountForDisinfect = MinGermCountForDisinfect,
            };
        }
    }

    public sealed class PlayerDefaultsSaveData
    {
        public const int CurrentVersion = 1;

        public int Version;
        public List<string> OwnerKeys = new List<string>();
        public List<bool> AdvancedPriorities = new List<bool>();
        public List<bool> AutoDisinfectEnabled = new List<bool>();
        public List<int> AutoDisinfectMinGerms = new List<int>();
        public List<string> PriorityOwnerKeys = new List<string>();
        public List<string> PriorityGroupIds = new List<string>();
        public List<int> PriorityValues = new List<int>();
        public List<string> ForbiddenOwnerKeys = new List<string>();
        public List<string> ForbiddenTags = new List<string>();

        public bool HasData => Version > 0;
    }

    /// <summary>
    /// Pure per-player defaults & colony policies model (Protocol 20):
    /// default personal priorities, default forbidden consumables, Enable Proximity (advancedPersonalPriorities),
    /// and Auto-Disinfect toggle/threshold, isolated per normalized player key.
    /// </summary>
    public sealed class PlayerDefaultsModel
    {
        public const int MaxOwners = 64;
        public const int MaxPrioritiesPerOwner = 128;
        public const int MaxForbiddenPerOwner = 512;

        private readonly Dictionary<string, PlayerDefaultsEntry> _entries = new Dictionary<string, PlayerDefaultsEntry>(StringComparer.Ordinal);

        public int Version { get; private set; }
        public int Count => _entries.Count;

        public static bool TryNormalizeOwner(string? raw, out string owner)
        {
            if (PlayerKey.TryNormalize(raw, out string? normalized) && !string.IsNullOrEmpty(normalized))
            {
                owner = normalized;
                return true;
            }
            owner = string.Empty;
            return false;
        }

        public static int ClampPriority(int value)
        {
            if (value < PlayerDefaultsEntry.MinPriorityValue) return PlayerDefaultsEntry.MinPriorityValue;
            if (value > PlayerDefaultsEntry.MaxPriorityValue) return PlayerDefaultsEntry.MaxPriorityValue;
            return value;
        }

        public static int ClampGermThreshold(int germs)
        {
            if (germs < 0) return 0;
            if (germs > PlayerDefaultsEntry.MaxGermCount) return PlayerDefaultsEntry.MaxGermCount;
            return germs;
        }

        public bool TryGet(string? rawOwner, out PlayerDefaultsEntry entry)
        {
            if (TryNormalizeOwner(rawOwner, out string key) && _entries.TryGetValue(key, out entry!))
                return true;
            entry = null!;
            return false;
        }

        public PlayerDefaultsEntry? GetOrCreate(string? rawOwner)
        {
            if (!TryNormalizeOwner(rawOwner, out string key))
                return null;
            if (_entries.TryGetValue(key, out var existing))
                return existing;
            if (_entries.Count >= MaxOwners)
                return null;
            var created = new PlayerDefaultsEntry { OwnerKey = key };
            _entries[key] = created;
            return created;
        }

        public int GetPersonalPriority(string? rawOwner, string? choreGroupId, int fallback = PlayerDefaultsEntry.DefaultPriorityValue)
        {
            if (string.IsNullOrEmpty(choreGroupId))
                return fallback;
            if (TryGet(rawOwner, out var entry) && entry.PersonalPriorities.TryGetValue(choreGroupId!, out int value))
                return value;
            return fallback;
        }

        public bool SetPersonalPriority(string? rawOwner, string? choreGroupId, int value, bool bumpVersion = true)
        {
            if (string.IsNullOrEmpty(choreGroupId))
                return false;
            var entry = GetOrCreate(rawOwner);
            if (entry == null)
                return false;
            int clamped = ClampPriority(value);
            if (entry.PersonalPriorities.TryGetValue(choreGroupId!, out int old) && old == clamped)
                return false;
            if (!entry.PersonalPriorities.ContainsKey(choreGroupId!) && entry.PersonalPriorities.Count >= MaxPrioritiesPerOwner)
                return false;
            entry.PersonalPriorities[choreGroupId!] = clamped;
            if (bumpVersion)
                Version++;
            return true;
        }

        public bool ResetPersonalPriorities(string? rawOwner, IEnumerable<KeyValuePair<string, int>> defaults, bool bumpVersion = true)
        {
            var entry = GetOrCreate(rawOwner);
            if (entry == null)
                return false;
            var next = new Dictionary<string, int>(StringComparer.Ordinal);
            if (defaults != null)
            {
                foreach (var kv in defaults)
                {
                    if (!string.IsNullOrEmpty(kv.Key) && next.Count < MaxPrioritiesPerOwner)
                        next[kv.Key] = ClampPriority(kv.Value);
                }
            }
            bool changed = entry.PersonalPriorities.Count != next.Count;
            if (!changed)
            {
                foreach (var kv in next)
                {
                    if (!entry.PersonalPriorities.TryGetValue(kv.Key, out int existing) || existing != kv.Value)
                    {
                        changed = true;
                        break;
                    }
                }
            }
            if (!changed)
                return false;
            entry.PersonalPriorities = next;
            if (bumpVersion)
                Version++;
            return true;
        }

        public bool IsConsumableForbidden(string? rawOwner, string? consumableId)
        {
            if (string.IsNullOrEmpty(consumableId))
                return false;
            return TryGet(rawOwner, out var entry) && entry.ForbiddenConsumables.Contains(consumableId!);
        }

        public bool SetConsumablePermitted(string? rawOwner, string? consumableId, bool permitted, bool bumpVersion = true)
        {
            if (string.IsNullOrEmpty(consumableId))
                return false;
            var entry = GetOrCreate(rawOwner);
            if (entry == null)
                return false;
            bool changed;
            if (permitted)
            {
                changed = entry.ForbiddenConsumables.Remove(consumableId!);
            }
            else
            {
                if (!entry.ForbiddenConsumables.Contains(consumableId!) && entry.ForbiddenConsumables.Count >= MaxForbiddenPerOwner)
                    return false;
                changed = entry.ForbiddenConsumables.Add(consumableId!);
            }
            if (changed && bumpVersion)
                Version++;
            return changed;
        }

        public bool GetAdvancedPersonalPriorities(string? rawOwner, bool fallback = false)
        {
            return TryGet(rawOwner, out var entry) ? entry.AdvancedPersonalPriorities : fallback;
        }

        public bool SetAdvancedPersonalPriorities(string? rawOwner, bool enabled, bool bumpVersion = true)
        {
            var entry = GetOrCreate(rawOwner);
            if (entry == null || entry.AdvancedPersonalPriorities == enabled)
                return false;
            entry.AdvancedPersonalPriorities = enabled;
            if (bumpVersion)
                Version++;
            return true;
        }

        public void GetAutoDisinfect(string? rawOwner, out bool enabled, out int minGerms, bool fallbackEnabled = true, int fallbackGerms = PlayerDefaultsEntry.DefaultMinGermCount)
        {
            if (TryGet(rawOwner, out var entry))
            {
                enabled = entry.EnableAutoDisinfect;
                minGerms = entry.MinGermCountForDisinfect;
                return;
            }
            enabled = fallbackEnabled;
            minGerms = ClampGermThreshold(fallbackGerms);
        }

        public bool SetAutoDisinfect(string? rawOwner, bool enabled, int minGerms, bool bumpVersion = true)
        {
            var entry = GetOrCreate(rawOwner);
            if (entry == null)
                return false;
            int clamped = ClampGermThreshold(minGerms);
            if (entry.EnableAutoDisinfect == enabled && entry.MinGermCountForDisinfect == clamped)
                return false;
            entry.EnableAutoDisinfect = enabled;
            entry.MinGermCountForDisinfect = clamped;
            if (bumpVersion)
                Version++;
            return true;
        }

        public List<PlayerDefaultsEntry> SnapshotEntries()
        {
            var list = new List<PlayerDefaultsEntry>(_entries.Count);
            foreach (var entry in _entries.Values)
                list.Add(entry.Clone());
            list.Sort((a, b) => string.CompareOrdinal(a.OwnerKey, b.OwnerKey));
            return list;
        }

        public bool ApplySnapshot(PlayerDefaultsSnapshot snapshot)
        {
            if (snapshot == null)
                return false;
            if (snapshot.Version > 0 && snapshot.Version < Version)
                return false;
            _entries.Clear();
            foreach (var src in snapshot.Entries)
            {
                if (!TryNormalizeOwner(src.OwnerKey, out string key) || _entries.Count >= MaxOwners)
                    continue;
                var copy = src.Clone();
                copy.OwnerKey = key;
                _entries[key] = copy;
            }
            Version = Math.Max(Version, snapshot.Version);
            return true;
        }

        public PlayerDefaultsSnapshot BuildSnapshot() => new PlayerDefaultsSnapshot
        {
            Version = Version,
            Entries = SnapshotEntries(),
        };

        public PlayerDefaultsSaveData Capture()
        {
            var data = new PlayerDefaultsSaveData { Version = PlayerDefaultsSaveData.CurrentVersion };
            foreach (var entry in SnapshotEntries())
            {
                data.OwnerKeys.Add(entry.OwnerKey);
                data.AdvancedPriorities.Add(entry.AdvancedPersonalPriorities);
                data.AutoDisinfectEnabled.Add(entry.EnableAutoDisinfect);
                data.AutoDisinfectMinGerms.Add(entry.MinGermCountForDisinfect);

                var groups = new List<KeyValuePair<string, int>>(entry.PersonalPriorities);
                groups.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
                foreach (var g in groups)
                {
                    data.PriorityOwnerKeys.Add(entry.OwnerKey);
                    data.PriorityGroupIds.Add(g.Key);
                    data.PriorityValues.Add(g.Value);
                }

                var tags = new List<string>(entry.ForbiddenConsumables);
                tags.Sort(StringComparer.Ordinal);
                foreach (string tag in tags)
                {
                    data.ForbiddenOwnerKeys.Add(entry.OwnerKey);
                    data.ForbiddenTags.Add(tag);
                }
            }
            return data;
        }

        public void Restore(PlayerDefaultsSaveData? data)
        {
            _entries.Clear();
            if (data == null || !data.HasData)
                return;

            int ownerCount = data.OwnerKeys?.Count ?? 0;
            for (int i = 0; i < ownerCount; i++)
            {
                var entry = GetOrCreate(data.OwnerKeys![i]);
                if (entry == null)
                    continue;
                if (data.AdvancedPriorities != null && i < data.AdvancedPriorities.Count)
                    entry.AdvancedPersonalPriorities = data.AdvancedPriorities[i];
                if (data.AutoDisinfectEnabled != null && i < data.AutoDisinfectEnabled.Count)
                    entry.EnableAutoDisinfect = data.AutoDisinfectEnabled[i];
                if (data.AutoDisinfectMinGerms != null && i < data.AutoDisinfectMinGerms.Count)
                    entry.MinGermCountForDisinfect = ClampGermThreshold(data.AutoDisinfectMinGerms[i]);
            }

            int pCount = Math.Min(data.PriorityOwnerKeys?.Count ?? 0,
                Math.Min(data.PriorityGroupIds?.Count ?? 0, data.PriorityValues?.Count ?? 0));
            for (int i = 0; i < pCount; i++)
            {
                var entry = GetOrCreate(data.PriorityOwnerKeys![i]);
                string groupId = data.PriorityGroupIds![i];
                if (entry != null && !string.IsNullOrEmpty(groupId) && entry.PersonalPriorities.Count < MaxPrioritiesPerOwner)
                    entry.PersonalPriorities[groupId] = ClampPriority(data.PriorityValues![i]);
            }

            int fCount = Math.Min(data.ForbiddenOwnerKeys?.Count ?? 0, data.ForbiddenTags?.Count ?? 0);
            for (int i = 0; i < fCount; i++)
            {
                var entry = GetOrCreate(data.ForbiddenOwnerKeys![i]);
                string tag = data.ForbiddenTags![i];
                if (entry != null && !string.IsNullOrEmpty(tag) && entry.ForbiddenConsumables.Count < MaxForbiddenPerOwner)
                    entry.ForbiddenConsumables.Add(tag);
            }
            Version++;
        }
    }

    public sealed class PlayerDefaultsSnapshot
    {
        public const byte FormatVersion = 1;

        public int Version;
        public List<PlayerDefaultsEntry> Entries = new List<PlayerDefaultsEntry>();

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(Version);
            int count = Math.Min(Entries.Count, PlayerDefaultsModel.MaxOwners);
            writer.Write(count);
            for (int i = 0; i < count; i++)
            {
                var e = Entries[i];
                writer.Write(e.OwnerKey ?? string.Empty);
                writer.Write(e.AdvancedPersonalPriorities);
                writer.Write(e.EnableAutoDisinfect);
                writer.Write(e.MinGermCountForDisinfect);

                int pCount = Math.Min(e.PersonalPriorities.Count, PlayerDefaultsModel.MaxPrioritiesPerOwner);
                writer.Write(pCount);
                int pWritten = 0;
                foreach (var kv in e.PersonalPriorities)
                {
                    if (pWritten++ >= pCount) break;
                    writer.Write(kv.Key ?? string.Empty);
                    writer.Write(kv.Value);
                }

                int fCount = Math.Min(e.ForbiddenConsumables.Count, PlayerDefaultsModel.MaxForbiddenPerOwner);
                writer.Write(fCount);
                int fWritten = 0;
                foreach (string tag in e.ForbiddenConsumables)
                {
                    if (fWritten++ >= fCount) break;
                    writer.Write(tag ?? string.Empty);
                }
            }
        }

        public static PlayerDefaultsSnapshot Read(BinaryReader reader)
        {
            byte fmt = reader.ReadByte();
            if (fmt != FormatVersion)
                throw new InvalidDataException($"player defaults format {fmt}, expected {FormatVersion}");
            var s = new PlayerDefaultsSnapshot { Version = reader.ReadInt32() };
            int count = reader.ReadInt32();
            if (count < 0 || count > PlayerDefaultsModel.MaxOwners)
                throw new InvalidDataException($"player defaults count {count} out of range");
            for (int i = 0; i < count; i++)
            {
                string owner = reader.ReadString();
                bool adv = reader.ReadBoolean();
                bool autoDis = reader.ReadBoolean();
                int minGerms = PlayerDefaultsModel.ClampGermThreshold(reader.ReadInt32());

                int pCount = reader.ReadInt32();
                if (pCount < 0 || pCount > PlayerDefaultsModel.MaxPrioritiesPerOwner)
                    throw new InvalidDataException($"priority count {pCount} out of range");
                var priorities = new Dictionary<string, int>(pCount, StringComparer.Ordinal);
                for (int p = 0; p < pCount; p++)
                {
                    string g = reader.ReadString();
                    int v = PlayerDefaultsModel.ClampPriority(reader.ReadInt32());
                    if (!string.IsNullOrEmpty(g))
                        priorities[g] = v;
                }

                int fCount = reader.ReadInt32();
                if (fCount < 0 || fCount > PlayerDefaultsModel.MaxForbiddenPerOwner)
                    throw new InvalidDataException($"forbidden count {fCount} out of range");
                var forbidden = new HashSet<string>(StringComparer.Ordinal);
                for (int f = 0; f < fCount; f++)
                {
                    string t = reader.ReadString();
                    if (!string.IsNullOrEmpty(t))
                        forbidden.Add(t);
                }

                if (PlayerDefaultsModel.TryNormalizeOwner(owner, out string norm))
                {
                    s.Entries.Add(new PlayerDefaultsEntry
                    {
                        OwnerKey = norm,
                        AdvancedPersonalPriorities = adv,
                        EnableAutoDisinfect = autoDis,
                        MinGermCountForDisinfect = minGerms,
                        PersonalPriorities = priorities,
                        ForbiddenConsumables = forbidden,
                    });
                }
            }
            return s;
        }
    }

    /// <summary>
    /// Shared per-player visibility rules for management tables (Priorities, Consumables, Vitals, Skills):
    /// shows the viewed player's home world + all unclaimed/outer asteroids &amp; rockets in space,
    /// hiding other players' claimed home worlds unless viewing "all" or explicitly switching to them.
    /// </summary>
    public static class TableOwnerVisibility
    {
        public static bool IsWorldVisible(bool perPlayerActive, string? view, string? worldOwner)
        {
            if (!perPlayerActive || string.IsNullOrEmpty(view) || view == ScheduleRules.ViewAll)
                return true;
            if (string.IsNullOrEmpty(worldOwner))
                return true;
            return string.Equals(worldOwner, view, StringComparison.Ordinal);
        }

        public static bool IsMinionVisible(bool perPlayerActive, string? view, string? minionWorldOwner) =>
            IsWorldVisible(perPlayerActive, view, minionWorldOwner);
    }
}
