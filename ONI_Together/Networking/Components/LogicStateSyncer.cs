using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using System.Collections.Generic;
using System.Reflection;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
    public class LogicStateSyncer : KMonoBehaviour
    {
        public static LogicStateSyncer Instance { get; private set; }
        public static bool IsApplyingPacket { get; private set; }

        private const float SEND_INTERVAL = 1f;
        private const float INIT_DELAY = 1f;
        private const float CLIENT_STALE_THRESHOLD = 2f;
        private const float CLIENT_REQUEST_COOLDOWN = 0.5f;

        private float _timer;
        private bool _initialized;
        private float _initTime;

        // NetId -> tracked building
        private readonly Dictionary<int, BuildingEntry> _tracked = new();

        // Client: last packet time per building for stale detection
        private readonly Dictionary<int, float> _lastPacketTime = new();
        private float _clientRequestTimer;

        // Viewport & tick scratch buffers (reused across ticks to avoid GC allocations)
        private static readonly Dictionary<string, Variant> EmptyOptional = new();
        private readonly HashSet<ulong> _viewportScratch = new();
        private readonly List<int> _toRemoveScratch = new();
        private readonly Dictionary<string, Variant> _optionalScratch = new(8);

        private class BuildingEntry
        {
            public GameObject go;
            public bool hasSampled;
            public bool seedSilently;
            public Variant lastValue;
            public bool lastActive;
            public Dictionary<string, Variant> lastOptional;

            // Cached component references populated once at Register() to avoid 12x GetComponent per building per tick.
            public Switch sw;
            public Operational op;
            public LogicGate gate;
            public LogicGateFilter filter;
            public LogicGateBuffer buffer;
            public LogicCounter counter;
            public LogicMemory memory;
            public LogicTimerSensor timer;
            public LogicRibbonReader ribbonReader;
            public LogicRibbonWriter ribbonWriter;
            public Automatable automatable;
            public LogicBroadcastReceiver receiver;
            public LogicWattageSensor wattageSensor;
            public bool isCometDetector;
            public LogicPorts logicPorts;
            public bool hasAny;

            /// <summary>Phase 1.4: <see cref="ComputeDigest"/> at the last sample (valid once <see cref="hasDigest"/>).</summary>
            public ulong lastDigest;
            public bool hasDigest;
        }

        // ---- Phase 1.4 logic-tick sync (2026-12-18) ----
        // Discrete automation state (switches, sensors, gates, memory, counters, ribbons, automation-only toggles) only
        // changes in the 0.1 s logic tick (LogicCircuitManager.PropagateSignals) or in a sensor's own sim update before it.
        // After every tick, and at most every DigestFrameSeconds between ticks, each tracked building's discrete state is
        // reduced to a digest without allocations; only buildings whose digest moved are fully sampled and sent, at once.
        // The 1 s pass stays for continuous readings (timer progress, wattage, filter/buffer countdown) and new buildings.
        // Slice 3c: with logic tick bundles on (LogicTickBundleSync.HostActive) the digest pass is held; the bundles carry every
        // sender's output per tick, and a frozen client applies this syncer's packets to building state only (its senders
        // keep the host's values).
        private const float DigestFrameSeconds = 0.05f;
        private const int MaxDigestSendsPerPass = 128;
        private float _lastDigestPass = float.NegativeInfinity;
        private int _lastTickPassFrame = -1;
        public long DigestPasses, DigestSends, DigestCapped;

        private static readonly FieldInfo LogicGateOutputTwoSenderField = AccessTools.Field(typeof(LogicGate), "outputTwoSender");
        private static readonly FieldInfo LogicGateOutputThreeSenderField = AccessTools.Field(typeof(LogicGate), "outputThreeSender");
        private static readonly FieldInfo LogicGateOutputFourSenderField = AccessTools.Field(typeof(LogicGate), "outputFourSender");
        private static readonly MethodInfo LogicGateRefreshAnimMethod = AccessTools.Method(typeof(LogicGate), "RefreshAnimation");
        private static readonly FieldInfo LogicMemoryPortsField = AccessTools.Field(typeof(LogicMemory), "ports");
        private static readonly FieldInfo LogicWattageCurrentField = AccessTools.Field(typeof(LogicWattageSensor), "currentWattage");
        private static readonly MethodInfo LogicCounterUpdateCircuitMethod = AccessTools.Method(typeof(LogicCounter), "UpdateLogicCircuit");
        private static readonly MethodInfo LogicCounterUpdateMeterMethod = AccessTools.Method(typeof(LogicCounter), "UpdateMeter");
        private static readonly MethodInfo LogicCounterUpdateVisualMethod = AccessTools.Method(typeof(LogicCounter), "UpdateVisualState", new[] { typeof(bool) });
        private static readonly MethodInfo RibbonReaderUpdateCircuitMethod = AccessTools.Method(typeof(LogicRibbonReader), "UpdateLogicCircuit");
        private static readonly MethodInfo RibbonReaderUpdateVisualsMethod = AccessTools.Method(typeof(LogicRibbonReader), "UpdateVisuals");
        private static readonly MethodInfo RibbonWriterUpdateCircuitMethod = AccessTools.Method(typeof(LogicRibbonWriter), "UpdateLogicCircuit");
        private static readonly MethodInfo RibbonWriterUpdateVisualsMethod = AccessTools.Method(typeof(LogicRibbonWriter), "UpdateVisuals");

        public static void ResetOnLevelLoad()
        {
            LogicTickBundleSync.ResetOnLevelLoad(); // Slice 3c
            ClientNativeMirror.ResetOnLevelLoad(); // Slice 4a
            ThermalSync.ResetOnLevelLoad(); // Slice 4b
            var inst = Instance;
            if (inst == null) return;
            inst._tracked.Clear();
            inst._lastPacketTime.Clear();
            inst._lastRequestTime.Clear();
            inst._viewportScratch.Clear();
            inst._toRemoveScratch.Clear();
            inst._optionalScratch.Clear();
            inst._initialized = false;
            inst._timer = 0f;
            inst._clientRequestTimer = 0f;
        }

        public override void OnSpawn()
        {
            base.OnSpawn();
            Instance = this;
            NetworkIdentity.OnNetIdChanged -= HandleNetIdChanged;
            NetworkIdentity.OnNetIdChanged += HandleNetIdChanged;
        }

        public override void OnCleanUp()
        {
            NetworkIdentity.OnNetIdChanged -= HandleNetIdChanged;
            base.OnCleanUp();
            if (Instance == this)
                Instance = null;
        }

        private void HandleNetIdChanged(NetworkIdentity identity, int oldNetId, int newNetId)
        {
            if (oldNetId == 0 || newNetId == 0 || oldNetId == newNetId)
                return;
            if (!_tracked.TryGetValue(oldNetId, out var entry))
                return;

            _tracked.Remove(oldNetId);
            _tracked[newNetId] = entry;
            if (_lastPacketTime.TryGetValue(oldNetId, out float lastPkt))
            {
                _lastPacketTime.Remove(oldNetId);
                _lastPacketTime[newNetId] = lastPkt;
            }
            if (_lastRequestTime.TryGetValue(oldNetId, out float lastReq))
            {
                _lastRequestTime.Remove(oldNetId);
                _lastRequestTime[newNetId] = lastReq;
            }
        }

        private void Update()
        {
            if (MultiplayerSession.IsHost)
            {
                if (Game.Instance == null || !Game.Instance.isSpawned)
                    return;
                HostUpdate();
                return;
            }

            if (!MultiplayerSession.SessionHasPlayers) return;
            ClientUpdate();
        }

        /// <summary>
        /// Slice 3c: after every Update of the frame, so after Game.Update ran this frame's logic ticks: the host sends the
        /// frame's logic tick bundle. (Not a postfix on LogicCircuitManager.RenderEveryTick: that one-call method is small
        /// enough for Mono to inline into Game.Update.)
        /// </summary>
        private void LateUpdate()
        {
            if (Game.Instance == null || !Game.Instance.isSpawned || Game.Instance.isLoading)
                return;
            LogicTickBundleSync.AfterLogicFrame();
            ThermalSync.OnLateUpdate(); // ---- Slice 4b: thermal streams ----
        }

        private void HostUpdate()
        {
            if (!_initialized)
            {
                _initTime = Time.unscaledTime;
                _initialized = true;
                return;
            }
            if (Time.unscaledTime - _initTime < INIT_DELAY) return;

            bool hasPlayers = MultiplayerSession.InActiveSession && MultiplayerSession.SessionHasPlayers;

            // Phase 1.4: what changed between logic ticks (a player toggle, a sensor's own update) goes out this frame.
            // Slice 3c: not while logic tick bundles carry every sender's output per tick (only the 1 s pass below stays).
            if (hasPlayers && HighTickSettings.LogicTickSync && !LogicTickBundleSync.HostActive && _lastTickPassFrame != Time.frameCount
                && Time.unscaledTime - _lastDigestPass >= DigestFrameSeconds)
                DigestPass();

            _timer += Time.unscaledDeltaTime;
            if (_timer < SEND_INTERVAL) return;
            _timer = 0f;

            if (_tracked.Count == 0) return;

            // Collect dead entries in a reused scratch buffer to avoid per-tick allocations.
            _toRemoveScratch.Clear();

            foreach (var kvp in _tracked)
            {
                int netId = kvp.Key;
                var entry = kvp.Value;

                if (entry.go.IsNullOrDestroyed())
                {
                    _toRemoveScratch.Add(netId);
                    continue;
                }

                if (!SampleBuilding(entry, out var value, out var active, _optionalScratch))
                    continue;
                entry.lastDigest = ComputeDigest(entry);
                entry.hasDigest = true;

                if (!entry.hasSampled && entry.seedSilently)
                {
                    // Save-loaded buildings are already delivered via SendAllStatesToPlayer on join;
                    // seed their baseline once silently to avoid a mega-base duplicate broadcast burst.
                    entry.hasSampled = true;
                    entry.seedSilently = false;
                    entry.lastValue = value;
                    entry.lastActive = active;
                    CopyOptionalInto(ref entry.lastOptional, _optionalScratch);
                    continue;
                }

                if (!hasPlayers)
                    continue;

                bool discreteChanged = !entry.hasSampled
                    || LogicStatePacket.VariantValueChanged(value, entry.lastValue)
                    || active != entry.lastActive
                    || DiscreteOptionalChanged(_optionalScratch, entry.lastOptional);
                bool changed = discreteChanged
                    || LogicStatePacket.OptionalValuesChanged(_optionalScratch, entry.lastOptional);

                if (!changed)
                    continue;

                entry.hasSampled = true;
                entry.seedSilently = false;
                entry.lastValue = value;
                entry.lastActive = active;
                CopyOptionalInto(ref entry.lastOptional, _optionalScratch);
                SendSample(netId, entry, value, active, discreteChanged);
            }

            for (int i = 0; i < _toRemoveScratch.Count; i++)
            {
                int netId = _toRemoveScratch[i];
                _tracked.Remove(netId);
                _lastPacketTime.Remove(netId);
                _lastRequestTime.Remove(netId);
            }
            _toRemoveScratch.Clear();
        }

        /// <summary>Sends one sample whose state the entry already holds (lastValue / lastActive / lastOptional).</summary>
        private void SendSample(int netId, BuildingEntry entry, Variant value, bool active, bool discreteChanged)
        {
            int cell = Grid.PosToCell(entry.go);

            var packet = new LogicStatePacket
            {
                NetId = netId,
                Cell = cell,
                Value = value,
                IsActive = active,
                OptionalValues = CloneOptional(_optionalScratch),
            };

            // Discrete switch/gate/sensor flips propagate across wires off-screen and must reach
            // all clients reliably; continuous readings (timeElapsed/wattage/ticksRemaining) remain viewport-scoped.
            if (discreteChanged || WorldStateSyncer.Instance == null)
            {
                PacketSender.SendToAllClients(packet, PacketSendMode.Reliable);
            }
            else
            {
                WorldStateSyncer.Instance.GetClientsViewingCell(cell, _viewportScratch, 2);
                foreach (var playerId in _viewportScratch)
                    PacketSender.SendToPlayer(playerId, packet, PacketSendMode.Reliable);
            }
        }

        /// <summary>Host: LogicCircuitManager.PropagateSignals just ran (one 0.1 s logic tick, or a circuit rebuild).</summary>
        public void OnHostLogicTick()
        {
            if (!_initialized || Time.unscaledTime - _initTime < INIT_DELAY)
                return;
            if (Game.Instance == null || !Game.Instance.isSpawned || !MultiplayerSession.SessionHasPlayers)
                return;
            if (LogicTickBundleSync.HostActive)
                return; // Slice 3c: the logic tick bundle carries this tick
            _lastTickPassFrame = Time.frameCount;
            DigestPass();
        }

        /// <summary>Sends, at once, every building whose discrete digest moved since its last sample (no allocation unless it did).</summary>
        private void DigestPass()
        {
            _lastDigestPass = Time.unscaledTime;
            if (_tracked.Count == 0) return;
            DigestPasses++;
            int sent = 0;
            foreach (var kvp in _tracked)
            {
                var entry = kvp.Value;
                // New buildings are seeded (silently or with a first send) by the 1 s pass; destroyed ones are removed there.
                if (!entry.hasDigest || !entry.hasSampled || !entry.hasAny || entry.go.IsNullOrDestroyed())
                    continue;
                ulong digest = ComputeDigest(entry);
                if (digest == entry.lastDigest)
                    continue;
                if (sent >= MaxDigestSendsPerPass)
                {
                    DigestCapped++;
                    continue; // left for the next pass: its digest still differs
                }
                entry.lastDigest = digest;
                if (!SampleBuilding(entry, out var value, out var active, _optionalScratch))
                    continue;
                bool discreteChanged = LogicStatePacket.VariantValueChanged(value, entry.lastValue)
                    || active != entry.lastActive
                    || DiscreteOptionalChanged(_optionalScratch, entry.lastOptional);
                if (!discreteChanged)
                    continue;
                entry.lastValue = value;
                entry.lastActive = active;
                CopyOptionalInto(ref entry.lastOptional, _optionalScratch);
                SendSample(kvp.Key, entry, value, active, discreteChanged: true);
                sent++;
                DigestSends++;
            }
        }

        /// <summary>The discrete part of <see cref="SampleBuilding"/> (no timer progress, wattage or countdowns), mixed into 64 bits.</summary>
        private static ulong ComputeDigest(BuildingEntry entry)
        {
            ulong h = Shared.Sync.LogicDigest.Seed;
            if (entry.sw != null)
            {
                h = Shared.Sync.LogicDigest.Mix(h, entry.sw.IsSwitchedOn);
                h = Shared.Sync.LogicDigest.Mix(h, entry.op != null && entry.op.IsActive);
            }
            if (entry.gate != null)
            {
                h = Shared.Sync.LogicDigest.Mix(h, entry.gate.outputValueOne);
                h = Shared.Sync.LogicDigest.Mix(h, entry.gate.outputValueTwo);
                h = Shared.Sync.LogicDigest.Mix(h, entry.gate.outputValueThree);
                h = Shared.Sync.LogicDigest.Mix(h, entry.gate.outputValueFour);
                if (entry.filter != null) h = Shared.Sync.LogicDigest.Mix(h, entry.filter.input_was_previously_negative);
                if (entry.buffer != null) h = Shared.Sync.LogicDigest.Mix(h, entry.buffer.input_was_previously_positive);
            }
            if (entry.counter != null)
            {
                h = Shared.Sync.LogicDigest.Mix(h, entry.counter.currentCount);
                h = Shared.Sync.LogicDigest.Mix(h, entry.counter.wasResetting);
                h = Shared.Sync.LogicDigest.Mix(h, entry.counter.wasIncrementing);
                h = Shared.Sync.LogicDigest.Mix(h, entry.counter.receivedFirstSignal);
            }
            if (entry.memory != null) h = Shared.Sync.LogicDigest.Mix(h, entry.memory.value);
            if (entry.ribbonReader != null)
            {
                h = Shared.Sync.LogicDigest.Mix(h, entry.ribbonReader.selectedBit);
                h = Shared.Sync.LogicDigest.Mix(h, entry.ribbonReader.currentValue);
            }
            if (entry.ribbonWriter != null)
            {
                h = Shared.Sync.LogicDigest.Mix(h, entry.ribbonWriter.selectedBit);
                h = Shared.Sync.LogicDigest.Mix(h, entry.ribbonWriter.currentValue);
            }
            if (entry.automatable != null) h = Shared.Sync.LogicDigest.Mix(h, entry.automatable.GetAutomationOnly());
            if (entry.logicPorts != null)
            {
                if (entry.receiver != null) h = Shared.Sync.LogicDigest.Mix(h, entry.logicPorts.GetOutputValue(entry.receiver.PORT_ID));
                if (entry.isCometDetector) h = Shared.Sync.LogicDigest.Mix(h, entry.logicPorts.GetOutputValue(LogicSwitch.PORT_ID));
            }
            return h;
        }

        public Dictionary<string, object> DescribeTick() => new Dictionary<string, object>
        {
            ["enabled"] = HighTickSettings.LogicTickSync,
            ["heldByBundle"] = LogicTickBundleSync.HostActive,
            ["tracked"] = _tracked.Count,
            ["digestPasses"] = DigestPasses,
            ["digestSends"] = DigestSends,
            ["digestCapped"] = DigestCapped,
        };

        private readonly Dictionary<int, float> _lastRequestTime = new Dictionary<int, float>();
        private const float CLIENT_IDLE_RESYNC_INTERVAL = 5f;

        private void ClientUpdate()
        {
            if (_tracked.Count == 0) return;

            if (!WorldStateSyncer.TryGetLocalViewport(out var viewport))
                return;

            _clientRequestTimer += Time.unscaledDeltaTime;
            if (_clientRequestTimer < CLIENT_REQUEST_COOLDOWN) return;
            _clientRequestTimer = 0f;

            float now = Time.unscaledTime;
            foreach (var kvp in _tracked)
            {
                int netId = kvp.Key;
                var entry = kvp.Value;

                if (entry.go.IsNullOrDestroyed())
                    continue;

                int cell = Grid.PosToCell(entry.go);
                if (!WorldStateSyncer.IsCellInRect(cell, viewport))
                {
                    // Allow prompt refresh when the player pans back to this building later.
                    _lastRequestTime.Remove(netId);
                    continue;
                }

                // Do not spam requests every 2s for idle visible logic buildings whose host state never changed.
                // Request once on viewport entry (or if never received), then back off to low-rate keepalive resync.
                bool hasEverReceived = _lastPacketTime.TryGetValue(netId, out var lastTime);
                if (hasEverReceived && now - lastTime <= CLIENT_IDLE_RESYNC_INTERVAL)
                    continue;
                if (_lastRequestTime.TryGetValue(netId, out var lastReq) && now - lastReq < CLIENT_IDLE_RESYNC_INTERVAL)
                    continue;

                _lastRequestTime[netId] = now;
                PacketSender.SendToHost(new StructureStateRequestPacket
                {
                    NetId = netId,
                    RequesterId = MultiplayerSession.LocalUserID,
                }, PacketSendMode.ReliableImmediate);
            }
        }

        private static bool IsContinuousOptionalKey(string key)
        {
            return key == "timeElapsed" || key == "wattage" || key == "ticksRemaining";
        }

        private static bool DiscreteOptionalChanged(Dictionary<string, Variant> current, Dictionary<string, Variant> previous)
        {
            if (current != null)
            {
                foreach (var kvp in current)
                {
                    if (IsContinuousOptionalKey(kvp.Key))
                        continue;
                    if (previous == null || !previous.TryGetValue(kvp.Key, out var prevVal)
                        || LogicStatePacket.VariantValueChanged(kvp.Value, prevVal))
                    {
                        return true;
                    }
                }
            }
            if (previous != null)
            {
                foreach (var kvp in previous)
                {
                    if (IsContinuousOptionalKey(kvp.Key))
                        continue;
                    if (current == null || !current.ContainsKey(kvp.Key))
                        return true;
                }
            }
            return false;
        }

        public void HandlePacket(LogicStatePacket packet)
        {
            if (!Grid.IsValidCell(packet.Cell)) return;

            _lastPacketTime[packet.NetId] = Time.unscaledTime;

            GameObject go = null;
            if (_tracked.TryGetValue(packet.NetId, out var entry) && !entry.go.IsNullOrDestroyed())
            {
                go = entry.go;
            }
            else if (NetworkIdentityRegistry.TryGetGameObject(packet.NetId, out var resolved) && !resolved.IsNullOrDestroyed())
            {
                go = resolved;
                Register(go);
            }

            if (go == null)
                return;

            ApplyBuildingState(go, packet);
        }

        public void SendStateToClient(ulong playerId, int netId)
        {
            if (!_tracked.TryGetValue(netId, out var entry))
            {
                if (!NetworkIdentityRegistry.TryGetGameObject(netId, out var resolved) || resolved.IsNullOrDestroyed())
                    return;
                Register(resolved);
                if (!_tracked.TryGetValue(netId, out entry))
                    return;
            }

            if (entry.go.IsNullOrDestroyed())
                return;

            if (!SampleBuilding(entry, out var value, out var active, _optionalScratch))
                return;

            int cell = Grid.PosToCell(entry.go);

            PacketSender.SendToPlayer(playerId, new LogicStatePacket
            {
                NetId = netId,
                Cell = cell,
                Value = value,
                IsActive = active,
                OptionalValues = CloneOptional(_optionalScratch),
            }, PacketSendMode.ReliableImmediate);
        }

        public void SendAllStatesToPlayer(ulong playerId)
        {
            if (!MultiplayerSession.IsHostInSession || _tracked.Count == 0)
                return;

            foreach (var kvp in _tracked)
            {
                var entry = kvp.Value;
                if (entry == null || entry.go.IsNullOrDestroyed())
                    continue;
                if (!SampleBuilding(entry, out var value, out var active, _optionalScratch))
                    continue;

                PacketSender.SendToPlayer(playerId, new LogicStatePacket
                {
                    NetId = kvp.Key,
                    Cell = Grid.PosToCell(entry.go),
                    Value = value,
                    IsActive = active,
                    OptionalValues = CloneOptional(_optionalScratch),
                }, PacketSendMode.Reliable);
            }
        }

        public void Register(GameObject go)
        {
            if (go.IsNullOrDestroyed()) return;
            //if (!MultiplayerSession.SessionHasPlayers) return;

            var identity = go.GetNetIdentity();
            if (identity == null || identity.NetId == 0) return;

            int netId = identity.NetId;
            if (_tracked.ContainsKey(netId)) return;

            var sw = go.GetComponent<Switch>();
            var gate = go.GetComponent<LogicGate>();
            var memory = go.GetComponent<LogicMemory>();
            var ribbonReader = go.GetComponent<LogicRibbonReader>();
            var ribbonWriter = go.GetComponent<LogicRibbonWriter>();
            var automatable = go.GetComponent<Automatable>();
            var receiver = go.GetComponent<LogicBroadcastReceiver>();
            var wattageSensor = sw as LogicWattageSensor ?? go.GetComponent<LogicWattageSensor>();
            bool isCometDetector = go.GetDef<CometDetector.Def>() != null
                || go.GetDef<ClusterCometDetector.Def>() != null;

            bool seedSilently = Game.Instance == null
                || !Game.Instance.isSpawned
                || !MultiplayerSession.InActiveSession
                || !MultiplayerSession.SessionHasPlayers;

            _tracked[netId] = new BuildingEntry
            {
                go = go,
                seedSilently = seedSilently,
                lastValue = default,
                lastActive = false,
                lastOptional = null,
                sw = sw,
                op = sw != null ? go.GetComponent<Operational>() : null,
                gate = gate,
                filter = gate != null ? go.GetComponent<LogicGateFilter>() : null,
                buffer = gate != null ? go.GetComponent<LogicGateBuffer>() : null,
                counter = go.GetComponent<LogicCounter>(),
                memory = memory,
                timer = go.GetComponent<LogicTimerSensor>(),
                ribbonReader = ribbonReader,
                ribbonWriter = ribbonWriter,
                automatable = automatable,
                receiver = receiver,
                wattageSensor = wattageSensor,
                isCometDetector = isCometDetector,
                logicPorts = (receiver != null || isCometDetector) ? go.GetComponent<LogicPorts>() : null,
                hasAny = sw != null || gate != null || memory != null || ribbonReader != null || ribbonWriter != null || automatable != null || receiver != null || isCometDetector,
            };
        }

        public void Unregister(GameObject go)
        {
            if (go.IsNullOrDestroyed()) return;

            // This runs from Building.OnCleanUp, which the game calls inside OnDestroy.
            // GetNetIdentity would try to AddComponent here, which Unity refuses on an
            // object that is being destroyed - so only ever ask for an existing identity.
            var identity = go.GetExistingNetIdentity();
            if (identity != null && _tracked.Remove(identity.NetId))
            {
                _lastPacketTime.Remove(identity.NetId);
                _lastRequestTime.Remove(identity.NetId);
                return;
            }

            // The identity component may already be gone, or its NetId may have been
            // overridden after registration. Match the tracked entry by reference
            // instead so the building still stops being sampled.
            int trackedNetId = 0;
            foreach (var kvp in _tracked)
            {
                if (kvp.Value.go == go)
                {
                    trackedNetId = kvp.Key;
                    break;
                }
            }

            if (trackedNetId != 0)
            {
                _tracked.Remove(trackedNetId);
                _lastPacketTime.Remove(trackedNetId);
                _lastRequestTime.Remove(trackedNetId);
            }
        }

        private static void CopyOptionalInto(ref Dictionary<string, Variant> dest, Dictionary<string, Variant> src)
        {
            if (src.Count == 0)
            {
                if (dest == null)
                    dest = EmptyOptional;
                else if (!ReferenceEquals(dest, EmptyOptional))
                    dest.Clear();
                return;
            }
            if (dest == null || ReferenceEquals(dest, EmptyOptional))
                dest = new Dictionary<string, Variant>(src.Count);
            else
                dest.Clear();
            foreach (var kvp in src)
                dest[kvp.Key] = kvp.Value;
        }

        private static Dictionary<string, Variant> CloneOptional(Dictionary<string, Variant> src)
        {
            if (src.Count == 0)
                return EmptyOptional;
            var copy = new Dictionary<string, Variant>(src.Count);
            foreach (var kvp in src)
                copy[kvp.Key] = kvp.Value;
            return copy;
        }

        private static bool SampleBuilding(BuildingEntry entry, out Variant value, out bool active, Dictionary<string, Variant> optional)
        {
            value = default;
            active = false;
            optional.Clear();

            if (!entry.hasAny)
                return false;

            // Switch subclasses: sensors, LogicSwitch, LogicCounter, LogicHammer, TimerSensor, TimeOfDaySensor
            if (entry.sw != null)
            {
                value = (Variant)(entry.sw.IsSwitchedOn ? 1 : 0);
                active = entry.op != null && entry.op.IsActive;
            }

            // LogicGate (base gates: AND, OR, NOT, XOR, multiplexer, demux)
            if (entry.gate != null)
            {
                // output values are already serialized bits of gate logic
                optional["out1"] = entry.gate.outputValueOne;
                optional["out2"] = entry.gate.outputValueTwo;
                optional["out3"] = entry.gate.outputValueThree;
                optional["out4"] = entry.gate.outputValueFour;

                // LogicGateFilter specific
                if (entry.filter != null)
                {
                    optional["ticksRemaining"] = entry.filter.delayTicksRemaining;
                    optional["wasNegative"] = entry.filter.input_was_previously_negative ? 1 : 0;
                }

                // LogicGateBuffer specific
                if (entry.buffer != null)
                {
                    optional["ticksRemaining"] = entry.buffer.delayTicksRemaining;
                    optional["wasPositive"] = entry.buffer.input_was_previously_positive ? 1 : 0;
                }
            }

            // LogicCounter extends Switch, but has extra state beyond switchedOn
            if (entry.counter != null)
            {
                optional["currentCount"] = entry.counter.currentCount;
                optional["wasResetting"] = entry.counter.wasResetting ? 1 : 0;
                optional["wasIncrementing"] = entry.counter.wasIncrementing ? 1 : 0;
                optional["receivedFirstSignal"] = entry.counter.receivedFirstSignal ? 1 : 0;
            }

            // LogicMemory
            if (entry.memory != null)
            {
                value = (Variant)(entry.memory.value != 0 ? 1 : 0);
            }

            // LogicTimerSensor extends Switch, extra time tracking
            if (entry.timer != null)
            {
                optional["timeElapsed"] = entry.timer.timeElapsedInCurrentState;
            }

            // LogicRibbonReader
            if (entry.ribbonReader != null)
            {
                value = (Variant)entry.ribbonReader.selectedBit;
                optional["currentValue"] = entry.ribbonReader.currentValue;
                optional["type"] = "reader";
            }

            // LogicRibbonWriter
            if (entry.ribbonWriter != null)
            {
                value = (Variant)entry.ribbonWriter.selectedBit;
                optional["currentValue"] = entry.ribbonWriter.currentValue;
                optional["type"] = "writer";
            }

            // Automatable
            if (entry.automatable != null)
            {
                value = (Variant)(entry.automatable.GetAutomationOnly() ? 1 : 0);
            }

            // LogicBroadcastReceiver (interplanetary automation)
            if (entry.receiver != null && entry.logicPorts != null)
            {
                optional["rxSignal"] = entry.logicPorts.GetOutputValue(entry.receiver.PORT_ID);
            }

            // LogicWattageSensor: clients do not run full power grid simulation, so carry host wattage reading
            if (entry.wattageSensor != null)
            {
                optional["wattage"] = entry.wattageSensor.GetWattageUsed();
            }

            // CometDetector / ClusterCometDetector (GameStateMachines writing LogicSwitch.PORT_ID)
            if (entry.isCometDetector && entry.logicPorts != null)
            {
                int sig = entry.logicPorts.GetOutputValue(LogicSwitch.PORT_ID);
                value = (Variant)sig;
                optional["cometSig"] = sig;
            }

            return true;
        }

        private void ApplyBuildingState(GameObject go, LogicStatePacket packet)
        {
            bool prevApplying = IsApplyingPacket;
            IsApplyingPacket = true;
            try
            {
                ApplyBuildingStateCore(go, packet);
            }
            finally
            {
                IsApplyingPacket = prevApplying;
            }
        }

        private void ApplyBuildingStateCore(GameObject go, LogicStatePacket packet)
        {
            // Switch subclasses
            var sw = go.GetComponent<Switch>();
            if (sw != null)
            {
                bool targetOn = packet.Value.Int != 0 || (packet.Value.Type == Variant.TypeCode.Float && packet.Value.Float > 0.5f);
                if (sw.IsSwitchedOn != targetOn)
                    sw.SetState(targetOn);
                if (sw is LogicSwitch logicSw)
                {
                    logicSw.UpdateVisualization();
                    logicSw.UpdateLogicCircuit();
                }
            }

            // LogicGate output values + circuit/animation propagation
            var gate = go.GetComponent<LogicGate>();
            if (gate != null && packet.OptionalValues.TryGetValue("out1", out var out1))
            {
                gate.outputValueOne = out1.Int;
                if (packet.OptionalValues.TryGetValue("out2", out var out2))
                {
                    gate.outputValueTwo = out2.Int;
                    (LogicGateOutputTwoSenderField?.GetValue(gate) as LogicEventSender)?.SetValue(out2.Int);
                }
                if (packet.OptionalValues.TryGetValue("out3", out var out3))
                {
                    gate.outputValueThree = out3.Int;
                    (LogicGateOutputThreeSenderField?.GetValue(gate) as LogicEventSender)?.SetValue(out3.Int);
                }
                if (packet.OptionalValues.TryGetValue("out4", out var out4))
                {
                    gate.outputValueFour = out4.Int;
                    (LogicGateOutputFourSenderField?.GetValue(gate) as LogicEventSender)?.SetValue(out4.Int);
                }
                LogicGateRefreshAnimMethod?.Invoke(gate, null);
            }

            // LogicGateFilter ticks
            var filter = go.GetComponent<LogicGateFilter>();
            if (filter != null)
            {
                if (packet.OptionalValues.TryGetValue("ticksRemaining", out var ticks))
                    filter.delayTicksRemaining = ticks.Int;
                if (packet.OptionalValues.TryGetValue("wasNegative", out var wasNeg))
                    filter.input_was_previously_negative = wasNeg.Int != 0;
            }

            // LogicGateBuffer ticks
            var buffer = go.GetComponent<LogicGateBuffer>();
            if (buffer != null)
            {
                if (packet.OptionalValues.TryGetValue("ticksRemaining", out var ticks))
                    buffer.delayTicksRemaining = ticks.Int;
                if (packet.OptionalValues.TryGetValue("wasPositive", out var wasPos))
                    buffer.input_was_previously_positive = wasPos.Int != 0;
            }

            // LogicCounter
            var counter = go.GetComponent<LogicCounter>();
            if (counter != null)
            {
                if (packet.OptionalValues.TryGetValue("currentCount", out var count))
                    counter.currentCount = count.Int;
                if (packet.OptionalValues.TryGetValue("wasResetting", out var wasRst))
                    counter.wasResetting = wasRst.Int != 0;
                if (packet.OptionalValues.TryGetValue("wasIncrementing", out var wasInc))
                    counter.wasIncrementing = wasInc.Int != 0;
                if (packet.OptionalValues.TryGetValue("receivedFirstSignal", out var rfs))
                    counter.receivedFirstSignal = rfs.Int != 0;
                LogicCounterUpdateCircuitMethod?.Invoke(counter, null);
                LogicCounterUpdateMeterMethod?.Invoke(counter, null);
                LogicCounterUpdateVisualMethod?.Invoke(counter, new object[] { true });
            }

            // LogicMemory
            var memory = go.GetComponent<LogicMemory>();
            if (memory != null)
            {
                bool targetOn = packet.Value.Int != 0 || (packet.Value.Type == Variant.TypeCode.Float && packet.Value.Float > 0.5f);
                int targetVal = targetOn ? 1 : 0;
                if (memory.value != targetVal)
                    memory.value = targetVal;
                var memPorts = LogicMemoryPortsField?.GetValue(memory) as LogicPorts ?? go.GetComponent<LogicPorts>();
                memPorts?.SendSignal(LogicMemory.READ_PORT_ID, memory.value);
            }

            // LogicTimerSensor
            var timer = go.GetComponent<LogicTimerSensor>();
            if (timer != null)
            {
                if (packet.OptionalValues.TryGetValue("timeElapsed", out var elapsed))
                    timer.timeElapsedInCurrentState = elapsed.Float;
            }

            // LogicRibbonReader
            var ribbonReader = go.GetComponent<LogicRibbonReader>();
            if (ribbonReader != null)
            {
                ribbonReader.selectedBit = packet.Value.Int;
                if (packet.OptionalValues.TryGetValue("currentValue", out var val))
                    ribbonReader.currentValue = val.Int;
                RibbonReaderUpdateCircuitMethod?.Invoke(ribbonReader, null);
                RibbonReaderUpdateVisualsMethod?.Invoke(ribbonReader, null);
            }

            // LogicRibbonWriter
            var ribbonWriter = go.GetComponent<LogicRibbonWriter>();
            if (ribbonWriter != null)
            {
                ribbonWriter.selectedBit = packet.Value.Int;
                if (packet.OptionalValues.TryGetValue("currentValue", out var val))
                    ribbonWriter.currentValue = val.Int;
                RibbonWriterUpdateCircuitMethod?.Invoke(ribbonWriter, null);
                RibbonWriterUpdateVisualsMethod?.Invoke(ribbonWriter, null);
            }

            // Automatable
            var automatable = go.GetComponent<Automatable>();
            if (automatable != null)
            {
                bool targetOn = packet.Value.Int != 0 || (packet.Value.Type == Variant.TypeCode.Float && packet.Value.Float > 0.5f);
                if (automatable.GetAutomationOnly() != targetOn)
                    automatable.SetAutomationOnly(targetOn);
            }

            // LogicBroadcastReceiver
            var receiver = go.GetComponent<LogicBroadcastReceiver>();
            if (receiver != null && packet.OptionalValues.TryGetValue("rxSignal", out var rxSig))
            {
                go.GetComponent<LogicPorts>()?.SendSignal(receiver.PORT_ID, rxSig.Int);
            }

            // LogicWattageSensor wattage readout
            if (packet.OptionalValues.TryGetValue("wattage", out var wattageVal) && LogicWattageCurrentField != null)
            {
                var wattSensor = go.GetComponent<LogicWattageSensor>();
                if (wattSensor != null)
                    LogicWattageCurrentField.SetValue(wattSensor, wattageVal.Float);
            }

            // CometDetector / ClusterCometDetector signal
            if (packet.OptionalValues.TryGetValue("cometSig", out var cometSig))
            {
                bool detected = cometSig.Int != 0;
                go.GetComponent<LogicPorts>()?.SendSignal(LogicSwitch.PORT_ID, detected ? 1 : 0);
                var clusterDet = go.GetSMI<ClusterCometDetector.Instance>();
                if (clusterDet != null && clusterDet.sm != null)
                    clusterDet.sm.lastIsTargetDetected.Set(detected, clusterDet, false);
                var baseDet = go.GetSMI<CometDetector.Instance>();
                if (baseDet != null && baseDet.sm != null)
                    baseDet.sm.lastIsTargetDetected.Set(detected, baseDet, false);
            }
        }
    }
}
