#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using LiteNetLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Synchronization;
using ONI_Together.SharedUniverse;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Dedicated-server live diagnostics:
    /// - Emits a single-line structured <c>[DedicatedHealth]</c> summary every 60 seconds in dedicated mode.
    /// - Provides low-overhead peer/actor formatting helpers (IP, RTT, loss%, player name/key) for structured event logs.
    /// </summary>
    internal static class DedicatedDiagnostics
    {
        public const double HealthSummaryIntervalSeconds = 60.0;

        private static readonly NetRateDeltaTracker HealthNetTracker = new NetRateDeltaTracker();
        private static readonly HealthWindowFrameTracker HealthFrameTracker = new HealthWindowFrameTracker(HealthWindowFrameTracker.DefaultCapacity);
        private static double _nextHealthSummaryAt;

        public static void RecordFrameMs(double ms)
        {
            HealthFrameTracker.RecordFrameMs(ms);
        }

        public static void OnHostSessionStarted()
        {
            double now = MonotonicClock.Seconds;
            NetStats.ReadTotals(out _, out long txB, out _, out long rxB);
            HealthNetTracker.Prime(now, txB, rxB);
            HealthFrameTracker.Reset();
            _nextHealthSummaryAt = now + HealthSummaryIntervalSeconds;
        }

        public static void ResetOnShutdown()
        {
            HealthNetTracker.Reset();
            HealthFrameTracker.Reset();
            _nextHealthSummaryAt = 0.0;
        }

        /// <summary>
        /// Main-thread tick hook called from <see cref="DedicatedServerBootstrap.TickFromBehaviour"/>.
        /// Hot-path cost when not due: one double comparison (zero allocations).
        /// </summary>
        public static void TickHealthSummaryIfDue(double nowSec)
        {
            if (!DedicatedServerConfig.IsDedicatedProcess || DedicatedServerBootstrap.IsShuttingDown)
                return;
            if (double.IsNaN(nowSec) || double.IsInfinity(nowSec))
                return;

            if (_nextHealthSummaryAt <= 0.0 || nowSec < _nextHealthSummaryAt - HealthSummaryIntervalSeconds - 1.0)
            {
                NetStats.ReadTotals(out _, out long txB, out _, out long rxB);
                HealthNetTracker.Prime(nowSec, txB, rxB);
                _nextHealthSummaryAt = nowSec + HealthSummaryIntervalSeconds;
                return;
            }

            if (nowSec < _nextHealthSummaryAt)
                return;

            // Never burst catch-up summaries if a long pause/save stalled the main thread.
            _nextHealthSummaryAt = nowSec + HealthSummaryIntervalSeconds;

            try
            {
                EmitHealthSummary(nowSec);
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedHealth] Failed to emit health summary: {ex.Message}");
            }
        }

        internal static void EmitHealthSummary(double nowSec)
        {
            var snap = CaptureHealthSnapshot(nowSec);
            DebugConsole.Log(DedicatedHealthFormatter.Format(snap));
        }

        internal static DedicatedHealthSnapshot CaptureHealthSnapshot(double nowSec)
        {
            bool inGame = Utils.IsInGame();
            string state = NewUniverseFlow.Running
                ? "worldgen"
                : (inGame && MultiplayerSession.IsHostInSession
                    ? "running"
                    : (Utils.IsInMenu() ? "main_menu" : "loading"));

            int cycle = inGame && GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 0;
            var frameSnap = HealthFrameTracker.ConsumeSnapshot();
            if (frameSnap.SampleCount == 0)
                frameSnap = DedicatedServerBootstrap.GetFrameTimeSnapshot();
            int targetFps = WorldTimelineService.CurrentTargetFrameRate > 0
                ? WorldTimelineService.CurrentTargetFrameRate
                : Application.targetFrameRate;

            long gcHeapMb = GC.GetTotalMemory(false) / (1024 * 1024);
            long memMb = gcHeapMb;
            try
            {
                using var proc = Process.GetCurrentProcess();
                memMb = proc.WorkingSet64 / (1024 * 1024);
            }
            catch { }

            // Players (name, RTT ms, viewed world)
            var players = new List<DedicatedHealthPlayerSample>();
            try
            {
                ulong hostId = MultiplayerSession.HostUserID;
                foreach (var kv in MultiplayerSession.ConnectedPlayers)
                {
                    ulong peerId = kv.Key;
                    var player = kv.Value;
                    if (player == null || peerId == hostId)
                        continue;

                    GetPeerEndpointAndRtt(peerId, out _, out int rttMs, out _);
                    int viewedWorld = WorldViewRegistry.GetActiveWorld(peerId);
                    players.Add(new DedicatedHealthPlayerSample(peerId, player.PlayerName, rttMs, viewedWorld));
                }
                if (players.Count > 1)
                    players.Sort((a, b) => a.PeerId.CompareTo(b.PeerId));
            }
            catch { }

            // Worlds (active / paused discovered non-interior worlds)
            int activeWorlds = 0;
            int pausedWorlds = 0;
            try
            {
                var cm = ClusterManager.Instance;
                var timeline = WorldTimelineState.Instance;
                bool globalPaused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
                if (inGame && cm?.WorldContainers != null)
                {
                    for (int i = 0; i < cm.WorldContainers.Count; i++)
                    {
                        var w = cm.WorldContainers[i];
                        if (w == null || w.IsModuleInterior || !w.IsDiscovered)
                            continue;
                        if (globalPaused || (timeline != null && timeline.IsEnabled && timeline.Model.IsWorldPaused(w.id)))
                            pausedWorlds++;
                        else
                            activeWorlds++;
                    }
                }
            }
            catch { }

            // Network TX/RX KB/s over the 60s window
            double netTxKBps = 0.0;
            double netRxKBps = 0.0;
            try
            {
                NetStats.ReadTotals(out _, out long txBytes, out _, out long rxBytes);
                var srv = NetworkConfig.TransportServer;
                double fallbackTx = srv != null ? srv.OutgoingBandwidth : 0.0;
                double fallbackRx = srv != null ? srv.IncomingBandwidth : 0.0;
                HealthNetTracker.Sample(nowSec, txBytes, rxBytes, fallbackTx, fallbackRx, out netTxKBps, out netRxKBps);
            }
            catch { }

            // Sync counters (zero-allocation O(N) scans once every 60s)
            int storageBackoffs = StorageReconciler.CountActiveBackoffs(nowSec);
            int storageMismatches = StorageReconciler.Mismatches + StorageReconciler.StatesSent;
            int entityDiffs = EntityReconciler.Mismatches + EntityReconciler.StatesSent;

            int oxyDirty = 0;
            try
            {
                var mgr = OxySyncManager.Instance;
                if (mgr != null)
                {
                    var all = mgr.AllBehaviours;
                    for (int i = 0; i < all.Count; i++)
                    {
                        var b = all[i];
                        if (b != null && !b.IsDestroyed && b.SyncVarDirtyBits != 0)
                            oxyDirty++;
                    }
                }
            }
            catch { }

            int wiltingPlants = 0;
            try
            {
                if (inGame)
                {
                    wiltingPlants = PlantSyncer.CountWiltingPlants(out int trackedPlants);
                    if (trackedPlants == 0)
                    {
                        var crops = global::Components.Crops.Items;
                        for (int i = 0; i < crops.Count; i++)
                        {
                            var crop = crops[i];
                            if (crop == null)
                                continue;
                            var wilt = crop.GetComponent<WiltCondition>();
                            if (wilt != null && wilt.IsWilting())
                                wiltingPlants++;
                        }
                    }
                }
            }
            catch { }

            return new DedicatedHealthSnapshot
            {
                State = state,
                Cycle = cycle,
                Fps = DedicatedServerBootstrap.SmoothedFps,
                TargetFps = targetFps,
                FrameAvgMs = frameSnap.AvgMs,
                FrameP95Ms = frameSnap.P95Ms,
                FrameMaxMs = frameSnap.MaxMs,
                Sim200msMs = DedicatedServerBootstrap.Sim200msMs,
                MemMB = memMb,
                GcHeapMB = gcHeapMb,
                Players = players,
                ActiveWorlds = activeWorlds,
                PausedWorlds = pausedWorlds,
                NetTxKBps = netTxKBps,
                NetRxKBps = netRxKBps,
                StorageBackoffs = storageBackoffs,
                StorageMismatches = storageMismatches,
                EntityDiffs = entityDiffs,
                OxyDirty = oxyDirty,
                WiltingPlants = wiltingPlants,
            };
        }

        internal static void GetPeerEndpointAndRtt(ulong clientId, out string endpoint, out int rttMs)
        {
            GetPeerEndpointAndRtt(clientId, out endpoint, out rttMs, out double _);
        }

        /// <summary>
        /// Safely extracts peer IP:port, RTT (ms), and packet loss (%) for structured diagnostic logs.
        /// Never throws; returns <c>"?"</c> and <c>-1</c> when unavailable.
        /// </summary>
        internal static void GetPeerEndpointAndRtt(ulong clientId, out string endpoint, out int rttMs, out double lossPct)
        {
            endpoint = "?";
            rttMs = -1;
            lossPct = 0.0;

            if (clientId == 0)
                return;

            try
            {
                var player = MultiplayerSession.GetPlayer(clientId);
                if (player?.Connection is NetPeer peer)
                {
                    ExtractNetPeerMetrics(peer, out endpoint, out rttMs, out lossPct);
                    return;
                }

                var srv = NetworkConfig.TransportServer;
                if (srv != null && srv.TryGetPeerMetrics(clientId, out int metricRtt, out _))
                    rttMs = metricRtt;
            }
            catch { }
        }

        internal static void ExtractNetPeerMetrics(NetPeer? peer, out string endpoint, out int rttMs)
        {
            ExtractNetPeerMetrics(peer, out endpoint, out rttMs, out double _);
        }

        internal static void ExtractNetPeerMetrics(NetPeer? peer, out string endpoint, out int rttMs, out double lossPct)
        {
            endpoint = "?";
            rttMs = -1;
            lossPct = 0.0;
            if (peer == null)
                return;

            try
            {
                endpoint = peer.Address != null ? $"{peer.Address}:{peer.Port}" : "?";
            }
            catch { }

            try
            {
                int rtt = peer.RoundTripTime > 0 ? peer.RoundTripTime : peer.Ping * 2;
                rttMs = rtt >= 0 ? rtt : 0;
            }
            catch { }

            try
            {
                var stats = peer.Statistics;
                if (stats != null && stats.PacketsSent > 0)
                    lossPct = 100.0 * stats.PacketLoss / stats.PacketsSent;
            }
            catch { }
        }

        internal static string FormatActor(ulong clientId, string? explicitName = null, string? explicitKey = null)
        {
            string rawName = explicitName ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawName) && clientId != 0)
            {
                try
                {
                    var player = MultiplayerSession.GetPlayer(clientId);
                    if (player != null && !string.IsNullOrWhiteSpace(player.PlayerName))
                        rawName = player.PlayerName;
                    else if (MultiplayerSession.KnownPlayerNames.TryGetValue(clientId, out var known) && !string.IsNullOrWhiteSpace(known))
                        rawName = known;
                }
                catch { }
            }

            string name = DedicatedHealthFormatter.SanitizeInline(rawName, maxLength: 40, fallback: clientId != 0 ? $"Player#{clientId}" : "Unknown");

            string rawKey = explicitKey ?? string.Empty;
            if (string.IsNullOrWhiteSpace(rawKey) && clientId != 0)
            {
                try
                {
                    if (PlayerIdentityService.TryGetPlayerKey(clientId, out string boundKey) && !string.IsNullOrWhiteSpace(boundKey))
                        rawKey = boundKey;
                }
                catch { }
            }

            if (!string.IsNullOrWhiteSpace(rawKey))
            {
                string shortKey = PlayerKey.Abbreviate(rawKey);
                return $"'{name}'(p{clientId},key={shortKey})";
            }

            return $"'{name}'(p{clientId})";
        }
    }
}
