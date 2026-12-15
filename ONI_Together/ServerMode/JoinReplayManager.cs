#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.OxySync.Packets;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Packets.Events;
using ONI_Together.Networking.Packets.Handshake;
using ONI_Together.Networking.Packets.Social;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Buildings;
using ONI_Together.Networking.States;
using ONI_Together.Networking.Synchronization;
using ONI_Together.SharedUniverse;
using Shared.Helpers;
using Shared.Interfaces.Networking;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Host-side coordinator for Zero-Pause Buffered Hot-Join on Dedicated Server.
    /// Captures outgoing reliable world-state broadcasts while a joining client downloads and loads
    /// an in-memory snapshot, then replays them in exact FIFO order inside a brief micro-barrier when
    /// the joiner reports Ready — or cleanly falls back to a standard fresh snapshot if invalidated.
    /// </summary>
    internal static class JoinReplayManager
    {
        internal sealed class Session
        {
            public ulong InitialRequesterId;
            public string PlayerKey = string.Empty;
            public string PlayerName = string.Empty;
            public JoinReplayBuffer Buffer = null!;
            public double CreatedAt;
            public bool ExpiryLogged;
        }

        private sealed class FallbackTombstone
        {
            public ulong InitialRequesterId;
            public string PlayerKey = string.Empty;
            public string PlayerName = string.Empty;
            public string Reason = string.Empty;
            public double CreatedAt;
        }

        private const double TombstoneTtlSeconds = 600.0;
        public const int MaxZeroPauseFallbackRetries = 2;

        private static readonly List<Session> Sessions = new List<Session>();
        private static readonly List<FallbackTombstone> FallbackTombstones = new List<FallbackTombstone>();
        private static readonly Dictionary<string, int> FallbackRetriesByIdentity = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        private static readonly int OxySyncChatNetId = DeterministicHash.Hash32(nameof(OxySyncChat));
        private static readonly int GameSpeedSyncerNetId = DeterministicHash.Hash32(nameof(GameSpeedSyncer));
        private static bool _isReplaying;

        public static int ActiveSessionCount => Sessions.Count;

        public static bool HasActiveSessions => Sessions.Count > 0;

        /// <summary>
        /// True when at least one other remote player (besides <paramref name="excludeClientId"/>)
        /// is currently actively playing (unpaused) on the server.
        /// </summary>
        public static bool HasOtherActiveRunningPlayers(ulong excludeClientId)
        {
            if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                return false;

            ulong hostId = MultiplayerSession.HostUserID;
            bool perWorld = WorldTimelineService.IsPerWorldPauseActive;
            var timeline = WorldTimelineState.Instance;
            bool globalPaused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;

            foreach (var kv in MultiplayerSession.ConnectedPlayers)
            {
                ulong id = kv.Key;
                var player = kv.Value;
                if (id == hostId || id == excludeClientId || player == null || player.Connection == null)
                    continue;
                if (player.readyState != ClientReadyState.Ready)
                    continue;

                if (!perWorld || timeline == null)
                {
                    if (!globalPaused)
                        return true;
                    continue;
                }

                if (PlayerIdentityService.TryGetPlayerKey(id, out string key) && !string.IsNullOrEmpty(key))
                {
                    var owned = WorldTimelineService.GetOwnedWorldIds(key);
                    if (owned.Count > 0)
                    {
                        for (int i = 0; i < owned.Count; i++)
                        {
                            if (!timeline.Model.IsWorldPaused(owned[i]))
                                return true;
                        }
                        continue;
                    }
                }

                // Online ready player without a claimed home yet counts as active if global sim is running.
                if (!globalPaused)
                    return true;
            }
            return false;
        }

        public static Session BeginSession(ulong requesterId, string? playerKey, string? playerName)
        {
            var cfg = DedicatedServerConfig.Current;
            double now = MonotonicClock.Seconds;
            RemoveExistingFor(requesterId, playerKey, playerName);
            RemoveTombstonesFor(requesterId, playerKey, playerName);

            var session = new Session
            {
                InitialRequesterId = requesterId,
                PlayerKey = playerKey?.Trim() ?? string.Empty,
                PlayerName = playerName?.Trim() ?? string.Empty,
                Buffer = new JoinReplayBuffer(cfg.HotJoinMaxBufferBytes, cfg.HotJoinMaxSeconds, now),
                CreatedAt = now,
            };
            Sessions.Add(session);
            string shortKey = !string.IsNullOrEmpty(session.PlayerKey) ? PlayerKey.Abbreviate(session.PlayerKey) : "none";
            string safeName = DedicatedHealthFormatter.SanitizeInline(session.PlayerName, 40, $"Player#{requesterId}");
            DebugConsole.Log($"[HotJoin] Opened replay session for conn={requesterId} name='{safeName}' key={shortKey} (maxBytes={cfg.HotJoinMaxBufferBytes}, maxSec={cfg.HotJoinMaxSeconds}, active={Sessions.Count}).");
            return session;
        }

        public static Session? BeginCoalescedSession(ulong requesterId, string? playerKey, string? playerName, Session? template)
        {
            if (template == null || template.Buffer == null)
                return null;

            double now = MonotonicClock.Seconds;
            var clonedBuffer = template.Buffer.TryClone(now);
            if (clonedBuffer == null)
            {
                // Template already overflowed/expired/invalidated while compressing:
                // STILL register an already-invalidated session for this coalesced joiner so Ready
                // cleanly triggers a fresh fallback snapshot instead of silently promoting stale state!
                var cfg = DedicatedServerConfig.Current;
                clonedBuffer = new JoinReplayBuffer(cfg.HotJoinMaxBufferBytes, cfg.HotJoinMaxSeconds, template.CreatedAt);
                clonedBuffer.Invalidate(template.Buffer.InvalidReason, $"coalesced-from-invalidated: {template.Buffer.InvalidDetail}");
            }

            RemoveExistingFor(requesterId, playerKey, playerName);
            RemoveTombstonesFor(requesterId, playerKey, playerName);
            var session = new Session
            {
                InitialRequesterId = requesterId,
                PlayerKey = playerKey?.Trim() ?? string.Empty,
                PlayerName = playerName?.Trim() ?? string.Empty,
                Buffer = clonedBuffer,
                CreatedAt = template.CreatedAt,
                ExpiryLogged = clonedBuffer.IsInvalidated,
            };
            Sessions.Add(session);
            string safeName = DedicatedHealthFormatter.SanitizeInline(session.PlayerName, 40, $"Player#{requesterId}");
            DebugConsole.Log(string.Format(
                CultureInfo.InvariantCulture,
                "[HotJoin] Opened coalesced replay session for conn={0} name='{1}' (clonedPackets={2}, bytes={3}, ageSec={4:F2}, invalid={5}, active={6}).",
                requesterId,
                safeName,
                clonedBuffer.Count,
                clonedBuffer.TotalBytes,
                Math.Max(0.0, now - template.CreatedAt),
                clonedBuffer.IsInvalidated,
                Sessions.Count));
            return session;
        }

        public static bool IsHotJoinActiveFor(ulong clientId, string? playerName)
        {
            if (Sessions.Count == 0)
                return false;
            PlayerIdentityService.TryGetPlayerKey(clientId, out string key);
            return FindSessionIndex(clientId, key, playerName) >= 0;
        }

        /// <summary>
        /// True when Host should keep live playing teammates completely free of blocking waiting/progress
        /// overlays (Dedicated Server with HotJoinEnabled and no full-server reload/HardSync/standard-pause hold).
        /// </summary>
        public static bool ShouldSuppressHostWaitingOverlay()
        {
            return MultiplayerSession.IsDedicatedServer
                && DedicatedServerConfig.Current.HotJoinEnabled
                && !MultiplayerPauseHold.HasTransientOperationalHold
                && !QuickCheckpointService.IsReloading
                && !GameServerHardSync.IsHardSyncInProgress;
        }

        public static bool AreAllPendingLoadingClientsHotJoin()
        {
            if (Sessions.Count == 0)
                return false;

            ulong hostId = MultiplayerSession.HostUserID;
            foreach (var kv in MultiplayerSession.ConnectedPlayers)
            {
                if (kv.Key == hostId)
                    continue;
                var p = kv.Value;
                if (p == null)
                    continue;
                if (p.readyState != ClientReadyState.Ready && !IsHotJoinActiveFor(kv.Key, p.PlayerName))
                    return false;
            }

            var pendingNames = NetworkConfig.TransportServer?.GetPendingLoadingClientNames();
            if (pendingNames != null)
            {
                for (int i = 0; i < pendingNames.Count; i++)
                {
                    if (FindSessionIndex(0, null, pendingNames[i]) < 0)
                        return false;
                }
            }

            return true;
        }

        public static void CancelSession(ulong clientId, string? playerKey = null, string? playerName = null, string? reason = null)
        {
            int idx = FindSessionIndex(clientId, playerKey, playerName);
            if (idx < 0)
                return;
            var s = Sessions[idx];
            double durationSec = Math.Max(0.0, MonotonicClock.Seconds - s.CreatedAt);
            int bufferedPackets = s.Buffer.Count;
            int bufferedBytes = s.Buffer.TotalBytes;
            s.Buffer.Close();
            Sessions.RemoveAt(idx);
            DebugConsole.Log(string.Format(
                CultureInfo.InvariantCulture,
                "[HotJoin] Cancelled session for conn={0} name='{1}' duration={2:F2}s bufferedPackets={3} bufferedBytes={4} reason={5} remaining={6}.",
                s.InitialRequesterId,
                s.PlayerName,
                durationSec,
                bufferedPackets,
                bufferedBytes,
                string.IsNullOrEmpty(reason) ? "cancelled" : reason,
                Sessions.Count));
        }

        /// <summary>
        /// Replaces an expired/loading-timed-out hot-join session with a zero-byte tombstone so a slow WAN
        /// client that reconnects minutes later ALWAYS receives a fresh snapshot instead of silently promoting
        /// a stale world.
        /// </summary>
        public static void MarkFallbackRequired(ulong clientId, string? playerKey = null, string? playerName = null, string? reason = null)
        {
            double now = MonotonicClock.Seconds;
            int idx = FindSessionIndex(clientId, playerKey, playerName);
            string resolvedKey = playerKey?.Trim() ?? string.Empty;
            string resolvedName = playerName?.Trim() ?? string.Empty;
            ulong resolvedId = clientId;
            if (idx >= 0)
            {
                var s = Sessions[idx];
                if (string.IsNullOrEmpty(resolvedKey)) resolvedKey = s.PlayerKey;
                if (string.IsNullOrEmpty(resolvedName)) resolvedName = s.PlayerName;
                if (resolvedId == 0) resolvedId = s.InitialRequesterId;
                s.Buffer.Close();
                Sessions.RemoveAt(idx);
            }

            if (string.IsNullOrEmpty(resolvedKey) && string.IsNullOrEmpty(resolvedName) && resolvedId == 0)
                return;

            RemoveTombstonesFor(resolvedId, resolvedKey, resolvedName);
            FallbackTombstones.Add(new FallbackTombstone
            {
                InitialRequesterId = resolvedId,
                PlayerKey = resolvedKey,
                PlayerName = resolvedName,
                Reason = string.IsNullOrEmpty(reason) ? "loading-timeout" : reason!,
                CreatedAt = now,
            });
            DebugConsole.LogWarning($"[HotJoin] Marked fallback tombstone for conn={resolvedId} name='{DedicatedHealthFormatter.SanitizeInline(resolvedName, 40)}' reason={reason ?? "loading-timeout"} (tombstones={FallbackTombstones.Count}).");
        }

        public static int IncrementFallbackRetryCount(ulong clientId, string? playerKey, string? playerName)
        {
            string identity = BuildRetryIdentity(clientId, playerKey, playerName);
            if (string.IsNullOrEmpty(identity))
                return MaxZeroPauseFallbackRetries;
            int next = FallbackRetriesByIdentity.TryGetValue(identity, out int count) ? count + 1 : 1;
            FallbackRetriesByIdentity[identity] = next;
            if (FallbackRetriesByIdentity.Count > 128)
                FallbackRetriesByIdentity.Clear();
            return next;
        }

        public static void ClearFallbackRetryCount(ulong clientId, string? playerKey, string? playerName)
        {
            string identity = BuildRetryIdentity(clientId, playerKey, playerName);
            if (!string.IsNullOrEmpty(identity))
                FallbackRetriesByIdentity.Remove(identity);
        }

        private static string BuildRetryIdentity(ulong clientId, string? playerKey, string? playerName)
        {
            if (!string.IsNullOrEmpty(playerKey))
                return "k:" + playerKey!.Trim();
            if (!string.IsNullOrEmpty(playerName))
                return "n:" + playerName!.Trim();
            return clientId != 0 ? "c:" + clientId.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }

        public static void InvalidateAll(string reason)
        {
            if (Sessions.Count == 0)
                return;

            for (int i = 0; i < Sessions.Count; i++)
            {
                Sessions[i].Buffer.Invalidate(JoinReplayInvalidReason.WorldTransition, reason);
                Sessions[i].ExpiryLogged = true;
            }

            DebugConsole.Log($"[HotJoin] Invalidated {Sessions.Count} active replay session(s): {reason}");
        }

        public static void ClearAll()
        {
            for (int i = 0; i < Sessions.Count; i++)
                Sessions[i].Buffer.Close();
            Sessions.Clear();
            FallbackTombstones.Clear();
            FallbackRetriesByIdentity.Clear();
        }

        public static void PruneExpired()
        {
            if (Sessions.Count == 0)
                return;

            double now = MonotonicClock.Seconds;
            for (int i = Sessions.Count - 1; i >= 0; i--)
            {
                var s = Sessions[i];
                if (s.Buffer.CheckExpiry(now))
                {
                    if (!s.ExpiryLogged && s.Buffer.InvalidReason == JoinReplayInvalidReason.Expired)
                    {
                        s.ExpiryLogged = true;
                        string safeName = DedicatedHealthFormatter.SanitizeInline(s.PlayerName, 40, $"Player#{s.InitialRequesterId}");
                        DebugConsole.LogWarning(string.Format(
                            CultureInfo.InvariantCulture,
                            "[HotJoin] Session expired for conn={0} name='{1}' duration={2:F2}s reason={3} detail='{4}' (will fall back on Ready).",
                            s.InitialRequesterId,
                            safeName,
                            Math.Max(0.0, now - s.CreatedAt),
                            s.Buffer.InvalidReason,
                            DedicatedHealthFormatter.SanitizeInline(s.Buffer.InvalidDetail, 120)));
                    }

                    // Keep invalidated session briefly until the client reconnects so Ready triggers clean fallback;
                    // drop truly abandoned sessions into a lightweight zero-byte tombstone after 2x MaxAgeSeconds.
                    if (now - s.CreatedAt > s.Buffer.MaxAgeSeconds * 2.0 + 30.0)
                    {
                        double ageSec = Math.Max(0.0, now - s.CreatedAt);
                        string abandonedKey = s.PlayerKey;
                        string abandonedName = s.PlayerName;
                        ulong abandonedId = s.InitialRequesterId;
                        s.Buffer.Close();
                        Sessions.RemoveAt(i);
                        FallbackTombstones.Add(new FallbackTombstone
                        {
                            InitialRequesterId = abandonedId,
                            PlayerKey = abandonedKey,
                            PlayerName = abandonedName,
                            Reason = "abandoned-session",
                            CreatedAt = now,
                        });
                        DebugConsole.LogWarning(string.Format(
                            CultureInfo.InvariantCulture,
                            "[HotJoin] Evicted abandoned session into fallback tombstone for conn={0} name='{1}' age={2:F2}s remaining={3}.",
                            abandonedId,
                            abandonedName,
                            ageSec,
                            Sessions.Count));
                    }
                }
            }

            for (int i = FallbackTombstones.Count - 1; i >= 0; i--)
            {
                if (now - FallbackTombstones[i].CreatedAt > TombstoneTtlSeconds)
                    FallbackTombstones.RemoveAt(i);
            }
        }

        /// <summary>
        /// Taps outgoing Host Reliable broadcasts from <see cref="PacketSender"/> into every valid active session.
        /// Never mutates <paramref name="nonBulkCachedBytes"/> for <see cref="IBulkablePacket"/> instances.
        /// </summary>
        public static void RecordBroadcast(IPacket packet, PacketSendMode sendType, ref byte[]? nonBulkCachedBytes)
        {
            if (_isReplaying || Sessions.Count == 0 || !MultiplayerSession.IsHost || packet == null)
                return;

            if (!IsReliableBroadcast(packet, sendType))
                return;

            if (ShouldExcludeFromReplay(packet))
                return;

            bool anyValid = false;
            double now = MonotonicClock.Seconds;
            for (int i = 0; i < Sessions.Count; i++)
            {
                if (!Sessions[i].Buffer.CheckExpiry(now))
                {
                    anyValid = true;
                    break;
                }
            }
            if (!anyValid)
                return;

            byte[] serialized;
            try
            {
                if (packet is IBulkablePacket)
                {
                    // Bulkable packets store body-only bytes in PacketSender's cachedBytes;
                    // replay needs standalone framed [packetId][body] bytes.
                    serialized = PacketSender.SerializePacketForSending(packet);
                }
                else
                {
                    nonBulkCachedBytes ??= PacketSender.SerializePacketForSending(packet);
                    serialized = nonBulkCachedBytes;
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[HotJoin] Failed to serialize broadcast {packet.GetType().Name}: {ex.Message}");
                return;
            }

            int packetId;
            try { packetId = PacketRegistry.GetPacketId(packet); }
            catch { packetId = 0; }
            bool isPriority = (sendType & PacketSendMode.Priority) != 0 || packet is IPriorityPacket;

            for (int i = 0; i < Sessions.Count; i++)
            {
                var s = Sessions[i];
                if (s.Buffer.IsInvalidated)
                    continue;
                int prevCount = s.Buffer.Count;
                int prevBytes = s.Buffer.TotalBytes;
                if (!s.Buffer.TryEnqueue(serialized, packetId, isPriority, now))
                {
                    s.ExpiryLogged = true;
                    string safeName = DedicatedHealthFormatter.SanitizeInline(s.PlayerName, 40, $"Player#{s.InitialRequesterId}");
                    DebugConsole.LogWarning(string.Format(
                        CultureInfo.InvariantCulture,
                        "[HotJoin] Session for conn={0} ('{1}') invalidated after {2:F2}s ({3}: {4}, bufferedPackets={5}, bufferedBytes={6}); will fall back to fresh snapshot on Ready.",
                        s.InitialRequesterId,
                        safeName,
                        Math.Max(0.0, now - s.CreatedAt),
                        s.Buffer.InvalidReason,
                        DedicatedHealthFormatter.SanitizeInline(s.Buffer.InvalidDetail, 120),
                        prevCount,
                        prevBytes));
                }
            }
        }

        /// <summary>
        /// Called on Host when a client reports <see cref="ClientReadyState.Ready"/>.
        /// If a valid hot-join session exists, replays all buffered reliable broadcasts in FIFO order
        /// inside a brief micro-barrier and triggers immediate catch-up sync for that client.
        /// If the session overflowed/expired/invalidated, sets <paramref name="requiresFallbackSnapshot"/> = true.
        /// </summary>
        public static bool TryCompleteOnClientReady(ulong clientId, string? playerName, out bool replayed, out bool requiresFallbackSnapshot)
        {
            replayed = false;
            requiresFallbackSnapshot = false;

            if ((Sessions.Count == 0 && FallbackTombstones.Count == 0) || !MultiplayerSession.IsHost)
                return false;

            PlayerIdentityService.TryGetPlayerKey(clientId, out string key);
            int idx = FindSessionIndex(clientId, key, playerName);
            if (idx < 0)
            {
                int tombIdx = FindTombstoneIndex(clientId, key, playerName);
                if (tombIdx >= 0)
                {
                    var tomb = FallbackTombstones[tombIdx];
                    FallbackTombstones.RemoveAt(tombIdx);
                    DebugConsole.LogWarning($"[HotJoin] Late reconnect for conn={clientId} ('{DedicatedHealthFormatter.SanitizeInline(playerName, 40)}') matched fallback tombstone (reason={tomb.Reason}, age={Math.Max(0.0, MonotonicClock.Seconds - tomb.CreatedAt):F1}s); requesting fresh snapshot.");
                    requiresFallbackSnapshot = true;
                    return true;
                }
                return false;
            }

            var session = Sessions[idx];
            Sessions.RemoveAt(idx);
            RemoveTombstonesFor(clientId, key, playerName);

            double now = MonotonicClock.Seconds;
            double totalDurationSec = Math.Max(0.0, now - session.CreatedAt);
            if (!session.Buffer.TryDrainAll(now, out var entries))
            {
                DebugConsole.LogWarning(string.Format(
                    CultureInfo.InvariantCulture,
                    "[HotJoin] Session for conn={0} ('{1}') invalid after {2:F2}s ({3}: {4}); triggering fallback snapshot.",
                    clientId,
                    session.PlayerName,
                    totalDurationSec,
                    session.Buffer.InvalidReason,
                    session.Buffer.InvalidDetail));
                requiresFallbackSnapshot = true;
                return true;
            }

            if (!MultiplayerSession.ConnectedPlayers.TryGetValue(clientId, out var player) || player?.Connection == null)
                return true;

            // Synchronous single-frame ordered replay burst on Unity's main thread (simulation cannot tick during
            // this method): wake dedicated idle FPS without calling SpeedControlScreen.Pause/Unpause so live
            // online teammates never see pause-icon blinks or keyboard focus steals.
            var barrierSw = Stopwatch.StartNew();
            WorldTimelineService.WakeDedicatedForOperationalHold();
            _isReplaying = true;
            int sentCount = 0;
            int failedCount = 0;
            long replayedBytes = 0;
            try
            {
                PacketSender.FlushAllPendingBulkPackets(player.Connection);

                for (int i = 0; i < entries.Count; i++)
                {
                    var entry = entries[i];
                    // Always send replay bursts on the single ordered Reliable channel (Channel 0) so
                    // priority and non-priority mutations can never overtake each other across LiteNetLib channels.
                    if (PacketSender.SendRawReplayBytesToPlayer(clientId, entry.Payload, PacketSendMode.Reliable))
                    {
                        sentCount++;
                        replayedBytes += entry.Payload != null ? entry.Payload.Length : 0;
                    }
                    else
                    {
                        failedCount++;
                    }
                }

                if (failedCount > 0)
                {
                    // Never silently promote a client that dropped replay mutations: trigger a fresh snapshot!
                    requiresFallbackSnapshot = true;
                    replayed = false;
                }
                else
                {
                    // Immediate state catch-up for ONLY the joining client (WorldTimelineState.OnClientReady,
                    // ConduitFlowSyncer, and SolidConduitSyncer run right after in ClientReadyStatusPacket).
                    OxySyncManager.SendDirtyCatchUpToPlayer(clientId);
                    CellDeltaSyncer.ForceViewportCatchUpForPlayer(clientId);
                    ClearFallbackRetryCount(clientId, key, playerName);
                    replayed = true;
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[HotJoin] Replay failed for conn={clientId}: {ex}");
                requiresFallbackSnapshot = true;
                replayed = false;
            }
            finally
            {
                _isReplaying = false;
            }

            double barrierMs = barrierSw.Elapsed.TotalMilliseconds;
            DedicatedDiagnostics.GetPeerEndpointAndRtt(clientId, out string ip, out int rttMs, out _);
            string safePlayerName = DedicatedHealthFormatter.SanitizeInline(player.PlayerName, 40, $"Player#{clientId}");
            if (requiresFallbackSnapshot)
            {
                DebugConsole.LogWarning(string.Format(
                    CultureInfo.InvariantCulture,
                    "[HotJoin] Replay aborted for conn={0} ('{1}') ip={2} rttMs={3}: duration={4:F2}s barrierMs={5:F1} replayed={6}/{7} ({8:F1} KiB) failed={9} fallback=True.",
                    clientId,
                    safePlayerName,
                    ip,
                    rttMs,
                    totalDurationSec,
                    barrierMs,
                    sentCount,
                    entries.Count,
                    replayedBytes / 1024.0,
                    failedCount));
            }
            else
            {
                DebugConsole.Log(string.Format(
                    CultureInfo.InvariantCulture,
                    "[HotJoin] Promoted conn={0} ('{1}') ip={2} rttMs={3} to Live: duration={4:F2}s barrierMs={5:F1} replayed={6}/{7} ({8:F1} KiB) failed={9} fallback=False.",
                    clientId,
                    safePlayerName,
                    ip,
                    rttMs,
                    totalDurationSec,
                    barrierMs,
                    sentCount,
                    entries.Count,
                    replayedBytes / 1024.0,
                    failedCount));
            }
            return true;
        }

        private static bool IsReliableBroadcast(IPacket packet, PacketSendMode sendType)
        {
            if (packet is ILatencySensitivePacket)
                return false;
            if ((sendType & PacketSendMode.NoDelay) != 0)
                return false;
            return (sendType & PacketSendMode.Reliable) != 0;
        }

        private static bool ShouldExcludeFromReplay(IPacket packet)
        {
            // Transient non-state packets + periodic full-state dumps / join-snapshot-covered state that
            // are immediately pushed fresh on Ready (cuts 60-180s buffer size by 10x-30x with zero desync).
            if (packet is ChatMessagePacket
                || packet is ChatHistorySyncPacket
                || packet is PlayerCursorPacket
                || packet is PingPacket
                || packet is TrailPointsPacket
                || packet is TrailDeletePacket
                || packet is ThoughtBubblePacket
                || packet is DreamBubblePacket
                || packet is SaveFileRequestPacket
                || packet is SaveFileChunkPacket
                || packet is SecureTransferPacket
                || packet is TcpTransferStartPacket
                || packet is ChunkedPacket
                || packet is ClientReadyStatusPacket
                || packet is ClientReadyStatusUpdatePacket
                || packet is AllClientsReadyPacket
                || packet is SyncProgressPacket
                || packet is GameStateRequestPacket
                || packet is HardSyncPacket
                || packet is HardSyncCompletePacket
                || packet is HostReloadingPacket
                || packet is WorldTimelineNoticePacket
                || packet is WorldTimelineStatePacket
                || packet is WorldCyclePacket
                || packet is ResourceCountPacket
                || packet is DiagnosticPacket
                || packet is EntityDigestPacket
                || packet is StorageDigestPacket
                || packet is CellDigestRequestPacket
                || packet is CellDigestReplyPacket
                || packet is SyncVarPacket
                || packet is SyncVarBatchPacket
                || packet is BuildingStatePacket
                || packet is DiggingStatePacket
                || packet is ChoreStatePacket
                || packet is LogicStatePacket
                || packet is OperationalStatePacket
                || packet is PlayAnimPacket
                || packet is ConduitContentsPacket
                || packet is SolidConduitContentsPacket
                || packet is SuitTankSyncPacket
                || packet is BuildingVisualStatePacket
                || packet is AttributeLevelsSyncPacket
                || packet is SingleWorldSwapChunkPacket
                || packet is SingleWorldSwapAckPacket)
            {
                return true;
            }

            if (packet is WorldUpdatePacket && CellDeltaSyncer.Enabled)
                return true;

            if (packet is ClientRpcPacket rpc && (rpc.NetId == OxySyncChatNetId || rpc.NetId == GameSpeedSyncerNetId))
                return true;

            return false;
        }

        private static bool MatchesIdentity(ulong targetId, string? targetKey, string? targetName, ulong entryId, string entryKey, string entryName)
        {
            bool hasTargetKey = !string.IsNullOrEmpty(targetKey);
            bool hasEntryKey = !string.IsNullOrEmpty(entryKey);
            if (hasTargetKey && hasEntryKey)
                return string.Equals(targetKey, entryKey, StringComparison.Ordinal);
            if (targetId != 0 && entryId == targetId)
                return true;
            if (!string.IsNullOrEmpty(targetName) && !string.IsNullOrEmpty(entryName)
                && string.Equals(targetName, entryName, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return false;
        }

        private static void RemoveExistingFor(ulong clientId, string? playerKey, string? playerName)
        {
            for (int i = Sessions.Count - 1; i >= 0; i--)
            {
                var s = Sessions[i];
                if (MatchesIdentity(clientId, playerKey, playerName, s.InitialRequesterId, s.PlayerKey, s.PlayerName))
                {
                    s.Buffer.Close();
                    Sessions.RemoveAt(i);
                }
            }
        }

        private static void RemoveTombstonesFor(ulong clientId, string? playerKey, string? playerName)
        {
            for (int i = FallbackTombstones.Count - 1; i >= 0; i--)
            {
                var t = FallbackTombstones[i];
                if (MatchesIdentity(clientId, playerKey, playerName, t.InitialRequesterId, t.PlayerKey, t.PlayerName))
                    FallbackTombstones.RemoveAt(i);
            }
        }

        private static int FindTombstoneIndex(ulong clientId, string? playerKey, string? playerName)
        {
            if (!string.IsNullOrEmpty(playerKey))
            {
                for (int i = FallbackTombstones.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrEmpty(FallbackTombstones[i].PlayerKey)
                        && string.Equals(FallbackTombstones[i].PlayerKey, playerKey, StringComparison.Ordinal))
                        return i;
                }
            }

            if (!string.IsNullOrEmpty(playerName))
            {
                for (int i = FallbackTombstones.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrEmpty(playerKey) && !string.IsNullOrEmpty(FallbackTombstones[i].PlayerKey))
                        continue;
                    if (!string.IsNullOrEmpty(FallbackTombstones[i].PlayerName)
                        && string.Equals(FallbackTombstones[i].PlayerName, playerName, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            if (clientId != 0)
            {
                for (int i = FallbackTombstones.Count - 1; i >= 0; i--)
                {
                    if (FallbackTombstones[i].InitialRequesterId == clientId)
                        return i;
                }
            }
            return -1;
        }

        private static int FindSessionIndex(ulong clientId, string? playerKey, string? playerName)
        {
            if (!string.IsNullOrEmpty(playerKey))
            {
                for (int i = Sessions.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrEmpty(Sessions[i].PlayerKey)
                        && string.Equals(Sessions[i].PlayerKey, playerKey, StringComparison.Ordinal))
                        return i;
                }
            }

            if (!string.IsNullOrEmpty(playerName))
            {
                for (int i = Sessions.Count - 1; i >= 0; i--)
                {
                    // Never clobber another player's session when both sides carry distinct PlayerKeys.
                    if (!string.IsNullOrEmpty(playerKey) && !string.IsNullOrEmpty(Sessions[i].PlayerKey))
                        continue;
                    if (!string.IsNullOrEmpty(Sessions[i].PlayerName)
                        && string.Equals(Sessions[i].PlayerName, playerName, StringComparison.OrdinalIgnoreCase))
                        return i;
                }
            }

            if (clientId != 0)
            {
                for (int i = Sessions.Count - 1; i >= 0; i--)
                {
                    if (Sessions[i].InitialRequesterId == clientId)
                        return i;
                }
            }

            return -1;
        }
    }
}
