using LiteNetLib;
using LiteNetLib.Utils;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.States;
using Shared;
using Shared.Networking;
using Shared.Profiling;
using Shared.Time;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using UnityEngine;
using static ONI_Together.Menus.NetworkIndicatorsScreen;

namespace ONI_Together.Networking.Transport.Lan
{
    public class LiteNetLibClient : TransportClient
    {
        private static NetManager _client;
        private static EventBasedNetListener _listener;
        private static NetPeer _serverPeer;

        /// <summary>
        /// Set once OnConnectedToServer has run for the current connection attempt.
        ///
        /// The mod only learns it is connected from LiteNetLib's PeerConnectedEvent, which
        /// is delivered by PollEvents. Twice in one evening the host accepted a client's
        /// reconnect after a world load within half a second - "Remote client connected" in
        /// the host log - and the client's event arrived 3.5 seconds later in one case and
        /// never in the other, although Unity was updating and PollEvents was being called.
        /// The peer's own ConnectionState said Connected the whole time. This flag lets
        /// WaitForConnectionSuccess tell that apart from a connection that is still pending.
        /// </summary>
        private static bool _connectedEventDelivered;
        private static int _connectGeneration;

        // LAN Discovery
        private static NetManager _discoveryClient;
        private static EventBasedNetListener _discoveryListener;
        public static readonly Dictionary<string, LanDiscoveredHost> DiscoveredHosts = new Dictionary<string, LanDiscoveredHost>();
        public static event System.Action OnDiscoveredHostsChanged;

        public static NetManager Client => _client;
        public static NetPeer ServerPeer => _serverPeer;
        public static ulong CLIENT_ID { get; private set; }
        /// <summary>Exact remote host/IP that won endpoint selection and completed UDP connect.</summary>
        public static string ConnectedRemoteHost { get; private set; }
        /// <summary>Exact remote UDP port connected to (used for NAT-safe TCP save transfer on port + 1).</summary>
        public static int ConnectedUdpPort { get; private set; }
        /// <summary>P1-11: Original configured endpoint list (e.g. LAN;Tailscale;PublicIP) preserved across reconnects.</summary>
        public string ConfiguredEndpointSpec { get; private set; }
        /// <summary>P1-11: Default port associated with <see cref="ConfiguredEndpointSpec"/>.</summary>
        public int ConfiguredDefaultPort { get; private set; }

        public int CurrentRttMs { get; private set; }

        public override ulong LocalPlayerId => CLIENT_ID;
        public override ulong HostPlayerId => 1UL;
        public override bool IsConnected => _serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected;
        public static int MaxServerCapacity { get; internal set; } = 16;
        public override bool IsLoadingReconnect { get; set; }

        private static readonly ConcurrentQueue<(byte[] data, bool reliable)> _incomingPackets = new ConcurrentQueue<(byte[], bool)>();

        // Network health
        private const int JITTER_SAMPLE_COUNT = 20;
        private readonly Queue<int> _pingSamples = new Queue<int>();

        // Bandwidth tracking
        private long _lastBytesIn, _lastBytesOut;
        private long _lastPacketsIn, _lastPacketsOut;
        private float _clientInBw, _clientOutBw;
        private int _clientInPps, _clientOutPps;
        private double _lastBwPollTime;

        public override float IncomingBandwidth => _clientInBw;
        public override float OutgoingBandwidth => _clientOutBw;
        public override int IncomingPps => _clientInPps;
        public override int OutgoingPps => _clientOutPps;

        public static void ResetLocalId()
        {
            CLIENT_ID = 0;
        }

        public static void StartLanDiscovery(int targetPort = 8080)
        {
            if (_discoveryClient == null)
            {
                _discoveryListener = new EventBasedNetListener();
                _discoveryListener.NetworkReceiveUnconnectedEvent += OnDiscoveryResponseReceived;
                _discoveryClient = new NetManager(_discoveryListener)
                {
                    UnsyncedEvents = false,
                    BroadcastReceiveEnabled = true
                };
                _discoveryClient.Start();
            }

            var writer = new NetDataWriter();
            writer.Put("ONI_DISCOVERY_REQ");
            _discoveryClient.SendBroadcast(writer, targetPort);
            if (targetPort != 7777)
            {
                _discoveryClient.SendBroadcast(writer, 7777);
            }
        }

