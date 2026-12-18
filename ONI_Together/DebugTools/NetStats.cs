using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using LiteNetLib;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync;
using ONI_Together.Networking.Packets;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Synchronization;
using Shared.Sync;
using Steamworks;

namespace ONI_Together.DebugTools
{
    /// <summary>
    /// Message and byte counters per packet type, channel (reliable / unreliable) and peer, both directions, on
    /// host and client (M5 high-tick sync). The transports feed it with whole packets: before chunking on the
    /// sender (TransportPacketSender.SendChunkedIfNeeded, SteamworksPacketSender), after reassembly on the
    /// receiver (PacketHandler.HandleIncoming, with the sender and channel the transport set just before);
    /// chunk fragments are counted apart. A bulk packet is also keyed by the packet type it batches.
    /// Always on and cheap: one dictionary update per message under a lock, no allocation once a row exists.
    /// PacketTracker (the dev UI) keeps per-type totals too, but no channel or peer, and it can be paused.
    /// Read by the TestHarness command "netstats".
    /// </summary>
    public static class NetStats
    {
        private static readonly object Gate = new object();
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static readonly TrafficCounters Counters = new TrafficCounters(0);
        private static readonly Dictionary<Type, int> TypeIds = new Dictionary<Type, int>();
        private static readonly Dictionary<object, ulong> PeerByConnection = new Dictionary<object, ulong>();
        private static int _peerCacheCount = -1;
        private static int _chunkedId, _bulkId;
        private static bool _idsResolved;
        private static long _errors;
        private static long _serverTicks;

        private static long _wheelSteps;

        /// <summary>Host: one OxySync server tick ran (OxySyncManager.Update).</summary>
        public static void RecordServerTick() => _serverTicks++;

        /// <summary>Host: the OxySync wheel advanced this many tick intervals in one frame (Phase 1: real-seconds wheel).</summary>
        public static void RecordWheelSteps(int steps) => _wheelSteps += steps;

        /// <summary>Server ticks since the process started (the sync HUD takes differences).</summary>
        public static long ServerTicks => _serverTicks;

        /// <summary>Totals since the last reset, for rate sampling (the sync HUD).</summary>
        public static void ReadTotals(out long sentMsgs, out long sentBytes, out long receivedMsgs, out long receivedBytes)
        {
            lock (Gate)
            {
                var sent = Counters.Total(TrafficDirection.Sent);
                var received = Counters.Total(TrafficDirection.Received);
                sentMsgs = sent.Messages;
                sentBytes = sent.Bytes;
                receivedMsgs = received.Messages;
                receivedBytes = received.Bytes;
            }
        }

        private static double Now => Clock.Elapsed.TotalSeconds;

        /// <summary>perf/net M1: copies the per-type totals (since the last reset) for NetPerf's 30 s deltas.</summary>
        public static void CopyTypeTotals(Dictionary<(int Id, int Inner, TrafficDirection Dir, TrafficChannel Channel), (long Msgs, long Bytes)> into)
        {
            lock (Gate)
            {
                foreach (var kv in Counters.Types)
                    into[kv.Key] = (kv.Value.Messages, kv.Value.Bytes);
            }
        }

        /// <summary>Peer id of the packet currently being dispatched on the main thread.</summary>
        public static ulong CurrentRxPeer => Shared.Networking.ReceiveContext.CurrentRxPeer;

        /// <summary>Transports, right before PacketHandler.HandleIncoming: who sent the next packet and how.</summary>
        public static void SetReceiveContext(ulong peer, bool reliable)
        {
            Shared.Networking.ReceiveContext.Set(peer, reliable);
        }

        /// <summary>A transport that does not report the channel (external transports).</summary>
        public static void SetReceiveContext(ulong peer)
        {
            Shared.Networking.ReceiveContext.Set(peer, TrafficChannel.Unknown);
        }

        /// <summary>Transports, in a finally block right after PacketHandler.HandleIncoming: clears receive context.</summary>
        public static void ClearReceiveContext()
        {
            Shared.Networking.ReceiveContext.Clear();
        }

