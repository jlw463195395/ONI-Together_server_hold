using System;
using System.Collections.Generic;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.States;
using ONI_Together.SharedUniverse;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Slice 4b (protocol 39, 2026-12-19): under B0 (ClientNativeMirror) only the host's native step moves building and item
    /// temperatures and the DLC1 radiation field, so the host streams them to each mirror client's viewport (+8 cells).
    /// <list type="bullet">
    /// <item>Host (<see cref="ClientNativeMirror.HostStreams"/>): three scans, each once a second and staggered by a third
    /// (LogicStateSyncer.LateUpdate), against a per-client shadow (ThermalPeerShadow): buildings over 1 K (0.2 K on hot cells
    /// and temperature-control buildings), loose items and stored food over 1 K (0.2 K near 255.15 K / 277.15 K, every
    /// crossing, every rot state change), radiation over max(5, 5 %) or 0 &lt;-&gt; &gt;0. Entries age out after 30 s (a lost
    /// unreliable packet is repaired); per-client caps keep the largest changes. Paused worlds and worlds a client has not
    /// acknowledged a live swap of send nothing; a globally paused game sends only the first scan after it ran.</item>
    /// <item>Client (<see cref="ClientNativeMirror.Active"/>): PrimaryElement.Temperature (buildings: the heat exchange goes to
    /// the native sim; items: the chunk data) inside the Thermal write scope; radiation: the host's values in RadiationOverlay,
    /// written into Grid.radiation on arrival and after every StepTheSim (an elapsed-0 native field never takes
    /// ModifyRadiationOnCell deltas, 188 2026-12-19); the host's rot state answers Rottable.RefrigerationLevel and
    /// Rottable.AtmosphereQuality for that item (ThermalRotPatches).</item>
    /// </list>
    /// </summary>
    internal static partial class ThermalSync
    {
        private sealed class HostCounters
        {
            public long Scans, Entries, Packets, Bytes, Capped, SkippedPaused, SkippedSwap, PausedScans, SendFailed, Forgotten;
            public readonly long[] ByReason = new long[6];

            public void Reset()
            {
                Scans = Entries = Packets = Bytes = Capped = SkippedPaused = SkippedSwap = PausedScans = SendFailed = Forgotten = 0;
                Array.Clear(ByReason, 0, ByReason.Length);
            }
        }

        private static readonly Dictionary<ulong, ThermalPeerShadow> Peers = new Dictionary<ulong, ThermalPeerShadow>();
        private static readonly ThermalScanClock Clock = new ThermalScanClock(1.0);
        private static readonly ThermalPauseGate[] Gates = { new ThermalPauseGate(), new ThermalPauseGate(), new ThermalPauseGate() };
        private static readonly uint[] ScanSeq = new uint[ThermalSyncRules.StreamCount];
        private static readonly HostCounters[] Host = { new HostCounters(), new HostCounters(), new HostCounters() };
        private static readonly ThermalCollector Collector = new ThermalCollector();
        private static readonly ThermalWorldSkips WorldSkips = new ThermalWorldSkips();
        private static readonly List<ThermalRecord> Records = new List<ThermalRecord>(512);
        private static readonly List<(ulong PlayerId, RectInt Rect)> Viewports = new List<(ulong PlayerId, RectInt Rect)>();
        private static readonly List<ScenePartitionerEntry> Gathered = new List<ScenePartitionerEntry>(256);
        private static readonly List<ulong> GonePeers = new List<ulong>();
        private static readonly Func<byte, bool> KeepPausedWorld = w => WorldTimelineService.IsWorldPaused(w);
        private static bool _hostActive;

        public static long HostResets, PeersDropped, SwapForgotten, LiveSwaps, Errors;

        /// <summary>Thermo regulator, aquatuner, the thermo sensors (cell, pipes, rail, power), tempshift plate, heaters, ice fans, ice maker, fridge.</summary>
        private static readonly HashSet<string> TemperatureControlIds = new HashSet<string>(StringComparer.Ordinal)
        {
            AirConditionerConfig.ID, LiquidConditionerConfig.ID, LogicTemperatureSensorConfig.ID,
            GasConduitTemperatureSensorConfig.ID, LiquidConduitTemperatureSensorConfig.ID, SolidConduitTemperatureSensorConfig.ID,
            TemperatureControlledSwitchConfig.ID, ThermalBlockConfig.ID, SpaceHeaterConfig.ID, LiquidHeaterConfig.ID,
            IceCooledFanConfig.ID, IceMachineConfig.ID, LiquidCooledFanConfig.ID, RefrigeratorConfig.ID,
        };

        /// <summary>LogicStateSyncer.LateUpdate (game spawned, not loading), both roles.</summary>
        internal static void OnLateUpdate()
        {
            try
            {
                if (MultiplayerSession.IsHost) HostTick();
                else if (MultiplayerSession.IsClient) ClientTick();
            }
            catch (Exception ex)
            {
                Fail("tick", ex);
            }
        }

        // ---------------------------------------------------------------- host

        private static void HostTick()
        {
            if (!ClientNativeMirror.HostStreams)
            {
                if (_hostActive) StopHost(); // mirror off or nobody left: the clients' sims run again, shadows start over
                return;
            }
            _hostActive = true;
            bool paused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
            for (int s = 0; s < Gates.Length; s++) Gates[s].OnFrame(paused);
            int due = Clock.Due(MonotonicClock.Seconds);
            if (due < 0) return;
            if (due == (int)ThermalStream.Radiation && !DlcManager.IsExpansion1Active()) return;
            if (!Gates[due].Allow(paused))
            {
                Host[due].PausedScans++;
                return;
            }
            Scan((ThermalStream)due);
        }

        private static void StopHost()
        {
            _hostActive = false;
            foreach (var peer in Peers.Values) peer.Clear();
            Peers.Clear();
            Clock.Reset();
            for (int s = 0; s < Gates.Length; s++) Gates[s].Reset();
            HostResets++;
        }

        private static bool IsReady(MultiplayerPlayer player) =>
            player != null && player.PlayerId != MultiplayerSession.HostUserID && player.Connection != null
            && player.readyState == ClientReadyState.Ready && PacketSender.CanBroadcastTo(player);

        /// <summary>A client that left or is not Ready (loading, reconnecting) starts over with an empty shadow.</summary>
        private static void DropGonePeers()
        {
            if (Peers.Count == 0) return;
            GonePeers.Clear();
            foreach (var kv in Peers)
                if (!MultiplayerSession.ConnectedPlayers.TryGetValue(kv.Key, out var player) || !IsReady(player))
                    GonePeers.Add(kv.Key);
            for (int i = 0; i < GonePeers.Count; i++)
            {
                Peers[GonePeers[i]].Clear();
                Peers.Remove(GonePeers[i]);
                PeersDropped++;
            }
            GonePeers.Clear();
        }

        private static void Scan(ThermalStream stream)
        {
            var ws = WorldStateSyncer.Instance;
            int width = Grid.WidthInCells, height = Grid.HeightInCells;
            if (ws == null || width <= 0 || height <= 0) return;
            int s = (int)stream;
            var counters = Host[s];
            counters.Scans++;
            uint seq = ++ScanSeq[s];
            DropGonePeers();
            Viewports.Clear();
            ws.GetActiveClientViewports(Viewports);
            const int m = ThermalSyncRules.ViewportMargin;
            for (int v = 0; v < Viewports.Count; v++)
            {
                ulong id = Viewports[v].PlayerId;
                if (!MultiplayerSession.ConnectedPlayers.TryGetValue(id, out var player) || !IsReady(player)) continue;
                if (!Peers.TryGetValue(id, out var peer)) Peers[id] = peer = new ThermalPeerShadow();
                var rect = Viewports[v].Rect;
                int x0 = Math.Max(0, rect.xMin - m), y0 = Math.Max(0, rect.yMin - m);
                int x1 = Math.Min(width - 1, rect.xMax - 1 + m), y1 = Math.Min(height - 1, rect.yMax - 1 + m);
                if (x1 < x0 || y1 < y0) continue;
                Collector.Begin(peer, stream, seq);
                WorldSkips.Reset();
                switch (stream)
                {
                    case ThermalStream.Building: CollectBuildings(id, x0, y0, x1, y1); break;
                    case ThermalStream.Item: CollectItems(id, x0, y0, x1, y1); break;
                    default:
                        peer.RadiationConfirmed.EnsureSize(Grid.CellCount);
                        CollectRadiation(peer, id, x0, y0, x1, y1);
                        break;
                }
                SendSelected(player, stream, seq, counters);
                if (seq % ThermalSyncRules.PruneEveryScans == 0) peer.Prune(stream, seq, KeepPausedWorld);
            }
        }

        private static ThermalSkip SkipOf(ulong playerId, int world)
        {
            if (WorldSkips.TryGet(world, out var skip)) return skip;
            skip = ThermalSyncRules.Classify(WorldTimelineService.IsWorldPaused(world),
                LiveWorldSwapService.HasAnyPendingClientAcks && LiveWorldSwapService.IsClientPendingSwapForWorld(playerId, world));
            WorldSkips.Set(world, skip);
            return skip;
        }
    }
}