        public static void PollDiscovery()
        {
            if (_discoveryClient != null && _discoveryClient.IsRunning)
            {
                _discoveryClient.PollEvents();
            }
        }

        public static void StopLanDiscovery()
        {
            if (_discoveryClient != null)
            {
                _discoveryClient.Stop();
                _discoveryClient = null;
                _discoveryListener = null;
            }
        }

        private static void OnDiscoveryResponseReceived(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            try
            {
                string resp = reader.GetString();
                if (resp == "ONI_DISCOVERY_RESP")
                {
                    var host = new LanDiscoveredHost
                    {
                        EndPoint = remoteEndPoint,
                        HostName = reader.GetString(),
                        WorldName = reader.GetString(),
                        Cycle = reader.GetInt(),
                        PlayerCount = reader.GetInt(),
                        MaxPlayers = reader.GetInt(),
                        Port = reader.GetInt(),
                        LastSeenTime = MonotonicClock.Seconds
                    };

                    string key = remoteEndPoint.Address.ToString() + ":" + host.Port;
                    DiscoveredHosts[key] = host;
                    OnDiscoveredHostsChanged?.Invoke();
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning("[LiteNetLibClient] Error parsing discovery response: " + ex.Message);
            }
        }

        public override void Prepare()
        {
            using var _ = Profiler.Scope();
        }

        public override void ConnectToHost(string ip, int port)
        {
            using var _ = Profiler.Scope();

            StopLanDiscovery();

            if (_client != null && _client.IsRunning)
            {
                if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
                    return;
                Disconnect();
            }

            int gen = ++_connectGeneration;
            ConfiguredEndpointSpec = ip;
            ConfiguredDefaultPort = port;
            MultiplayerSession.ServerIp = ip;
            MultiplayerSession.ServerPort = port;
            var endpoints = EndpointListParser.Parse(ip, port);
            if (endpoints.Count == 0)
            {
                DebugConsole.LogError($"[LiteNetLibClient] No valid server endpoint found in '{ip}:{port}'.");
                if (GameClient.IsWaitingForHostReload)
                {
                    OnClientDisconnected?.Invoke();
                }
                else
                {
                    OnReturnToMenu?.Invoke(
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_FAILED,
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_FAILED_DESC
                    );
                }
                return;
            }
            if (endpoints.Count > 1)
            {
                DebugConsole.Log($"[LiteNetLibClient] Racing {endpoints.Count} candidate endpoints for lowest RTT...");
                CoroutineRunner.RunOne(RaceAndConnectEndpoints(endpoints, gen));
                return;
            }

            ConnectSingleEndpoint(endpoints[0].Host, endpoints[0].Port, gen);
        }

        private void ConnectSingleEndpoint(string ip, int port, int generation)
        {
            if (generation != _connectGeneration)
                return;

            ConnectedRemoteHost = ip;
            ConnectedUdpPort = port;
            if (string.IsNullOrWhiteSpace(ConfiguredEndpointSpec))
            {
                MultiplayerSession.ServerIp = ip;
                MultiplayerSession.ServerPort = port;
            }

            _listener = new EventBasedNetListener();
            _listener.PeerConnectedEvent += OnConnectedToServer;
            _listener.PeerDisconnectedEvent += OnDisconnectedFromServer;
            _listener.NetworkReceiveEvent += OnNetworkReceive;
            _listener.NetworkErrorEvent += OnNetworkError;

            // UnsyncedEvents = false ensures ALL events execute on Main Thread in PollEvents()
            _client = new NetManager(_listener)
            {
                AutoRecycle = true,
                DisconnectTimeout = Configuration.Instance.Client.TimeoutSeconds * 1000,
                UnsyncedEvents = false,
                ChannelsCount = 4,
                UpdateTime = 4,
                PingInterval = 1000,
                EnableStatistics = true
            };

            _client.Start();
            DebugConsole.Log("[LiteNetLibClient] Connecting to " + ip + ":" + port + "...");

            var writer = new NetDataWriter();
            writer.Put("ONI_TOGETHER");
            _connectedEventDelivered = false;
            try
            {
                _serverPeer = _client.Connect(ip, port, writer);
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[LiteNetLibClient] Failed to initiate connect to {ip}:{port}: {ex.Message}");
                _serverPeer = null;
            }

            if (_serverPeer == null)
            {
                Disconnect();
                if (!GameClient.IsWaitingForHostReload)
                {
                    OnReturnToMenu?.Invoke(
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_FAILED,
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_FAILED_DESC
                    );
                }
                return;
            }

            int timeout = GameClient.IsWaitingForHostReload ? 2 : Configuration.Instance.Client.TimeoutSeconds;
            CoroutineRunner.RunOne(WaitForConnectionSuccess(timeout, generation));
        }

        private static Task<IPEndPoint> ResolveEndpointAsync(ParsedEndpoint ep)
        {
            if (IPAddress.TryParse(ep.Host, out var literal))
                return Task.FromResult(new IPEndPoint(literal, ep.Port));

            return Task.Run(async () =>
            {
                try
                {
                    var addresses = await Dns.GetHostAddressesAsync(ep.Host).ConfigureAwait(false);
                    if (addresses != null && addresses.Length > 0)
                    {
                        for (int i = 0; i < addresses.Length; i++)
                        {
                            if (addresses[i].AddressFamily == AddressFamily.InterNetwork)
                                return new IPEndPoint(addresses[i], ep.Port);
                        }
                        return new IPEndPoint(addresses[0], ep.Port);
                    }
                }
                catch { }
                return (IPEndPoint)null;
            });
        }

        private IEnumerator RaceAndConnectEndpoints(IReadOnlyList<ParsedEndpoint> endpoints, int generation)
        {
            const double ProbeMaxSeconds = 1.2;
            const double LanEarlyExitSeconds = 0.12;
            const double LanFastRttMs = 15.0;
            const double RetryProbeAtSeconds = 0.25;

            int count = endpoints.Count;
            var resolveTasks = new Task<IPEndPoint>[count];
            var resolved = new IPEndPoint[count];
            var resolveChecked = new bool[count];
            var sentProbes = new int[count];
            var replied = new bool[count];
            var bestRttMs = new double[count];
            int unresolvableCount = 0;
            for (int i = 0; i < count; i++)
            {
                bestRttMs[i] = double.PositiveInfinity;
                resolveTasks[i] = ResolveEndpointAsync(endpoints[i]);
            }

            var probeListener = new EventBasedNetListener();
            int repliedCount = 0;
            double lowestRttMs = double.PositiveInfinity;
            int winnerIdx = -1;
            double ticksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;

            probeListener.NetworkReceiveUnconnectedEvent += (remoteEp, reader, msgType) =>
            {
                try
                {
                    string tag = reader.GetString();
                    if (tag != "ONI_PING_RESP")
                        return;
                    int magic = reader.GetInt();
                    int idx = reader.GetInt();
                    long sentTicks = reader.GetLong();
                    if (magic != generation || idx < 0 || idx >= count)
                        return;
                    double rttMs = Math.Max(0.1, (System.Diagnostics.Stopwatch.GetTimestamp() - sentTicks) * ticksToMs);
                    if (!replied[idx])
                    {
                        replied[idx] = true;
                        repliedCount++;
                    }
                    if (rttMs < bestRttMs[idx])
                        bestRttMs[idx] = rttMs;
                    if (rttMs < lowestRttMs)
                    {
                        lowestRttMs = rttMs;
                        winnerIdx = idx;
                    }
                }
                catch { }
            };

            NetManager probeManager = null;
            try
            {
                probeManager = new NetManager(probeListener)
                {
                    AutoRecycle = true,
                    UnsyncedEvents = false,
                    UnconnectedMessagesEnabled = true,
                    UpdateTime = 4,
                };
                probeManager.Start();

                double startTime = MonotonicClock.Seconds;
                var writer = new NetDataWriter();
                while (generation == _connectGeneration)
                {
                    double elapsed = MonotonicClock.Seconds - startTime;
                    long nowTicks = System.Diagnostics.Stopwatch.GetTimestamp();

                    for (int i = 0; i < count; i++)
                    {
                        if (!resolveChecked[i] && resolveTasks[i].IsCompleted)
                        {
                            resolveChecked[i] = true;
                            if (!resolveTasks[i].IsFaulted)
                                resolved[i] = resolveTasks[i].Result;
                            if (resolved[i] == null)
                                unresolvableCount++;
                        }

                        if (resolved[i] != null && !replied[i])
                        {
                            bool shouldSend = sentProbes[i] == 0 || (sentProbes[i] == 1 && elapsed >= RetryProbeAtSeconds);
                            if (shouldSend)
                            {
                                sentProbes[i]++;
                                writer.Reset();
                                writer.Put("ONI_PING_REQ");
                                writer.Put(generation);
                                writer.Put(i);
                                writer.Put(nowTicks);
                                try { probeManager.SendUnconnectedMessage(writer, resolved[i]); }
                                catch { }
                            }
                        }
                    }

                    probeManager.PollEvents();

                    if (repliedCount + unresolvableCount >= count)
                        break;
                    if (winnerIdx >= 0 && lowestRttMs <= LanFastRttMs && elapsed >= LanEarlyExitSeconds)
                        break;
                    if (elapsed >= ProbeMaxSeconds)
                        break;

                    yield return null;
                }
            }
            finally
            {
                try { probeManager?.Stop(); } catch { }
            }

            if (generation != _connectGeneration)
                yield break;

            if (winnerIdx >= 0)
            {
                var winner = endpoints[winnerIdx];
                DebugConsole.Log($"[LiteNetLibClient] Selected lowest-RTT endpoint {winner.Host}:{winner.Port} ({lowestRttMs:F1} ms) from {count} candidates.");
                ConnectSingleEndpoint(winner.Host, winner.Port, generation);
                yield break;
            }

            // Fallback when UDP unconnected probes are blocked (e.g. strict firewall):
            // attempt direct staggered connection across candidates until one succeeds.
            int perAttemptTimeout = Math.Max(3, Math.Min(6, Configuration.Instance.Client.TimeoutSeconds / count));
            for (int i = 0; i < count; i++)
            {
                if (generation != _connectGeneration)
                    yield break;

                var ep = endpoints[i];
                bool isLast = i == count - 1;
                DebugConsole.Log($"[LiteNetLibClient] Probe received no reply; trying candidate {i + 1}/{count}: {ep.Host}:{ep.Port}");

                // Tear down any previous timed-out candidate socket cleanly before next attempt (including the last).
                if (_client != null)
                {
                    try { _serverPeer?.Disconnect(); } catch { }
                    try { _client.Stop(); } catch { }
                    _serverPeer = null;
                    _client = null;
                    _connectedEventDelivered = false;
                }

                if (isLast)
                {
                    ConnectSingleEndpoint(ep.Host, ep.Port, generation);
                    yield break;
                }

                ConnectedRemoteHost = ep.Host;
                ConnectedUdpPort = ep.Port;

                _listener = new EventBasedNetListener();
                bool attemptFailed = false;
                _listener.PeerConnectedEvent += peer =>
                {
                    if (generation != _connectGeneration)
                        return;
                    OnConnectedToServer(peer);
                };
                _listener.PeerDisconnectedEvent += (peer, info) =>
                {
                    if (!_connectedEventDelivered)
                    {
                        attemptFailed = true;
                        return;
                    }
                    OnDisconnectedFromServer(peer, info);
                };
                _listener.NetworkReceiveEvent += OnNetworkReceive;
                _listener.NetworkErrorEvent += OnNetworkError;

                _client = new NetManager(_listener)
                {
                    AutoRecycle = true,
                    DisconnectTimeout = Configuration.Instance.Client.TimeoutSeconds * 1000,
                    UnsyncedEvents = false,
                    ChannelsCount = 4,
                    UpdateTime = 4,
                    PingInterval = 1000,
                    EnableStatistics = true
                };
                _client.Start();
                var reqWriter = new NetDataWriter();
                reqWriter.Put("ONI_TOGETHER");
                _connectedEventDelivered = false;
                if (!resolveChecked[i] && resolveTasks[i].IsCompleted && !resolveTasks[i].IsFaulted)
                {
                    resolveChecked[i] = true;
                    resolved[i] = resolveTasks[i].Result;
                }
                try
                {
                    _serverPeer = resolved[i] != null
                        ? _client.Connect(resolved[i], reqWriter)
                        : _client.Connect(ep.Host, ep.Port, reqWriter);
                }
                catch (Exception ex)
                {
                    DebugConsole.LogWarning($"[LiteNetLibClient] Candidate {ep.Host}:{ep.Port} connect threw: {ex.Message}");
                    _serverPeer = null;
                }
                if (_serverPeer == null)
                    continue;

                double attemptStart = MonotonicClock.Seconds;
                while (generation == _connectGeneration && !attemptFailed && MonotonicClock.Seconds - attemptStart < perAttemptTimeout)
                {
                    if (_connectedEventDelivered)
                        yield break;
                    if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
                    {
                        OnConnectedToServer(_serverPeer);
                        yield break;
                    }
                    yield return null;
                }
            }
        }

        private IEnumerator WaitForConnectionSuccess(int timeoutSeconds, int generation)
        {
            float elapsed = 0f;
            float connectedWithoutEventSince = -1f;

            while (elapsed < timeoutSeconds)
            {
                if (generation != _connectGeneration || _connectedEventDelivered)
                    yield break;

                if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
                {
                    // The transport is connected; only the event has not reached the mod. Give
                    // PollEvents one more tick in case it is merely queued, then stop waiting for
                    // it - the handler is the same one the event would have run.
                    if (connectedWithoutEventSince < 0f)
                        connectedWithoutEventSince = elapsed;
                    else if (elapsed - connectedWithoutEventSince >= 1f)
                    {
                        DebugConsole.LogWarning($"[LiteNetLibClient] Peer has been Connected for {elapsed - connectedWithoutEventSince:0.0}s ({elapsed:0.0}s since connect) but PeerConnectedEvent never arrived - completing the connection from the poll loop.");
                        OnConnectedToServer(_serverPeer);
                        yield break;
                    }
                }

                yield return new WaitForSecondsRealtime(0.5f);
                elapsed += 0.5f;
            }

            if (generation != _connectGeneration)
                yield break;

            if (_serverPeer == null || _serverPeer.ConnectionState != ConnectionState.Connected)
            {
                if (GameClient.IsWaitingForHostReload)
                {
                    DebugConsole.Log("[LiteNetLibClient] Host still reloading; will retry connection.");
                    Disconnect();
                    OnClientDisconnected?.Invoke();
                    yield break;
                }
                DebugConsole.LogError("[LiteNetLibClient] Connection timed out.");
                Disconnect();
                OnReturnToMenu?.Invoke(
                    STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_FAILED,
                    STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_FAILED_DESC
                );
            }
        }

        private void OnConnectedToServer(NetPeer peer)
        {
            using var _ = Profiler.Scope();

            // Reached either from PeerConnectedEvent or from WaitForConnectionSuccess when
            // the event failed to arrive; whichever comes second must not run this twice.
            if (_connectedEventDelivered)
                return;
            _connectedEventDelivered = true;

            _serverPeer = peer;
            CLIENT_ID = (ulong)peer.RemoteId + 2;
            if (string.IsNullOrWhiteSpace(ConnectedRemoteHost) && peer.Address != null)
            {
                var addr = peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address;
                ConnectedRemoteHost = addr.ToString();
            }
            if (ConnectedUdpPort <= 0 && peer.Port > 0)
                ConnectedUdpPort = peer.Port;
            int initialRtt = peer.RoundTripTime > 0 ? peer.RoundTripTime : peer.Ping * 2;
            CurrentRttMs = initialRtt > 0 ? initialRtt : 0;
            NetworkConfig.CurrentRttMs = CurrentRttMs;

            OnClientConnected?.Invoke();
            MultiplayerSession.SetHost(1);
            MultiplayerSession.InActiveSession = true;
            PacketHandler.readyToProcess = true;

            var host = new MultiplayerPlayer(1) { Connection = peer };
            MultiplayerSession.ConnectedPlayers[1] = host;
            MultiplayerSession.KnownPlayerNames[CLIENT_ID] = Utils.GetLocalPlayerName();

            DebugConsole.Log("[LiteNetLibClient] Connected to host! Assigned Client ID: " + CLIENT_ID);
            Game.Instance?.Trigger(MP_HASHES.OnConnected);
            OnRequestStateOrReturn?.Invoke();
        }

        private void OnDisconnectedFromServer(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            using var _ = Profiler.Scope();

            _serverPeer = null;
            CurrentRttMs = 0;
            NetworkConfig.CurrentRttMs = 0;
            MultiplayerSession.InActiveSession = false;

            OnClientDisconnected?.Invoke();
            MultiplayerSession.ConnectedPlayers.Clear();

            if (GameClient.IsWaitingForHostReload)
            {
                DebugConsole.Log($"[LiteNetLibClient] Disconnected while waiting for host reload ({disconnectInfo.Reason}).");
                return;
            }

            var (reason, message) = GetDisconnectInfo(disconnectInfo);
            DebugConsole.Log($"[LiteNetLibClient] Disconnected from server. Reason: {disconnectInfo.Reason} ({reason})");
            OnReturnToMenu?.Invoke(reason, message);
        }

        private (string reason, string message) GetDisconnectInfo(DisconnectInfo info)
        {
            switch (info.Reason)
            {
                case DisconnectReason.Timeout:
                    return (
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_TIMED_OUT,
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_TIMED_OUT_DESC
                    );

                case DisconnectReason.RemoteConnectionClose:
                case DisconnectReason.DisconnectPeerCalled:
                    return (
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.HOST_DISCONNECTED,
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.HOST_DISCONNECTED_DESC
                    );

                case DisconnectReason.ConnectionRejected:
                    return (
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_REJECTED,
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_REJECTED_DESC
                    );

                case DisconnectReason.ConnectionFailed:
                case DisconnectReason.HostUnreachable:
                case DisconnectReason.NetworkUnreachable:
                case DisconnectReason.UnknownHost:
                    return (
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_FAILED,
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.CONNECTION_FAILED_DESC
                    );

                default:
                    return (
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.UNKNOWN,
                        STRINGS.UI.MP_OVERLAY.CLIENT.LITENETLIB.UNKNOWN_DESC
                    );
            }
        }

        private void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            byte[] rawData = reader.GetRemainingBytes();
            _incomingPackets.Enqueue((rawData, deliveryMethod != DeliveryMethod.Unreliable && deliveryMethod != DeliveryMethod.Sequenced));
        }

