using System;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>The cells of one world in one 16x16 chunk of the live grid, as a <see cref="CellResyncDigest"/> (host and client alike).</summary>
    internal static class CellResyncGrid
    {
        private static CellPhase[] _phases;
        private static int _phaseCount = -1;

        public static CellPhase[] Phases()
        {
            int count = ElementLoader.elements?.Count ?? 0;
            if (_phases == null || count != _phaseCount)
            {
                _phases = CellDigestDump.Phases();
                _phaseCount = count;
            }
            return _phases;
        }

        public static void ChunkRect(int chunk, int width, int height, out int x0, out int y0, out int x1, out int y1)
        {
            int perRow = EntityDigest.ChunksPerRow(width);
            x0 = chunk % perRow * EntityDigest.ChunkSize;
            y0 = chunk / perRow * EntityDigest.ChunkSize;
            x1 = Math.Min(width, x0 + EntityDigest.ChunkSize);
            y1 = Math.Min(height, y0 + EntityDigest.ChunkSize);
        }

        public static CellResyncDigest Digest(int world, int chunk, CellResyncDigestBuilder builder)
        {
            var phases = Phases();
            int width = Grid.WidthInCells, height = Grid.HeightInCells;
            ChunkRect(chunk, width, height, out int x0, out int y0, out int x1, out int y1);
            builder.Reset();
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int cell = y * width + x;
                    if (Grid.WorldIdx[cell] != world) continue;
                    int element = Grid.ElementIdx[cell];
                    builder.Add(cell, element, element < phases.Length ? phases[element] : CellPhase.Vacuum, Grid.Mass[cell], Grid.Temperature[cell]);
                }
            return builder.Finish();
        }
    }

    /// <summary>
    /// Client side of the M5 chunk resync: answers the host's digest requests and writes chunk repairs through the
    /// cell-delta path (<see cref="WorldUpdatePacket.OnDispatched"/>: same validation, constructed tiles kept).
    /// The host decides what to check and when (<see cref="CellDeltaSyncer"/>), so its "synccfg" switches act at once.
    /// </summary>
    internal static class CellResyncClient
    {
        private static readonly CellResyncDigestBuilder Builder = new CellResyncDigestBuilder();
        private static long _requests, _chunks, _rejected, _repairs, _repairCells, _repairErrors;
        private static readonly long[] Reasons = new long[16];
        private static double _lastRepairAt = -1.0;
        private static string _lastRepair = "";

        public static void OnRequest(CellDigestRequestPacket request)
        {
            int width = Grid.WidthInCells, height = Grid.HeightInCells;
            if (width <= 0 || height <= 0 || request.GridWidth != width || Grid.WorldIdx == null)
            {
                _rejected++;
                return;
            }
            int chunks = EntityDigest.ChunkCount(width, height);
            var reply = new CellDigestReplyPacket
            {
                PlayerId = MultiplayerSession.LocalUserID,
                RequestId = request.RequestId,
                WorldId = request.WorldId,
                GridWidth = width,
            };
            foreach (int chunk in request.Chunks)
            {
                if (chunk < 0 || chunk >= chunks) continue;
                reply.Chunks.Add(chunk);
                reply.Digests.Add(CellResyncGrid.Digest(request.WorldId, chunk, Builder));
            }
            PacketSender.SendToHost(reply, PacketSendMode.Reliable);
            _requests++;
            _chunks += reply.Chunks.Count;
        }

        public static void OnRepair(CellChunkResyncPacket repair)
        {
            int width = Grid.WidthInCells, height = Grid.HeightInCells;
            if (width <= 0 || height <= 0 || repair.GridWidth != width || repair.Chunk < 0 || repair.Chunk >= EntityDigest.ChunkCount(width, height))
            {
                _rejected++;
                return;
            }
            try
            {
                CellResyncGrid.ChunkRect(repair.Chunk, width, height, out int x0, out int y0, out int x1, out int y1);
                var cells = CellResyncPayload.Decode(repair.Payload);
                // Protocol 39: the repair is host data of frame HostFrame and goes through the same per-cell order.
                var updates = new WorldUpdatePacket
                {
                    Updates = new List<WorldUpdatePacket.CellUpdate>(cells.Count),
                    Ordered = true,
                    LocalRepair = true,
                    HostFrame = repair.HostFrame,
                    WorldId = repair.WorldId >= 0 && repair.WorldId < byte.MaxValue ? (byte)repair.WorldId : byte.MaxValue,
                    WorldEpoch = repair.WorldEpoch,
                };
                foreach (var c in cells)
                {
                    int x = x0 + c.Index % EntityDigest.ChunkSize, y = y0 + c.Index / EntityDigest.ChunkSize;
                    if (x >= x1 || y >= y1) continue;
                    updates.Updates.Add(new WorldUpdatePacket.CellUpdate
                    {
                        Cell = y * width + x,
                        ElementIdx = c.Element,
                        Mass = c.Mass,
                        Temperature = c.Temperature,
                        DiseaseIdx = c.DiseaseIdx,
                        DiseaseCount = c.DiseaseCount,
                    });
                }
                updates.OnDispatched();
                _repairs++;
                _repairCells += updates.Updates.Count;
                Count(Reasons, (CellResyncReason)repair.Reasons);
                _lastRepairAt = MonotonicClock.Seconds;
                _lastRepair = $"w{repair.WorldId} chunk {x0 / EntityDigest.ChunkSize},{y0 / EntityDigest.ChunkSize} {CellResyncReasons.Format((CellResyncReason)repair.Reasons)} attempt={repair.Attempt} cells={updates.Updates.Count}";
            }
            catch (Exception ex)
            {
                _repairErrors++;
                if (_repairErrors <= 5) DebugConsole.LogWarning($"[CellResync] bad chunk repair: {ex.Message}");
            }
        }

        internal static void Count(long[] counters, CellResyncReason reasons)
        {
            for (int bit = 0; bit < counters.Length; bit++)
                if (((int)reasons & (1 << bit)) != 0) counters[bit]++;
        }

        internal static Dictionary<string, object> ReasonTable(long[] counters)
        {
            var table = new Dictionary<string, object>();
            foreach (var (flag, name) in CellResyncReasons.All)
            {
                int bit = 0;
                while ((1 << bit) != (int)flag) bit++;
                table[name] = counters[bit];
            }
            return table;
        }

        public static void ResetCounters()
        {
            _requests = _chunks = _rejected = _repairs = _repairCells = _repairErrors = 0;
            Array.Clear(Reasons, 0, Reasons.Length);
        }

        public static Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["requests"] = _requests,
            ["chunksDigested"] = _chunks,
            ["rejected"] = _rejected,
            ["repairs"] = _repairs,
            ["repairCells"] = _repairCells,
            ["repairErrors"] = _repairErrors,
            ["reasons"] = ReasonTable(Reasons),
            ["lastRepairAgoS"] = _lastRepairAt >= 0.0 ? Math.Round(MonotonicClock.Seconds - _lastRepairAt, 1) : -1.0,
            ["lastRepair"] = _lastRepair,
        };

        public static string Summary() =>
            $"resync client requests={_requests} chunks={_chunks} rejected={_rejected} repairs={_repairs} cells={_repairCells} errors={_repairErrors} last=[{_lastRepair}]";
    }
}
