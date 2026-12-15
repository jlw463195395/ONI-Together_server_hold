using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Transfer;
using ONI_Together.Networking.Transport.External;
using ONI_Together.Networking.Transport.Lan;
using ONI_Together.Networking.Transport.Steamworks;
using Steamworks;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using Shared.Profiling;
using Shared.ServerMode;
using Shared.Time;
using ONI_Together.Menus;
using ONI_Together.ServerMode;
using ONI_Together.SharedUniverse;

namespace ONI_Together.Networking.Packets.World
{
	public class SaveFileRequestPacket : IPacket, IPriorityPacket, IAllowedWithoutWorldPacket
	{
		public ulong Requester;

		public const float SAVE_DATA_SEND_DELAY = 0.05f;

		private static bool _snapshotInProgress;
		private static int _snapshotGeneration;
		private static bool _activeSnapshotUsesHotJoin;
		private static bool _activeSnapshotHoldsJoiningLock;
		private static double _activeSnapshotStartedAt;
		private static ulong _activeSnapshotPrimaryRequesterId;
		private static string _activeSnapshotPrimaryPlayerKey = string.Empty;
		private static JoinReplayManager.Session _activeSnapshotReplayTemplate;
		private static readonly List<ulong> _coalescedRequesters = new List<ulong>();
		private static readonly List<ulong> _pendingStandardPauseRequesters = new List<ulong>();

		public static bool IsSnapshotInProgress => _snapshotInProgress;

		/// <summary>Clears any in-flight snapshot batch state across session teardown / QuickSL reload.</summary>
		public static void ResetOnSessionClear()
		{
			_snapshotGeneration++;
			_snapshotInProgress = false;
			_activeSnapshotUsesHotJoin = false;
			_activeSnapshotHoldsJoiningLock = false;
			_activeSnapshotStartedAt = 0.0;
			_activeSnapshotPrimaryRequesterId = 0;
			_activeSnapshotPrimaryPlayerKey = string.Empty;
			_activeSnapshotReplayTemplate = null;
			_coalescedRequesters.Clear();
			_pendingStandardPauseRequesters.Clear();
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(Requester);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			Requester = reader.ReadUInt64();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
				return;

			ulong requester = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : Requester;
			DebugConsole.Log($"[Packets/SaveFileRequest] Received request from {requester}");
			SendSaveFile(requester, forceStandardPause: false);
		}

		public static void SendSaveFile(ulong requester, bool forceStandardPause = false)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
				return;

			string playerName = string.Empty;
			PlayerIdentityService.TryGetPlayerKey(requester, out string playerKey);
			if (MultiplayerSession.ConnectedPlayers.TryGetValue(requester, out var player))
			{
				playerName = player.PlayerName ?? string.Empty;
				ReadyManager.SetPlayerReadyState(player, Networking.States.ClientReadyState.Loading);
				NetworkConfig.TransportServer?.MarkClientLoading(requester, player.PlayerName);
			}

			// Coalesce concurrent join requests arriving while an async snapshot capture/compression is already in flight.
			if (_snapshotInProgress)
			{
				// P1-9: Never coalesce a forceStandardPause fallback request onto a non-paused (hot-join or empty-direct) snapshot!
				// Queue it so it runs cleanly with full standard-pause barrier right after the active batch completes.
				if (forceStandardPause && !_activeSnapshotHoldsJoiningLock)
				{
					if (!_pendingStandardPauseRequesters.Contains(requester))
						_pendingStandardPauseRequesters.Add(requester);
					DebugConsole.Log($"[SaveFileRequest] Deferred forceStandardPause request from {requester} until active hot-join snapshot completes (queued={_pendingStandardPauseRequesters.Count}).");
					return;
				}

				if (!_coalescedRequesters.Contains(requester))
					_coalescedRequesters.Add(requester);
				if (_activeSnapshotUsesHotJoin && _activeSnapshotReplayTemplate != null)
					JoinReplayManager.BeginCoalescedSession(requester, playerKey, playerName, _activeSnapshotReplayTemplate);
				ONI_Together.Networking.Synchronization.CellDeltaSyncer.ShareTransferBaseline(
					_activeSnapshotPrimaryRequesterId,
					_activeSnapshotPrimaryPlayerKey,
					requester,
					playerKey);
				DebugConsole.Log($"[SaveFileRequest] Coalesced concurrent join request from {requester} into active snapshot batch (batch={_coalescedRequesters.Count}).");
				return;
			}

