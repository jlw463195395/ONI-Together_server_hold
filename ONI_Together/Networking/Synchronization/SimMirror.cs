using System;
using System.Collections.Generic;
using System.Globalization;
using HarmonyLib;
using ONI_Together.DebugTools;

namespace ONI_Together.Networking.Synchronization
{
    internal enum SimMirrorMode : byte { Off = 0, B0 = 1, B1 = 2, G5 = 3 }

    /// <summary>
    /// Phase 0 gate experiments for route B (client native physics frozen, the client a mirror of the host). Client only,
    /// off by default, a test switch for 188 ("synccfg mirror=off|b0|b1|g5:WORLD"), never for play:
    /// <list type="bullet">
    /// <item>b0: every NewGameFrame with elapsed 0 (all regions kept); C# still steps with 0.2 s;</item>
    /// <item>b1: the real regions replaced by one 1x1 dummy region on a grid cell no world owns, with the real elapsed,
    /// so the native frame is "processed" while real cells only take messages (G3);</item>
    /// <item>g5:W: the regions of world W with elapsed 0, the others with the real elapsed (G5, per-region elapsed).</item>
    /// </list>
    /// </summary>
    internal static class SimMirror
    {
        public static SimMirrorMode Mode { get; private set; }
        public static int G5World { get; private set; } = -1;
        public static long Frames;
        public static int DummyCell { get; private set; } = -1;
        private static Game.SimActiveRegion _dummy;
        private const int NewGameFrameMessageId = -775326397; // SimMessages.NewGameFrame (U60)

        public static string Describe() => Mode == SimMirrorMode.G5 ? "g5:" + G5World.ToString(CultureInfo.InvariantCulture) : Mode.ToString().ToLowerInvariant();

        /// <summary>Returns null on success, otherwise the error text.</summary>
        public static string SetMode(string value)
        {
            string v = (value ?? "").Trim().ToLowerInvariant();
            SimMirrorMode mode;
            int world = -1;
            if (v == "off" || v == "0" || v == "false") mode = SimMirrorMode.Off;
            else if (v == "b0") mode = SimMirrorMode.B0;
            else if (v == "b1") mode = SimMirrorMode.B1;
            else if (v.StartsWith("g5:", StringComparison.Ordinal) && int.TryParse(v.Substring(3), NumberStyles.Integer, CultureInfo.InvariantCulture, out world) && world >= 0)
                mode = SimMirrorMode.G5;
            else
                return $"bad mirror '{value}' (off, b0, b1, g5:WORLD)";
            if (mode != SimMirrorMode.Off && MultiplayerSession.IsHost)
                return "mirror is a client-only test switch (the host stays authoritative)";
            if (mode == SimMirrorMode.B1 && !ResolveDummy())
                return "mirror b1: no grid cell outside every world";
            Mode = mode;
            G5World = world;
            Frames = 0;
            DebugConsole.LogWarning($"[SimMirror] native mirror mode {Describe()} (Phase 0 test switch; client physics differ from play)");
            return null;
        }

        private static bool ResolveDummy()
        {
            int count = Grid.CellCount;
            if (count <= 0 || Grid.WorldIdx == null) return false;
            for (int cell = 0; cell < count; cell++)
            {
                if (Grid.WorldIdx[cell] != ClusterManager.INVALID_WORLD_IDX) continue;
                Grid.CellToXY(cell, out int x, out int y);
                if (x + 1 >= Grid.WidthInCells || y + 1 >= Grid.HeightInCells) continue;
                DummyCell = cell;
                _dummy = new Game.SimActiveRegion
                {
                    region = new Pair<Vector2I, Vector2I>(new Vector2I(x, y), new Vector2I(x + 1, y + 1)),
                    currentSunlightIntensity = 0f,
                    currentCosmicRadiationIntensity = 0f,
                };
                return true;
            }
            return false;
        }

        /// <summary>NewGameFrame prefix body; false = the frame was sent here (g5).</summary>
        internal static bool OnNewGameFrame(ref float elapsedSeconds, List<Game.SimActiveRegion> regions)
        {
            if (regions == null || regions.Count == 0 || !MultiplayerSession.IsClient)
                return true;
            Frames++;
            switch (Mode)
            {
                case SimMirrorMode.B0:
                    elapsedSeconds = 0f;
                    return true;
                case SimMirrorMode.B1:
                    if (_dummy == null) return true;
                    regions.Clear();
                    regions.Add(_dummy);
                    return true;
                case SimMirrorMode.G5:
                    SendPerRegion(elapsedSeconds, regions);
                    return false;
                default:
                    return true;
            }
        }

        /// <summary>Vanilla SimMessages.NewGameFrame (U60, same clamps) with elapsed 0 for the regions of <see cref="G5World"/>.</summary>
        private static unsafe void SendPerRegion(float elapsed, List<Game.SimActiveRegion> regions)
        {
            int n = regions.Count;
            Sim.NewGameFrame* frames = stackalloc Sim.NewGameFrame[n];
            for (int i = 0; i < n; i++)
            {
                var r = regions[i];
                int minX = MathUtil.Clamp(0, Grid.WidthInCells - 1, r.region.first.x);
                int minY = MathUtil.Clamp(0, Grid.HeightInCells - 1, r.region.first.y);
                int maxX = MathUtil.Clamp(0, Grid.WidthInCells, r.region.second.x);
                int maxY = MathUtil.Clamp(0, Grid.HeightInCells - 1, r.region.second.y);
                int sample = Grid.XYToCell((minX + maxX) / 2, (minY + maxY) / 2);
                bool frozen = Grid.IsValidCell(sample) && Grid.WorldIdx[sample] == G5World;
                frames[i].elapsedSeconds = frozen ? 0f : elapsed;
                frames[i].minX = minX;
                frames[i].minY = minY;
                frames[i].maxX = maxX;
                frames[i].maxY = maxY;
                frames[i].currentSunlightIntensity = r.currentSunlightIntensity;
                frames[i].currentCosmicRadiationIntensity = r.currentCosmicRadiationIntensity;
            }
            Sim.SIM_HandleMessage(NewGameFrameMessageId, sizeof(Sim.NewGameFrame) * n, (byte*)frames);
        }
    }

    /// <summary>Runs after WorldTimelineSimPatches' paused-world prefix (Priority.Last), only while a mirror mode is on.</summary>
    [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.NewGameFrame))]
    internal static class SimMessages_NewGameFrame_MirrorPatch
    {
        [HarmonyPriority(Priority.Last)]
        private static bool Prefix(ref float elapsed_seconds, List<Game.SimActiveRegion> activeRegions)
        {
            if (SimMirror.Mode == SimMirrorMode.Off)
                return true;
            try
            {
                return SimMirror.OnNewGameFrame(ref elapsed_seconds, activeRegions);
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[SimMirror] {ex.Message}");
                return true;
            }
        }
    }
}