        /// <summary>PacketHandler.HandleIncoming: one received payload (packet id first).</summary>
        public static void RecordReceived(byte[] data)
        {
            if (data == null || data.Length < 4) return;
            try
            {
                ResolveIds();
                int id = BitConverter.ToInt32(data, 0);
                lock (Gate)
                {
                    if (id == _chunkedId)
                    {
                        Counters.RecordFragment(TrafficDirection.Received, data.Length);
                        return;
                    }
                    int inner = id == _bulkId && data.Length >= 8 ? BitConverter.ToInt32(data, 4) : 0;
                    Counters.Record(id, inner, TrafficDirection.Received,
                        Shared.Networking.ReceiveContext.CurrentRxChannel,
                        Shared.Networking.ReceiveContext.CurrentRxPeer,
                        data.Length);
                }
            }
            catch
            {
                _errors++;
            }
        }

        /// <summary>A whole packet went out to <paramref name="connection"/> (before any chunking).</summary>
        public static void RecordSent(object connection, IPacket packet, int bytes, bool reliable)
        {
            if (packet == null) return;
            try
            {
                lock (Gate)
                {
                    var type = packet.GetType();
                    if (!TypeIds.TryGetValue(type, out int id))
                        TypeIds[type] = id = API_Helper.GetHashCode(type);
                    int inner = packet is BulkSenderPacket bulk ? bulk.InnerPacketId : 0;
                    Counters.Record(id, inner, TrafficDirection.Sent,
                        reliable ? TrafficChannel.Reliable : TrafficChannel.Unreliable, ResolvePeer(connection), bytes);
                }
            }
            catch
            {
                _errors++;
            }
        }

        /// <summary>One wire fragment of a chunked packet.</summary>
        public static void RecordSentFragment(int bytes)
        {
            lock (Gate) Counters.RecordFragment(TrafficDirection.Sent, bytes);
        }

        public static void Reset()
        {
            lock (Gate)
            {
                Counters.Reset(Now);
                PeerByConnection.Clear();
                _peerCacheCount = -1;
                _errors = 0;
            }
            SyncLatency.Positions.Reset();
            SyncLatency.Frames.Reset();
            EntitySyncCounters.Reset();
            AnimSyncCounters.Reset();
            NetworkIdentityRegistry.ResetFailureStats();
            _ticksAtReset = _serverTicks;
            _wheelStepsAtReset = _wheelSteps;
            SyncStats.ResetTotals();
            DupeWorldInterest.ResetCounters();
            CellDeltaSyncer.ResetCounters();
            CellResyncClient.ResetCounters();
            LogicTickBundleSync.ResetCounters(); // ---- Slice 3c: logic tick bundle ----
            ONI_Together.Networking.Components.ConduitClientFreeze.ResetCounters(); // ---- Slice 3b: conduit freeze ----
            ClientNativeMirror.ResetCounters(); // ---- Slice 4a: native mirror ----
            ThermalSync.ResetCounters(); // ---- Slice 4b: thermal streams ----
        }

        private static void ResolveIds()
        {
            if (_idsResolved) return;
            _chunkedId = API_Helper.GetHashCode(typeof(ChunkedPacket));
            _bulkId = API_Helper.GetHashCode(typeof(BulkSenderPacket));
            _idsResolved = true;
        }

        private static ulong ResolvePeer(object connection)
        {
            if (connection == null) return 0;
            if (connection is ulong direct) return direct;
            if (!MultiplayerSession.IsHost) return MultiplayerSession.HostUserID;
            var players = MultiplayerSession.ConnectedPlayers;
            if (players.Count != _peerCacheCount)
            {
                PeerByConnection.Clear();
                _peerCacheCount = players.Count;
            }
            if (PeerByConnection.TryGetValue(connection, out ulong cached)) return cached;
            foreach (var player in players.Values)
            {
                if (player.Connection != null && player.Connection.Equals(connection))
                {
                    PeerByConnection[connection] = player.PlayerId;
                    return player.PlayerId;
                }
            }
            return 0;
        }

