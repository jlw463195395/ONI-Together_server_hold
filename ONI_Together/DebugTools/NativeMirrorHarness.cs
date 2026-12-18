using System;
using System.Collections.Generic;
using System.Globalization;
using ONI_Together.Networking;
using ONI_Together.Networking.Synchronization;

namespace ONI_Together.DebugTools
{
    /// <summary>
    /// TestHarness (Slice 4a):
    /// <list type="bullet">
    /// <item>"nativemirror [NAME]": B0 frames and the write filter's counters -> nativemirror_NAME.json; "nativemirror reset".</item>
    /// <item>"fields [TAG]": the camera area's radiation, sunlight exposure (native, Grid.ExposedToSunlight) and light
    /// (Grid.LightIntensity: exposure x the world's sunlight + lamps) as sums, non-zero counts and FNV hashes; with TAG also
    /// every non-zero cell -> fields_TAG.json (host and client compared by the scenario). The U60 check of B0: whether the
    /// client's native sunlight exposure follows its cells at elapsed 0, and whether its radiation field holds still.</item>
    /// </list>
    /// </summary>
    internal static class NativeMirrorHarness
    {
        internal static string Mirror(string[] a, Func<string, object, string> writeJson)
        {
            string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "now";
            if (sub == "reset")
            {
                ClientNativeMirror.ResetCounters();
                return "nativemirror counters reset";
            }
            var d = ClientNativeMirror.Describe();
            string path = writeJson("nativemirror_" + sub, d);
            var f = ClientSimWriteFilter.Callbacks;
            return $"enabled={ClientNativeMirror.Enabled} active={ClientNativeMirror.Active} framesFrozen={ClientNativeMirror.FramesFrozen}"
                + $" blocked={ClientSimWriteFilter.Stats.TotalBlocked()} callbacksQueued={f.Queued} callbacksDelivered={f.Delivered}"
                + $" callbacksFailed={f.Failed} callbacksPending={f.Count} unbalancedPops={ClientSimWriteFilter.UnbalancedPops} -> {path}";
        }

