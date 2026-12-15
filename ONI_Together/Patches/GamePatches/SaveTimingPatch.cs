using HarmonyLib;
using ONI_Together.DebugTools;

namespace ONI_Together.Patches.GamePatches
{
    /// <summary>
    /// perf/net M1/M7: around every main-thread SaveLoader.Save (quick checkpoints, dedicated autosave/backup,
    /// Klei autosave, hard-sync stubs):
    /// <list type="bullet">
    /// <item>times it and counts the Gen2 collections it caused ([Perf] save line, NetPerf spike attribution);</item>
    /// <item>switches the GC to LowLatency for the duration (no blocking Gen2 in the middle of the save's
    /// hundreds of MB of LOH churn unless memory is short), then restores the previous mode;</item>
    /// <item>remembers when the last save ended, so a quick checkpoint right after another save does not save again
    /// (it copies that save's file when it was a colony save).</item>
    /// </list>
    /// The finalizer runs even when the save throws, so the latency mode is always restored.
    /// </summary>
    [HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.Save), new[] { typeof(string), typeof(bool), typeof(bool) })]
    internal static class SaveLoader_Save_Timing_Patch
    {
        /// <summary>MonotonicClock seconds when the last save finished (negative: none yet).</summary>
        public static double LastSaveEndSeconds { get; private set; } = -1e9;

        internal struct State
        {
            public long StartTicks;
            public int Gen2;
            public bool ModeChanged;
            public System.Runtime.GCLatencyMode PreviousMode;
        }

        [HarmonyPriority(Priority.First)]
        private static void Prefix(out State __state)
        {
            __state = new State
            {
                StartTicks = System.Diagnostics.Stopwatch.GetTimestamp(),
                Gen2 = System.GC.CollectionCount(2),
            };
            try
            {
                __state.PreviousMode = System.Runtime.GCSettings.LatencyMode;
                System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.LowLatency;
                __state.ModeChanged = true;
            }
            catch (System.Exception)
            {
                // Runtimes without latency modes (or server GC) keep their mode.
            }
        }

        [HarmonyPriority(Priority.Last)]
        private static void Finalizer(State __state, object[] __args, System.Exception __exception)
        {
            try
            {
                if (__state.ModeChanged)
                    System.Runtime.GCSettings.LatencyMode = __state.PreviousMode;
            }
            catch (System.Exception) { }

            try
            {
                LastSaveEndSeconds = Shared.Time.MonotonicClock.Seconds;
                double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - __state.StartTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                string filename = __args != null && __args.Length > 0 ? __args[0] as string : null;
                bool isAutoSave = __args != null && __args.Length > 1 && __args[1] is bool b && b;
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

            try
            {
                // A colony save the next automatic checkpoint may copy instead of saving again (QuickCheckpointService).
                string filename = __args != null && __args.Length > 0 ? __args[0] as string : null;
                bool isAutoSave = __args != null && __args.Length > 1 && __args[1] is bool b && b;
                ONI_Together.ServerMode.QuickCheckpointService.OnSaveFinished(filename, isAutoSave, LastSaveEndSeconds, __exception != null);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning("[QuickSL] remembering the finished save failed: " + ex.Message);
            }
        }
    }
}
