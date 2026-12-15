#nullable enable
namespace Shared.Perf
{
    /// <summary>What the host does when an automatic quick checkpoint comes due.</summary>
    public enum AutoCheckpointAction
    {
        /// <summary>No save within the gap: write a new checkpoint.</summary>
        SaveNew,
        /// <summary>A colony save within the gap: copy that file in as the checkpoint (no extra save stall).</summary>
        AdoptRecent,
        /// <summary>That save ended moments ago and may still be written in the background: ask again shortly.</summary>
        WaitForRecent,
        /// <summary>The recent save was a checkpoint or cannot be copied: skip this one.</summary>
        Skip,
    }

    /// <summary>
    /// perf/net M7 (audit P1-1, B-F8): every SaveLoader.Save runs on the host's main thread (0.4-2 s at cycle 400
    /// with ~27k objects) and freezes every client's world for that long. An automatic quick checkpoint that comes
    /// within <see cref="MinGapSeconds"/> of any other save (autosave, backup, manual, checkpoint) adds a stall
    /// without adding a meaningfully different rollback point, so it does not save again. When that other save was a
    /// colony save (Klei autosave, the active save), its file is copied in as the checkpoint instead: at 3x speed a
    /// cycle is ~200 s, so the Klei autosave alone used to starve every automatic checkpoint.
    /// </summary>
    public static class HostSavePolicy
    {
        public const double MinGapSeconds = 300.0;

        /// <summary>A save younger than this may still be written by a background save; its copy waits.</summary>
        public const double SettleSeconds = 5.0;

        public const string CheckpointFilePrefix = "cp_";
        public const string KleiAutoSaveFolder = "auto_save";

        public static bool ShouldSkipAutoCheckpoint(double nowSeconds, double lastSaveEndSeconds, double minGapSeconds = MinGapSeconds)
        {
            double since = nowSeconds - lastSaveEndSeconds;
            // A clock that went backwards (negative gap) does not block checkpoints forever.
            return since >= 0 && since < minGapSeconds;
        }

        public static AutoCheckpointAction DecideAutoCheckpoint(double nowSeconds, double lastSaveEndSeconds,
            bool hasReusableSave, double reusableSaveEndSeconds,
            double minGapSeconds = MinGapSeconds, double settleSeconds = SettleSeconds)
        {
            if (!ShouldSkipAutoCheckpoint(nowSeconds, lastSaveEndSeconds, minGapSeconds))
                return AutoCheckpointAction.SaveNew;
            if (hasReusableSave)
            {
                double age = nowSeconds - reusableSaveEndSeconds;
                if (age >= 0 && age < minGapSeconds)
                    return age < settleSeconds ? AutoCheckpointAction.WaitForRecent : AutoCheckpointAction.AdoptRecent;
            }
            return AutoCheckpointAction.Skip;
        }

        /// <summary>
        /// A finished save whose file is a full copy of the running colony: the Klei autosave (auto_save next to the
        /// active save) or the active save itself. Not checkpoints, and not temporary saves elsewhere (join snapshots).
        /// </summary>
        public static bool IsReusableSave(string? savePath, bool isAutoSave, string? activeSavePath)
        {
            if (string.IsNullOrEmpty(savePath) || string.IsNullOrEmpty(activeSavePath))
                return false;
            string path = Normalize(savePath!);
            string active = Normalize(activeSavePath!);
            string name = FileName(path);
            if (name.Length == 0 || name.StartsWith(CheckpointFilePrefix, System.StringComparison.OrdinalIgnoreCase))
                return false;
            if (!name.EndsWith(".sav", System.StringComparison.OrdinalIgnoreCase))
                return false;
            if (isAutoSave)
                return string.Equals(Directory(path), Directory(active) + "/" + KleiAutoSaveFolder, System.StringComparison.OrdinalIgnoreCase);
            return string.Equals(path, active, System.StringComparison.OrdinalIgnoreCase);
        }

        private static string Normalize(string p)
        {
            p = p.Replace('\\', '/');
            while (p.Contains("//"))
                p = p.Replace("//", "/");
            return p.TrimEnd('/');
        }

        private static string FileName(string normalized)
        {
            int i = normalized.LastIndexOf('/');
            return i >= 0 ? normalized.Substring(i + 1) : normalized;
        }

        private static string Directory(string normalized)
        {
            int i = normalized.LastIndexOf('/');
            return i > 0 ? normalized.Substring(0, i) : string.Empty;
        }
    }
}
