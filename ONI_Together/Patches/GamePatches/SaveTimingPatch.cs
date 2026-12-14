using HarmonyLib;
using ONI_Together.DebugTools;

namespace ONI_Together.Patches.GamePatches
{
    /// <summary>
    /// perf/net M1: times every main-thread SaveLoader.Save (quick checkpoints, dedicated autosave/backup,
    /// Klei autosave, hard-sync stubs) and counts the Gen2 collections it caused, for the [Perf] save log
    /// line and the spike attribution in NetPerf (the audit's prime suspect for 0.4-2 s host frame spikes).
    /// </summary>
    [HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.Save), new[] { typeof(string), typeof(bool), typeof(bool) })]
    internal static class SaveLoader_Save_Timing_Patch
    {
        internal struct State
        {
            public long StartTicks;
            public int Gen2;
        }

        [HarmonyPriority(Priority.First)]
        private static void Prefix(out State __state)
        {
            __state = new State
            {
                StartTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
                Gen2 = System.GC.CollectionCount(2),
            };
        }

        [HarmonyPriority(Priority.Last)]
        private static void Postfix(State __state, object[] __args)
        {
            try
            {
                string filename = __args != null && __args.Length > 0 ? __args[0] as string : null;
                bool isAutoSave = __args != null && __args.Length > 1 && __args[1] is bool b && b;
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - __state.StartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                string name = System.IO.Path.GetFileName(filename ?? string.Empty) ?? string.Empty;
                string kind = name.StartsWith("cp_", System.StringComparison.Ordinal) ? "quick"
                    : isAutoSave ? "autosave"
                    : "save";
                long bytes = 0;
                try { if (!string.IsNullOrEmpty(filename) && System.IO.File.Exists(filename)) bytes = new System.IO.FileInfo(filename).Length; }
                catch { }
                NetPerf.RecordSave(kind, ms, System.GC.CollectionCount(2) - __state.Gen2, bytes);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning("[Perf] save timing failed: " + ex.Message);
            }
        }
    }
}
