using System;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.World;
using ONI_Together.SharedUniverse;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Host side of the M5 chunk resync (CellResync=true, needs CellInterestSync): closes the gap of the shadow deltas,
    /// which only send cells that changed on the host, so a cell the client's own sim moved away is never corrected.
    /// <para>
    /// Every CellResyncIntervalMs each ready player is asked for the digests of CellResyncBatchSize chunks of the world it
    /// views (<see cref="CellResyncPlanner"/>: re-checks, then its viewport, then a rotation over the whole world). The
    /// reply is compared with the host's own digest of the same chunks (<see cref="CellResyncCompare"/>); a mismatch seen
    /// CellResyncConfirmRounds times in a row queues a repair (<see cref="CellResyncTracker"/>): the host's state of every
    /// cell of that world in the chunk, which also becomes the player's shadow, so the next deltas start from what the
    /// client really has. Repairs share the player's cell budget (at most CellResyncBudgetShare of it) and rest
    /// CellResyncCooldownMs per chunk (doubling while they do not hold). If CellResyncEscalationPercent of a world's chunks
    /// mismatch for CellResyncEscalationRounds rounds, the host logs it and, with CellResyncWorldEscalation, queues the
    /// whole world (chunk by chunk, same budget) instead of a full Hard Sync; the harness "resync world" does it by hand.
    /// </para>
    /// </summary>
    internal static partial class CellDeltaSyncer
    {
        private const double ResyncReplyTimeoutSeconds = 5.0;
        private const int ResyncRepairsPerTick = 2;
        private const double ResyncBurstSeconds = 1.0;
        private const int RepairHeaderBytes = 4 + 4 + 4 + 2 + 1 + 4 + 4;

        internal sealed class ResyncRecord
        {
            public double AtS;
            public string Player;
            public int World, ChunkX, ChunkY, Attempt, Cells, Bytes;
            public string Reasons;
            public double WaitMs;
            public float MassScore, MassKg, TemperatureScore, TemperatureK;
            public string MassPhase, TemperaturePhase;
        }

        private struct MotionState
        {
            public uint Hash;
            public byte SuppressedCount;
        }

        private sealed class ResyncState
        {
            public CellResyncPlanner Planner;
            public CellResyncTracker Tracker;
            public readonly CellResyncEscalation Escalation = new CellResyncEscalation();
            public ByteBudget Budget;
            public bool Outstanding;
            public ushort RequestId;
            public double SentAt;
            public int RequestWorld = -1;
            public readonly List<int> RequestChunks = new List<int>();
            public double NextRequestAt;
            public int LastWorld = int.MinValue;
            public readonly Dictionary<int, CellResyncErrors> Errors = new Dictionary<int, CellResyncErrors>();
            public readonly Dictionary<int, MotionState> LastHostLiquidHash = new Dictionary<int, MotionState>();
            public readonly Dictionary<int, MotionState> LastHostVacuumHash = new Dictionary<int, MotionState>();
            public readonly LatencyHistogram RttMs = new LatencyHistogram(2.0, 2500);
            public readonly LatencyHistogram MassScore = new LatencyHistogram(0.05, 400);
            public readonly LatencyHistogram TemperatureScore = new LatencyHistogram(0.05, 400);
            public readonly long[] Reasons = new long[16];
            public long Requests, Replies, Timeouts, Stale, Compared, Matched, Mismatched, Rechecks, Cooldowns, Queued;
            public long Repairs, RepairCells, RepairBytes, BudgetWaits, WorldResyncs, EscalationOffers;

            public void ResetCounters()
            {
                Requests = Replies = Timeouts = Stale = Compared = Matched = Mismatched = Rechecks = Cooldowns = Queued = 0;
                Repairs = RepairCells = RepairBytes = BudgetWaits = WorldResyncs = EscalationOffers = 0;
                Array.Clear(Reasons, 0, Reasons.Length);
                RttMs.Reset();
                MassScore.Reset();
                TemperatureScore.Reset();
                Escalation.ResetCounters();
            }
        }

        private static readonly RingLog<ResyncRecord> ResyncLog = new RingLog<ResyncRecord>(64);
        private static readonly CellResyncDigestBuilder HostBuilder = new CellResyncDigestBuilder();
        private static readonly List<CellResyncCell> RepairCells = new List<CellResyncCell>(CellResyncPayload.MaxCells);
        private static readonly List<int> ResyncBatch = new List<int>();
        private static ushort _resyncRequestId;
        private static long _resyncLogged;

        /// <summary>Harness "resync hold on": no requests and no repairs, state kept (the scenario's paused drift samples).</summary>
        internal static bool ResyncHold;

        /// <summary>Per tick and player, before the delta scan: repairs first (they replace whole chunks), then the next request.</summary>
        private static void ResyncTick(Client client, double now)
        {
            if (!HighTickSettings.CellResync)
            {
                client.Resync = null;
                return;
            }
            var s = client.Resync ??= new ResyncState
            {
                Planner = new CellResyncPlanner(_map),
                Tracker = new CellResyncTracker(_map.Count),
                Budget = new ByteBudget(ResyncRate(client), ResyncBurstSeconds, now),
                NextRequestAt = now + HighTickSettings.CellResyncIntervalSeconds,
            };
            if (ResyncHold) return;
            SendRepairs(client, s, now);
            if (s.Outstanding && now - s.SentAt > ResyncReplyTimeoutSeconds)
            {
                s.Outstanding = false;
                s.Timeouts++;
            }
            if (!s.Outstanding && now >= s.NextRequestAt)
                SendDigestRequest(client, s, now);
        }

        private static double ResyncRate(Client client)
        {
            double baseRate = client?.Budget != null ? client.Budget.RatePerSecond : HighTickSettings.CellBudgetBytesPerSecond;
            return baseRate * HighTickSettings.CellResyncBudgetShare;
        }

        private static void SendDigestRequest(Client client, ResyncState s, double now)
        {
            ulong id = client.Player.PlayerId;
            s.NextRequestAt = now + HighTickSettings.CellResyncIntervalSeconds;
            int world = WorldViewRegistry.GetActiveWorld(id);
            if (world >= 0 && WorldTimelineService.HasAnyPausedWorld && WorldTimelineService.IsWorldPaused(world))
                return;
            if (world >= 0 && LiveWorldSwapService.HasAnyPendingClientAcks && LiveWorldSwapService.IsClientPendingSwapForWorld(id, world))
                return;
            if (world != s.LastWorld)
            {
                s.Tracker.ClearRechecks();
                s.LastWorld = world;
            }
            int count = s.Planner.NextBatch(world, client.ViewX0, client.ViewY0, client.ViewX1, client.ViewY1, s.Tracker.Rechecks, now,
                HighTickSettings.CellResyncBatchSize, HighTickSettings.CellResyncRecheckSeconds, ResyncBatch, out bool roundEnded);
            if (roundEnded) EndResyncRound(client, s, world, now);
            if (count == 0) return;
            s.Outstanding = true;
            s.RequestId = ++_resyncRequestId;
            s.SentAt = now;
            s.RequestWorld = world;
            s.RequestChunks.Clear();
            s.RequestChunks.AddRange(ResyncBatch);
            PacketSender.SendToPlayer(id, new CellDigestRequestPacket
            {
                RequestId = s.RequestId,
                WorldId = world,
                GridWidth = _map.GridWidth,
                Chunks = ResyncBatch.ToArray(),
            }, PacketSendMode.Reliable);
            s.Requests++;
        }

        private static void EndResyncRound(Client client, ResyncState s, int world, double now)
        {
            var chunks = s.Planner.WorldChunks(world);
            s.Tracker.Count(chunks, out int observed, out int mismatched);
            if (!s.Escalation.EndRound(world, observed, mismatched, HighTickSettings.CellResyncEscalationPercent,
                    HighTickSettings.CellResyncEscalationRounds, now))
                return;
            string what = $"[CellResync] player {client.Player.PlayerId} world {world}: {mismatched}/{observed} chunks mismatched for "
                + $"{HighTickSettings.CellResyncEscalationRounds} rounds (>= {HighTickSettings.CellResyncEscalationPercent}%)";
            if (HighTickSettings.CellResyncWorldEscalation)
            {
                int queued = QueueWorldResync(client, world, CellResyncReason.World, now);
                s.WorldResyncs++;
                DebugConsole.LogWarning($"{what}: world resync, {queued} chunks queued (instead of a hard sync)");
            }
            else
            {
                s.EscalationOffers++;
                DebugConsole.LogWarning($"{what}: a world resync would help (TestHarness 'resync world {world} {client.Player.PlayerId}' or synccfg resyncWorld=1)");
            }
        }

        private static int QueueWorldResync(Client client, int world, CellResyncReason reason, double now)
        {
            var s = client.Resync;
            if (s == null) return 0;
            int queued = 0;
            foreach (int chunk in s.Planner.WorldChunks(world))
                if (s.Tracker.Enqueue(chunk, world, reason, now)) queued++;
            s.Queued += queued;
            return queued;
        }

        /// <summary>A CellDigestReplyPacket arrived: compare each chunk with the host's grid now.</summary>
        internal static void OnDigestReply(ulong playerId, CellDigestReplyPacket reply)
        {
            if (!Clients.TryGetValue(playerId, out var client) || client.Resync == null || _map == null) return;
            var s = client.Resync;
            if (!s.Outstanding || reply.RequestId != s.RequestId || reply.WorldId != s.RequestWorld || reply.GridWidth != _map.GridWidth)
            {
                s.Stale++;
                return;
            }
            double now = MonotonicClock.Seconds;
            s.Outstanding = false;
            s.Replies++;
            s.RttMs.Record((now - s.SentAt) * 1000.0);
            try
            {
                var tolerances = HighTickSettings.CellResyncTolerances;
                int confirm = HighTickSettings.CellResyncConfirmRounds;
                for (int i = 0; i < reply.Chunks.Count && i < reply.Digests.Count; i++)
                {
                    int chunk = reply.Chunks[i];
                    if (chunk < 0 || chunk >= _map.Count || !s.RequestChunks.Contains(chunk)) { s.Stale++; continue; }
                    var clientDigest = reply.Digests[i];
                    var host = CellResyncGrid.Digest(reply.WorldId, chunk, HostBuilder);
                    bool hadPrevLiquid = s.LastHostLiquidHash.TryGetValue(chunk, out var prevLiquid);
                    bool hostLiquidMoving = hadPrevLiquid && prevLiquid.Hash != host.LiquidHash;
                    bool hadPrevVacuum = s.LastHostVacuumHash.TryGetValue(chunk, out var prevVacuum);
                    bool hostVacuumMoving = hadPrevVacuum && prevVacuum.Hash != host.VacuumHash;
                    var reasons = CellResyncCompare.Classify(host, clientDigest, tolerances, out var errors);
                    byte nextSuppressed = 0;
                    if ((reasons & CellResyncReason.Liquid) != 0)
                    {
                        int liquidCellDelta = Math.Abs(host.LiquidCells - clientDigest.LiquidCells);
                        if (hostLiquidMoving
                            && prevLiquid.SuppressedCount < 3
                            && liquidCellDelta <= 2
                            && !CellResyncCompare.PresenceDiffers(host.LiquidStrong, host.LiquidWeak, clientDigest.LiquidStrong, clientDigest.LiquidWeak))
                        {
                            // Host liquid is actively moving (waterfall/dripping): suppress transient cell-level hash noise up to 3 rounds.
                            reasons &= ~CellResyncReason.Liquid;
                            nextSuppressed = (byte)(prevLiquid.SuppressedCount + 1);
                        }
                    }
                    s.LastHostLiquidHash[chunk] = new MotionState
                    {
                        Hash = host.LiquidHash,
                        SuppressedCount = nextSuppressed,
                    };
                    byte nextVacuumSuppressed = 0;
                    if ((reasons & CellResyncReason.Vacuum) != 0)
                    {
                        int vacuumCellDelta = Math.Abs(host.VacuumCells - clientDigest.VacuumCells);
                        if (hostVacuumMoving
                            && prevVacuum.SuppressedCount < 3
                            && vacuumCellDelta <= 4)
                        {
                            // Host vacuum boundary is actively moving (pumping down / space venting):
                            // suppress transient cell-level vacuum hash noise up to 3 rounds while it settles.
                            reasons &= ~CellResyncReason.Vacuum;
                            nextVacuumSuppressed = (byte)(prevVacuum.SuppressedCount + 1);
                        }
                    }
                    s.LastHostVacuumHash[chunk] = new MotionState
                    {
                        Hash = host.VacuumHash,
                        SuppressedCount = nextVacuumSuppressed,
                    };
                    s.Compared++;
                    s.MassScore.Record(errors.MassScore);
                    s.TemperatureScore.Record(errors.TemperatureScore);
                    if (reasons == CellResyncReason.None) s.Matched++;
                    else { s.Mismatched++; CellResyncClient.Count(s.Reasons, reasons); }
                    switch (s.Tracker.Observe(chunk, reply.WorldId, reasons, now, confirm))
                    {
                        case CellResyncVerdict.Recheck: s.Rechecks++; break;
                        case CellResyncVerdict.Cooldown: s.Cooldowns++; break;
                        case CellResyncVerdict.Repair: s.Queued++; s.Errors[chunk] = errors; break;
                    }
                }
            }
            catch (Exception ex)
            {
                _errors++;
                _lastError = ex.Message;
                if (_errors <= 5 || _errors % 100 == 0) DebugConsole.LogError($"[CellResync] digest reply failed (#{_errors}): {ex}");
            }
        }

        private static void SendRepairs(Client client, ResyncState s, double now)
        {
            if (s.Tracker.QueueCount == 0) return;
            double rate = ResyncRate(client);
            if (Math.Abs(s.Budget.RatePerSecond - rate) > 0.5) s.Budget.SetRate(rate, ResyncBurstSeconds);
            s.Budget.Refill(now);
            client.Budget.Refill(now);
            double cooldown = HighTickSettings.CellResyncCooldownSeconds;
            for (int sent = 0; sent < ResyncRepairsPerTick && s.Tracker.QueueCount > 0; sent++)
            {
                if (!s.Budget.CanSpend || !client.Budget.CanSpend)
                {
                    s.BudgetWaits++;
                    return;
                }
                s.Tracker.TryDequeue(out var repair);
                if (!_map.Contains(repair.Chunk, repair.World)
                    || (LiveWorldSwapService.HasAnyPendingClientAcks
                        && LiveWorldSwapService.IsClientPendingSwapForWorld(client.Player.PlayerId, repair.World)))
                {
                    s.Tracker.OnRepairDropped(repair.Chunk);
                    continue;
                }
                int bytes = SendRepair(client, s, repair, now);
                s.Budget.Spend(bytes);
                client.Budget.Spend(bytes);
                s.Tracker.OnRepairSent(repair.Chunk, now, cooldown);
            }
        }

        /// <summary>Sends the host's state of the chunk's cells of that world and makes it the player's shadow there.</summary>
        private static int SendRepair(Client client, ResyncState s, CellResyncRepair repair, double now)
        {
            _map.CellRect(repair.Chunk, out int x0, out int y0, out int x1, out int y1);
            int width = _map.GridWidth;
            RepairCells.Clear();
            for (int y = y0; y < y1; y++)
                for (int x = x0; x < x1; x++)
                {
                    int cell = y * width + x;
                    if (Grid.WorldIdx[cell] != repair.World) continue;
                    ushort element = Grid.ElementIdx[cell];
                    float mass = Grid.Mass[cell], temperature = Grid.Temperature[cell];
                    byte diseaseIdx = Grid.DiseaseIdx[cell];
                    int diseaseCount = Grid.DiseaseCount[cell];
                    RepairCells.Add(new CellResyncCell
                    {
                        Index = (byte)((y - y0) * EntityDigest.ChunkSize + (x - x0)),
                        Element = element,
                        Mass = mass,
                        Temperature = temperature,
                        DiseaseIdx = diseaseIdx,
                        DiseaseCount = diseaseCount,
                    });
                    client.Element[cell] = element;
                    client.Mass[cell] = mass;
                    client.Temperature[cell] = temperature;
                    client.DiseaseIdx[cell] = diseaseIdx;
                    client.DiseaseCount[cell] = diseaseCount;
                    if (client.VacuumEcho.Count > 0)
                        client.VacuumEcho.Cancel(cell);
                }
            int attempt = s.Tracker.Repairs(repair.Chunk) + 1;
            var payload = CellResyncPayload.Encode(RepairCells);
            PacketSender.SendToPlayer(client.Player.PlayerId, new CellChunkResyncPacket
            {
                WorldId = repair.World,
                Chunk = repair.Chunk,
                GridWidth = width,
                Reasons = (ushort)repair.Reasons,
                Attempt = (byte)Math.Min(attempt, byte.MaxValue),
                Payload = payload,
                HostFrame = SimEdge.HostFrame,
                WorldEpoch = CellOrder.HostEpoch(repair.World),
            }, PacketSendMode.Reliable);
            int bytes = payload.Length + RepairHeaderBytes;
            s.Repairs++;
            s.RepairCells += RepairCells.Count;
            s.RepairBytes += bytes;
            s.Errors.TryGetValue(repair.Chunk, out var errors);
            s.Errors.Remove(repair.Chunk);
            int cx = repair.Chunk % _map.ChunksPerRow, cy = repair.Chunk / _map.ChunksPerRow;
            ResyncLog.Add(new ResyncRecord
            {
                AtS = Math.Round(now, 2),
                Player = client.Player.PlayerId.ToString(),
                World = repair.World, ChunkX = cx, ChunkY = cy, Attempt = attempt, Cells = RepairCells.Count, Bytes = bytes,
                Reasons = CellResyncReasons.Format(repair.Reasons),
                WaitMs = Math.Round((now - repair.QueuedAt) * 1000.0, 1),
                MassScore = errors.MassScore, MassKg = errors.MassKg, MassPhase = errors.MassScore > 0 ? errors.MassPhase.ToString() : "",
                TemperatureScore = errors.TemperatureScore, TemperatureK = errors.TemperatureK,
                TemperaturePhase = errors.TemperatureScore > 0 ? errors.TemperaturePhase.ToString() : "",
            });
            if (++_resyncLogged <= 20 || _resyncLogged % 200 == 0)
                DebugConsole.Log($"[CellResync] repair #{_resyncLogged} for {client.Player.PlayerId}: w{repair.World} chunk {cx},{cy} "
                    + $"{CellResyncReasons.Format(repair.Reasons)} attempt={attempt} cells={RepairCells.Count} bytes={bytes} "
                    + $"massScore={errors.MassScore:F2} tempScore={errors.TemperatureScore:F2}");
            return bytes;
        }
    }
}