        private static string PacketName(int id)
        {
            if (id == 0) return "";
            return PacketRegistry.TryGetPacketType(id, out var type) ? type.Name : "id:" + id;
        }

        private static string DirName(TrafficDirection dir) => dir == TrafficDirection.Sent ? "sent" : "received";

        private static string ChannelName(TrafficChannel channel) =>
            channel == TrafficChannel.Reliable ? "reliable" : channel == TrafficChannel.Unreliable ? "unreliable" : "unknown";

        private static Dictionary<string, object> Totals(TrafficTotals totals, double elapsed) => new Dictionary<string, object>
        {
            ["msgs"] = totals.Messages,
            ["bytes"] = totals.Bytes,
            ["msgsPerSec"] = Math.Round(TrafficCounters.Rate(totals.Messages, elapsed), 2),
            ["bytesPerSec"] = Math.Round(TrafficCounters.Rate(totals.Bytes, elapsed), 1),
        };

        private static Dictionary<string, object> Histogram(LatencyHistogram h) => new Dictionary<string, object>
        {
            ["count"] = h.Count,
            ["mean"] = Math.Round(h.Mean, 2),
            ["p50"] = Math.Round(h.Percentile(0.5), 1),
            ["p95"] = Math.Round(h.Percentile(0.95), 1),
            ["p99"] = Math.Round(h.Percentile(0.99), 1),
            ["max"] = Math.Round(h.Max, 1),
            ["negative"] = h.Negative,
        };