			bool dedicated = MultiplayerSession.IsDedicatedServer;
			// On Dedicated Server with HotJoinEnabled (and not a forced standard-pause fallback), ALWAYS open
			// a JoinReplaySession even if no other player is currently unpaused: if nobody wakes up, the buffer
			// stays 0 bytes (zero overhead); if another player presses Space while this client loads, zero
			// world mutations are missed!
			bool useHotJoin = !forceStandardPause
				&& dedicated
				&& DedicatedServerConfig.Current.HotJoinEnabled;
			bool hasOtherRunningPlayers = dedicated && JoinReplayManager.HasOtherActiveRunningPlayers(requester);
			bool useEmptyDedicatedDirect = !forceStandardPause
				&& dedicated
				&& !useHotJoin
				&& !hasOtherRunningPlayers;
			bool holdJoiningLock = !useHotJoin && !useEmptyDedicatedDirect;

			int generation = ++_snapshotGeneration;
			_snapshotInProgress = true;
			_activeSnapshotUsesHotJoin = useHotJoin;
			_activeSnapshotHoldsJoiningLock = holdJoiningLock;
			_activeSnapshotStartedAt = MonotonicClock.Seconds;
			_activeSnapshotPrimaryRequesterId = requester;
			_activeSnapshotPrimaryPlayerKey = playerKey ?? string.Empty;
			_activeSnapshotReplayTemplate = null;
			_coalescedRequesters.Clear();
			_coalescedRequesters.Add(requester);

			if (holdJoiningLock)
			{
				MultiplayerPauseHold.Acquire(PauseHoldReason.Joining, $"save requested by {requester}");
				MultiplayerOverlay.Show(STRINGS.UI.MP_OVERLAY.HOST.SEND_SAVE_FILE);
			}
			else if (useHotJoin)
			{
				// Serialization runs synchronously on Unity's main thread (simulation cannot advance during Save);
				// only wake dedicated idle FPS without calling SpeedControlScreen.Pause/Unpause so live teammates
				// never see pause blinks or keyboard focus steals. Open the replay session strictly AFTER Save
				// finishes via onSerialized so serialization-time broadcasts are never duplicated.
				WorldTimelineService.WakeDedicatedForOperationalHold();
			}

			bool dispatchedAsync = false;
			bool failedSync = false;
			try
			{
				SaveHelper.CaptureJoinSnapshotAsync(
					requester,
					playerKey,
					onSuccess: (fileName, data) => CompleteSnapshotDelivery(generation, fileName, data),
					onError: ex => FailSnapshotDelivery(generation, ex),
					onSerialized: useHotJoin
						? () => { _activeSnapshotReplayTemplate = JoinReplayManager.BeginSession(requester, playerKey, playerName); }
						: (System.Action)null);

				dispatchedAsync = true;
			}
			catch (Exception ex)
			{
				failedSync = true;
				DebugConsole.LogError($"[SaveFileRequest] Snapshot capture threw for {requester}: {ex}");
				FailSnapshotDelivery(generation, ex);
			}
			finally
			{
				if (!useHotJoin && !dispatchedAsync && !failedSync && holdJoiningLock)
				{
					ReleaseFailedJoinLock("unexpected abort");
				}
			}
		}

