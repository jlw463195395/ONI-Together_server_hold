using LiteNetLib;
using LiteNetLib.Utils;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Misc.World;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.States;
using ONI_Together.Networking.Transfer;
using ONI_Together.ServerMode;
using ONI_Together.UI;
using Shared;
using Shared.Profiling;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using UnityEngine;

namespace ONI_Together.Networking.Transport.Lan
{
    public class LiteNetLibServer : TransportServer
    {
        private static NetManager _server;
        private static EventBasedNetListener _listener;

        private TcpFileTransferServer _tcpTransfer;
        private readonly Dictionary<ulong, NetPeer> _peersByClientId = new Dictionary<ulong, NetPeer>();
        private readonly Dictionary<int, ulong> _clientIdByPeerId = new Dictionary<int, ulong>();
        private readonly ConcurrentQueue<(ulong clientId, NetPeer peer, byte[] data, bool reliable)> _incomingPackets = new ConcurrentQueue<(ulong, NetPeer, byte[], bool)>();
        private readonly ConcurrentQueue<ServerNetEvent> _serverEvents = new ConcurrentQueue<ServerNetEvent>();
        private readonly DiagnosticLogRateLimiter<(string Ip, string Reason)> _rejectLogLimiter = new DiagnosticLogRateLimiter<(string, string)>(128);
        private readonly DiagnosticLogRateLimiter<(string Ip, SocketError Error)> _netErrorLogLimiter = new DiagnosticLogRateLimiter<(string, SocketError)>(128);
        private int _cachedMaxRemotePeers = 16;

        private enum ServerNetEventKind : byte
        {
            PeerConnected,
            PeerDisconnected,
            DataReceived,
            DiscoveryRequest,
            NetworkError,
            ConnectionRejected,
        }

        private struct ServerNetEvent
        {
            public ServerNetEventKind Kind;
            public NetPeer Peer;
            public int PeerId;
            public byte[] Data;
            public bool Reliable;
            public DisconnectInfo DisconnectInfo;
            public IPEndPoint EndPoint;
            public SocketError SocketError;
            public string RejectReason;
            public int SuppressedCount;
            public string PeerEndpointText;
            public int PeerRttMs;
            public double PeerLossPct;
            public bool HasPeerMetrics;
        }

        public static NetManager ServerInstance => _server;
        public static ulong CLIENT_ID { get; private set; } = 1;

        /// <summary>
        /// MaxLobbySize is the total player count, including the host.
        /// </summary>
        private static int GetMaxPlayerCapacity()
        {
            return Math.Max(NetworkConfig.LOBBY_SIZE_MIN, Configuration.Instance.Host.MaxLobbySize);
        }

        public bool IsRunning => _server != null && _server.IsRunning;
        public int ConnectedClientCount => _server != null ? _server.ConnectedPeersCount : 0;
        public TcpFileTransferServer TcpTransfer => _tcpTransfer;

        public override ulong LocalPlayerId => CLIENT_ID;

        public override IReadOnlyList<ulong> GetConnectedPlayerIds() => ClientList;

        private static double LoadingClientTimeoutSeconds => DedicatedServerConfig.Current.LoadingClientTimeoutSeconds;

        private struct LoadingClientEntry
        {
            public ulong ClientId;
            public string PlayerName;
            public double MarkedAt;
        }

        private readonly List<LoadingClientEntry> _loadingClients = new List<LoadingClientEntry>();

        public override void MarkClientLoading(ulong clientId, string playerName)
        {
            string resolvedName = !string.IsNullOrEmpty(playerName)
                ? playerName
                : (MultiplayerSession.ConnectedPlayers.TryGetValue(clientId, out var p) ? p.PlayerName : $"Player {clientId}");

            double now = MonotonicClock.Seconds;
            for (int i = 0; i < _loadingClients.Count; i++)
            {
                if (_loadingClients[i].ClientId == clientId ||
                    (!string.IsNullOrEmpty(resolvedName) && _loadingClients[i].PlayerName == resolvedName))
                {
                    _loadingClients[i] = new LoadingClientEntry
                    {
                        ClientId = clientId,
                        PlayerName = resolvedName,
                        MarkedAt = now
                    };
                    return;
                }
            }

            _loadingClients.Add(new LoadingClientEntry
            {
                ClientId = clientId,
                PlayerName = resolvedName,
                MarkedAt = now
            });
        }