        /// <summary>The whole report as a JSON-ready object (TestHarness "netstats NAME").</summary>
        public static Dictionary<string, object> Report()
        {
            double now = Now;
            var report = new Dictionary<string, object>
            {
                ["host"] = MultiplayerSession.IsHost,
                ["transport"] = NetworkConfig.transport.ToString(),
                ["cycle"] = GameClock.Instance?.GetCycle(),
                ["time"] = GameClock.Instance != null ? Math.Round(GameClock.Instance.GetTime(), 1) : 0,
                ["speed"] = SpeedControlScreen.Instance?.GetSpeed(),
                ["paused"] = SpeedControlScreen.Instance?.IsPaused,
                ["players"] = MultiplayerSession.PlayerCount,
                ["remotePlayers"] = MultiplayerSession.RemotePlayerCount,
                ["activeWorld"] = ClusterManager.Instance?.activeWorldId,
            };
            lock (Gate)
            {
                double elapsed = Counters.Elapsed(now);
                report["elapsed"] = Math.Round(elapsed, 2);
                report["sent"] = Totals(Counters.Total(TrafficDirection.Sent), elapsed);
                report["received"] = Totals(Counters.Total(TrafficDirection.Received), elapsed);
                report["fragments"] = new Dictionary<string, object>
                {
                    ["sent"] = Totals(Counters.Fragments(TrafficDirection.Sent), elapsed),
                    ["received"] = Totals(Counters.Fragments(TrafficDirection.Received), elapsed),
                };
                report["types"] = Counters.Types.OrderByDescending(r => r.Value.Bytes).Select(r => (object)new Dictionary<string, object>
                {
                    ["type"] = PacketName(r.Key.Id),
                    ["inner"] = PacketName(r.Key.Inner),
                    ["dir"] = DirName(r.Key.Dir),
                    ["channel"] = ChannelName(r.Key.Channel),
                    ["msgs"] = r.Value.Messages,
                    ["bytes"] = r.Value.Bytes,
                    ["msgsPerSec"] = Math.Round(TrafficCounters.Rate(r.Value.Messages, elapsed), 2),
                    ["bytesPerSec"] = Math.Round(TrafficCounters.Rate(r.Value.Bytes, elapsed), 1),
                    ["avgBytes"] = r.Value.Messages > 0 ? r.Value.Bytes / r.Value.Messages : 0,
                }).ToList();
                report["peers"] = Counters.Peers.OrderBy(r => r.Key.Peer).ThenBy(r => r.Key.Dir).Select(r => (object)new Dictionary<string, object>
                {
                    ["peer"] = r.Key.Peer.ToString(),
                    ["dir"] = DirName(r.Key.Dir),
                    ["channel"] = ChannelName(r.Key.Channel),
                    ["msgs"] = r.Value.Messages,
                    ["bytes"] = r.Value.Bytes,
                    ["msgsPerSec"] = Math.Round(TrafficCounters.Rate(r.Value.Messages, elapsed), 2),
                    ["bytesPerSec"] = Math.Round(TrafficCounters.Rate(r.Value.Bytes, elapsed), 1),
                }).ToList();
                report["errors"] = _errors;
            }
            report["links"] = Links();
            report["transportBytesPerSec"] = TransportRates();
            // Skew-free since playtest-1: queueing delay above the fastest sample (per-entity minimum envelope of
            // local clock - host stamp) plus half the RTT. The old UTC(client) - UTC(host) measured clock skew.
            report["positionAgeMs"] = Histogram(SyncLatency.Positions);
            double window = Counters.Elapsed(now);
            report["entitySync"] = EntitySync(window);
            report["anims"] = Anims(window);
            report["serverTicksPerSec"] = Math.Round(TrafficCounters.Rate(_serverTicks - _ticksAtReset, window), 2);
            report["wheelStepsPerSec"] = Math.Round(TrafficCounters.Rate(_wheelSteps - _wheelStepsAtReset, window), 2);
            if (MultiplayerSession.IsHost)
            {
                report["conduitEdge"] = ONI_Together.Networking.Components.ConduitFlowSyncer.Instance?.DescribeEdge();
                report["logicTick"] = ONI_Together.Networking.Components.LogicStateSyncer.Instance?.DescribeTick();
            }
            report["logicTickBundle"] = LogicTickBundleSync.Describe(); // ---- Slice 3c: logic tick bundle ----
            report["lookupFailures"] = NetworkIdentityRegistry.DescribeFailures();
            report["pendingRemovals"] = ONI_Together.Networking.Packets.World.GroundItemPickedUpPacket.DescribePending();
            report["frameMs"] = Histogram(SyncLatency.Frames);
            report["syncCost"] = SyncCost(Counters.Elapsed(now));
            report["dupeInterest"] = DupeWorldInterest.Describe();
            report["cellSync"] = CellDeltaSyncer.Describe();
            report["cellResync"] = MultiplayerSession.IsHost ? CellDeltaSyncer.DescribeResync(10) : CellResyncClient.Describe();
            report["cellOrder"] = CellOrder.Describe();
            report["syncVarHold"] = ONI_Together.Networking.OxySync.Packets.SyncVarHold.Describe();
            report["config"] = HighTickSettings.Describe();
            report["features"] = FeatureFlags.DescribeJson();
            // ---- Slice 3b: conduit freeze (client re-phases / phase fights; the host's ticks and pulses under "host") ----
            report["conduitFreeze"] = ONI_Together.Networking.Components.ConduitClientFreeze.Describe();
            report["nativeMirror"] = ClientNativeMirror.Describe(); // ---- Slice 4a: B0 frames, write filter ----
            report["thermalSync"] = ThermalSync.Describe(); // ---- Slice 4b: building / item temperatures, rot states, radiation ----
            report["netPerf"] = NetPerf.Describe();
            if (MultiplayerSession.IsHost)
                report["interest"] = ONI_Together.Networking.OxySync.Components.OxySyncManager.DescribeInterest();
            return report;
        }

        private static long _ticksAtReset;
        private static long _wheelStepsAtReset;

        private static double PerMinute(long count, double elapsed) => Math.Round(elapsed > 1e-6 ? count * 60.0 / elapsed : 0.0, 1);