		private static void CompleteSnapshotDelivery(int generation, string fileName, byte[] data)
		{
			if (generation != _snapshotGeneration)
				return;

			var batch = new List<ulong>(_coalescedRequesters);
			bool heldJoining = _activeSnapshotHoldsJoiningLock;
			bool usedHotJoin = _activeSnapshotUsesHotJoin;
			double captureSec = _activeSnapshotStartedAt > 0.0 ? Math.Max(0.0, MonotonicClock.Seconds - _activeSnapshotStartedAt) : 0.0;
			_coalescedRequesters.Clear();
			_activeSnapshotPrimaryRequesterId = 0;
			_activeSnapshotPrimaryPlayerKey = string.Empty;
			_activeSnapshotReplayTemplate = null;
			_activeSnapshotUsesHotJoin = false;
			_activeSnapshotHoldsJoiningLock = false;
			_activeSnapshotStartedAt = 0.0;
			_snapshotInProgress = false;

			if (!MultiplayerSession.IsHost || data == null || data.Length == 0)
			{
				if (usedHotJoin)
				{
					for (int i = 0; i < batch.Count; i++)
						JoinReplayManager.CancelSession(batch[i]);
				}
				if (heldJoining)
					ReleaseFailedJoinLock("host stopped or empty snapshot");
				DrainPendingStandardPauseRequests();
				return;
			}

			int delivered = 0;
			for (int i = 0; i < batch.Count; i++)
			{
				ulong reqId = batch[i];
				if (!MultiplayerSession.ConnectedPlayers.ContainsKey(reqId))
				{
					if (usedHotJoin)
						JoinReplayManager.CancelSession(reqId);
					continue;
				}
				try
				{
					SendSaveDataToPlayer(reqId, fileName, data);
					delivered++;
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[SaveFileRequest] Failed delivering snapshot '{fileName}' to {reqId}: {ex}");
					if (usedHotJoin)
						JoinReplayManager.CancelSession(reqId);
				}
			}

			DebugConsole.Log(string.Format(
				CultureInfo.InvariantCulture,
				"[SaveFileRequest] Snapshot '{0}' ({1:F1} KiB) captured in {2:F2}s mode={3} targets={4} delivered={5}",
				fileName,
				data.Length / 1024.0,
				captureSec,
				usedHotJoin ? "hot-join" : (heldJoining ? "standard-pause" : "empty-direct"),
				batch.Count,
				delivered));

			if (delivered == 0 && heldJoining)
				ReleaseFailedJoinLock("no connected joiner received snapshot");

			DrainPendingStandardPauseRequests();
		}

		private static void DrainPendingStandardPauseRequests()
		{
			if (_snapshotInProgress || _pendingStandardPauseRequesters.Count == 0 || !MultiplayerSession.IsHost)
				return;

			while (_pendingStandardPauseRequesters.Count > 0)
			{
				ulong nextRequester = _pendingStandardPauseRequesters[0];
				_pendingStandardPauseRequesters.RemoveAt(0);
				if (!MultiplayerSession.ConnectedPlayers.ContainsKey(nextRequester))
					continue;
				SendSaveFile(nextRequester, forceStandardPause: true);
				// Any remaining entries in _pendingStandardPauseRequesters will coalesce into this standard-pause batch.
				while (_snapshotInProgress && _pendingStandardPauseRequesters.Count > 0)
				{
					ulong coalesced = _pendingStandardPauseRequesters[0];
					_pendingStandardPauseRequesters.RemoveAt(0);
					if (MultiplayerSession.ConnectedPlayers.ContainsKey(coalesced))
						SendSaveFile(coalesced, forceStandardPause: true);
				}
				break;
			}
		}

		private static void FailSnapshotDelivery(int generation, Exception ex)
		{
			if (generation != _snapshotGeneration)
				return;

			var batch = new List<ulong>(_coalescedRequesters);
			bool heldJoining = _activeSnapshotHoldsJoiningLock;
			bool usedHotJoin = _activeSnapshotUsesHotJoin;
			_coalescedRequesters.Clear();
			_activeSnapshotPrimaryRequesterId = 0;
			_activeSnapshotPrimaryPlayerKey = string.Empty;
			_activeSnapshotReplayTemplate = null;
			_activeSnapshotUsesHotJoin = false;
			_activeSnapshotHoldsJoiningLock = false;
			_activeSnapshotStartedAt = 0.0;
			_snapshotInProgress = false;

			DebugConsole.LogError($"[SaveFileRequest] Failed to capture/compress save file: {ex}");

			if (usedHotJoin)
			{
				for (int i = 0; i < batch.Count; i++)
					JoinReplayManager.CancelSession(batch[i]);
			}
			if (heldJoining)
				ReleaseFailedJoinLock(ex?.Message ?? "snapshot failed");

			DrainPendingStandardPauseRequests();
		}