        private void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            DebugConsole.LogWarning("[LiteNetLibClient] Network error: " + socketError);
        }

        public override void Disconnect()
        {
            using var _ = Profiler.Scope();

            _connectGeneration++;
            _serverPeer?.Disconnect();
            _client?.Stop();
            _serverPeer = null;
            _connectedEventDelivered = false;
            _client = null;
            ConnectedRemoteHost = null;
            ConnectedUdpPort = 0;
            CurrentRttMs = 0;
            NetworkConfig.CurrentRttMs = 0;
            MultiplayerSession.InActiveSession = false;

            while (_incomingPackets.TryDequeue(out var _)) { }
            OnClientDisconnected?.Invoke();
        }

        public override void ReconnectToSession()
        {
            EndpointListParser.ResolveReconnectTarget(
                ConfiguredEndpointSpec,
                ConfiguredDefaultPort,
                MultiplayerSession.ServerIp,
                MultiplayerSession.ServerPort,
                out string spec,
                out int port);
            if (!string.IsNullOrEmpty(spec) && port > 0)
            {
                ConnectToHost(spec, port);
            }
        }

        public override void Update()
        {
            using var _ = Profiler.Scope();

            PollDiscovery();

            if (_client == null)
                return;

            _client.PollEvents();
            if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
            {
                int rtt = _serverPeer.RoundTripTime > 0 ? _serverPeer.RoundTripTime : _serverPeer.Ping * 2;
                CurrentRttMs = rtt > 0 ? rtt : 0;
                NetworkConfig.CurrentRttMs = CurrentRttMs;
            }
            else
            {
                CurrentRttMs = 0;
                NetworkConfig.CurrentRttMs = 0;
            }
            // OnMessageRecieved() is invoked by GameClient.Poll() immediately after TransportClient.Update().
            UpdateMetrics();
        }

