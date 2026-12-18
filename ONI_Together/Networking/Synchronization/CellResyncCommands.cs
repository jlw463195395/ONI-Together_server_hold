using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using ONI_Together.Networking.Components;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    internal static partial class CellDeltaSyncer
    {
        private static Dictionary<string, object> Hist(LatencyHistogram h) => new Dictionary<string, object>
        {
            ["count"] = h.Count,
            ["mean"] = Math.Round(h.Mean, 3),
            ["p50"] = Math.Round(h.Percentile(0.5), 2),
            ["p95"] = Math.Round(h.Percentile(0.95), 2),
            ["p99"] = Math.Round(h.Percentile(0.99), 2),
            ["max"] = Math.Round(h.Max, 2),
        };

        /// <summary>Host: per player counters, score histograms (1 = at the tolerance), worlds and the latest repairs.</summary>
        internal static Dictionary<string, object> DescribeResync(int last)
        {
            var players = new List<object>();
            foreach (var kv in Clients)
            {
                var s = kv.Value.Resync;
                if (s == null) continue;
                players.Add(new Dictionary<string, object>
                {
                    ["peer"] = kv.Key.ToString(),
                    ["world"] = s.LastWorld,
                    ["rounds"] = s.LastWorld >= 0 ? s.Planner.Rounds(s.LastWorld) : 0,
                    ["requests"] = s.Requests, ["replies"] = s.Replies, ["timeouts"] = s.Timeouts, ["stale"] = s.Stale,
                    ["compared"] = s.Compared, ["matched"] = s.Matched, ["mismatched"] = s.Mismatched,
                    ["mismatchPercent"] = s.Compared > 0 ? Math.Round(100.0 * s.Mismatched / s.Compared, 2) : 0.0,
                    ["rechecks"] = s.Rechecks, ["cooldowns"] = s.Cooldowns, ["queued"] = s.Queued, ["queue"] = s.Tracker.QueueCount,
                    ["repairs"] = s.Repairs, ["repairCells"] = s.RepairCells, ["repairBytes"] = s.RepairBytes,
                    ["budgetWaits"] = s.BudgetWaits, ["budgetAvailable"] = Math.Round(s.Budget.Available),
                    ["worldResyncs"] = s.WorldResyncs, ["escalationOffers"] = s.EscalationOffers,
                    ["reasons"] = CellResyncClient.ReasonTable(s.Reasons),
                    ["rttMs"] = Hist(s.RttMs), ["massScore"] = Hist(s.MassScore), ["temperatureScore"] = Hist(s.TemperatureScore),
                    ["worlds"] = s.Escalation.Worlds().Select(w => (object)new Dictionary<string, object>
                    {
                        ["world"] = w.World, ["mismatchPercent"] = Math.Round(w.Percent, 2), ["observed"] = w.Observed,
                        ["mismatched"] = w.Mismatched, ["consecutive"] = w.Consecutive,
                    }).ToList(),
                });
            }
            return new Dictionary<string, object>
            {
                ["enabled"] = HighTickSettings.CellResync,
                ["hold"] = ResyncHold,
                ["players"] = players,
                ["repairsLogged"] = _resyncLogged,
                ["last"] = ResyncLog.Latest(last),
            };
        }

        internal static string ResyncSummary()
        {
            long compared = 0, mismatched = 0, repairs = 0, bytes = 0, queue = 0, timeouts = 0, offers = 0, worlds = 0;
            var reasons = new long[16];
            int players = 0;
            foreach (var client in Clients.Values)
            {
                var s = client.Resync;
                if (s == null) continue;
                players++;
                compared += s.Compared; mismatched += s.Mismatched; repairs += s.Repairs; bytes += s.RepairBytes;
                queue += s.Tracker.QueueCount; timeouts += s.Timeouts; offers += s.EscalationOffers; worlds += s.WorldResyncs;
                for (int i = 0; i < reasons.Length; i++) reasons[i] += s.Reasons[i];
            }
            string table = string.Join(" ", CellResyncClient.ReasonTable(reasons).Where(r => (long)r.Value > 0).Select(r => r.Key + "=" + r.Value));
            var latest = ResyncLog.Latest(1).FirstOrDefault();
            return $"resync enabled={HighTickSettings.CellResync} hold={ResyncHold} players={players} compared={compared} mismatched={mismatched} "
                + $"repairs={repairs} bytes={bytes} queue={queue} timeouts={timeouts} offers={offers} worldResyncs={worlds} reasons=[{table}] "
                + (latest == null ? "last=none" : $"last=w{latest.World} {latest.ChunkX},{latest.ChunkY} {latest.Reasons} at {latest.AtS}s");
        }

        internal static void ResetResync(bool clearLog)
        {
            foreach (var client in Clients.Values) client.Resync?.ResetCounters();
            if (clearLog) { ResyncLog.Clear(); _resyncLogged = 0; }
        }

        /// <summary>Harness: queue a world (cx &lt; 0) or one chunk for one player (0 = every player with resync state).</summary>
        internal static string QueueResync(int world, int cx, int cy, ulong player)
        {
            if (!HighTickSettings.CellResync) return "resync is off (synccfg resync=1; needs cellInterest=1)";
            if (_map == null) return "no chunk map yet";
            double now = MonotonicClock.Seconds;
            int queued = 0, players = 0;
            foreach (var kv in Clients)
            {
                if ((player != 0 && kv.Key != player) || kv.Value.Resync == null) continue;
                players++;
                if (cx < 0) queued += QueueWorldResync(kv.Value, world, CellResyncReason.World, now);
                else
                {
                    int chunk = cy * _map.ChunksPerRow + cx;
                    if (cx < _map.ChunksPerRow && chunk >= 0 && chunk < _map.Count && _map.Contains(chunk, world)
                        && kv.Value.Resync.Tracker.Enqueue(chunk, world, CellResyncReason.Manual, now)) { queued++; kv.Value.Resync.Queued++; }
                }
            }
            return $"resync queued {queued} chunks of w{world} for {players} players";
        }
    }

    /// <summary>
    /// TestHarness "resync": [NAME [reset]] writes resync_NAME.json (host: per player state and the last repairs; client:
    /// its counters); reset; hold on|off (host: pause requests and repairs, keep the state); world W [PLAYER] and
    /// chunk W CX CY [PLAYER] queue repairs on the host; inject heat|mass|solid
    /// [CELL] makes the client's own cells drift in one chunk (default: the one under the camera) so the host has
    /// something to find: +40 K, half the gas and liquid mass, or up to four natural solid cells turned into vacuum.
    /// </summary>
    internal static class CellResyncCommands
    {
        public static string Execute(string[] a, string dir)
        {
            string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "now";
            bool host = MultiplayerSession.IsHost;
            switch (sub)
            {
                case "reset":
                    if (host) CellDeltaSyncer.ResetResync(true); else CellResyncClient.ResetCounters();
                    return "resync reset";
                case "world":
                    if (!host) return "resync world runs on the host";
                    return CellDeltaSyncer.QueueResync(int.Parse(a[2]), -1, -1, a.Length > 3 ? ulong.Parse(a[3]) : 0);
                case "chunk":
                    if (!host) return "resync chunk runs on the host";
                    return CellDeltaSyncer.QueueResync(int.Parse(a[2]), int.Parse(a[3]), int.Parse(a[4]), a.Length > 5 ? ulong.Parse(a[5]) : 0);
                case "hold":
                    if (!host) return "resync hold runs on the host";
                    CellDeltaSyncer.ResyncHold = a.Length < 3 || a[2] == "on" || a[2] == "1";
                    return $"resync hold={CellDeltaSyncer.ResyncHold}";
                case "inject":
                    return Inject(a.Length > 2 ? a[2].ToLowerInvariant() : "heat", a.Length > 3 ? int.Parse(a[3]) : -1);
            }
            var report = host
                ? new Dictionary<string, object> { ["host"] = true, ["state"] = CellDeltaSyncer.DescribeResync(50), ["config"] = HighTickSettings.Describe() }
                : new Dictionary<string, object> { ["host"] = false, ["state"] = CellResyncClient.Describe() };
            string path = Path.Combine(dir ?? ".", "resync_" + (a.Length > 1 ? a[1] : "now") + ".json");
            File.WriteAllText(path, JsonConvert.SerializeObject(report, Formatting.Indented));
            string line = host ? CellDeltaSyncer.ResyncSummary() : CellResyncClient.Summary();
            if (a.Length > 2 && a[2] == "reset")
            {
                if (host) CellDeltaSyncer.ResetResync(false); else CellResyncClient.ResetCounters();
            }
            return line + " -> " + path;
        }

        private static string Inject(string kind, int cell)
        {
            if (MultiplayerSession.IsHost) return "inject runs on a client (the host's own changes go out as deltas)";
            using var mirrorScope = ClientSimWriteFilter.Enter(Shared.Sync.MirrorWriteScope.Test); // Slice 4a: deliberate drift
            if (cell < 0)
            {
                if (!WorldStateSyncer.TryGetLocalViewport(out var rect, 0)) return "no viewport";
                cell = Grid.XYToCell(rect.x + rect.width / 2, rect.y + rect.height / 2);
            }
            if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] == byte.MaxValue) return $"bad cell {cell}";
            int width = Grid.WidthInCells, world = Grid.WorldIdx[cell], chunk = EntityDigest.ChunkOf(cell, width);
            CellResyncGrid.ChunkRect(chunk, width, Grid.HeightInCells, out int x0, out int y0, out int x1, out int y1);
            ushort vacuum = ElementLoader.FindElementByHash(SimHashes.Vacuum).idx;
            int changed = 0;
            for (int y = y0; y < y1 && changed < (kind == "solid" ? 4 : int.MaxValue); y++)
                for (int x = x0; x < x1 && changed < (kind == "solid" ? 4 : int.MaxValue); x++)
                {
                    int c = y * width + x;
                    if (Grid.WorldIdx[c] != world || Grid.Foundation[c]) continue;
                    var element = ElementLoader.elements[Grid.ElementIdx[c]];
                    float mass = Grid.Mass[c], temperature = Grid.Temperature[c];
                    if (kind == "heat" && mass > 0f && !element.IsVacuum)
                        SimMessages.ModifyCell(c, element.idx, temperature + 40f, mass, Grid.DiseaseIdx[c], Grid.DiseaseCount[c], SimMessages.ReplaceType.Replace);
                    else if (kind == "mass" && mass > 0f && (element.IsGas || element.IsLiquid))
                        SimMessages.ModifyCell(c, element.idx, temperature, mass * 0.5f, Grid.DiseaseIdx[c], Grid.DiseaseCount[c], SimMessages.ReplaceType.Replace);
                    else if (kind == "solid" && element.IsSolid)
                        SimMessages.ModifyCell(c, vacuum, 0f, 0f, byte.MaxValue, 0, SimMessages.ReplaceType.Replace);
                    else continue;
                    changed++;
                }
            int perRow = EntityDigest.ChunksPerRow(width);
            return string.Format(CultureInfo.InvariantCulture, "inject {0}: w{1} chunk {2},{3} cells={4}", kind, world, chunk % perRow, chunk / perRow, changed);
        }
    }
}