        public override bool ConsumeReconnectFromLoad(ulong clientId, string playerName)
        {
            for (int i = 0; i < _loadingClients.Count; i++)
            {
                if (_loadingClients[i].ClientId == clientId ||
                    (!string.IsNullOrEmpty(playerName) && _loadingClients[i].PlayerName == playerName))
                {
                    _loadingClients.RemoveAt(i);
                    return true;
                }
            }

            // Fallback for clients using the default "Player <id>" LAN name: on reconnect
            // the peer gets a new ID (e.g. 2 -> 3) so neither ID nor name matches.
            // Consume the oldest pending entry whose previous client ID is no longer connected.
            for (int i = 0; i < _loadingClients.Count; i++)
            {
                if (!MultiplayerSession.ConnectedPlayers.ContainsKey(_loadingClients[i].ClientId))
                {
                    _loadingClients.RemoveAt(i);
                    return true;
                }
            }

            return false;
        }

        public override bool HasPendingLoadingClients()
        {
            PruneExpiredLoadingClients(MonotonicClock.Seconds, notifyReadyManager: false);
            return _loadingClients.Count > 0;
        }

        public override List<string> GetPendingLoadingClientNames()
        {
            PruneExpiredLoadingClients(MonotonicClock.Seconds, notifyReadyManager: false);
            var names = new List<string>(_loadingClients.Count);
            foreach (var entry in _loadingClients)
            {
                if (!MultiplayerSession.ConnectedPlayers.ContainsKey(entry.ClientId))
                {
                    names.Add(entry.PlayerName);
                }
            }
            return names;
        }

        private void PruneExpiredLoadingClients(double now, bool notifyReadyManager)
        {
            bool removedAny = false;
            double timeoutSeconds = LoadingClientTimeoutSeconds;
            for (int i = _loadingClients.Count - 1; i >= 0; i--)
            {
                if (now - _loadingClients[i].MarkedAt > timeoutSeconds)
                {
                    var expired = _loadingClients[i];
                    DebugConsole.LogWarning($"[LiteNetLibServer] Timed out waiting for loading client '{expired.PlayerName}' to reconnect ({timeoutSeconds:F0}s).");
                    JoinReplayManager.MarkFallbackRequired(expired.ClientId, null, expired.PlayerName, "loading-timeout");
                    _loadingClients.RemoveAt(i);
                    removedAny = true;
                }
            }

            if (removedAny && notifyReadyManager)
            {
                ReadyManager.RefreshReadyState();
            }
        }

        public List<ulong> ClientList { get; internal set; } = new List<ulong>();

        // Bandwidth and PPS tracking
        private long _srvLastBytesIn, _srvLastBytesOut;
        private long _srvLastMsgIn, _srvLastMsgOut;
        private float _srvInBw, _srvOutBw;
        private int _srvInPps, _srvOutPps;
        private double _srvLastBwPollTime;

        public override float IncomingBandwidth => _srvInBw;
        public override float OutgoingBandwidth => _srvOutBw;
        public override int IncomingPps => _srvInPps;
        public override int OutgoingPps => _srvOutPps;

        public override bool TryGetPeerMetrics(ulong clientId, out int rttMs, out int reliableQueueDepth)
        {
            if (_peersByClientId.TryGetValue(clientId, out var peer) && peer != null && peer.ConnectionState == ConnectionState.Connected)
            {
                int rtt = peer.RoundTripTime > 0 ? peer.RoundTripTime : peer.Ping * 2;
                rttMs = rtt > 0 ? rtt : 0;
                reliableQueueDepth = peer.GetPacketsCountInReliableQueue(0, true)
                    + peer.GetPacketsCountInReliableQueue(1, true);
                return true;
            }
            rttMs = 0;
            reliableQueueDepth = 0;
            return false;
        }

