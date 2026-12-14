#nullable enable
namespace Shared.Perf
{
    /// <summary>
    /// perf/net M7 (audit P1-1, B-F8): every SaveLoader.Save runs on the host's main thread (0.4-2 s at cycle 400
    /// with ~27k objects) and freezes every client's world for that long. An automatic quick checkpoint that comes
    /// within <see cref="MinGapSeconds"/> of any other save (autosave, backup, manual, checkpoint) adds a stall
    /// without adding a meaningfully different rollback point, so it is skipped and re-armed.
    /// </summary>
    public static class HostSavePolicy
    {
        public const double MinGapSeconds = 300.0;

        public static bool ShouldSkipAutoCheckpoint(double nowSeconds, double lastSaveEndSeconds, double minGapSeconds = MinGapSeconds)
        {
            double since = nowSeconds - lastSaveEndSeconds;
            // A clock that went backwards (negative gap) does not block checkpoints forever.
            return since >= 0 && since < minGapSeconds;
        }
    }
}