        private const int MaxMessagesPerFrame = 512;
        private const double MaxDrainMsPerFrame = 6.0;

        public override void OnMessageRecieved()
        {
            using var _ = Profiler.Scope();

            int processed = 0;
            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            double maxTicks = MaxDrainMsPerFrame * System.Diagnostics.Stopwatch.Frequency / 1000.0;
            int backlog = _incomingPackets.Count;
            try
            {
                DrainIncoming(ref processed, startTicks, maxTicks);
            }
            finally
            {
                NetPerf.RecordRxDrain(backlog, processed, processed >= MaxMessagesPerFrame && !_incomingPackets.IsEmpty);
            }
        }

        private void DrainIncoming(ref int processed, long startTicks, double maxTicks)
        {
            while (processed < MaxMessagesPerFrame && _incomingPackets.TryDequeue(out var received))
            {
                processed++;
                try
                {
                    NetStats.SetReceiveContext(MultiplayerSession.HostUserID, received.reliable);
                    PacketHandler.HandleIncoming(received.data);
                }
                catch (Exception ex)
                {
                    DebugConsole.LogError("[LiteNetLibClient] Exception while handling packet from host: " + ex);
                }
                finally
                {
                    NetStats.ClearReceiveContext();
                }
                if (processed >= 16 && (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) >= maxTicks)
                    break;
            }
        }