        public override bool TryGetChannelQueueDepth(ulong clientId, byte channel, out int depth)
        {
            if (channel < 4 && _peersByClientId.TryGetValue(clientId, out var peer) && peer != null && peer.ConnectionState == ConnectionState.Connected)
            {
                depth = peer.GetPacketsCountInReliableQueue(channel, true);
                return true;
            }
            depth = 0;
            return false;
        }

        public override void Prepare()
        {
            using var _ = Profiler.Scope();
        }

        public override void Start()
        {
            using var _ = Profiler.Scope();

            if (_server != null)
                return;

            OxySyncChat.AddSystemMessage(string.Format(STRINGS.UI.MP_CHATWINDOW.CHAT_SERVER_STARTED, "LiteNetLib (LAN)"));

            string ip = Configuration.Instance.Host.LanSettings.Ip;
            int port = Configuration.Instance.Host.LanSettings.Port;

            int maxPlayers = GetMaxPlayerCapacity();
            Volatile.Write(ref _cachedMaxRemotePeers, MultiplayerSession.IsDedicatedServer ? maxPlayers : Math.Max(1, maxPlayers - 1));

            _listener = new EventBasedNetListener();
            _listener.ConnectionRequestEvent += OnConnectionRequest;
            _listener.PeerConnectedEvent += OnPeerConnected;
            _listener.PeerDisconnectedEvent += OnPeerDisconnected;
            _listener.NetworkReceiveEvent += OnNetworkReceive;
            _listener.NetworkErrorEvent += OnNetworkError;
            _listener.NetworkReceiveUnconnectedEvent += OnNetworkReceiveUnconnected;

            // UnsyncedEvents = true delivers socket callbacks on LiteNetLib's receive thread so
            // MoonoDedicatedBridge.WakeFrameSleep() wakes an idle sleeping dedicated server in <1 ms
            // and ONI_PING_REQ replies immediately without frame-sleep bias. All Unity/session work
            // is marshaled onto the Unity main thread via the ordered _serverEvents queue in Update().
            _server = new NetManager(_listener)
            {
                AutoRecycle = true,
                DisconnectTimeout = Configuration.Instance.Host.TimeoutSeconds * 1000,
                UnsyncedEvents = true,
                ChannelsCount = 4,
                BroadcastReceiveEnabled = true,
                UnconnectedMessagesEnabled = true,
                UpdateTime = 4,
                PingInterval = 1000,
                EnableStatistics = true
            };

            bool started = _server.Start(port);
            if (!started)
            {
                DebugConsole.LogError("[LiteNetLibServer] Failed to start server on port " + port);
                _server = null;
                _listener = null;
                OnError?.Invoke();
                return;
            }

            DebugConsole.Log("[LiteNetLibServer] LiteNetLib server started on port " + port);
            try
            {
                string shareable = HostAddressHelper.ShareableEndpoint(ip, port, out var detected);
                string kind = HostAddressHelper.KindLabel(detected.Kind);
                OxySyncChat.AddSystemMessage(string.Format(STRINGS.UI.SHARED_UNIVERSE.HOST.HOSTING_CHAT, $"{shareable} ({kind})"));
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning("[LiteNetLibServer] Shareable address message failed: " + ex.Message);
            }

            try
            {
                _tcpTransfer = new TcpFileTransferServer();
                _tcpTransfer.Start(port);
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning("[LiteNetLibServer] TCP file transfer server failed to start: " + ex.Message);
                _tcpTransfer = null;
            }

            // Register Local Host
            CLIENT_ID = 1;
            MultiplayerSession.SetHost(1);
            MultiplayerSession.InActiveSession = true;

            ClientList.Clear();
            ClientList.Add(1);

            if (!MultiplayerSession.ConnectedPlayers.TryGetValue(1, out var hostPlayer))
            {
                hostPlayer = new MultiplayerPlayer(1)
                {
                    PlayerName = Utils.GetLocalPlayerName(),
                    Connection = null
                };
                MultiplayerSession.ConnectedPlayers[1] = hostPlayer;
            }
            else
            {
                hostPlayer.PlayerName = Utils.GetLocalPlayerName();
                hostPlayer.Connection = null;
            }
            MultiplayerSession.KnownPlayerNames[1] = hostPlayer.PlayerName;

            if (!MultiplayerSession.IsDedicatedServer)
                OxySyncChat.AddSystemMessage(string.Format(STRINGS.UI.MP_CHATWINDOW.CHAT_CLIENT_JOINED, hostPlayer.PlayerName));
        }

