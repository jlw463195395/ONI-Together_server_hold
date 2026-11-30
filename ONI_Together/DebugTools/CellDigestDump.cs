using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ONI_Together.Misc;
using ONI_Together.Networking;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.DebugTools
{
    /// <summary>
    /// Read-only cell drift detector (M5, TestHarness "cells TAG" / "celldiff"). "cells" digests every cell per world
    /// and per 16x16 chunk of the global grid (the interest-group chunks): element histogram hash, solid layout hash,
    /// total / gas / liquid mass and mass-weighted mean temperature (<see cref="CellChunkDigest"/>), a slice of
    /// cells per frame, and writes cells_TAG.json (one comma-separated row per chunk, written to a temporary file
    /// and renamed). "celldiff" compares a host and a client file (<see cref="CellDigestCompare"/>). Nothing is
    /// changed in the game; pause both sides first for a like-for-like snapshot.
    /// </summary>
    internal static class CellDigestDump
    {
        private const int CellsPerFrame = 131072;

        private sealed class Box
        {
            public CellChunkDigest Digest;
        }

        private static bool _running;

        public static string Start(string path, string tag, System.Action<string> done)
        {
            if (Grid.WidthInCells <= 0 || Grid.HeightInCells <= 0) return "no grid";
            if (_running) return "a cell digest is already running";
            _running = true;
            CoroutineRunner.RunOne(Run(path, tag, done));
            return $"started ({Grid.CellCount} cells, {CellsPerFrame} per frame)";
        }

        private static IEnumerator Run(string path, string tag, System.Action<string> done)
        {
            var watch = Stopwatch.StartNew();
            int width = Grid.WidthInCells, height = Grid.HeightInCells;
            int count = width * height;
            var phases = Phases();
            var digests = new Dictionary<long, Box>();
            int next = 0, frames = 0;
            string error = null;
            while (next < count && error == null)
            {
                try
                {
                    next = Slice(next, Math.Min(count, next + CellsPerFrame), width, phases, digests);
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                }
                frames++;
                if (next < count && error == null) yield return null;
            }

            string line;
            try
            {
                if (error != null) throw new InvalidOperationException(error);
                var rows = digests
                    .Select(kv => CellDigestEntry.From((int)(kv.Key >> 32), (int)(kv.Key & 0xFFFFFFFF) % EntityDigest.ChunksPerRow(width),
                        (int)(kv.Key & 0xFFFFFFFF) / EntityDigest.ChunksPerRow(width), kv.Value.Digest))
                    .OrderBy(e => e.World).ThenBy(e => e.ChunkY).ThenBy(e => e.ChunkX)
                    .ToList();
                var json = new Dictionary<string, object>
                {
                    ["host"] = MultiplayerSession.IsHost,
                    ["tag"] = tag,
                    ["cycle"] = GameClock.Instance?.GetCycle(),
                    ["time"] = GameClock.Instance != null ? Math.Round(GameClock.Instance.GetTime(), 1) : 0,
                    ["paused"] = SpeedControlScreen.Instance?.IsPaused,
                    ["grid"] = new[] { width, height },
                    ["chunkSize"] = EntityDigest.ChunkSize,
                    ["frames"] = frames,
                    ["ms"] = watch.ElapsedMilliseconds,
                    ["columns"] = CellDigestEntry.Columns,
                    ["rows"] = rows.Select(r => r.Format()).ToList(),
                };
                string temp = path + ".tmp";
                File.WriteAllText(temp, JsonConvert.SerializeObject(json, Formatting.None));
                if (File.Exists(path)) File.Delete(path);
                File.Move(temp, path);
                line = $"cells {tag} done: chunks={rows.Count} cells={count} frames={frames} ms={watch.ElapsedMilliseconds} path={path}";
            }
            catch (Exception ex)
            {
                line = $"cells {tag} FAILED: {ex.Message}";
            }
            finally
            {
                _running = false;
            }
            done?.Invoke(line);
        }

        private static int Slice(int start, int end, int width, CellPhase[] phases, Dictionary<long, Box> digests)
        {
            for (int cell = start; cell < end; cell++)
            {
                int world = Grid.WorldIdx[cell];
                if (world == byte.MaxValue) continue;
                int chunk = EntityDigest.ChunkOf(cell, width);
                long key = ((long)world << 32) | (uint)chunk;
                if (!digests.TryGetValue(key, out var box))
                    digests[key] = box = new Box();
                int element = Grid.ElementIdx[cell];
                var phase = element < phases.Length ? phases[element] : CellPhase.Vacuum;
                box.Digest.Add(cell, element, phase, Grid.Mass[cell], Grid.Temperature[cell]);
            }
            return end;
        }

        internal static CellPhase[] Phases()
        {
            var elements = ElementLoader.elements;
            var phases = new CellPhase[elements?.Count ?? 0];
            for (int i = 0; i < phases.Length; i++)
            {
                var e = elements[i];
                phases[i] = e == null ? CellPhase.Vacuum
                    : e.IsSolid ? CellPhase.Solid
                    : e.IsLiquid ? CellPhase.Liquid
                    : e.IsGas ? CellPhase.Gas
                    : CellPhase.Vacuum;
            }
            return phases;
        }

        /// <summary>"celldiff HOST_JSON CLIENT_JSON NAME [WORST]": writes celldiff_NAME.json and returns the summary line.</summary>
        public static string Diff(string hostPath, string clientPath, string outPath, int worst)
        {
            var host = Load(hostPath, out var hostInfo);
            var client = Load(clientPath, out var clientInfo);
            var report = CellDigestCompare.Compare(host, client, worst);
            var json = new Dictionary<string, object>
            {
                ["summary"] = report.Summary(),
                ["host"] = hostInfo,
                ["client"] = clientInfo,
                ["hostChunks"] = report.HostChunks,
                ["clientChunks"] = report.ClientChunks,
                ["matched"] = report.Matched,
                ["hostOnly"] = report.HostOnly,
                ["clientOnly"] = report.ClientOnly,
                ["elementMismatch"] = report.ElementMismatch,
                ["elementMismatchPercent"] = Math.Round(report.ElementMismatchPercent, 3),
                ["solidMismatch"] = report.SolidMismatch,
                ["solidMismatchPercent"] = Math.Round(report.SolidMismatchPercent, 3),
                ["driftedChunks"] = report.DriftChunks,
                ["driftedPercent"] = Math.Round(report.DriftPercent, 3),
                ["massDriftedPercent"] = Math.Round(report.MassDriftPercent, 3),
                ["temperatureDriftedPercent"] = Math.Round(report.TemperatureDriftPercent, 3),
                ["hostMassKg"] = Math.Round(report.HostMass, 1),
                ["massErrorKg"] = Math.Round(report.MassError, 2),
                ["massErrorPercent"] = Math.Round(report.MassErrorPercent, 4),
                ["chunkMassErrorP95Percent"] = Math.Round(report.ChunkMassErrorP95Percent, 3),
                ["chunkMassErrorMaxPercent"] = Math.Round(report.ChunkMassErrorMaxPercent, 3),
                ["temperatureChunks"] = report.TemperatureChunks,
                ["temperatureErrorMeanK"] = Math.Round(report.TemperatureErrorMeanK, 4),
                ["temperatureErrorP95K"] = Math.Round(report.TemperatureErrorP95K, 3),
                ["temperatureErrorMaxK"] = Math.Round(report.TemperatureErrorMaxK, 3),
                ["worlds"] = report.Worlds.Select(w => (object)new Dictionary<string, object>
                {
                    ["world"] = w.World,
                    ["chunks"] = w.Chunks,
                    ["elementMismatch"] = w.ElementMismatch,
                    ["elementMismatchPercent"] = Math.Round(w.ElementMismatchPercent, 3),
                    ["solidMismatch"] = w.SolidMismatch,
                    ["massErrorPercent"] = Math.Round(w.MassErrorPercent, 4),
                    ["temperatureErrorMeanK"] = Math.Round(w.TemperatureErrorMeanK, 4),
                }).ToList(),
                ["worstMass"] = report.WorstMass,
                ["worstTemperature"] = report.WorstTemperature,
                ["elementMismatches"] = report.ElementMismatches,
            };
            File.WriteAllText(outPath, JsonConvert.SerializeObject(json, Formatting.Indented));
            return report.Summary() + " -> " + outPath;
        }

        private static List<CellDigestEntry> Load(string path, out Dictionary<string, object> info)
        {
            var root = JObject.Parse(File.ReadAllText(path));
            var list = new List<CellDigestEntry>();
            int bad = 0;
            foreach (var row in root["rows"] ?? new JArray())
            {
                if (CellDigestEntry.TryParse((string)row, out var entry)) list.Add(entry);
                else bad++;
            }
            info = new Dictionary<string, object>
            {
                ["path"] = path,
                ["cycle"] = (object)root["cycle"] ?? "",
                ["time"] = (object)root["time"] ?? "",
                ["paused"] = (object)root["paused"] ?? "",
                ["rows"] = list.Count,
                ["badRows"] = bad,
            };
            return list;
        }
    }
}