        /// <summary>"fields find [WORLD]": the 16x16 chunks of a world with the most sunlit and the most irradiated cells.</summary>
        private static unsafe string Find(int world)
        {
            var cm = ClusterManager.Instance;
            if (world < 0) world = cm != null ? cm.activeWorldId : 0;
            var container = cm != null ? cm.GetWorld(world) : null;
            if (container == null) return $"no world {world}";
            int ox = container.WorldOffset.x, oy = container.WorldOffset.y, w = container.WorldSize.x, h = container.WorldSize.y;
            int bestSun = -1, bestSunCount = 0, bestRad = -1, bestRadCount = 0;
            long sunTotal = 0, radTotal = 0;
            for (int cy = oy; cy < oy + h; cy += 16)
                for (int cx = ox; cx < ox + w; cx += 16)
                {
                    int sun = 0, rad = 0;
                    for (int y = cy; y < Math.Min(cy + 16, oy + h); y++)
                        for (int x = cx; x < Math.Min(cx + 16, ox + w); x++)
                        {
                            int cell = Grid.XYToCell(x, y);
                            if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] != world) continue;
                            if (Grid.exposedToSunlight != null && Grid.exposedToSunlight[cell] != 0) sun++;
                            if (Grid.radiation != null && Grid.radiation[cell] > 0f) rad++;
                        }
                    sunTotal += sun;
                    radTotal += rad;
                    int center = Grid.XYToCell(Math.Min(cx + 8, ox + w - 1), Math.Min(cy + 8, oy + h - 1));
                    if (sun > bestSunCount) { bestSunCount = sun; bestSun = center; }
                    if (rad > bestRadCount) { bestRadCount = rad; bestRad = center; }
                }
            return $"world={world} sun={bestSun} sunCells={bestSunCount} rad={bestRad} radCells={bestRadCount} sunTotal={sunTotal} radTotal={radTotal} gridWidth={Grid.WidthInCells}";
        }

        internal static unsafe string Fields(string[] a, Func<string, object, string> writeJson)
        {
            if (Grid.WidthInCells <= 0 || Game.Instance == null) return "no game";
            if (a.Length > 1 && a[1] == "find")
                return Find(a.Length > 2 ? int.Parse(a[2], CultureInfo.InvariantCulture) : -1);
            // "fields TAG X0 Y0 X1 Y1": a fixed rectangle (host and client compare the same cells); otherwise the camera area.
            int x0, y0, x1, y1;
            if (a.Length > 5)
            {
                x0 = int.Parse(a[2], CultureInfo.InvariantCulture); y0 = int.Parse(a[3], CultureInfo.InvariantCulture);
                x1 = int.Parse(a[4], CultureInfo.InvariantCulture); y1 = int.Parse(a[5], CultureInfo.InvariantCulture);
            }
            else
            {
                var area = GridVisibleArea.GetVisibleArea();
                x0 = area.Min.x; y0 = area.Min.y; x1 = area.Max.x; y1 = area.Max.y;
            }
            x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
            x1 = Math.Min(Grid.WidthInCells - 1, x1); y1 = Math.Min(Grid.HeightInCells - 1, y1);
            bool radiation = Grid.radiation != null;
            bool sunlight = Grid.exposedToSunlight != null;
            string tag = a.Length > 1 ? a[1] : null;
            var radCells = tag != null ? new Dictionary<string, float>() : null;
            var sunCells = tag != null ? new Dictionary<string, int>() : null;
            long cells = 0, radNonZero = 0, sunNonZero = 0, lightNonZero = 0;
            double radSum = 0, sunSum = 0, lightSum = 0;
            float radMax = 0f;
            uint radHash = 2166136261u, sunHash = 2166136261u;
            for (int y = y0; y <= y1; y++)
            {
                for (int x = x0; x <= x1; x++)
                {
                    int cell = Grid.XYToCell(x, y);
                    if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] == ClusterManager.INVALID_WORLD_IDX) continue;
                    cells++;
                    if (radiation)
                    {
                        float r = Grid.radiation[cell];
                        if (r != 0f)
                        {
                            radNonZero++;
                            radSum += r;
                            if (r > radMax) radMax = r;
                            radHash = (radHash ^ (uint)cell) * 16777619u;
                            radHash = (radHash ^ (uint)Math.Round(r)) * 16777619u;
                            if (radCells != null) radCells[cell.ToString(CultureInfo.InvariantCulture)] = (float)Math.Round(r, 1);
                        }
                    }
                    if (sunlight)
                    {
                        byte s = Grid.exposedToSunlight[cell];
                        if (s != 0)
                        {
                            sunNonZero++;
                            sunSum += s;
                            sunHash = (sunHash ^ (uint)cell) * 16777619u;
                            sunHash = (sunHash ^ s) * 16777619u;
                            if (sunCells != null) sunCells[cell.ToString(CultureInfo.InvariantCulture)] = s;
                        }
                        int light = Grid.LightIntensity[cell];
                        if (light != 0)
                        {
                            lightNonZero++;
                            lightSum += light;
                        }
                    }
                }
            }
            string line = string.Format(CultureInfo.InvariantCulture,
                "area={0},{1}..{2},{3} cells={4} rad: nonzero={5} sum={6:F0} max={7:F0} hash={8:X8} sun: nonzero={9} sum={10:F0} hash={11:X8} light: nonzero={12} sum={13:F0} mirror={14}",
                x0, y0, x1, y1, cells, radNonZero, radSum, radMax, radHash, sunNonZero, sunSum, sunHash, lightNonZero, lightSum, ClientNativeMirror.Active);
            if (tag == null) return line;
            string path = writeJson("fields_" + tag, new Dictionary<string, object>
            {
                ["line"] = line,
                ["role"] = MultiplayerSession.IsHost ? "host" : "client",
                ["area"] = new[] { x0, y0, x1, y1 },
                ["cells"] = cells,
                ["radNonZero"] = radNonZero,
                ["radSum"] = Math.Round(radSum, 1),
                ["sunNonZero"] = sunNonZero,
                ["sunSum"] = sunSum,
                ["lightSum"] = lightSum,
                ["rad"] = radCells,
                ["sun"] = sunCells,
            });
            return line + " -> " + path;
        }
    }
}