        /// <summary>Client: how host-synced entities moved (EntitySyncCounters), totals and per minute.</summary>
        private static Dictionary<string, object> EntitySync(double elapsed)
        {
            var c = new Dictionary<string, object>
            {
                ["samples"] = EntitySyncCounters.Samples,
                ["samplesPerSec"] = Math.Round(TrafficCounters.Rate(EntitySyncCounters.Samples, elapsed), 1),
                ["meanBufferMs"] = EntitySyncCounters.BufferFrames > 0 ? Math.Round((double)EntitySyncCounters.BufferMsSum / EntitySyncCounters.BufferFrames, 1) : 0.0,
                ["rttHalfMs"] = Math.Round(EntitySyncCounters.RttHalfMs, 1),
            };
            void Add(string name, long n)
            {
                c[name] = n;
                c[name + "PerMin"] = PerMinute(n, elapsed);
            }
            Add("snaps", EntitySyncCounters.Snaps);
            Add("teleports", EntitySyncCounters.Teleports);
            Add("resyncRequests", EntitySyncCounters.ResyncRequests);
            Add("resyncApplied", EntitySyncCounters.ResyncApplied);
            Add("holds", EntitySyncCounters.Holds);
            Add("extrapolations", EntitySyncCounters.Extrapolations);
            Add("outOfOrderDrops", EntitySyncCounters.OutOfOrderDrops);
            Add("clockResets", EntitySyncCounters.ClockResets);
            Add("visualsDeferred", EntitySyncCounters.VisualsDeferred);
            Add("visualsApplied", EntitySyncCounters.VisualsApplied);
            Add("visualsDropped", EntitySyncCounters.VisualsDropped);
            Add("resyncServed", EntitySyncCounters.ResyncServed);
            Add("commandsUnresolved", EntitySyncCounters.CommandsUnresolved);
            c["resyncTargets"] = TopTargets(EntitySyncCounters.ResyncTargets);
            c["commandTargets"] = TopTargets(EntitySyncCounters.CommandTargets);
            return c;
        }

        private static List<object> TopTargets(Dictionary<int, (string Name, long Count)> table)
        {
            return table.OrderByDescending(p => p.Value.Count).Take(8)
                .Select(p => (object)$"{p.Key} {p.Value.Name} x{p.Value.Count}").ToList();
        }

        /// <summary>Client: animation packets applied to host-synced entities (AnimSyncCounters), totals and per minute.</summary>
        private static Dictionary<string, object> Anims(double elapsed)
        {
            var c = new Dictionary<string, object>();
            void Add(string name, long n)
            {
                c[name] = n;
                c[name + "PerMin"] = PerMinute(n, elapsed);
            }
            Add("playApplied", AnimSyncCounters.PlayApplied);
            Add("playStale", AnimSyncCounters.PlayStale);
            Add("reconcileOverrides", AnimSyncCounters.ReconcileOverrides);
            Add("reconcileElapsedFixes", AnimSyncCounters.ReconcileElapsedFixes);
            Add("reconcileSkipped", AnimSyncCounters.ReconcileSkipped);
            return c;
        }

        /// <summary>One line for the harness result: totals and the five heaviest rows.</summary>
        public static string Summary(Dictionary<string, object> report)
        {
            string Rate(object totals) => totals is Dictionary<string, object> t ? $"{t["msgsPerSec"]}/s {t["bytesPerSec"]}B/s" : "?";
            var top = (report["types"] as List<object> ?? new List<object>()).Take(5)
                .Select(o => o is Dictionary<string, object> r ? $"{r["dir"]} {r["type"]}{(string.IsNullOrEmpty(r["inner"] as string) ? "" : "(" + r["inner"] + ")")} {r["channel"]} {r["bytesPerSec"]}B/s" : "");
            return $"elapsed={report["elapsed"]} sent={Rate(report["sent"])} received={Rate(report["received"])} top: {string.Join("; ", top)}";
        }