		private static void ReleaseFailedJoinLock(string reason)
		{
			try { MultiplayerPauseHold.Release(PauseHoldReason.Joining, $"save transfer failed: {reason}"); }
			catch { }
			try { MultiplayerOverlay.Close(); }
			catch { }
			try { ReadyManager.RefreshReadyState(); }
			catch { }
		}

		private static void SendSaveDataToPlayer(ulong requester, string fileName, byte[] data)
		{
			// The active transport decides whether it offers a direct TCP save
			// path by returning a valid GetFileTransferPort(). Otherwise the save
			// uses the normal chunked packet path.
			if (TrySendViaTcp(requester, fileName, data))
			{
				return;
			}

			CoroutineRunner.RunOne(StreamChunks(data, fileName, requester));
		}

		public static void SendSaveFileViaUdp(ulong requester)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
				return;

			try
			{
				// Reuse the already-captured pending TCP save buffer when available instead of
				// triggering a second full-world save freeze; fall back to a fresh save otherwise.
				string fileName = null;
				byte[] data = null;
				bool reusedPending = false;
				var tcpServer = GetTcpTransferServer();
				if (tcpServer != null && tcpServer.TryTakePendingTransfer(requester, out fileName, out data))
				{
					reusedPending = true;
				}
				else
				{
					tcpServer?.CancelTransfer(requester);

					// P1-9: Cached TCP snapshot expired/missing -> re-capturing a fresh save means any older
					// JoinReplaySession for this client is from an earlier world tick! Re-anchor or cancel it
					// cleanly BEFORE taking the fresh save so replay never duplicates/corrupts world state.
					PlayerIdentityService.TryGetPlayerKey(requester, out string playerKey);
					string playerName = MultiplayerSession.ConnectedPlayers.TryGetValue(requester, out var p)
						? (p?.PlayerName ?? string.Empty)
						: string.Empty;
					bool hadHotJoin = JoinReplayManager.IsHotJoinActiveFor(requester, playerName);
					if (hadHotJoin)
					{
						WorldTimelineService.WakeDedicatedForOperationalHold();
						string name = SaveHelper.WorldName;
						data = SaveHelper.CaptureIsolatedSaveBytes(
							requester,
							playerKey,
							onSerialized: () => JoinReplayManager.BeginSession(requester, playerKey, playerName));
						fileName = name + ".sav";
					}
					else
					{
						JoinReplayManager.CancelSession(requester, playerKey, playerName);
						string name = SaveHelper.WorldName;
						data = SaveHelper.CaptureIsolatedSaveBytes(requester, playerKey);
						fileName = name + ".sav";
					}
				}

				DebugConsole.Log(string.Format(
					CultureInfo.InvariantCulture,
					"[SaveFileRequest] Starting UDP fallback transfer for '{0}' ({1:F1} KiB, source={2}) to conn={3}",
					fileName,
					(data?.Length ?? 0) / 1024.0,
					reusedPending ? "cached-tcp" : "fresh-save",
					requester));
				CoroutineRunner.RunOne(StreamChunks(data, fileName, requester));
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[SaveFileRequest] Failed to send save file via UDP fallback: {ex}");
				JoinReplayManager.CancelSession(requester);
				ReleaseFailedJoinLock($"udp fallback failed: {ex.Message}");
			}
		}

        public static int SendSaveFileToAll()
        {
	        using var _ = Profiler.Scope();

            if (!MultiplayerSession.IsHost)
                return 0;

            bool hasRemoteClients = false;
            foreach (var player in MultiplayerSession.ConnectedPlayers)
            {
                if (player.Key != MultiplayerSession.HostUserID)
                {
                    hasRemoteClients = true;
                    break;
                }
            }
            if (!hasRemoteClients)
                return 0;

            try
            {
                string fileName = SaveHelper.WorldName + ".sav";
                byte[] data = SaveHelper.GetWorldSave(0);

                foreach (var player in MultiplayerSession.ConnectedPlayers)
                {
                    if (player.Key == MultiplayerSession.HostUserID)
                        continue;

                    ReadyManager.SetPlayerReadyState(player.Value, Networking.States.ClientReadyState.Loading);
                    NetworkConfig.TransportServer?.MarkClientLoading(player.Key, player.Value.PlayerName);
                    SendSaveDataToPlayer(player.Key, fileName, data);
                }

                return data.Length;
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[SaveFileRequest] Failed to broadcast save file: {ex}");
                return 0;
            }
        }


        private static TcpFileTransferServer GetTcpTransferServer()
        {
            switch (NetworkConfig.TransportServer)
            {
                case LiteNetLibServer lanServer:
                    return lanServer.TcpTransfer;
                case ExternalTransportServer externalServer:
                    return externalServer.TcpTransfer;
                default:
                    return null;
            }
        }

        private static bool TrySendViaTcp(ulong requester, string fileName, byte[] data)
        {
            using var _ = Profiler.Scope();

            TcpFileTransferServer server = GetTcpTransferServer();
            if (server == null || server.Port <= 0)
                return false;

            string token = server.QueueTransfer(requester, fileName, data);
            var startPacket = new TcpTransferStartPacket
            {
                TcpPort = server.Port,
                FileName = fileName,
                FileSize = data.Length,
                ClientId = requester,
                Token = token
            };

            if (!PacketSender.SendToPlayer(requester, startPacket))
            {
                server.CancelTransfer(requester);
                DebugConsole.LogWarning(
                    $"[SaveFileRequest] Could not send TCP start packet to {requester}. Falling back to packets.");
                return false;
            }

            DedicatedDiagnostics.GetPeerEndpointAndRtt(requester, out string peerIp, out int peerRttMs);
            DebugConsole.Log(
                $"[SaveFileRequest] Initiated TCP transfer for '{fileName}' ({data.Length} bytes) to conn={requester} ip={peerIp} rttMs={peerRttMs} on port {server.Port}.");
            return true;
        }


        private static IEnumerator StreamChunks(byte[] data, string fileName, ulong steamID)
		{
			using var _ = Profiler.Scope();

			int chunkSize = SaveHelper.SAVEFILE_CHUNKSIZE_KB * 1024;
			int totalChunks = (int)Math.Ceiling((double)data.Length / chunkSize);

			// Optimization: Send multiple chunks per frame to maximize throughput
			// 2 chunks * 256KB = 512KB per frame. At 60FPS -> ~30MB/s theoretical max.
			int chunksPerFrame = 2;
			int chunksSentThisFrame = 0;
			var streamSw = Stopwatch.StartNew();

			DebugConsole.Log($"[SaveFileRequest] Starting SECURE transfer of '{fileName}' ({Utils.FormatBytes(data.Length)}) to {steamID} in {totalChunks} chunks.");

			// SUA IDEIA: Registra transferência no manager para rastrear ACKs
			string transferId = fileName.Replace(" ", "_").Replace(".sav", "");
			SaveFileTransferManager.StartTransfer(steamID, transferId, fileName, data, chunkSize);

			int consecutiveSendFailures = 0;
			const int maxConsecutiveSendFailures = 600;
			for (int offset = 0; offset < data.Length; /* increments manually */)
			{
				if (!MultiplayerSession.IsHost || !MultiplayerSession.ConnectedPlayers.ContainsKey(steamID))
				{
					double abortSec = Math.Max(0.001, streamSw.Elapsed.TotalSeconds);
					double abortKbps = DedicatedHealthFormatter.ComputeKBps(offset, abortSec);
					DebugConsole.LogWarning(string.Format(
						CultureInfo.InvariantCulture,
						"[SaveFileRequest] Aborting UDP transfer '{0}' to conn={1}: host stopped or client disconnected (sent={2}/{3}, duration={4:F2}s, throughput={5:F1}KB/s).",
						transferId,
						steamID,
						offset,
						data.Length,
						abortSec,
						abortKbps));
					SaveFileTransferManager.ForgetPlayer(steamID);
					yield break;
				}

				// Backpressure against live reliable queue depth so UDP save fallback never starves active teammates.
				if (NetworkConfig.TransportServer != null
					&& NetworkConfig.TransportServer.TryGetPeerMetrics(steamID, out int _, out int reliableDepth)
					&& reliableDepth >= 64)
				{
					chunksSentThisFrame = 0;
					yield return null;
					continue;
				}

				int size = Math.Min(chunkSize, data.Length - offset);
				byte[] chunk = new byte[size];
				Buffer.BlockCopy(data, offset, chunk, 0, size);

				var chunkPacket = new SaveFileChunkPacket
				{
					FileName = fileName,
					Offset = offset,
					TotalSize = data.Length,
					Chunk = chunk
				};

				// Wrap in secure transfer packet and send on BulkTransfer Channel 2 (never blocking Channel 1 control/chat!).
				var securePacket = new SecureTransferPacket
				{
					SequenceNumber = offset / chunkSize,  // Calculate chunk index from offset
					TransferId = fileName.Replace(" ", "_").Replace(".sav", ""),
					PayloadBytes = SecureTransferPacket.SerializeSaveFileChunk(chunkPacket)
				};

				bool success = PacketSender.SendToPlayer(steamID, securePacket, PacketSendMode.ReliableImmediateBulkTransfer);

				if (success)
				{
					consecutiveSendFailures = 0;
					// SUA IDEIA: Marca chunk como enviado no sistema ACK
					int chunkIndex = offset / chunkSize;
					SaveFileTransferManager.MarkChunkSent(steamID, transferId, chunkIndex);

					offset += chunkSize; // Only advance if sent successfully
					chunksSentThisFrame++;
					if (chunksSentThisFrame >= chunksPerFrame)
					{
						chunksSentThisFrame = 0;
						yield return null; // Wait for next frame
					}
				}
				else
				{
					consecutiveSendFailures++;
					if (consecutiveSendFailures >= maxConsecutiveSendFailures)
					{
						double abortSec = Math.Max(0.001, streamSw.Elapsed.TotalSeconds);
						double abortKbps = DedicatedHealthFormatter.ComputeKBps(offset, abortSec);
						DebugConsole.LogWarning(string.Format(
							CultureInfo.InvariantCulture,
							"[SaveFileRequest] Aborting UDP transfer '{0}' to conn={1} after {2} consecutive send failures (sent={3}/{4}, duration={5:F2}s, throughput={6:F1}KB/s).",
							transferId,
							steamID,
							consecutiveSendFailures,
							offset,
							data.Length,
							abortSec,
							abortKbps));
						SaveFileTransferManager.ForgetPlayer(steamID);
						yield break;
					}
					// Backpressure: Failed to send (buffer likely full). Wait and retry same offset.
					chunksSentThisFrame = 0;
					yield return null;
				}
			}

			double totalSec = Math.Max(0.001, streamSw.Elapsed.TotalSeconds);
			double totalKbps = DedicatedHealthFormatter.ComputeKBps(data.Length, totalSec);
			DebugConsole.Log(string.Format(
				CultureInfo.InvariantCulture,
				"[SaveFileRequest] SECURE UDP transfer complete for '{0}' to conn={1}: chunks={2} bytes={3} duration={4:F2}s throughput={5:F1}KB/s.",
				fileName,
				steamID,
				totalChunks,
				data.Length,
				totalSec,
				totalKbps));
		}

    }
}
