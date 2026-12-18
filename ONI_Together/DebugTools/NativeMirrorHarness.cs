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

        internal static unsafe string Fields(string[] a, Func<string, object, string> writeJson)
        {
            if (Grid.WidthInCells <= 0 || Game.Instance == null) return "no game";
            var area = GridVisibleArea.GetVisibleArea();
            int x0 = Math.Max(0, area.Min.x), y0 = Math.Max(0, area.Min.y);
            int x1 = Math.Min(Grid.WidthInCells - 1, area.Max.x), y1 = Math.Min(Grid.HeightInCells - 1, area.Max.y);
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