        // Runs on LiteNetLib's receive thread (UnsyncedEvents = true): keep strictly free of Unity/session APIs.
        private void OnConnectionRequest(ConnectionRequest request)
        {
            MoonoDedicatedBridge.WakeFrameSleep();
            var server = _server;
            IPEndPoint remoteEp = null;
            try
            {
                if (request.RemoteEndPoint != null)
                    remoteEp = new IPEndPoint(request.RemoteEndPoint.Address, request.RemoteEndPoint.Port);
            }
            catch { }

            if (server == null)
            {
                request.Reject();
                EnqueueConnectionRejected(remoteEp, "server_stopped");
                return;
            }
            int maxRemotePeers = Volatile.Read(ref _cachedMaxRemotePeers);
            if (server.ConnectedPeersCount < maxRemotePeers)
            {
                string rejectReason = "invalid_key";
                try
                {
                    string key = request.Data.GetString();
                    if (key == "ONI_TOGETHER")
                    {
                        request.Accept();
                        return;
                    }
                }
                catch
                {
                    rejectReason = "malformed_request";
                }

                request.Reject();
                EnqueueConnectionRejected(remoteEp, rejectReason);
            }
            else
            {
                request.Reject();
                EnqueueConnectionRejected(remoteEp, "server_full");
            }
        }

        private void EnqueueConnectionRejected(IPEndPoint remoteEp, string reason)
        {
            // Rate-limit BEFORE enqueuing so UDP connection floods cannot grow _serverEvents.
            string ipKey = remoteEp?.Address?.ToString() ?? "?";
            if (!_rejectLogLimiter.ShouldEmit((ipKey, reason), MonotonicClock.Seconds, 10.0, out int suppressed))
                return;
            _serverEvents.Enqueue(new ServerNetEvent
            {
                Kind = ServerNetEventKind.ConnectionRejected,
                EndPoint = remoteEp,
                RejectReason = reason,
                SuppressedCount = suppressed,
            });
        }

        // Runs on LiteNetLib's receive thread (UnsyncedEvents = true).
        private void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            MoonoDedicatedBridge.WakeFrameSleep();
            var server = _server;
            if (server == null || remoteEndPoint == null)
                return;
            try
            {
                string req = reader.GetString();
                if (req == "ONI_PING_REQ")
                {
                    int magic = reader.GetInt();
                    int candidateIndex = reader.GetInt();
                    long sentTicks = reader.GetLong();
                    var pong = new NetDataWriter();
                    pong.Put("ONI_PING_RESP");
                    pong.Put(magic);
                    pong.Put(candidateIndex);
                    pong.Put(sentTicks);
                    server.SendUnconnectedMessage(pong, remoteEndPoint);
                    return;
                }
                if (req == "ONI_DISCOVERY_REQ")
                {
                    _serverEvents.Enqueue(new ServerNetEvent
                    {
                        Kind = ServerNetEventKind.DiscoveryRequest,
                        EndPoint = new IPEndPoint(remoteEndPoint.Address, remoteEndPoint.Port),
                    });
                }
            }
            catch { }
        }

        private void HandleDiscoveryRequestMainThread(IPEndPoint remoteEndPoint)
        {
            var server = _server;
            if (server == null || remoteEndPoint == null)
                return;
            try
            {
                var writer = new NetDataWriter();
                writer.Put("ONI_DISCOVERY_RESP");
                writer.Put(Utils.GetLocalPlayerName() ?? "Host");
                writer.Put(SaveHelper.WorldName ?? "Colony");
                writer.Put(GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 1);
                int visiblePlayers = MultiplayerSession.IsDedicatedServer
                    ? MultiplayerSession.RemotePlayerCount
                    : MultiplayerSession.ConnectedPlayers.Count;
                writer.Put(visiblePlayers);
                writer.Put(Configuration.Instance.Host.MaxLobbySize);
                writer.Put(Configuration.Instance.Host.LanSettings.Port);
                server.SendUnconnectedMessage(writer, remoteEndPoint);
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning("[LiteNetLibServer] Error in discovery response: " + ex.Message);
            }
        }