        public override int GetPing()
        {
            if (_serverPeer == null) return -1;
            return _serverPeer.RoundTripTime > 0 ? _serverPeer.RoundTripTime : _serverPeer.Ping * 2; // RTT
        }

        public override NetworkIndicatorsScreen.NetworkState GetJitterState()
        {
            int currentPing = GetPing();
            if (currentPing < 0) return NetworkState.BAD;

            _pingSamples.Enqueue(currentPing);
            if (_pingSamples.Count > JITTER_SAMPLE_COUNT)
                _pingSamples.Dequeue();

            if (_pingSamples.Count < 5) return NetworkState.GOOD;

            int min = int.MaxValue, max = int.MinValue;
            foreach (var p in _pingSamples)
            {
                if (p < min) min = p;
                if (p > max) max = p;
            }

            int jitter = max - min;
            if (jitter > 80) return NetworkState.BAD;
            if (jitter > 40) return NetworkState.DEGRADED;
            return NetworkState.GOOD;
        }

        public override NetworkIndicatorsScreen.NetworkState GetLatencyState()
        {
            int ping = GetPing();
            if (ping < 0) return NetworkState.BAD;
            if (ping > NetworkConfig.PingRanges.BAD) return NetworkState.BAD;
            if (ping > NetworkConfig.PingRanges.DEGRADED) return NetworkState.DEGRADED;
            return NetworkState.GOOD;
        }

