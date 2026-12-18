using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using Shared.Sync;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Slice 3c verification (TestHarness "logictick", netstats "logicTickBundle"): counters on both sides, the ch3 queue
    /// depth at each bundle, and for watched cells the rising and falling edges of the network by host logic tick (host:
    /// every tick; client: every replayed tick) plus the open/close transitions of a door there, so a scenario can
    /// compare host and client.
    /// </summary>
    internal static partial class LogicTickBundleSync
    {
        private sealed class DoorWatch
        {
            public int Cell;
            public Door Door;
            public bool WasOpen;
            public int ControlState;
            public long Opens, Closes, ControlChanges;
        }

        internal static readonly LogicEdgeLog Edges = new LogicEdgeLog();
        private static readonly List<int> WatchedCells = new List<int>();
        private static readonly List<DoorWatch> DoorWatches = new List<DoorWatch>();
        private static readonly byte[] Ch3Depth = new byte[512];
        private static int _ch3Next, _ch3Count;

        private static void ResetHarness()
        {
            Edges.Clear();
            WatchedCells.Clear();
            DoorWatches.Clear();
        }

        public static void ResetCounters()
        {
            HostBundles = HostBundleSends = HostKeyframeSends = HostTicksBundled = HostEntriesBundled = HostBytes = HostMaxTicksPerBundle = 0;
            HostPausedNetworksSkipped = HostRescans = DoorEventsSent = Errors = 0;
            ClientBundles = ClientHeldNotReady = ClientPendingOverflow = ClientUnresolved = ClientWritten = ClientTicksPropagated = 0;
            FrozenBlocked = FrozenSubstituted = GateRestores = NativeTicksSkipped = ForcedResyncs = ReplayErrors = 0;
            DoorEventsApplied = DoorEventsStale = DoorLatchesIgnored = DoorOpenCorrections = 0;
            Collector.TicksScanned = Collector.SendersObserved = Collector.EntriesCollected = Collector.SendersSwept = 0;
            Replayer.ResetCounters();
            _ch3Next = _ch3Count = 0;
        }

        private static void SampleCh3Depth(ulong playerId)
        {
            var server = NetworkConfig.TransportServer;
            if (server == null || !server.TryGetChannelQueueDepth(playerId, 3, out int depth))
                return;
            Ch3Depth[_ch3Next] = (byte)Math.Min(depth, byte.MaxValue);
            _ch3Next = (_ch3Next + 1) % Ch3Depth.Length;
            if (_ch3Count < Ch3Depth.Length) _ch3Count++;
        }

        private static int Ch3DepthPercentile(double p)
        {
            if (_ch3Count == 0) return -1;
            var copy = new byte[_ch3Count];
            Array.Copy(Ch3Depth, copy, _ch3Count);
            Array.Sort(copy);
            return copy[Math.Max(0, Math.Min(_ch3Count - 1, (int)Math.Ceiling(p * _ch3Count) - 1))];
        }

        private static int NetworkValueAt(int cell)
        {
            var manager = Game.Instance != null ? Game.Instance.logicCircuitManager : null;
            var network = manager != null && Grid.IsValidCell(cell) ? manager.GetNetworkForCell(cell) : null;
            return network != null ? network.OutputValue : 0;
        }

        private static void RecordEdges(uint tick)
        {
            for (int i = 0; i < WatchedCells.Count; i++)
                Edges.Record(WatchedCells[i], tick, NetworkValueAt(WatchedCells[i]));
        }

        /// <summary>
        /// Door.SetWorldState postfix, both roles, only while a door is watched (event-driven, so no frame aliasing):
        /// updateSim=true is the state machine entering open / closed / locked (the world-state changes the host reports
        /// as DoorOpenState), updateSim=false is RefreshControlState (a control state applied: logic latch, chore, event).
        /// </summary>
        internal static void OnDoorWorldState(Door door, bool updateSim)
        {
            if (DoorWatches.Count == 0 || door == null) return;
            for (int i = 0; i < DoorWatches.Count; i++)
            {
                var w = DoorWatches[i];
                if (!ReferenceEquals(w.Door, door)) continue;
                if (updateSim)
                {
                    bool open = door.IsOpen();
                    if (open != w.WasOpen)
                    {
                        if (open) w.Opens++; else w.Closes++;
                        w.WasOpen = open;
                    }
                }
                else
                {
                    int control = (int)door.CurrentState;
                    if (control != w.ControlState)
                    {
                        w.ControlChanges++;
                        w.ControlState = control;
                    }
                }
            }
        }

        public static Dictionary<string, object> Describe()
        {
            var d = new Dictionary<string, object>
            {
                ["enabled"] = Enabled,
                ["role"] = MultiplayerSession.IsHost ? "host" : "client",
                ["errors"] = Errors,
                // the edge log's tick numbers: the host's own, the host's replayed on a frozen client, or a client's own (bundle mode off)
                ["edgeTicks"] = MultiplayerSession.IsHost ? "host" : ClientFrozen ? "host-replay" : "client-native",
            };
            if (MultiplayerSession.IsHost)
            {
                d["hostActive"] = HostActive;
                d["hostTick"] = HostTick;
                d["bundles"] = HostBundles;
                d["bundleSends"] = HostBundleSends;
                d["keyframeSends"] = HostKeyframeSends;
                d["ticksBundled"] = HostTicksBundled;
                d["entriesBundled"] = HostEntriesBundled;
                d["ticksPerBundle"] = HostBundles > 0 ? Math.Round((double)HostTicksBundled / HostBundles, 2) : 0.0;
                d["maxTicksPerBundle"] = HostMaxTicksPerBundle;
                d["bytes"] = HostBytes;
                d["bytesPerSend"] = HostBundleSends + HostKeyframeSends > 0 ? Math.Round((double)HostBytes / (HostBundleSends + HostKeyframeSends), 1) : 0.0;
                d["pausedNetworksSkipped"] = HostPausedNetworksSkipped;
                d["rescans"] = HostRescans;
                d["doorEventsSent"] = DoorEventsSent;
                d["shadow"] = Collector.ShadowCount;
                d["ticksScanned"] = Collector.TicksScanned;
                d["sendersObserved"] = Collector.SendersObserved;
                d["entriesCollected"] = Collector.EntriesCollected;
                d["swept"] = Collector.SendersSwept;
                d["synced"] = Peers.Count;
                d["liveSwapKeyframes"] = Peers.SwapResyncs; // Slice 4: clients re-keyed after a live world swap ACK
                d["ch3DepthP50"] = Ch3DepthPercentile(0.5);
                d["ch3DepthP95"] = Ch3DepthPercentile(0.95);
                d["ch3DepthMax"] = Ch3DepthPercentile(1.0);
                d["ch3DepthSamples"] = _ch3Count;
            }
            else
            {
                d["clientFrozen"] = ClientFrozen;
                d["lastTick"] = Replayer.HasTick ? (long)Replayer.LastTick : -1L;
                d["bundles"] = ClientBundles;
                d["heldNotReady"] = ClientHeldNotReady;
                d["pendingOverflow"] = ClientPendingOverflow;
                d["pending"] = Pending.Count;
                d["keyframes"] = Replayer.Keyframes;
                d["ticksReplayed"] = Replayer.TicksReplayed;
                d["ticksPropagated"] = ClientTicksPropagated;
                d["entriesApplied"] = Replayer.EntriesApplied;
                d["lateTicks"] = Replayer.LateTicks;
                d["lateEntries"] = Replayer.LateEntries;
                d["maxTicksPerBundle"] = Replayer.MaxTicksPerBundle;
                d["written"] = ClientWritten;
                d["unresolved"] = ClientUnresolved;
                d["hostValues"] = Replayer.HostValues.Count;
                d["frozenBlocked"] = FrozenBlocked;
                d["frozenSubstituted"] = FrozenSubstituted;
                d["gateRestores"] = GateRestores;
                d["frozenOverrides"] = FrozenBlocked + FrozenSubstituted + GateRestores;
                d["nativeTicksSkipped"] = NativeTicksSkipped;
                d["forcedResyncs"] = ForcedResyncs;
                d["replayErrors"] = ReplayErrors;
                d["doorEventsApplied"] = DoorEventsApplied;
                d["doorEventsStale"] = DoorEventsStale;
                d["doorLatchesIgnored"] = DoorLatchesIgnored;
                d["doorOpenCorrections"] = DoorOpenCorrections;
                d["doorStamps"] = DoorOrder.Count;
                d["liveSwaps"] = LiveSwapsSeen; // Slice 4: live world swaps seen; host values / door stamps dropped for them
                d["liveSwapValuesForgotten"] = LiveSwapValuesForgotten;
                d["liveSwapDoorsForgotten"] = LiveSwapDoorsForgotten;
            }
            return d;
        }

        private static string Summary()
        {
            var parts = Describe().Select(kv => kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture));
            return string.Join(" ", parts);
        }

        /// <summary>
        /// TestHarness "logictick": [status] | reset (counters) | watch CELL [CELL ...] (edges of the network at each cell
        /// from its current value, and the door there) | unwatch | dump TAG (logictick_TAG.json) | timer CELL ON OFF (the
        /// timer sensor's on/off seconds; 0 0 holds its state) | probe CELL.
        /// </summary>
        public static string Command(string[] a, Func<string, object, string> writeJson)
        {
            string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "status";
            switch (sub)
            {
                case "status":
                    return Summary();
                case "reset":
                    ResetCounters();
                    return "logictick counters reset; " + Summary();
                case "watch":
                {
                    ResetHarness();
                    for (int i = 2; i < a.Length; i++)
                    {
                        if (!int.TryParse(a[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cell) || !Grid.IsValidCell(cell))
                            return $"bad cell '{a[i]}'";
                        WatchedCells.Add(cell);
                        Edges.Watch(cell, NetworkValueAt(cell));
                        var door = Grid.Objects[cell, (int)ObjectLayer.Building]?.GetComponent<Door>();
                        if (door != null)
                            DoorWatches.Add(new DoorWatch { Cell = cell, Door = door, WasOpen = door.IsOpen(), ControlState = (int)door.CurrentState });
                    }
                    return $"watching cells=[{string.Join(",", WatchedCells)}] doors={DoorWatches.Count} values=[{string.Join(",", WatchedCells.Select(NetworkValueAt))}]";
                }
                case "unwatch":
                    ResetHarness();
                    return "unwatched";
                case "dump":
                {
                    string tag = a.Length > 2 ? a[2] : "now";
                    var report = Describe();
                    report["edges"] = Edges.Tracks.Select(kv => (object)new Dictionary<string, object>
                    {
                        ["cell"] = kv.Key,
                        ["value"] = kv.Value.Last,
                        ["records"] = kv.Value.Records,
                        ["dropped"] = kv.Value.Dropped,
                        ["rising"] = kv.Value.Rising.ToList(),
                        ["falling"] = kv.Value.Falling.ToList(),
                    }).ToList();
                    report["doors"] = DoorWatches.Select(w => (object)new Dictionary<string, object>
                    {
                        ["cell"] = w.Cell,
                        ["alive"] = w.Door != null,
                        ["isOpen"] = w.Door != null && w.Door.IsOpen(),
                        ["controlState"] = w.Door != null ? w.Door.CurrentState.ToString() : "",
                        ["opens"] = w.Opens,
                        ["closes"] = w.Closes,
                        ["controlChanges"] = w.ControlChanges,
                    }).ToList();
                    return Summary() + " -> " + writeJson("logictick_" + tag, report);
                }
                case "timer":
                {
                    if (a.Length < 5 || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cell) || !Grid.IsValidCell(cell))
                        return "usage: logictick timer CELL ON_SECONDS OFF_SECONDS";
                    var timer = Grid.Objects[cell, (int)ObjectLayer.Building]?.GetComponent<LogicTimerSensor>();
                    if (timer == null) return $"no timer sensor at {cell}";
                    timer.onDuration = float.Parse(a[3], CultureInfo.InvariantCulture);
                    timer.offDuration = float.Parse(a[4], CultureInfo.InvariantCulture);
                    timer.timeElapsedInCurrentState = 0f;
                    return $"timer {cell} on={timer.onDuration} off={timer.offDuration} switchedOn={timer.IsSwitchedOn} network={NetworkValueAt(cell)}";
                }
                case "probe":
                {
                    if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int cell) || !Grid.IsValidCell(cell))
                        return "usage: logictick probe CELL";
                    return Probe(cell);
                }
                default:
                    return "usage: logictick [status|reset|watch CELL..|unwatch|dump TAG|timer CELL ON OFF|probe CELL]";
            }
        }

        private static string Probe(int cell)
        {
            var sb = new StringBuilder();
            var manager = Game.Instance != null ? Game.Instance.logicCircuitManager : null;
            var network = manager != null ? manager.GetNetworkForCell(cell) : null;
            sb.Append($"cell={cell} world={Grid.WorldIdx[cell]} network={(network != null ? network.id : -1)} value={(network != null ? network.OutputValue : 0)}");
            if (network != null)
            {
                sb.Append($" senders={network.Senders.Count} receivers={network.Receivers.Count}");
                foreach (var sender in network.Senders)
                    if (!IsDead(sender) && sender.GetLogicCell() == cell)
                        sb.Append($" sender={sender.GetType().Name}:{sender.GetLogicValue()}");
            }
            if (!MultiplayerSession.IsHost)
                sb.Append(Replayer.TryGetHostValue(cell, out int host) ? $" hostValue={host}" : " hostValue=none");
            var go = Grid.Objects[cell, (int)ObjectLayer.Building];
            if (go != null)
            {
                sb.Append($" building={go.PrefabID().Name}#{go.GetExistingNetIdentity()?.NetId ?? 0}");
                var door = go.GetComponent<Door>();
                if (door != null) sb.Append($" door open={door.IsOpen()} control={door.CurrentState}");
                var timer = go.GetComponent<LogicTimerSensor>();
                if (timer != null) sb.Append($" timer on={timer.IsSwitchedOn} durations={timer.onDuration}/{timer.offDuration}");
            }
            sb.Append($" enabled={Enabled} tick={(MultiplayerSession.IsHost ? (long)HostTick : (Replayer.HasTick ? (long)Replayer.LastTick : -1L))}");
            return sb.ToString();
        }
    }
}