        /// <summary>Test harness (TestHarnessBehaviour.Update): one frame's unscaled duration.</summary>
        public static void RecordFrame(float seconds) => SyncLatency.Frames.Record(seconds * 1000.0);

        /// <summary>Main-thread cost of the periodic syncers since the last reset (SyncStats run totals).</summary>
        private static Dictionary<string, object> SyncCost(double elapsed)
        {
            var cost = new Dictionary<string, object>();
            foreach (var metric in SyncStats.AllMetrics)
            {
                if (metric.Runs == 0 || metric == SyncStats.AnimResyncRequest) continue; // that one records its retry interval
                cost[metric.Name] = new Dictionary<string, object>
                {
                    ["runs"] = metric.Runs,
                    ["totalMs"] = Math.Round(metric.TotalDurationMs, 1),
                    ["maxMs"] = Math.Round(metric.MaxDurationMs, 2),
                    ["msPerSec"] = Math.Round(elapsed > 1e-6 ? metric.TotalDurationMs / elapsed : 0.0, 3),
                };
            }
            return cost;
        }

        private static object TransportRates()
        {
            try
            {
                if (MultiplayerSession.IsHost)
                {
                    var server = NetworkConfig.TransportServer;
                    return new Dictionary<string, object> { ["in"] = Math.Round(server?.IncomingBandwidth ?? 0, 1), ["out"] = Math.Round(server?.OutgoingBandwidth ?? 0, 1) };
                }
                var client = NetworkConfig.TransportClient;
                return new Dictionary<string, object> { ["in"] = Math.Round(client?.IncomingBandwidth ?? 0, 1), ["out"] = Math.Round(client?.OutgoingBandwidth ?? 0, 1) };
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        /// <summary>Round-trip time (and LiteNetLib loss / Steam queue) per link, as the transports expose it.</summary>
        private static List<object> Links()
        {
            var links = new List<object>();
            if (!MultiplayerSession.IsHost)
            {
                int ping = -1;
                try { ping = NetworkConfig.TransportClient?.GetPing() ?? -1; } catch { }
                links.Add(new Dictionary<string, object> { ["peer"] = MultiplayerSession.HostUserID.ToString(), ["rttMs"] = ping });
                return links;
            }
            foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
            {
                if (player.PlayerId == MultiplayerSession.HostUserID) continue;
                var link = new Dictionary<string, object>
                {
                    ["peer"] = player.PlayerId.ToString(),
                    ["name"] = player.PlayerName,
                    ["ready"] = player.readyState.ToString(),
                    ["activeWorld"] = WorldViewRegistry.GetActiveWorld(player.PlayerId),
                    ["worldReported"] = WorldViewRegistry.IsReported(player.PlayerId),
                    ["rttMs"] = -1,
                };
                try
                {
                    if (player.Connection is NetPeer peer)
                    {
                        link["rttMs"] = peer.Ping * 2;
                        long sent = peer.Statistics.PacketsSent;
                        link["lossPct"] = sent > 0 ? Math.Round(100.0 * peer.Statistics.PacketLoss / sent, 3) : 0.0;
                    }
                    else if (player.Connection is HSteamNetConnection connection)
                    {
                        SteamNetConnectionRealTimeStatus_t status = default;
                        SteamNetConnectionRealTimeLaneStatus_t lanes = default;
                        if (SteamNetworkingSockets.GetConnectionRealTimeStatus(connection, ref status, 0, ref lanes) == EResult.k_EResultOK)
                        {
                            link["rttMs"] = status.m_nPing;
                            link["qualityLocal"] = Math.Round(status.m_flConnectionQualityLocal, 3);
                            link["pendingReliable"] = status.m_cbPendingReliable;
                            link["pendingUnreliable"] = status.m_cbPendingUnreliable;
                            link["queueTimeUs"] = (long)status.m_usecQueueTime;
                        }
                    }
                }
                catch (Exception ex)
                {
                    link["error"] = ex.Message;
                }
                links.Add(link);
            }
            return links;
        }
    }
}