        public override NetworkIndicatorsScreen.NetworkState GetPacketlossState()
        {
            if (_client == null || _serverPeer == null) return NetworkState.BAD;
            return NetworkState.GOOD;
        }

        public override NetworkIndicatorsScreen.NetworkState GetServerPerformanceState()
        {
            return NetworkState.GOOD;
        }

        private void UpdateMetrics()
        {
            if (_client == null)
                return;

            double now = MonotonicClock.Seconds;
            if (_lastBwPollTime <= 0.0)
            {
                _lastBwPollTime = now;
                _lastBytesIn = _client.Statistics.BytesReceived;
                _lastBytesOut = _client.Statistics.BytesSent;
                _lastPacketsIn = _client.Statistics.PacketsReceived;
                _lastPacketsOut = _client.Statistics.PacketsSent;
                return;
            }

            double dt = now - _lastBwPollTime;
            if (dt < 1.0)
                return;

            long totalBytesIn = _client.Statistics.BytesReceived;
            long totalBytesOut = _client.Statistics.BytesSent;
            long totalPacketsIn = _client.Statistics.PacketsReceived;
            long totalPacketsOut = _client.Statistics.PacketsSent;

            _clientInBw = (float)((totalBytesIn - _lastBytesIn) / dt);
            _clientOutBw = (float)((totalBytesOut - _lastBytesOut) / dt);
            _clientInPps = (int)((totalPacketsIn - _lastPacketsIn) / dt);
            _clientOutPps = (int)((totalPacketsOut - _lastPacketsOut) / dt);

            _lastBytesIn = totalBytesIn;
            _lastBytesOut = totalBytesOut;
            _lastPacketsIn = totalPacketsIn;
            _lastPacketsOut = totalPacketsOut;
            _lastBwPollTime = now;
        }
    }
}
