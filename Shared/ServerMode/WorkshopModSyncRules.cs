#nullable enable
using System.Collections.Generic;
using System.Globalization;

namespace Shared.ServerMode
{
    public readonly struct ModEntrySnapshot
    {
        public readonly bool IsSteamOrLocal;
        public readonly string LabelId;
        public readonly bool IsEnabled;

        public ModEntrySnapshot(bool isSteamOrLocal, string? labelId, bool isEnabled)
        {
            IsSteamOrLocal = isSteamOrLocal;
            LabelId = labelId ?? string.Empty;
            IsEnabled = isEnabled;
        }
    }

    /// <summary>
    /// Shared Steam Workshop mod ID matching rules for Dedicated Server (<c>mods/Local/&lt;workshopId&gt;</c>
    /// or <c>mods/Steam/&lt;workshopId&gt;</c>) and Steam/Moono clients.
    /// </summary>
    public static class WorkshopModSyncRules
    {
        public static bool TryExtractWorkshopId(bool isSteamOrLocal, string? labelId, out ulong workshopId)
        {
            workshopId = 0;
            if (!isSteamOrLocal || string.IsNullOrWhiteSpace(labelId))
                return false;

            return ulong.TryParse(labelId!.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out workshopId)
                && workshopId > 0;
        }

        public static List<ulong> CollectActiveWorkshopIds(IEnumerable<ModEntrySnapshot> installedMods)
        {
            var seen = new HashSet<ulong>();
            var result = new List<ulong>();
            if (installedMods == null)
                return result;

            foreach (var mod in installedMods)
            {
                if (!mod.IsEnabled)
                    continue;
                if (TryExtractWorkshopId(mod.IsSteamOrLocal, mod.LabelId, out ulong id) && seen.Add(id))
                    result.Add(id);
            }
            return result;
        }

        /// <summary>
        /// Compares host-required Workshop mod IDs against the client's installed Steam and Local numeric
        /// Workshop mods. Returns true iff the active Workshop mod set matches with zero enable/disable/missing diffs.
        /// </summary>
        public static bool EvaluateModListSync(
            IEnumerable<ulong> hostWorkshopModIds,
            IEnumerable<ModEntrySnapshot> localMods,
            out HashSet<ulong> toEnable,
            out HashSet<ulong> toDisable,
            out HashSet<ulong> missingMods)
        {
            var hostSet = hostWorkshopModIds != null ? new HashSet<ulong>(hostWorkshopModIds) : new HashSet<ulong>();
            toEnable = new HashSet<ulong>();
            toDisable = new HashSet<ulong>();

            // Deduplicate local entries by Workshop ID: if both Steam and Local copies exist,
            // treat the Workshop ID as active if either copy is enabled.
            var localStateById = new Dictionary<ulong, bool>();
            if (localMods != null)
            {
                foreach (var mod in localMods)
                {
                    if (!TryExtractWorkshopId(mod.IsSteamOrLocal, mod.LabelId, out ulong localId))
                        continue;
                    if (localStateById.TryGetValue(localId, out bool prevEnabled))
                        localStateById[localId] = prevEnabled || mod.IsEnabled;
                    else
                        localStateById[localId] = mod.IsEnabled;
                }
            }

            foreach (var kv in localStateById)
            {
                ulong localId = kv.Key;
                bool isCurrentlyActive = kv.Value;
                bool shouldBeActive = hostSet.Contains(localId);
                if (shouldBeActive != isCurrentlyActive)
                {
                    if (isCurrentlyActive)
                        toDisable.Add(localId);
                    else
                        toEnable.Add(localId);
                }
                hostSet.Remove(localId);
            }

            missingMods = hostSet;
            return toEnable.Count == 0 && toDisable.Count == 0 && missingMods.Count == 0;
        }
    }
}