        // Runs on LiteNetLib's receive thread (UnsyncedEvents = true).
        private void OnPeerConnected(NetPeer peer)
        {
            MoonoDedicatedBridge.WakeFrameSleep();
            _serverEvents.Enqueue(new ServerNetEvent
            {
                Kind = ServerNetEventKind.PeerConnected,
                Peer = peer,
            });
        }

        private void HandlePeerConnectedMainThread(NetPeer peer)
        {
            using var _ = Profiler.Scope();
            if (peer == null)
                return;

            ulong clientId = (ulong)peer.Id + 2;
            if (_peersByClientId.TryGetValue(clientId, out var prevPeer) && !ReferenceEquals(prevPeer, peer))
            {
                // P1-12: Peer ID reused before previous peer's disconnect finished draining: clean up ONLY the stale peer.
                DebugConsole.LogWarning($"[LiteNetLibServer] Peer ID {peer.Id} (clientId={clientId}) reused before previous peer cleaned up; evicting stale peer.");
                PacketSender.ForgetConnection(prevPeer);
                _tcpTransfer?.CancelTransfer(clientId);
                if (MultiplayerSession.ConnectedPlayers.TryGetValue(clientId, out var stalePlayer))
                {
                    bool staleWasLoading = IsClientPendingLoad(clientId, stalePlayer);
                    stalePlayer.Connection = null;
                    MultiplayerSession.RemoveConnectedPlayer(clientId, isLoadingReconnect: staleWasLoading);
                }
            }

            _peersByClientId[clientId] = peer;
            _clientIdByPeerId[peer.Id] = clientId;

            if (!MultiplayerSession.ConnectedPlayers.TryGetValue(clientId, out var player))
            {
                player = new MultiplayerPlayer(clientId);
                MultiplayerSession.ConnectedPlayers[clientId] = player;
            }
            player.Connection = peer;

            if (!ClientList.Contains(clientId))
                ClientList.Add(clientId);

            DedicatedDiagnostics.ExtractNetPeerMetrics(peer, out string ip, out int rttMs);
            DebugConsole.Log($"[LiteNetLibServer] Peer connected: conn={clientId} peerId={peer.Id} ip={ip} rttMs={rttMs} peers={ConnectedClientCount}/{Volatile.Read(ref _cachedMaxRemotePeers)}");
        }

        private bool IsClientPendingLoad(ulong clientId, MultiplayerPlayer player)
        {
            if (player != null && player.readyState == ClientReadyState.Loading)
                return true;
            for (int i = 0; i < _loadingClients.Count; i++)
            {
                if (_loadingClients[i].ClientId == clientId)
                    return true;
            }
            return false;
        }

