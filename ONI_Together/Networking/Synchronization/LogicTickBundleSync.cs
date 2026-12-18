using System;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.States;
using ONI_Together.SharedUniverse;
using Shared.Sync;
using Shared.SharedUniverse;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Slice 3c (protocol 39, 2026-12-18): automation runs on the host's logic ticks only.
    /// <list type="bullet">
    /// <item>Host: at the start of every LogicCircuitManager.PropagateSignals (the 0.1 s logic tick, or a circuit rebuild)
    /// the outputs of all senders (port senders and gates) of every network that is not paused go through
    /// <see cref="LogicTickCollector{TSender}"/>; the changes of all ticks of a frame leave as one LogicTickBundlePacket per
    /// ready client on ch3 (LogicStateSyncer.LateUpdate). A client that becomes ready gets a keyframe (the
    /// whole table). A paused world is not scanned: no traffic, and its changes go out in the first tick after the resume.
    /// The door's logic latch (Door.Sim200ms applying the requested state) goes out as a DoorLogicState event.</item>
    /// <item>Client: replays the ticks in order, writing each tick's values into its own senders and running the networks
    /// once per tick (wires, port lights, sounds and receivers stay native). Its own senders are frozen: sensors, switches,
    /// counters, memory, ribbons and gates cannot change what they drive (LogicEventSender.SetValue prefix,
    /// LogicGate.RefreshAnimation restore), its own clock ticks leave the networks alone, and its doors ignore their logic
    /// input and follow the host's door events (DoorLogicState, DoorOpenState, DoorStateComplete, ordered by host frame).</item>
    /// </list>
    /// "synccfg logictickbundle=0/1" on the host (a FeatureFlags bit pushed to the clients, default on) switches live; off
    /// is the previous behaviour (local logic plus LogicStateSyncer's per-tick digest sends). LogicStateSyncer keeps its 1 s
    /// pass (continuous readings, new buildings) either way.
    /// </summary>
    internal static partial class LogicTickBundleSync
    {
        /// <summary>Bundle mode on this machine (FeatureFlags.ApplyLocal: the host's own switch, a client's from the host).</summary>
        public static bool Enabled { get; private set; } = true;

        public static bool HostActive => Enabled && MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers;
        public static bool ClientFrozen => Enabled && MultiplayerSession.IsClient;

        /// <summary>Our own writes into a frozen client's senders.</summary>
        internal static bool Writing;
        /// <summary>A replayed tick's propagation is running.</summary>
        internal static bool Replaying;
        /// <summary>A frozen client's own clock tick is running: its networks keep their values (UpdateLogicValue / SendLogicEvents prefixes).</summary>
        internal static bool NativeSkip;

        /// <summary>Host: PropagateSignals calls since the process started (never reset, like SimEdge.HostFrame).</summary>
        public static uint HostTick { get; private set; }

        internal static readonly int DoorLogicStateHash = Shared.Helpers.DeterministicHash.Hash32("DoorLogicState");

        private const uint SweepEveryTicks = 64;
        private const uint SweepMaxAge = 64;
        private static readonly LogicTickCollector<ILogicEventSender> Collector = new LogicTickCollector<ILogicEventSender>();
        private static readonly Func<ILogicEventSender, int> CellOf = s => s.GetLogicCell();
        private static readonly LogicTickPeerSet Peers = new LogicTickPeerSet();
        private static readonly List<MultiplayerPlayer> DeltaTargets = new List<MultiplayerPlayer>();
        private static readonly List<MultiplayerPlayer> KeyframeTargets = new List<MultiplayerPlayer>();
        private static readonly List<LogicTickEntry> KeyframeEntries = new List<LogicTickEntry>();
        private static readonly LogicTickSpan[] KeyframeSpan = new LogicTickSpan[1];
        private static bool _hostScanning;

        private static readonly LogicTickReplayer Replayer = new LogicTickReplayer();
        private static readonly Action<int, int> WriteAction = WriteSenderAt;
        private static readonly Action<uint> PropagateAction = tick => PropagateReplay(tick, record: true);
        private static readonly DoorControlOrder DoorOrder = new DoorControlOrder();

        // host counters
        public static long HostBundles, HostBundleSends, HostKeyframeSends, HostTicksBundled, HostEntriesBundled, HostBytes, HostMaxTicksPerBundle;
        public static long HostPausedNetworksSkipped, HostRescans, DoorEventsSent, Errors;
        // client counters
        public static long ClientBundles, ClientHeldNotReady, ClientPendingOverflow, ClientUnresolved, ClientWritten, ClientTicksPropagated;
        public static long FrozenBlocked, FrozenSubstituted, GateRestores, NativeTicksSkipped, ForcedResyncs, ReplayErrors;
        public static long DoorEventsApplied, DoorEventsStale, DoorLatchesIgnored, DoorOpenCorrections;

        public static void ResetOnLevelLoad()
        {
            Collector.Reset();
            Peers.Clear();
            _hostScanning = false;
            Replayer.Reset();
            Pending.Clear();
            DoorOrder.Clear();
            Writing = Replaying = NativeSkip = false;
            ResetHarness();
        }

        /// <summary>FeatureFlags.ApplyLocal: the switch in effect on this machine.</summary>
        internal static void SetEnabled(bool on)
        {
            if (Enabled == on) return;
            Enabled = on;
            if (MultiplayerSession.IsHost)
            {
                StopHostScanning(); // back on: every ready client gets a keyframe from a fresh table
            }
            else if (on && MultiplayerSession.IsClient && ClientCanReplay())
            {
                // Freezing: every sender takes the host's latest value (a bundle may have come before the switch).
                ResyncSendersFromHost();
                if (Replayer.HasTick) PropagateReplay(Replayer.LastTick, record: false);
            }
            DebugConsole.Log($"[LogicTickBundle] bundle mode {(on ? "on" : "off")} ({(MultiplayerSession.IsHost ? "host" : "client")})");
        }

        // ---------------------------------------------------------------- host

        /// <summary>LogicCircuitManager.PropagateSignals prefix (runs first): a logic tick or a rebuild begins.</summary>
        internal static void BeforePropagate(bool force)
        {
            try
            {
                if (MultiplayerSession.IsHost)
                {
                    HostTick++;
                    if (!HostActive)
                    {
                        StopHostScanning();
                        return;
                    }
                    BeginHostScanning();
                    ScanHost();
                    return;
                }
                if (Replaying) return;
                if (!ClientFrozen)
                {
                    ClientNativeTick++; // bundle mode off: the client's own ticks (the harness edge log counts them)
                    return;
                }
                if (force)
                {
                    ResyncSendersFromHost(); // a rebuild: senders that just joined a network take the host's values first
                    return;
                }
                NativeSkip = true;
                NativeTicksSkipped++;
            }
            catch (Exception ex)
            {
                Fail("tick", ex);
            }
        }

        /// <summary>PropagateSignals finalizer.</summary>
        internal static void AfterPropagate()
        {
            NativeSkip = false;
            if (WatchedCells.Count == 0) return;
            if (MultiplayerSession.IsHost)
                RecordEdges(HostTick);
            else if (MultiplayerSession.IsClient && !ClientFrozen && !Replaying)
                RecordEdges(ClientNativeTick); // the control: the client's own ticks, comparable by count only
        }

        /// <summary>Client, bundle mode off: its own PropagateSignals calls (the harness edge log's tick numbers then).</summary>
        public static uint ClientNativeTick { get; private set; }

        private static void BeginHostScanning()
        {
            if (_hostScanning) return;
            _hostScanning = true;
            Collector.Reset();
            Peers.Clear();
        }

        private static void StopHostScanning()
        {
            if (!_hostScanning) return;
            _hostScanning = false;
            Collector.Reset();
            Peers.Clear();
        }

        private static void ScanHost()
        {
            var system = Game.Instance != null ? Game.Instance.logicCircuitSystem : null;
            if (system == null) return;
            var networks = system.GetNetworks();
            bool anyPaused = WorldTimelineService.HasAnyPausedWorld;
            uint tick = HostTick;
            Collector.BeginTick(tick);
            try
            {
                for (int i = 0; i < networks.Count; i++)
                {
                    if (!(networks[i] is LogicCircuitNetwork network)) continue;
                    if (anyPaused && WorldTimelineSimPatches.LogicCircuitPauseHelper.IsLogicNetworkPaused(network))
                    {
                        HostPausedNetworksSkipped++;
                        continue;
                    }
                    var senders = network.Senders;
                    for (int j = 0; j < senders.Count; j++)
                    {
                        var sender = senders[j];
                        if (!IsDead(sender))
                            Collector.Observe(sender, sender.GetLogicValue(), CellOf);
                    }
                }
            }
            finally
            {
                Collector.EndTick();
            }
            if (tick % SweepEveryTicks == 0)
                Collector.Sweep(tick, SweepMaxAge);
        }

        /// <summary>LogicStateSyncer.LateUpdate (game running, not loading): this frame's ticks are done.</summary>
        internal static void AfterLogicFrame()
        {
            try
            {
                if (MultiplayerSession.IsHost)
                    FlushHost();
                else if (Pending.Count > 0)
                    DrainPending();
            }
            catch (Exception ex)
            {
                Fail("flush", ex);
            }
        }

        private static void FlushHost()
        {
            if (!HostActive)
            {
                StopHostScanning();
                return;
            }
            BeginHostScanning();
            DeltaTargets.Clear();
            KeyframeTargets.Clear();
            foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
            {
                if (player == null || player.PlayerId == MultiplayerSession.HostUserID || player.Connection == null)
                    continue;
                bool ready = player.readyState == ClientReadyState.Ready && PacketSender.CanBroadcastTo(player);
                switch (Peers.Classify(player.PlayerId, ready))
                {
                    case LogicTickTarget.Keyframe: KeyframeTargets.Add(player); break;
                    case LogicTickTarget.Delta: DeltaTargets.Add(player); break;
                }
            }
            if (Peers.Count > DeltaTargets.Count)
                Peers.RemoveGone(IsConnected);
            if (KeyframeTargets.Count > 0)
            {
                if (!Collector.HasScanned || Collector.LastScanTick != HostTick)
                {
                    ScanHost(); // no scan since the last tick (just switched on, or paused): the table must be current
                    HostRescans++;
                }
                SendKeyframes();
            }
            if (Collector.FrameTicks.Count > 0 && DeltaTargets.Count > 0)
                SendDeltas();
            Collector.ClearFrame();
        }

        private static void SendKeyframes()
        {
            Collector.Snapshot(KeyframeEntries);
            KeyframeSpan[0] = new LogicTickSpan(HostTick, 0, KeyframeEntries.Count);
            var packet = LogicTickBundlePacket.Encode(true, KeyframeSpan, KeyframeEntries);
            CollectLogicDoors();
            byte[] cached = null;
            foreach (var player in KeyframeTargets)
            {
                if (!PacketSender.SendPreSerializedToPlayer(player, packet, ref cached, PacketSendMode.ReliableEventLane))
                    continue; // retried next frame
                Peers.OnKeyframeSent(player.PlayerId);
                HostKeyframeSends++;
                HostBytes += packet.Body.Length;
                // The doors on a logic wire: their latched state too (latches sent while the client loaded were dropped there).
                for (int i = 0; i < KeyframeDoorPackets.Count; i++)
                {
                    byte[] doorBytes = KeyframeDoorBytes[i];
                    if (PacketSender.SendPreSerializedToPlayer(player, KeyframeDoorPackets[i], ref doorBytes, PacketSendMode.ReliableEventLane))
                        DoorEventsSent++;
                    KeyframeDoorBytes[i] = doorBytes;
                }
            }
            KeyframeDoorPackets.Clear();
            KeyframeDoorBytes.Clear();
        }

        private static readonly List<BuildingConfigPacket> KeyframeDoorPackets = new List<BuildingConfigPacket>();
        private static readonly List<byte[]> KeyframeDoorBytes = new List<byte[]>();
        private static readonly HashSet<int> KeyframeDoorIds = new HashSet<int>();

        /// <summary>A DoorLogicState event for every door whose logic input is on a network (found through the receivers).</summary>
        private static void CollectLogicDoors()
        {
            KeyframeDoorPackets.Clear();
            KeyframeDoorBytes.Clear();
            KeyframeDoorIds.Clear();
            var networks = Game.Instance.logicCircuitSystem.GetNetworks();
            for (int i = 0; i < networks.Count; i++)
            {
                if (!(networks[i] is LogicCircuitNetwork network)) continue;
                var receivers = network.Receivers;
                for (int j = 0; j < receivers.Count; j++)
                {
                    if (!(receivers[j] is LogicEventHandler handler)) continue;
                    int cell = handler.GetLogicCell();
                    var go = Grid.IsValidCell(cell) ? Grid.Objects[cell, (int)ObjectLayer.Building] : null;
                    var door = go != null ? go.GetComponent<Door>() : null;
                    if (door == null) continue;
                    var packet = DoorLogicPacket(door);
                    if (packet == null || !KeyframeDoorIds.Add(packet.NetId)) continue;
                    KeyframeDoorPackets.Add(packet);
                    KeyframeDoorBytes.Add(null);
                }
            }
            KeyframeDoorIds.Clear();
        }

        private static BuildingConfigPacket DoorLogicPacket(Door door)
        {
            var identity = door.gameObject.GetExistingNetIdentity();
            if (identity == null || identity.NetId == 0) return null;
            // Same lane and frame stamp as DoorOpenState (BuildingConfigPacket.HostFrame): the client applies both in host order.
            return new BuildingConfigPacket
            {
                NetId = identity.NetId,
                Cell = Grid.PosToCell(door.gameObject),
                ConfigHash = DoorLogicStateHash,
                Value = (int)door.controlState,
                ConfigType = BuildingConfigType.Float,
            };
        }

        private static void SendDeltas()
        {
            var packet = LogicTickBundlePacket.Encode(false, Collector.FrameTicks, Collector.FrameEntries);
            int ticks = Collector.FrameTicks.Count;
            HostBundles++;
            HostTicksBundled += ticks;
            HostEntriesBundled += Collector.FrameEntries.Count;
            if (ticks > HostMaxTicksPerBundle) HostMaxTicksPerBundle = ticks;
            byte[] cached = null;
            foreach (var player in DeltaTargets)
            {
                if (!PacketSender.SendPreSerializedToPlayer(player, packet, ref cached, PacketSendMode.ReliableEventLane))
                {
                    Peers.OnSendFailed(player.PlayerId); // it missed ticks: a keyframe next frame
                    continue;
                }
                HostBundleSends++;
                HostBytes += packet.Body.Length;
                SampleCh3Depth(player.PlayerId);
            }
        }

        /// <summary>Door.Sim200ms prefix (host): the control state before a pending logic latch is applied, or -1.</summary>
        internal static int DoorLatchBefore(Door door)
        {
            return HostActive && door != null && door.applyLogicChange ? (int)door.controlState : -1;
        }

        /// <summary>Door.Sim200ms postfix (host): the latch changed the control state; the clients apply the same change.</summary>
        internal static void DoorLatchAfter(Door door, int before)
        {
            if (before < 0 || door == null || (int)door.controlState == before) return;
            try
            {
                var packet = DoorLogicPacket(door);
                if (packet == null) return;
                PacketSender.SendToAllClients(packet, PacketSendMode.ReliableEventLane);
                DoorEventsSent++;
            }
            catch (Exception ex)
            {
                Fail("door latch", ex);
            }
        }

        // ---------------------------------------------------------------- client

        internal static bool ClientCanReplay()
        {
            var game = Game.Instance;
            return game != null && game.isSpawned && !game.isLoading && game.logicCircuitSystem != null
                && game.logicCircuitManager != null && GameClient.State == ClientState.InGame;
        }

        /// <summary>LogicTickBundlePacket.OnDispatched on a client.</summary>
        internal static void OnBundle(LogicTickBundlePacket packet)
        {
            if (!MultiplayerSession.IsClient) return;
            ClientBundles++;
            if (!ClientCanReplay() || Pending.Count > 0)
            {
                // Not in the game yet (the keyframe can beat the end of loading): held in order, replayed once it is.
                if (packet.Keyframe) Pending.Clear(); // a keyframe supersedes everything before it
                if (Pending.Count >= MaxPending)
                {
                    Pending.Dequeue();
                    ClientPendingOverflow++;
                }
                Pending.Enqueue(packet);
                ClientHeldNotReady++;
                DrainPending();
                return;
            }
            Replay(packet);
        }

        private const int MaxPending = 1024;
        private static readonly Queue<LogicTickBundlePacket> Pending = new Queue<LogicTickBundlePacket>();

        private static void DrainPending()
        {
            if (Pending.Count == 0 || !ClientCanReplay()) return;
            while (Pending.Count > 0)
                Replay(Pending.Dequeue());
        }

        private static void Replay(LogicTickBundlePacket packet)
        {
            try
            {
                Replayer.Replay(packet.Keyframe, packet.Ticks, packet.Entries, WriteAction, PropagateAction);
            }
            catch (Exception ex)
            {
                ReplayErrors++;
                Fail("replay", ex);
            }
            finally
            {
                Writing = false;
                Replaying = false;
            }
        }

        private static void WriteSenderAt(int cell, int value)
        {
            try
            {
                var network = Grid.IsValidCell(cell) ? Game.Instance.logicCircuitManager.GetNetworkForCell(cell) : null;
                if (network == null)
                {
                    ClientUnresolved++; // no wire there (yet): the value waits in HostValues for the sender
                    return;
                }
                var senders = network.Senders;
                bool found = false;
                for (int i = 0; i < senders.Count; i++)
                {
                    var sender = senders[i];
                    if (IsDead(sender) || sender.GetLogicCell() != cell) continue;
                    found = true;
                    WriteSender(sender, value);
                }
                if (!found) ClientUnresolved++;
            }
            catch (Exception ex)
            {
                ReplayErrors++; // one bad sender must not drop the rest of the tick
                Fail("write", ex);
            }
        }

        /// <summary>A null sender, or a gate whose building was destroyed but is still listed until the next rebuild.</summary>
        private static bool IsDead(ILogicEventSender sender) => sender == null || (sender is UnityEngine.Object unity && unity == null);

        private static void WriteSender(ILogicEventSender sender, int value)
        {
            if (sender.GetLogicValue() == value) return;
            Writing = true;
            try
            {
                if (sender is LogicEventSender port)
                {
                    port.SetValue(value);
                }
                else if (sender is LogicGate gate)
                {
                    gate.outputValueOne = value;
                    gate.RefreshAnimation();
                }
                else
                {
                    return;
                }
                ClientWritten++;
            }
            finally
            {
                Writing = false;
            }
        }

        /// <summary>One replayed tick: the networks run once (unfiltered: the host scanned only running worlds).</summary>
        private static void PropagateReplay(uint tick, bool record)
        {
            var networks = Game.Instance.logicCircuitSystem.GetNetworks();
            Replaying = true;
            try
            {
                for (int i = 0; i < networks.Count; i++)
                    if (networks[i] is LogicCircuitNetwork network) network.UpdateLogicValue();
                for (int i = 0; i < networks.Count; i++)
                    if (networks[i] is LogicCircuitNetwork network) network.SendLogicEvents(false, network.id);
                ClientTicksPropagated++;
            }
            catch (Exception ex)
            {
                ReplayErrors++;
                Fail("propagate", ex);
            }
            finally
            {
                Replaying = false;
            }
            if (record && WatchedCells.Count > 0)
                RecordEdges(tick);
        }

        /// <summary>Client: every sender of every network takes the host's latest value (a rebuild, or freezing).</summary>
        private static void ResyncSendersFromHost()
        {
            if (Replayer.HostValues.Count == 0) return;
            var system = Game.Instance != null ? Game.Instance.logicCircuitSystem : null;
            if (system == null) return;
            var networks = system.GetNetworks();
            for (int i = 0; i < networks.Count; i++)
            {
                if (!(networks[i] is LogicCircuitNetwork network)) continue;
                var senders = network.Senders;
                for (int j = 0; j < senders.Count; j++)
                {
                    var sender = senders[j];
                    if (!IsDead(sender) && Replayer.TryGetHostValue(sender.GetLogicCell(), out int value))
                        WriteSender(sender, value);
                }
            }
            ForcedResyncs++;
        }

        /// <summary>LogicEventSender.SetValue prefix on a frozen client: only the host's value may be written.</summary>
        internal static bool AllowSetValue(LogicEventSender sender, ref int value)
        {
            if (Writing || !ClientFrozen || sender == null) return true;
            int current = sender.logicValue;
            if (Replayer.TryGetHostValue(sender.cell, out int host))
            {
                if (current == host)
                {
                    FrozenBlocked++;
                    return false;
                }
                value = host; // a new port, or one that missed a replay (no wire then), takes the host's value
                FrozenSubstituted++;
                return true;
            }
            if (current == LogicCircuitNetwork.UNINITIALIZED_LOGIC_STATE)
                return true; // a new port the host has not described yet keeps its first value
            FrozenBlocked++;
            return false;
        }

        /// <summary>LogicGate.RefreshAnimation prefix on a frozen client: every writer of a gate output ends here, so the outputs go back to the host's values first.</summary>
        internal static void RestoreGate(LogicGate gate)
        {
            if (Writing || !ClientFrozen || gate == null || gate.cleaningUp || Replayer.HostValues.Count == 0) return;
            if (Replayer.TryGetHostValue(gate.OutputCellOne, out int one) && gate.outputValueOne != one)
            {
                gate.outputValueOne = one;
                GateRestores++;
            }
            if (!gate.RequiresFourOutputs) return;
            if (Replayer.TryGetHostValue(gate.OutputCellTwo, out int two)) gate.outputValueTwo = two;
            if (Replayer.TryGetHostValue(gate.OutputCellThree, out int three)) gate.outputValueThree = three;
            if (Replayer.TryGetHostValue(gate.OutputCellFour, out int four)) gate.outputValueFour = four;
        }

        /// <summary>Door.OnLogicValueChanged prefix: a frozen client's door does not latch its own logic input.</summary>
        internal static bool AllowDoorLatch(object data)
        {
            if (!ClientFrozen || !(data is LogicValueChanged change) || change.portID != Door.OPEN_CLOSE_PORT_ID) return true;
            DoorLatchesIgnored++;
            return false;
        }

        /// <summary>Client: a door control event (logic latch, chore completion) older than the last one applied to that door.</summary>
        internal static bool IsStaleDoorControl(int netId, int cell, uint hostFrame)
        {
            if (!DoorOrder.IsStale(netId, cell, hostFrame)) return false;
            DoorEventsStale++;
            return true;
        }

        private static readonly Func<ulong, bool> IsConnected = id => MultiplayerSession.ConnectedPlayers.ContainsKey(id);

        // ---------------------------------------------------------------- live world swap (Slice 4, Slice 3 review)

        public static long LiveSwapsSeen, LiveSwapValuesForgotten, LiveSwapDoorsForgotten;

        /// <summary>
        /// LiveWorldSwapService Phase 5, before the logic networks are rebuilt. Client: the host values and door control
        /// stamps of the swapped world's cells are from before the swap; the rebuild (ResyncSendersFromHost) would write them
        /// over the senders and doors just restored from the swap payload, so they go until the host's keyframe (sent once
        /// this client ACKs, <see cref="OnLiveSwapAck"/>). Host: its own senders are the restored ones; nothing to drop.
        /// </summary>
        internal static void OnWorldLiveSwapped(int worldId, WorldRect rect, bool isHost)
        {
            LiveSwapsSeen++;
            if (isHost) return;
            try
            {
                int width = Grid.WidthInCells;
                if (width <= 0) return;
                Predicate<int> inWorld = cell => rect.ContainsCell(cell, width);
                int values = Replayer.ForgetCells(inWorld);
                int doors = DoorOrder.ForgetCells(inWorld);
                LiveSwapValuesForgotten += values;
                LiveSwapDoorsForgotten += doors;
                DebugConsole.Log($"[LogicTickBundle] live swap w{worldId}: dropped {values} host values and {doors} door stamps until the host's keyframe");
            }
            catch (Exception ex)
            {
                Fail("live swap", ex);
            }
        }

        /// <summary>Host, LiveWorldSwapService.OnHostReceivedClientAck (success): the client gets a fresh keyframe next frame.</summary>
        internal static void OnLiveSwapAck(ulong peerId) => Peers.OnLiveSwapAck(peerId);

        private static void Fail(string where, Exception ex)
        {
            Errors++;
            if (Errors <= 5 || Errors % 100 == 0)
                DebugConsole.LogWarning($"[LogicTickBundle] {where} failed (#{Errors}): {ex}");
        }
    }
}