        // Runs on LiteNetLib's receive thread (UnsyncedEvents = true).
        private void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            MoonoDedicatedBridge.WakeFrameSleep();
            DedicatedDiagnostics.ExtractNetPeerMetrics(peer, out string ip, out int rttMs, out double lossPct);
            _serverEvents.Enqueue(new ServerNetEvent
            {
                Kind = ServerNetEventKind.PeerDisconnected,
                Peer = peer,
                DisconnectInfo = disconnectInfo,
                PeerEndpointText = ip,
                PeerRttMs = rttMs,
                PeerLossPct = lossPct,
                HasPeerMetrics = peer != null,
            });
        }

        private void HandlePeerDisconnectedMainThread(NetPeer peer, DisconnectInfo disconnectInfo, bool hasSnapshottedMetrics, string snapIp, int snapRttMs, double snapLossPct)
        {
            using var _ = Profiler.Scope();
            if (peer == null)
                return;

            if (!_clientIdByPeerId.TryGetValue(peer.Id, out ulong clientId))
            {
                PacketSender.ForgetConnection(peer);
                return;
            }

            // P1-12: Verify exact NetPeer instance so a kicked/stale peer's delayed disconnect event
            // can NEVER tear down a newly connected client that reused the same LiteNetLib peer.Id.
            if (!_peersByClientId.TryGetValue(clientId, out var activePeer) || !ReferenceEquals(activePeer, peer))
            {
                PacketSender.ForgetConnection(peer);
                DebugConsole.Log($"[LiteNetLibServer] Ignored stale PeerDisconnected for reused peerId={peer.Id} (clientId={clientId}).");
                return;
            }

            _peersByClientId.Remove(clientId);
            _clientIdByPeerId.Remove(peer.Id);
            ClientList.Remove(clientId);
            _tcpTransfer?.CancelTransfer(clientId);
            PacketSender.ForgetConnection(peer);

            string ip;
            int rttMs;
            double lossPct;
            if (hasSnapshottedMetrics && !string.IsNullOrEmpty(snapIp))
            {
                ip = snapIp;
                rttMs = snapRttMs;
                lossPct = snapLossPct;
            }
            else
            {
                DedicatedDiagnostics.ExtractNetPeerMetrics(peer, out ip, out rttMs, out lossPct);
            }

            string disconnectedName = null;
            ONI_Together.SharedUniverse.PlayerIdentityService.TryGetPlayerKey(clientId, out string disconnectedKey);
            bool wasLoading = false;
            if (MultiplayerSession.ConnectedPlayers.TryGetValue(clientId, out var player))
            {
                disconnectedName = player.PlayerName;
                wasLoading = IsClientPendingLoad(clientId, player);
                player.Connection = null;
                MultiplayerSession.RemoveConnectedPlayer(clientId, isLoadingReconnect: wasLoading);
            }

            string actor = DedicatedDiagnostics.FormatActor(clientId, disconnectedName, disconnectedKey);
            string disconnectMsg = string.Format(
                CultureInfo.InvariantCulture,
                "[LiteNetLibServer] Peer disconnected: actor={0} ip={1} reason={2} socketErr={3} rttMs={4} lossPct={5:F2} loading={6} remaining={7}",
                actor,
                ip,
                disconnectInfo.Reason,
                disconnectInfo.SocketErrorCode,
                rttMs,
                lossPct,
                wasLoading,
                MultiplayerSession.RemotePlayerCount);

            bool unexpectedDrop = !wasLoading && (
                disconnectInfo.Reason == DisconnectReason.Timeout
                || disconnectInfo.Reason == DisconnectReason.ConnectionFailed
                || disconnectInfo.Reason == DisconnectReason.HostUnreachable
                || disconnectInfo.Reason == DisconnectReason.NetworkUnreachable
                || disconnectInfo.Reason == DisconnectReason.UnknownHost
                || disconnectInfo.Reason == DisconnectReason.ConnectionRejected
                || disconnectInfo.Reason == DisconnectReason.InvalidProtocol
                || disconnectInfo.Reason == DisconnectReason.PeerNotFound);
            if (unexpectedDrop)
                DebugConsole.LogWarning(disconnectMsg);
            else
                DebugConsole.Log(disconnectMsg);

            if (!wasLoading && clientId != MultiplayerSession.HostUserID && !ONI_Together.ServerMode.QuickCheckpointService.IsReloading)
            {
                JoinReplayManager.CancelSession(clientId, disconnectedKey, disconnectedName, $"disconnect:{disconnectInfo.Reason}");
                Utils.PauseSimOnPlayerLeft(disconnectedName, disconnectedKey);
            }

            ReadyManager.RefreshReadyState();
            MultiplayerSession.RemovePlayerCursor(clientId);
        }

        // Runs on LiteNetLib's receive thread (UnsyncedEvents = true).
        private void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            MoonoDedicatedBridge.WakeFrameSleep();
            if (peer == null)
                return;
            byte[] rawData = reader.GetRemainingBytes();
            bool reliable = deliveryMethod != DeliveryMethod.Unreliable && deliveryMethod != DeliveryMethod.Sequenced;
            _serverEvents.Enqueue(new ServerNetEvent
            {
                Kind = ServerNetEventKind.DataReceived,
                Peer = peer,
                PeerId = peer.Id,
                Data = rawData,
                Reliable = reliable,
            });
        }

        // Runs on LiteNetLib's receive thread (UnsyncedEvents = true).
        private void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            // Rate-limit BEFORE enqueuing (keyed by IP, not ephemeral port) so ICMP/socket error bursts cannot grow _serverEvents.
            IPEndPoint copiedEp = null;
            string ipKey = "?";
            try
            {
                if (endPoint != null && endPoint.Address != null)
                {
                    copiedEp = new IPEndPoint(endPoint.Address, endPoint.Port);
                    ipKey = endPoint.Address.ToString();
                }
            }
            catch { }

            if (!_netErrorLogLimiter.ShouldEmit((ipKey, socketError), MonotonicClock.Seconds, 5.0, out int suppressed))
                return;
            _serverEvents.Enqueue(new ServerNetEvent
            {
                Kind = ServerNetEventKind.NetworkError,
                EndPoint = copiedEp,
                SocketError = socketError,
                SuppressedCount = suppressed,
            });
        }

        private void DrainServerEventsMainThread()
        {
            while (_serverEvents.TryDequeue(out var ev))
            {
                switch (ev.Kind)
                {
                    case ServerNetEventKind.PeerConnected:
                        HandlePeerConnectedMainThread(ev.Peer);
                        break;
                    case ServerNetEventKind.DataReceived:
                        if (_clientIdByPeerId.TryGetValue(ev.PeerId, out ulong clientId)
                            && _peersByClientId.TryGetValue(clientId, out var currentPeer)
                            && (ev.Peer == null || ReferenceEquals(currentPeer, ev.Peer)))
                        {
                            _incomingPackets.Enqueue((clientId, currentPeer, ev.Data, ev.Reliable));
                        }
                        break;
                    case ServerNetEventKind.PeerDisconnected:
                        HandlePeerDisconnectedMainThread(ev.Peer, ev.DisconnectInfo, ev.HasPeerMetrics, ev.PeerEndpointText, ev.PeerRttMs, ev.PeerLossPct);
                        break;
                    case ServerNetEventKind.DiscoveryRequest:
                        HandleDiscoveryRequestMainThread(ev.EndPoint);
                        break;
                    case ServerNetEventKind.NetworkError:
                    {
                        string ep = ev.EndPoint != null ? ev.EndPoint.ToString() : "?";
                        DebugConsole.LogWarning($"[LiteNetLibServer] Network error: ip={ep} socketErr={ev.SocketError}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(ev.SuppressedCount)}");
                        break;
                    }
                    case ServerNetEventKind.ConnectionRejected:
                    {
                        string ep = ev.EndPoint != null ? ev.EndPoint.ToString() : "?";
                        string reason = ev.RejectReason ?? "rejected";
                        DebugConsole.LogWarning($"[LiteNetLibServer] Connection rejected: ip={ep} reason={reason} peers={ConnectedClientCount}/{Volatile.Read(ref _cachedMaxRemotePeers)}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(ev.SuppressedCount)}");
                        break;
                    }
                }
            }
        }

        public override void Stop()
        {
            using var _ = Profiler.Scope();

            if (_server == null)
                return;

            _server.Stop();
            _server = null;
            _listener = null;

            _tcpTransfer?.Stop();
            _tcpTransfer = null;

            _peersByClientId.Clear();
            _clientIdByPeerId.Clear();
            ClientList.Clear();
            _loadingClients.Clear();
            _rejectLogLimiter.Clear();
            _netErrorLogLimiter.Clear();

            while (_serverEvents.TryDequeue(out var _)) { }
            while (_incomingPackets.TryDequeue(out var _)) { }

            CLIENT_ID = Utils.NilUlong();
            MultiplayerSession.HostUserID = Utils.NilUlong();
            MultiplayerSession.InActiveSession = false;

            DebugConsole.Log("[LiteNetLibServer] Server stopped.");
        }

        public override void CloseConnections()
        {
            using var _ = Profiler.Scope();

            if (_server == null)
                return;

            _server.DisconnectAll();
            _peersByClientId.Clear();
            _clientIdByPeerId.Clear();
            ClientList.Clear();
            _loadingClients.Clear();
            ClientList.Add(1);
        }

        public override void Update()
        {
            using var _ = Profiler.Scope();

            if (_server == null)
                return;

            int maxPlayers = GetMaxPlayerCapacity();
            Volatile.Write(ref _cachedMaxRemotePeers, MultiplayerSession.IsDedicatedServer ? maxPlayers : Math.Max(1, maxPlayers - 1));

            DrainServerEventsMainThread();
            // OnMessageRecieved() is invoked by GameServer.Update() immediately after TransportServer.Update().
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

            while (processed < MaxMessagesPerFrame && _incomingPackets.TryDequeue(out var packet))
            {
                // P1-12: Drop stale queued packets from a disconnected/kicked peer even if peer.Id was reused mid-frame.
                if (packet.peer != null
                    && (!_peersByClientId.TryGetValue(packet.clientId, out var activePeer) || !ReferenceEquals(activePeer, packet.peer)))
                {
                    continue;
                }

                processed++;
                try
                {
                    NetStats.SetReceiveContext(packet.clientId, packet.reliable);
                    PacketHandler.HandleIncoming(packet.data);
                }
                catch (Exception ex)
                {
                    DebugConsole.LogError("[LiteNetLibServer] Exception while handling packet from " + packet.clientId + ": " + ex);
                }
                finally
                {
                    NetStats.ClearReceiveContext();
                }
                if (processed >= 16 && (System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) >= maxTicks)
                    break;
            }
        }

        public override void KickClient(ulong clientId)
        {
            using var _ = Profiler.Scope();

            if (_peersByClientId.TryGetValue(clientId, out var peer))
            {
                DedicatedDiagnostics.ExtractNetPeerMetrics(peer, out string ip, out int rttMs);
                string actor = DedicatedDiagnostics.FormatActor(clientId);
                peer.Disconnect();
                _peersByClientId.Remove(clientId);
                _clientIdByPeerId.Remove(peer.Id);
                ClientList.Remove(clientId);
                for (int i = _loadingClients.Count - 1; i >= 0; i--)
                {
                    if (_loadingClients[i].ClientId == clientId)
                        _loadingClients.RemoveAt(i);
                }
                _tcpTransfer?.CancelTransfer(clientId);
                PacketSender.ForgetConnection(peer);
                MultiplayerSession.RemoveConnectedPlayer(clientId);
                DebugConsole.Log($"[LiteNetLibServer] Kicked client: actor={actor} ip={ip} rttMs={rttMs}");
            }
        }

        private void UpdateMetrics()
        {
            if (_server == null)
                return;

            double now = MonotonicClock.Seconds;
            if (_srvLastBwPollTime <= 0.0)
            {
                _srvLastBwPollTime = now;
                _srvLastBytesIn = _server.Statistics.BytesReceived;
                _srvLastBytesOut = _server.Statistics.BytesSent;
                _srvLastMsgIn = _server.Statistics.PacketsReceived;
                _srvLastMsgOut = _server.Statistics.PacketsSent;
                return;
            }

            double dt = now - _srvLastBwPollTime;
            if (dt < 1.0)
                return;

            PruneExpiredLoadingClients(now, notifyReadyManager: true);

            long totalBytesIn = _server.Statistics.BytesReceived;
            long totalBytesOut = _server.Statistics.BytesSent;
            long totalPacketsIn = _server.Statistics.PacketsReceived;
            long totalPacketsOut = _server.Statistics.PacketsSent;

            _srvInBw = (float)((totalBytesIn - _srvLastBytesIn) / dt);
            _srvOutBw = (float)((totalBytesOut - _srvLastBytesOut) / dt);
            _srvInPps = (int)((totalPacketsIn - _srvLastMsgIn) / dt);
            _srvOutPps = (int)((totalPacketsOut - _srvLastMsgOut) / dt);

            _srvLastBytesIn = totalBytesIn;
            _srvLastBytesOut = totalBytesOut;
            _srvLastMsgIn = totalPacketsIn;
            _srvLastMsgOut = totalPacketsOut;
            _srvLastBwPollTime = now;
        }
    }
}
