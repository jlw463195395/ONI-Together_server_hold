#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.OxySync.Packets;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.DuplicantActions;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using ONI_Together.ServerMode;
using Shared.Interfaces.Networking;
using Shared.OxySync;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Zero-disruption live in-place Home Planet rollback engine executed symmetrically on Host and
	/// every connected Client via a 5-phase multi-frame coroutine:
	///   Phase 1: Clean teardown of live Planet W (chores, conduits, storages, entities, per-world caches)
	///   Phase 2: 2-frame Unity OnDestroy/SimDLL drain + Grid flag scrub for W
	///   Phase 3: Apply historical SIMSAVE (Main/Disease/Backwall/Radiation) + Prefix (Visible/Spawnable/Damage) + 1-frame SimDLL drain
	///   Phase 4: Single-frame SaveLoadRoot.Load respawn of W's Pass 1 (SimCellOccupier) + Pass 2 entities with canonical InstanceID &amp; NetId
	///   Phase 5: 1-frame OnSpawn() yield + utility/conduit/entombed/spawner/fallingWater/bubble/unstableGround/spaceScanner/schedule/timeline/nav/room/renderer rebuild
	///
	/// Other planets (W_other) NEVER pause, NEVER reload, and online players on W_other experience
	/// zero disconnects, zero overlays, and zero interruption! Any exception on Host triggers immediate
	/// atomic fallback to <see cref="QuickCheckpointService.ReloadSplicedCheckpoint"/>; any failure on a
	/// Client triggers a solo zero-pause Hot-Join recovery for ONLY that client.
	/// </summary>
	internal static class LiveWorldSwapService
	{
		private static int _nextSwapId = 1;
		private static bool _isSwapRunning;
		private static readonly Queue<LiveWorldSwapPayload> _pendingClientSwaps = new Queue<LiveWorldSwapPayload>();

		// Host ACK tracking: briefly prevents unpausing planet W for up to MaxAckWaitSeconds while
		// connected clients receive & apply W's swap payload (other planets stay 100% unaffected).
		private sealed class PendingHostAckState
		{
			public int SwapId;
			public int WorldId;
			public WorldRect Rect;
			public double StartedAt;
			public HashSet<ulong> PendingClients = new HashSet<ulong>();
		}

		private const double MaxAckWaitSeconds = 10.0;
		private static readonly Dictionary<int, PendingHostAckState> _pendingAcksByWorld = new Dictionary<int, PendingHostAckState>();

		// Cached reflection accessors (resolved once, safe on both Moono .NET 10 and Mono).
		private static readonly AccessTools.FieldRef<SimCellOccupier, bool>? SimCellOccupierCallDestroyRef =
			TryFieldRef<SimCellOccupier, bool>("callDestroy");
		private static readonly MethodInfo? EntombedRemoveItemMethod =
			typeof(EntombedItemManager).GetMethod("RemoveItem", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly MethodInfo? EntombedPopulateVisualizersMethod =
			typeof(EntombedItemManager).GetMethod("PopulateEntombedItemVisualizers", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly MethodInfo? WorldGenAddSpawnableMethod =
			typeof(WorldGenSpawner).GetMethod("AddSpawnable", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly MethodInfo? UnstableGroundSpawnOldMethod =
			typeof(UnstableGroundManager).GetMethod("SpawnOld", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly FieldInfo? FallingWaterInstanceField =
			typeof(FallingWater).GetField("_instance", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
		private static readonly MethodInfo? GameStepTheSimMethod =
			typeof(Game).GetMethod("StepTheSim", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

		public static bool IsSwapInProgress => _isSwapRunning || LiveWorldSwapGuard.IsSwapping;

		public static int AllocateSwapId() => System.Threading.Interlocked.Increment(ref _nextSwapId);

		public static void ResetOnLevelLoad()
		{
			_isSwapRunning = false;
			_pendingClientSwaps.Clear();
			_pendingAcksByWorld.Clear();
			LiveWorldSwapGuard.EndSwap();
		}

		public static bool HasAnyPendingClientAcks => _pendingAcksByWorld.Count > 0;

		public static bool IsClientPendingSwapForWorld(ulong clientId, int worldId)
		{
			if (_pendingAcksByWorld.Count == 0 || worldId < 0)
				return false;
			if (!_pendingAcksByWorld.TryGetValue(worldId, out var state))
				return false;
			if (state.PendingClients.Count == 0 || MonotonicClock.Seconds - state.StartedAt > MaxAckWaitSeconds)
			{
				_pendingAcksByWorld.Remove(worldId);
				return false;
			}
			return state.PendingClients.Contains(clientId);
		}

		public static bool IsClientPendingSwapForCell(ulong clientId, int cell)
		{
			if (_pendingAcksByWorld.Count == 0 || !Grid.IsValidCell(cell))
				return false;
			int worldId = Grid.WorldIdx[cell];
			return worldId != byte.MaxValue && IsClientPendingSwapForWorld(clientId, worldId);
		}

		public static bool IsClientPendingSwapForChunk(ulong clientId, int chunk, int gridWidth)
		{
			if (_pendingAcksByWorld.Count == 0 || chunk < 0 || gridWidth <= 0)
				return false;
			double now = MonotonicClock.Seconds;
			foreach (var kv in _pendingAcksByWorld)
			{
				var state = kv.Value;
				if (state.PendingClients.Count == 0 || now - state.StartedAt > MaxAckWaitSeconds)
					continue;
				if (state.PendingClients.Contains(clientId) && state.Rect.IntersectsChunk(chunk, gridWidth))
					return true;
			}
			return false;
		}

		private static readonly Dictionary<Type, Func<object, int>?> PacketNetIdExtractorCache = new Dictionary<Type, Func<object, int>?>();
		private static readonly string[] PacketNetIdFieldNames =
		{
			"NetId", "NetID", "MinionNetId", "TargetNetId", "EntityNetId", "BuildingNetId", "ObjectNetId", "WorkerNetId"
		};

		private static int ExtractPacketNetId(IPacket packet)
		{
			var type = packet.GetType();
			if (!PacketNetIdExtractorCache.TryGetValue(type, out var getter))
			{
				FieldInfo? field = null;
				for (int i = 0; i < PacketNetIdFieldNames.Length; i++)
				{
					var f = type.GetField(PacketNetIdFieldNames[i], BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
					if (f != null && f.FieldType == typeof(int))
					{
						field = f;
						break;
					}
				}
				if (field != null)
				{
					var captured = field;
					getter = pkt => (int)captured.GetValue(pkt);
				}
				PacketNetIdExtractorCache[type] = getter;
			}
			return getter != null ? getter(packet) : 0;
		}

		public static bool IsClientPendingSwapForNetId(ulong clientId, int netId)
		{
			if (_pendingAcksByWorld.Count == 0 || netId == 0)
				return false;
			if (!NetworkIdentityRegistry.TryGetQuiet(netId, out var identity))
			{
				// During host swap phases (teardown or Phase 4/5 OnSpawn before NetworkIdentity.OnSpawn registers),
				// an unregistered NetId belongs to the swapping world; hold it for clients pending that world's swap.
				return LiveWorldSwapGuard.IsSwapping
					&& IsClientPendingSwapForWorld(clientId, LiveWorldSwapGuard.SwappingWorldId);
			}
			int worldId = identity.gameObject.GetMyWorldId();
			if (worldId < 0)
			{
				int cell = Grid.PosToCell(identity.transform.position);
				if (Grid.IsValidCell(cell))
				{
					int cw = Grid.WorldIdx[cell];
					if (cw != byte.MaxValue)
						worldId = cw;
				}
			}
			return worldId >= 0 && IsClientPendingSwapForWorld(clientId, worldId);
		}

		/// <summary>
		/// Protocol 38: suppresses host broadcasts targeting a planet undergoing LiveWorldSwap strictly for
		/// clients that have not yet ACKed that planet's swap payload. Other planets (W_other) and control
		/// packets remain completely unaffected. Post-ACK catch-up refreshes the client immediately on ACK.
		/// </summary>
		public static bool ShouldSuppressBroadcastToClient(ulong clientId, IPacket? packet, int groupId = -1)
		{
			if (_pendingAcksByWorld.Count == 0 || packet == null)
				return false;
			if (packet is IAllowedWithoutWorldPacket || LiveWorldSwapGuard.IsControlPacketAllowedDuringSyncScope(packet))
				return false;
			if (groupId != -1 && InterestGroupIds.TryUnpack(groupId, out int groupWorld, out _, out _))
				return IsClientPendingSwapForWorld(clientId, groupWorld);
			if (packet is BuildingConfigPacket bcp)
				return IsClientPendingSwapForCell(clientId, bcp.Cell) || IsClientPendingSwapForNetId(clientId, bcp.NetId);
			if (packet is SyncVarPacket svp)
				return IsClientPendingSwapForNetId(clientId, svp.NetId);
			if (packet is SyncVarBatchPacket svbp)
				return IsClientPendingSwapForNetId(clientId, svbp.NetId);
			if (packet is ClientRpcPacket rpc)
				return IsClientPendingSwapForNetId(clientId, rpc.NetId);
			if (packet is ToggleEffectPacket tep)
				return IsClientPendingSwapForNetId(clientId, tep.MinionNetId);
			if (packet is StorageItemPacket sip)
				return IsClientPendingSwapForNetId(clientId, sip.StorageNetId) || IsClientPendingSwapForNetId(clientId, sip.NetId);
			if (packet is EntityChunkStatePacket ecsp)
				return IsClientPendingSwapForChunk(clientId, ecsp.Chunk, ecsp.GridWidth);
			if (packet is StorageChunkStatePacket scsp)
				return IsClientPendingSwapForChunk(clientId, scsp.Chunk, scsp.GridWidth);
			if (packet is IViewportCullable vp)
				return IsClientPendingSwapForCell(clientId, vp.GetViewportCell());
			int extractedNetId = ExtractPacketNetId(packet);
			if (extractedNetId != 0)
				return IsClientPendingSwapForNetId(clientId, extractedNetId);
			return false;
		}

		public static bool IsWorldWaitingForClientAcks(int worldId)
		{
			if (!_pendingAcksByWorld.TryGetValue(worldId, out var state))
				return false;
			if (state.PendingClients.Count == 0 || MonotonicClock.Seconds - state.StartedAt > MaxAckWaitSeconds)
			{
				_pendingAcksByWorld.Remove(worldId);
				return false;
			}
			// Drop any clients that disconnected meanwhile.
			var gone = new List<ulong>();
			foreach (ulong cid in state.PendingClients)
			{
				if (!MultiplayerSession.ConnectedPlayers.TryGetValue(cid, out var p) || p?.Connection == null)
					gone.Add(cid);
			}
			for (int i = 0; i < gone.Count; i++)
				state.PendingClients.Remove(gone[i]);
			if (state.PendingClients.Count == 0)
			{
				_pendingAcksByWorld.Remove(worldId);
				return false;
			}
			return true;
		}

		public static bool TryStartHostLiveSwap(
			LiveWorldSwapPayload payload,
			Func<string?> buildFallbackSplicedSavePath,
			string overlayLabel,
			out string error)
		{
			error = string.Empty;
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
			{
				error = "not hosting in game";
				return false;
			}
			if (IsSwapInProgress || QuickCheckpointService.IsReloading || GameServerHardSync.IsHardSyncInProgress)
			{
				error = "swap or reload already in progress";
				return false;
			}
			if (payload == null)
			{
				error = "null payload";
				return false;
			}

			_isSwapRunning = true;
			CoroutineRunner.RunOne(ExecuteHostSwapCoroutine(payload, buildFallbackSplicedSavePath, overlayLabel));
			return true;
		}

		public static void EnqueueClientLiveSwap(LiveWorldSwapPayload payload)
		{
			if (payload == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;

			_pendingClientSwaps.Enqueue(payload);
			if (!_isSwapRunning)
			{
				_isSwapRunning = true;
				CoroutineRunner.RunOne(DrainClientSwapQueueCoroutine());
			}
		}

		public static void ReportClientSwapOutcome(int swapId, int worldId, bool success, string? error)
		{
			if (MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			try
			{
				PacketSender.SendToHost(new SingleWorldSwapAckPacket
				{
					SwapId = swapId,
					WorldId = worldId,
					Success = success,
					Error = error ?? string.Empty,
				}, PacketSendMode.ReliableImmediatePriority);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] Failed to send ACK for swap #{swapId} w{worldId}: {ex.Message}");
			}
		}

		public static void OnHostReceivedClientAck(ulong peerId, int swapId, int worldId, bool success, string error)
		{
			if (_pendingAcksByWorld.TryGetValue(worldId, out var state) && state.SwapId == swapId)
			{
				state.PendingClients.Remove(peerId);
				if (state.PendingClients.Count == 0)
					_pendingAcksByWorld.Remove(worldId);
			}

			string actor = DedicatedDiagnostics.FormatActor(peerId);
			if (success)
			{
				DebugConsole.Log($"[LiveWorldSwap] Client {actor} completed live swap #{swapId} on w{worldId}.");
				try
				{
					OxySyncManager.SendDirtyCatchUpToPlayer(peerId);
					Networking.Synchronization.LogicTickBundleSync.OnLiveSwapAck(peerId); // Slice 4: a fresh logic keyframe
					ConduitFlowSyncer.ForceRefreshForPlayer(peerId);
					SolidConduitSyncer.ForceRefreshForPlayer(peerId);
					CellDeltaSyncer.ForceViewportCatchUpForPlayer(peerId);
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[LiveWorldSwap] Post-ACK catch-up for {actor} failed: {ex.Message}");
				}
			}
			else
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] Client {actor} reported live swap #{swapId} w{worldId} failure ('{error}'); triggering solo zero-pause Hot-Join recovery for ONLY this client.");
				if (MultiplayerSession.ConnectedPlayers.TryGetValue(peerId, out var player) && player?.Connection != null)
				{
					ReadyManager.SetPlayerReadyState(player, Networking.States.ClientReadyState.Loading);
					NetworkConfig.TransportServer?.MarkClientLoading(peerId, player.PlayerName);
					SaveFileRequestPacket.SendSaveFile(peerId, forceStandardPause: false);
				}
			}
		}

		// ---- Host & Client Coroutine Drivers ----------------------------------------------------------------

		private static IEnumerator ExecuteHostSwapCoroutine(
			LiveWorldSwapPayload payload,
			Func<string?> buildFallbackSplicedSavePath,
			string overlayLabel)
		{
			var sw = Stopwatch.StartNew();
			byte[]? compressedPayload = null;
			uint adler32 = 0;
			Exception? failure = null;

			try
			{
				compressedPayload = payload.ToCompressedBytes();
				if (compressedPayload.Length > LiveWorldSwapRules.MaxWireCompressedBytes)
					throw new InvalidOperationException($"Compressed swap payload ({compressedPayload.Length} B) exceeds limit.");
				adler32 = SingleWorldSaveSplicer.ComputeAdler32(compressedPayload);
			}
			catch (Exception ex)
			{
				failure = ex;
			}

			// Collect currently ready remote clients and arm the per-world ACK broadcast hold BEFORE
			// Phase 1 starts so mid-swap/OnSpawn broadcasts for W never leak to clients still running old W.
			var initialClients = CollectReadyRemoteClients();
			if (initialClients.Count > 0)
			{
				_pendingAcksByWorld[payload.WorldId] = new PendingHostAckState
				{
					SwapId = payload.SwapId,
					WorldId = payload.WorldId,
					Rect = payload.Rect,
					StartedAt = MonotonicClock.Seconds,
					PendingClients = new HashSet<ulong>(initialClients),
				};
			}

			if (failure == null)
			{
				var swapEnum = ExecuteFivePhaseSwapCore(payload, isHost: true, err => failure = err);
				while (failure == null)
				{
					bool hasNext;
					try { hasNext = swapEnum.MoveNext(); }
					catch (Exception ex)
					{
						failure = ex;
						break;
					}
					if (!hasNext)
						break;
					yield return swapEnum.Current;
				}
			}

			LiveWorldSwapGuard.EndSwap();
			_isSwapRunning = false;

			if (failure != null)
			{
				_pendingAcksByWorld.Remove(payload.WorldId);
				DebugConsole.LogError($"[LiveWorldSwap] Host live swap #{payload.SwapId} on w{payload.WorldId} failed ({failure.GetType().Name}: {failure.Message}); falling back atomically to QuickCheckpointService.ReloadSplicedCheckpoint!\n{failure}");
				JoinReplayManager.InvalidateAll("live-swap-fallback-reload");
				string? fallbackPath = null;
				try { fallbackPath = buildFallbackSplicedSavePath != null ? buildFallbackSplicedSavePath() : null; }
				catch (Exception fbEx) { DebugConsole.LogError($"[LiveWorldSwap] Building fallback spliced save failed: {fbEx}"); }
				if (!string.IsNullOrEmpty(fallbackPath) && File.Exists(fallbackPath))
				{
					QuickCheckpointService.ReloadSplicedCheckpoint(fallbackPath, overlayLabel, out _);
				}
				yield break;
			}

			// Invalidate any in-flight hot-join sessions whose snapshot predates this swap (they will
			// cleanly retry a fresh zero-pause snapshot on Ready without pausing teammates).
			JoinReplayManager.InvalidateAll($"live-world-swap-w{payload.WorldId}");

			// Refresh ready remote clients after the 5-phase swap and reset StartedAt so the ACK timeout starts at stream time.
			var targetClients = CollectReadyRemoteClients();

			DebugConsole.Log(string.Format(
				CultureInfo.InvariantCulture,
				"[LiveWorldSwap] Host completed live swap #{0} on w{1} ('{2}') in {3:F1} ms (payload={4:F1} KiB compressed, targets={5}, timeShift=+{6:F1}s).",
				payload.SwapId,
				payload.WorldId,
				payload.WorldName,
				sw.Elapsed.TotalMilliseconds,
				(compressedPayload?.Length ?? 0) / 1024.0,
				targetClients.Count,
				payload.TimeDeltaT1MinusT0));

			try
			{
				OxySyncChat.AddSystemMessage($"{payload.RequesterName} 已无感热回档星球「{payload.WorldName}」至 {payload.CheckpointLabel}（其他星球零中断，按空格即可恢复运行）。");
			}
			catch { }

			if (targetClients.Count > 0 && compressedPayload != null && compressedPayload.Length > 0)
			{
				_pendingAcksByWorld[payload.WorldId] = new PendingHostAckState
				{
					SwapId = payload.SwapId,
					WorldId = payload.WorldId,
					Rect = payload.Rect,
					StartedAt = MonotonicClock.Seconds,
					PendingClients = new HashSet<ulong>(targetClients),
				};
				CoroutineRunner.RunOne(StreamSwapPayloadToClientsCoroutine(payload.SwapId, payload.WorldId, compressedPayload, adler32, targetClients));
			}
			else
			{
				_pendingAcksByWorld.Remove(payload.WorldId);
			}
		}

		private static List<ulong> CollectReadyRemoteClients()
		{
			var targetClients = new List<ulong>();
			ulong hostId = MultiplayerSession.HostUserID;
			foreach (var kv in MultiplayerSession.ConnectedPlayers)
			{
				if (kv.Key != hostId && kv.Value?.Connection != null && kv.Value.ProtocolVerified
					&& kv.Value.readyState == Networking.States.ClientReadyState.Ready)
				{
					targetClients.Add(kv.Key);
				}
			}
			return targetClients;
		}

		private static IEnumerator StreamSwapPayloadToClientsCoroutine(
			int swapId,
			int worldId,
			byte[] compressed,
			uint adler32,
			List<ulong> clients)
		{
			const int chunkSize = LiveWorldSwapRules.DefaultChunkBytes;
			int totalChunks = (compressed.Length + chunkSize - 1) / chunkSize;
			const int chunksPerFrame = 4; // ~128 KiB/frame on Channel 2 (BulkTransfer)

			int sentThisFrame = 0;
			for (int idx = 0; idx < totalChunks; idx++)
			{
				if (!MultiplayerSession.IsHostInSession)
					yield break;

				int offset = idx * chunkSize;
				int len = Math.Min(chunkSize, compressed.Length - offset);
				byte[] slice = new byte[len];
				Buffer.BlockCopy(compressed, offset, slice, 0, len);

				var pkt = new SingleWorldSwapChunkPacket
				{
					SwapId = swapId,
					WorldId = worldId,
					ChunkIndex = idx,
					TotalChunks = totalChunks,
					TotalCompressedBytes = compressed.Length,
					Adler32 = adler32,
					Data = slice,
				};

				bool anyAlive = false;
				for (int c = 0; c < clients.Count; c++)
				{
					ulong cid = clients[c];
					if (!MultiplayerSession.ConnectedPlayers.TryGetValue(cid, out var p) || p?.Connection == null)
						continue;
					anyAlive = true;
					PacketSender.SendToPlayer(cid, pkt, PacketSendMode.ReliableImmediateBulkTransfer);
				}

				if (!anyAlive)
					yield break;

				sentThisFrame++;
				if (sentThisFrame >= chunksPerFrame)
				{
					sentThisFrame = 0;
					yield return null;
				}
			}

			DebugConsole.Log($"[LiveWorldSwap] Streamed swap #{swapId} w{worldId} ({totalChunks} chunks, {compressed.Length / 1024.0:F1} KiB) to {clients.Count} client(s) on Channel 2.");
		}

		private static IEnumerator DrainClientSwapQueueCoroutine()
		{
			try
			{
				while (_pendingClientSwaps.Count > 0)
				{
					var payload = _pendingClientSwaps.Dequeue();
					var sw = Stopwatch.StartNew();
					Exception? failure = null;

					var swapEnum = ExecuteFivePhaseSwapCore(payload, isHost: false, err => failure = err);
					while (failure == null)
					{
						bool hasNext;
						try { hasNext = swapEnum.MoveNext(); }
						catch (Exception ex)
						{
							failure = ex;
							break;
						}
						if (!hasNext)
							break;
						yield return swapEnum.Current;
					}

					LiveWorldSwapGuard.EndSwap();

					if (failure != null)
					{
						DebugConsole.LogError($"[LiveWorldSwap] Client live swap #{payload.SwapId} on w{payload.WorldId} failed: {failure}");
						ReportClientSwapOutcome(payload.SwapId, payload.WorldId, success: false, $"{failure.GetType().Name}: {failure.Message}");
					}
					else
					{
						DebugConsole.Log(string.Format(
							CultureInfo.InvariantCulture,
							"[LiveWorldSwap] Client completed live swap #{0} on w{1} ('{2}') in {3:F1} ms.",
							payload.SwapId,
							payload.WorldId,
							payload.WorldName,
							sw.Elapsed.TotalMilliseconds));
						ReportClientSwapOutcome(payload.SwapId, payload.WorldId, success: true, null);
						if (ClusterManager.Instance != null && ClusterManager.Instance.activeWorldId == payload.WorldId)
							WorldTimelineService.ShowLocalToast($"星球「{payload.WorldName}」已完成无感热回档（按空格恢复运行）。");
					}
				}
			}
			finally
			{
				LiveWorldSwapGuard.EndSwap();
				_isSwapRunning = false;
			}
		}

		// ---- Shared 5-Phase Multi-Frame Swap Engine (Host & Client Identical) -------------------------------

		private static IEnumerator ExecuteFivePhaseSwapCore(
			LiveWorldSwapPayload payload,
			bool isHost,
			Action<Exception> onError)
		{
			int worldId = payload.WorldId;
			WorldRect rect = payload.Rect;
			if (Grid.WidthInCells != payload.GridWidth || Grid.HeightInCells != payload.GridHeight)
			{
				onError(new InvalidOperationException($"Grid size mismatch during live swap: live={Grid.WidthInCells}x{Grid.HeightInCells}, payload={payload.GridWidth}x{payload.GridHeight}."));
				yield break;
			}

			var world = ClusterManager.Instance?.GetWorld(worldId);
			if (world == null || world.IsModuleInterior)
			{
				onError(new InvalidOperationException($"Invalid target WorldContainer w{worldId}."));
				yield break;
			}

			// ==================== PHASE 1: CLEAN TEARDOWN OF PLANET W ====================
			LiveWorldSwapGuard.BeginSwap(worldId, rect);
			LiveWorldSwapGuard.SetSyncWorkScope(true);
			try
			{
				Phase1TeardownWorld(world, worldId, rect, isHost);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// ==================== PHASE 2: DRAIN DESTROYED OBJECTS & SCRUB GRID ====================
			// Yield 2 frames so Unity finishes all OnDestroy/OnCleanUp callbacks and SimDLL drains native handle removals
			// while other planets (W_other) keep running smoothly at full frame rate!
			yield return null;
			yield return null;

			LiveWorldSwapGuard.SetSyncWorkScope(true);
			try
			{
				Phase2ScrubGridAfterDrain(rect);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// ==================== PHASE 3: APPLY HISTORICAL SIMSAVE + PREFIX ====================
			LiveWorldSwapGuard.SetSyncWorkScope(true);
			try
			{
				Phase3ApplyHistoricalSimAndPrefix(payload);
				FlushSimMessagesZeroDt(rect);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// Yield 1 frame so native SimDLL commits all ModifyCell / SetBackwallData / Radiation messages
			// with dt=0f, then pump GameDataUpdate* into Grid BEFORE Phase 4 spawns entities & Phase 5 WorldGenSpawner.
			yield return null;
			PumpSimDataToGridZeroDt();

			// ==================== PHASE 4: DESERIALIZE HISTORICAL W ENTITIES (1 FRAME) ====================
			LiveWorldSwapGuard.SetSyncWorkScope(true);
			LiveWorldSwapGuard.SetSpawningPhase(true);
			try
			{
				Phase4DeserializeHistoricalEntities(payload, isHost);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSpawningPhase(false);
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSpawningPhase(false);
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// ==================== PHASE 5: YIELD FOR OnSpawn() & REBUILD DERIVED STATE ====================
			// Yield 1 frame so Unity executes Start() -> KMonoBehaviour.OnSpawn() on every deserialized entity
			// (SimCellOccupier, MinionAssignablesProxy, Geyser, Conduit, SolidConduit, BuildingComplete, NetworkIdentity).
			yield return null;

			LiveWorldSwapGuard.SetSyncWorkScope(true);
			try
			{
				Phase5RebuildDerivedSystems(payload, world, isHost);
				FlushSimMessagesZeroDt(rect);
			}
			catch (Exception ex)
			{
				LiveWorldSwapGuard.SetSyncWorkScope(false);
				onError(ex);
				yield break;
			}
			LiveWorldSwapGuard.SetSyncWorkScope(false);

			// Final zero-dt SimDLL pump so Phase 5 SimCellOccupier tile registrations are committed even while paused.
			yield return null;
			PumpSimDataToGridZeroDt();
		}

		private static void FlushSimMessagesZeroDt(WorldRect rect)
		{
			try
			{
				if (Grid.Visible == null || Grid.Visible.Length == 0)
					return;
				int minX = Math.Max(0, rect.OffsetX);
				int minY = Math.Max(0, rect.OffsetY);
				int maxX = Math.Min(Grid.WidthInCells, Math.Max(minX + 1, rect.MaxXExclusive));
				int maxY = Math.Min(Grid.HeightInCells - 1, Math.Max(minY + 1, rect.MaxYExclusive));
				var regions = new List<Game.SimActiveRegion>(1)
				{
					new Game.SimActiveRegion
					{
						region = new Pair<Vector2I, Vector2I>(new Vector2I(minX, minY), new Vector2I(maxX, maxY)),
						currentSunlightIntensity = 0f,
						currentCosmicRadiationIntensity = 0f,
					}
				};
				SimMessages.NewGameFrame(0f, regions);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] FlushSimMessagesZeroDt warning: {ex.Message}");
			}
		}

		private static void PumpSimDataToGridZeroDt()
		{
			try
			{
				if (Game.Instance != null && GameStepTheSimMethod != null)
					GameStepTheSimMethod.Invoke(Game.Instance, new object[] { 0f });
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] PumpSimDataToGridZeroDt warning: {ex.Message}");
			}
		}

		private static void Phase1TeardownWorld(WorldContainer world, int worldId, WorldRect rect, bool isHost)
		{
			// 1. Ensure planet W is frozen immediately (never touches W_other!).
			var timeline = WorldTimelineState.Instance;
			if (timeline != null)
			{
				double now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
				timeline.Model.PauseWorld(worldId, WorldPauseReason.Player, now, now);
				WorldTimelineService.RebuildFastLookupFromModel(timeline.Model, timeline.IsEnabled);
			}

			// 2. Deselect ONLY if local player currently selected an entity inside W (never disturbs W_other!).
			if (SelectTool.Instance != null && SelectTool.Instance.selected != null)
			{
				int selWorld = WorldTimelineService.TryResolveGameObjectWorldId(SelectTool.Instance.selected.gameObject);
				if (selWorld == worldId)
					SelectTool.Instance.Select(null, true);
			}

			// 3. Cancel chores and purge GameScheduler timers for W.
			try { world.CancelChores(); }
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] CancelChores(w{worldId}) warning: {ex.Message}"); }
			WorldTimelineService.PurgeWorldSchedulerState(worldId);

			// 4. Empty all gas/liquid/solid conduits inside W BEFORE destroying conduit buildings so OnCleanUp spills ZERO matter!
			var game = Game.Instance;
			if (game != null)
			{
				int width = Grid.WidthInCells;
				int minX = Math.Max(0, rect.OffsetX);
				int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
				int minY = Math.Max(0, rect.OffsetY);
				int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);

				if (!isHost)
					SolidConduitSyncer.OnWorldLiveSwapped(rect, clearClientVisualsInRect: true);

				for (int y = minY; y < maxY; y++)
				{
					int row = y * width;
					for (int x = minX; x < maxX; x++)
					{
						int cell = row + x;
						if (game.gasConduitFlow != null)
							game.gasConduitFlow.SetContents(cell, ConduitFlow.ConduitContents.Empty);
						if (game.liquidConduitFlow != null)
							game.liquidConduitFlow.SetContents(cell, ConduitFlow.ConduitContents.Empty);
						if (game.solidConduitFlow != null)
						{
							var scContents = game.solidConduitFlow.GetContents(cell);
							if (scContents.pickupableHandle.IsValid())
							{
								var p = game.solidConduitFlow.RemovePickupable(cell);
								if (p != null && p.gameObject != null && !p.gameObject.IsNullOrDestroyed())
								{
									LiveWorldSwapGuard.TrackDestroying(p.gameObject);
									Util.KDestroyGameObject(p.gameObject);
								}
							}
						}
					}
				}
			}

			// 5. Collect EVERY live SaveLoadRoot belonging to W (matching SingleWorldSaveSplicer ownership rules!).
			var targetObjects = CollectLiveWorldEntities(worldId, rect);

			// 6. Prepare teardown suppression on all collected entities (prevent SimCellOccupier vacuum replace,
			//    KAnimGraphTileVisualizer cleanup churn, Assignment unassign spam, Equipment.UnequipAll, and Storage.DropAll spills).
			//    Destroy order: (1) Equippables & stored Pickupables first, (2) buildings/dupes/world objects, (3) MinionAssignablesProxy last.
			var equipAndItemsFirst = new List<GameObject>();
			var primaryToDestroy = new List<GameObject>(targetObjects.Count);
			var proxiesToDestroyLast = new List<GameObject>();
			bool prevAssignApplying = ONI_Together.Networking.Packets.World.AssignmentPacket.IsApplying;
			ONI_Together.Networking.Packets.World.AssignmentPacket.IsApplying = true;
			try
			{
				var kpidTracker = KPrefabIDTracker.Get();
				for (int i = 0; i < targetObjects.Count; i++)
				{
					var go = targetObjects[i];
					if (go == null || go.IsNullOrDestroyed())
						continue;

					LiveWorldSwapGuard.TrackDestroying(go);

					// Explicitly unregister every torn-down entity (including inactive Storage items whose Awake/OnDestroy
					// may never run) so no zombie destroyed KPrefabID remains in KPrefabIDTracker before Phase 4.
					if (kpidTracker != null && go.TryGetComponent<KPrefabID>(out var tearKpid) && tearKpid != null && tearKpid.InstanceID != -1)
						kpidTracker.Unregister(tearKpid);

					if (go.TryGetComponent<SimCellOccupier>(out var sco) && sco != null && SimCellOccupierCallDestroyRef != null)
						SimCellOccupierCallDestroyRef(sco) = false;

					if (go.TryGetComponent<KAnimGraphTileVisualizer>(out var tileVis) && tileVis != null)
						tileVis.skipCleanup = true;

					var storages = go.GetComponents<Storage>();
					if (storages != null)
					{
						for (int s = 0; s < storages.Length; s++)
						{
							var st = storages[s];
							if (st == null || st.items == null || st.items.Count == 0)
								continue;
							for (int k = st.items.Count - 1; k >= 0; k--)
							{
								var item = st.items[k];
								if (item != null && !item.IsNullOrDestroyed())
									LiveWorldSwapGuard.TrackDestroying(item);
							}
							st.items.Clear();
						}
					}

					if (go.GetComponent<MinionAssignablesProxy>() != null)
						proxiesToDestroyLast.Add(go);
					else if (go.GetComponent<Equippable>() != null || go.GetComponent<Pickupable>() != null)
						equipAndItemsFirst.Add(go);
					else
						primaryToDestroy.Add(go);
				}

				for (int i = 0; i < equipAndItemsFirst.Count; i++)
				{
					var go = equipAndItemsFirst[i];
					if (go != null && !go.IsNullOrDestroyed())
						Util.KDestroyGameObject(go);
				}

				for (int i = 0; i < primaryToDestroy.Count; i++)
				{
					var go = primaryToDestroy[i];
					if (go != null && !go.IsNullOrDestroyed())
						Util.KDestroyGameObject(go);
				}

				for (int i = 0; i < proxiesToDestroyLast.Count; i++)
				{
					var go = proxiesToDestroyLast[i];
					if (go != null && !go.IsNullOrDestroyed())
						Util.KDestroyGameObject(go);
				}
			}
			finally
			{
				ONI_Together.Networking.Packets.World.AssignmentPacket.IsApplying = prevAssignApplying;
			}

			// 7. Clear W entries from global scene managers (EntombedItemManager, WorldGenSpawner, FallingWater, BubbleManager, UnstableGroundManager).
			ClearLiveGlobalManagersForWorld(worldId, rect);

			// 8. Clear mod-side syncers/caches for W.
			EntityReconciler.OnWorldLiveSwapped();
			StorageReconciler.OnWorldLiveSwapped();
		}

		private static List<GameObject> CollectLiveWorldEntities(int worldId, WorldRect rect)
		{
			var result = new List<GameObject>(1024);
			var seenIds = new HashSet<int>();
			var targetDupeInstanceIds = new HashSet<int>();
			var targetProxyInstanceIds = new HashSet<int>();
			var targetStoredMinionInstanceIds = new HashSet<int>();
			var protectedPrefabIds = BuildProtectedPrefabIdSet();

			// Collect ONLY live registered scene instances from SaveManager.GetLists() (+ live minion/proxy registries).
			// CRITICAL: NEVER use Unity FindObjectsByType<SaveLoadRoot>(FindObjectsInactive.Include) — inactive prefab
			// templates in Assets.Prefabs sit at (0,0,0) inside world 0's bounding box and would be destroyed when
			// rolling back w0!
			var allRoots = new List<SaveLoadRoot>(4096);
			var seenRootIds = new HashSet<int>();
			void AddRootCandidate(SaveLoadRoot? slr)
			{
				if (slr == null || slr.gameObject == null || slr.gameObject.IsNullOrDestroyed())
					return;
				if (IsProtectedSingletonOrStarmap(slr.gameObject, protectedPrefabIds))
					return;
				if (seenRootIds.Add(slr.gameObject.GetInstanceID()))
					allRoots.Add(slr);
			}

			var saveLists = SaveLoader.Instance?.saveManager?.GetLists();
			if (saveLists != null)
			{
				foreach (var kv in saveLists)
				{
					var list = kv.Value;
					if (list == null)
						continue;
					for (int i = 0; i < list.Count; i++)
						AddRootCandidate(list[i]);
				}
			}

			// Belt-and-suspenders: also scan live minion/proxy component registries in case any instance was unregistered.
			var proxies = global::Components.MinionAssignablesProxy?.Items;
			if (proxies != null)
			{
				for (int i = 0; i < proxies.Count; i++)
				{
					var p = proxies[i];
					if (p != null && p.TryGetComponent<SaveLoadRoot>(out var slr))
						AddRootCandidate(slr);
				}
			}
			var storedMinions = global::Components.StoredMinionIdentities?.Items;
			if (storedMinions != null)
			{
				for (int i = 0; i < storedMinions.Count; i++)
				{
					var sm = storedMinions[i];
					if (sm != null && sm.TryGetComponent<SaveLoadRoot>(out var slr))
						AddRootCandidate(slr);
				}
			}

			// First pass: identify dupes & StoredMinionIdentity IDs inside W.
			for (int i = 0; i < allRoots.Count; i++)
			{
				var slr = allRoots[i];
				var go = slr.gameObject;

				var pos = go.transform.position;
				if (!rect.ContainsPosition(pos.x, pos.y))
					continue;

				if (go.GetComponent<MinionIdentity>() != null && go.TryGetComponent<KPrefabID>(out var dk) && dk != null && dk.InstanceID != 0)
					targetDupeInstanceIds.Add(dk.InstanceID);

				if (go.TryGetComponent<MinionStorage>(out var ms) && ms != null && ms.serializedMinions != null)
				{
					for (int k = 0; k < ms.serializedMinions.Count; k++)
					{
						var r = ms.serializedMinions[k].serializedMinion;
						if (r != null && r.id > 0)
						{
							targetStoredMinionInstanceIds.Add(r.id);
							targetDupeInstanceIds.Add(r.id);
						}
					}
				}
			}

			// Second pass: collect MinionAssignablesProxy IDs belonging to W's dupes.
			for (int i = 0; i < allRoots.Count; i++)
			{
				var go = allRoots[i].gameObject;
				if (go.TryGetComponent<MinionAssignablesProxy>(out var proxy) && proxy != null)
				{
					int tid = proxy.target_instance_id;
					bool belongs = targetDupeInstanceIds.Contains(tid);
					if (!belongs)
					{
						var tgo = proxy.GetTargetGameObject();
						if (tgo != null && rect.ContainsPosition(tgo.transform.position.x, tgo.transform.position.y))
							belongs = true;
					}
					if (belongs && go.TryGetComponent<KPrefabID>(out var pk) && pk != null && pk.InstanceID != 0)
						targetProxyInstanceIds.Add(pk.InstanceID);
				}
			}

			// Third pass: collect all live roots owned by W.
			for (int i = 0; i < allRoots.Count; i++)
			{
				var go = allRoots[i].gameObject;

				bool owned = false;
				if (go.TryGetComponent<MinionAssignablesProxy>(out var proxy) && proxy != null)
				{
					owned = go.TryGetComponent<KPrefabID>(out var pk) && pk != null && targetProxyInstanceIds.Contains(pk.InstanceID);
				}
				else if (go.GetComponent<StoredMinionIdentity>() != null)
				{
					owned = go.TryGetComponent<KPrefabID>(out var sk) && sk != null && targetStoredMinionInstanceIds.Contains(sk.InstanceID);
				}
				else if (go.TryGetComponent<Equippable>(out var eq) && eq != null && eq.assignee != null)
				{
					var ownerGo = eq.assignee.GetSoleOwner()?.gameObject;
					if (ownerGo != null)
					{
						if (ownerGo.TryGetComponent<KPrefabID>(out var ok) && ok != null
							&& (targetProxyInstanceIds.Contains(ok.InstanceID) || targetDupeInstanceIds.Contains(ok.InstanceID)))
						{
							owned = true;
						}
						else
						{
							int ownerWorld = WorldTimelineService.TryResolveGameObjectWorldId(ownerGo);
							owned = ownerWorld == worldId;
						}
					}
				}
				else if (go.TryGetComponent<Pickupable>(out var pick) && pick != null && pick.storage != null)
				{
					// Stored items are owned through their container Storage (fourth-pass BFS), never by raw (0,0,0) coordinates!
					owned = false;
				}
				else
				{
					var pos = go.transform.position;
					if (pos.x == 0f && pos.y == 0f && pos.z == 0f
						&& go.GetComponent<PrimaryElement>() == null
						&& go.GetComponent<BuildingComplete>() == null
						&& go.GetComponent<BuildingUnderConstruction>() == null
						&& go.GetComponent<MinionIdentity>() == null
						&& go.GetComponent<Equippable>() == null
						&& go.GetComponent<Pickupable>() == null
						&& go.GetComponent<Diggable>() == null)
					{
						owned = false;
					}
					else
					{
						owned = rect.ContainsPosition(pos.x, pos.y);
					}
				}

				if (owned && seenIds.Add(go.GetInstanceID()))
					result.Add(go);
			}

			// Fourth pass (BFS closure): recursively include EVERY item inside Storage.items, Equipment.Slots,
			// and child SaveLoadRoot transforms owned by W's collected objects (e.g. worn Atmo Suit internal O2/CO2
			// canisters positioned at (0,0,0) under MinionAssignablesProxy!). Prevents ANY stored/worn item from
			// escaping teardown and spilling into world 0 at (0,0,0).
			var queue = new Queue<GameObject>(result);
			while (queue.Count > 0)
			{
				var cur = queue.Dequeue();
				if (cur == null || cur.IsNullOrDestroyed())
					continue;

				var storages = cur.GetComponents<Storage>();
				if (storages != null)
				{
					for (int s = 0; s < storages.Length; s++)
					{
						var st = storages[s];
						if (st == null || st.items == null)
							continue;
						for (int k = 0; k < st.items.Count; k++)
						{
							var item = st.items[k];
							if (item != null && !item.IsNullOrDestroyed() && !IsProtectedSingletonOrStarmap(item, protectedPrefabIds) && seenIds.Add(item.GetInstanceID()))
							{
								result.Add(item);
								queue.Enqueue(item);
							}
						}
					}
				}

				if (cur.TryGetComponent<Equipment>(out var equip) && equip != null && equip.Slots != null)
				{
					for (int s = 0; s < equip.Slots.Count; s++)
					{
						var a = equip.Slots[s]?.assignable;
						if (a != null && a.gameObject != null && !a.gameObject.IsNullOrDestroyed()
							&& !IsProtectedSingletonOrStarmap(a.gameObject, protectedPrefabIds) && seenIds.Add(a.gameObject.GetInstanceID()))
						{
							result.Add(a.gameObject);
							queue.Enqueue(a.gameObject);
						}
					}
				}

				var tr = cur.transform;
				if (tr != null)
				{
					int childCount = tr.childCount;
					for (int c = 0; c < childCount; c++)
					{
						var childTr = tr.GetChild(c);
						if (childTr == null || childTr.gameObject == null || childTr.gameObject.IsNullOrDestroyed())
							continue;
						var childGo = childTr.gameObject;
						if ((childGo.GetComponent<SaveLoadRoot>() != null || childGo.GetComponent<Pickupable>() != null || childGo.GetComponent<Equippable>() != null)
							&& !IsProtectedSingletonOrStarmap(childGo, protectedPrefabIds) && seenIds.Add(childGo.GetInstanceID()))
						{
							result.Add(childGo);
							queue.Enqueue(childGo);
						}
					}
				}
			}

			return result;
		}

		private static HashSet<int> BuildProtectedPrefabIdSet()
		{
			var set = new HashSet<int>();
			try
			{
				var prefabs = Assets.Prefabs;
				if (prefabs != null)
				{
					for (int i = 0; i < prefabs.Count; i++)
					{
						var kp = prefabs[i];
						if (kp != null && kp.gameObject != null)
							set.Add(kp.gameObject.GetInstanceID());
					}
				}
			}
			catch { }
			return set;
		}

		private static bool IsProtectedSingletonOrStarmap(GameObject go, HashSet<int>? protectedPrefabIds = null)
		{
			if (go == null)
				return true;
			if (!go.scene.IsValid())
				return true;
			if (protectedPrefabIds != null && protectedPrefabIds.Contains(go.GetInstanceID()))
				return true;
			if (go.TryGetComponent<KPrefabID>(out var kpid) && kpid != null)
			{
				var sm = SaveLoader.Instance?.saveManager;
				if (sm != null && ReferenceEquals(sm.GetPrefab(kpid.PrefabTag), go))
					return true;
				if (ReferenceEquals(Assets.GetPrefab(kpid.PrefabTag), go))
					return true;
			}
			if (SaveGame.Instance != null && ReferenceEquals(go, SaveGame.Instance.gameObject))
				return true;
			if (Game.Instance != null && ReferenceEquals(go, Game.Instance.gameObject))
				return true;
			if (ClusterManager.Instance != null && ReferenceEquals(go, ClusterManager.Instance.gameObject))
				return true;
			if (Assets.instance != null && ReferenceEquals(go, Assets.instance.gameObject))
				return true;
			if (go.GetComponent<WorldContainer>() != null
				|| go.GetComponent<ClusterGridEntity>() != null
				|| go.GetComponent<Clustercraft>() != null
				|| go.GetComponent<ClusterTraveler>() != null
				|| go.GetComponent<StarmapHexCellInventory>() != null)
			{
				return true;
			}
			return false;
		}

		private static void ClearLiveGlobalManagersForWorld(int worldId, WorldRect rect)
		{
			int gridWidth = Grid.WidthInCells;

			// 1. EntombedItemManager
			try
			{
				var eim = SaveGame.Instance != null ? SaveGame.Instance.GetComponent<EntombedItemManager>() : null;
				if (eim != null && eim.cells != null)
				{
					for (int i = eim.cells.Count - 1; i >= 0; i--)
					{
						if (rect.ContainsCell(eim.cells[i], gridWidth))
						{
							if (EntombedRemoveItemMethod != null)
								EntombedRemoveItemMethod.Invoke(eim, new object[] { i });
							else
							{
								eim.cells.RemoveAt(i);
								if (i < eim.elementIds.Count) eim.elementIds.RemoveAt(i);
								if (i < eim.masses.Count) eim.masses.RemoveAt(i);
								if (i < eim.temperatures.Count) eim.temperatures.RemoveAt(i);
								if (i < eim.diseaseIndices.Count) eim.diseaseIndices.RemoveAt(i);
								if (i < eim.diseaseCounts.Count) eim.diseaseCounts.RemoveAt(i);
							}
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear EntombedItemManager w{worldId} warning: {ex.Message}"); }

			// 2. WorldGenSpawner
			try
			{
				var wgs = SaveGame.Instance != null ? SaveGame.Instance.worldGenSpawner : null;
				if (wgs != null && wgs.spawnables != null)
				{
					for (int i = wgs.spawnables.Count - 1; i >= 0; i--)
					{
						var sp = wgs.spawnables[i];
						if (sp != null && rect.ContainsCell(sp.cell, gridWidth))
						{
							try { sp.FreeResources(); } catch { }
							wgs.spawnables.RemoveAt(i);
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear WorldGenSpawner w{worldId} warning: {ex.Message}"); }

			// 3. FallingWater
			try
			{
				var fw = GetFallingWaterInstance();
				if (fw != null && fw.physics != null && fw.particleProperties != null)
				{
					for (int i = fw.physics.Count - 1; i >= 0; i--)
					{
						var pos = fw.physics[i].position;
						if (rect.ContainsPosition(pos.x, pos.y))
						{
							fw.physics.RemoveAt(i);
							if (i < fw.particleProperties.Count)
								fw.particleProperties.RemoveAt(i);
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear FallingWater w{worldId} warning: {ex.Message}"); }

			// 4. BubbleManager
			try
			{
				var bm = BubbleManager.instance;
				if (bm != null && bm.bubbles != null)
				{
					var toRemove = new List<BubbleManager.WorldArchetype>();
					foreach (var kv in bm.bubbles)
					{
						if (kv.Key.worldIdx == worldId)
							toRemove.Add(kv.Key);
					}
					for (int i = 0; i < toRemove.Count; i++)
						bm.bubbles.Remove(toRemove[i]);
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear BubbleManager w{worldId} warning: {ex.Message}"); }

			// 5. UnstableGroundManager
			try
			{
				var ugm = Game.Instance != null ? Game.Instance.GetComponent<UnstableGroundManager>() : null;
				if (ugm != null)
				{
					if (ugm.fallingObjects != null)
					{
						for (int i = ugm.fallingObjects.Count - 1; i >= 0; i--)
						{
							var fo = ugm.fallingObjects[i];
							if (fo == null || fo.IsNullOrDestroyed() || rect.ContainsPosition(fo.transform.position.x, fo.transform.position.y))
							{
								ugm.fallingObjects.RemoveAt(i);
								if (fo != null && !fo.IsNullOrDestroyed())
								{
									LiveWorldSwapGuard.TrackDestroying(fo);
									Util.KDestroyGameObject(fo);
								}
							}
						}
					}
					if (ugm.pendingCells != null)
					{
						for (int i = ugm.pendingCells.Count - 1; i >= 0; i--)
						{
							if (rect.ContainsCell(ugm.pendingCells[i], gridWidth))
								ugm.pendingCells.RemoveAt(i);
						}
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Clear UnstableGroundManager w{worldId} warning: {ex.Message}"); }
		}

		private static void Phase2ScrubGridAfterDrain(WorldRect rect)
		{
			NetworkIdentityRegistry.PurgeDestroyedEntries();
			int purgedKpids = LiveWorldSwapGuard.PurgeDestroyedKPrefabIdEntries();
			if (purgedKpids > 0)
				DebugConsole.Log($"[LiveWorldSwap] Phase 2 purged {purgedKpids} destroyed KPrefabIDTracker entry(s).");

			int width = Grid.WidthInCells;
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);
			int numLayers = (int)ObjectLayer.NumLayers;
			var solidDestroyEvent = CellEventLogger.Instance != null ? CellEventLogger.Instance.SimCellOccupierDestroy : default;

			for (int y = minY; y < maxY; y++)
			{
				int row = y * width;
				for (int x = minX; x < maxX; x++)
				{
					int cell = row + x;
					Grid.Foundation[cell] = false;
					Grid.RenderedByWorld[cell] = true;
					Grid.HasDoor[cell] = false;
					Grid.HasLadder[cell] = false;
					Grid.HasPole[cell] = false;
					Grid.HasTube[cell] = false;
					Grid.HasNavTeleporter[cell] = false;
					Grid.HasTubeEntrance[cell] = false;
					Grid.HasSuitMarker[cell] = false;
					Grid.PreventIdleTraversal[cell] = false;
					Grid.BuildMasks[cell] &= ~Grid.BuildFlags.FakeFloor;
					Grid.DupePassable[cell] = false;
					Grid.DupeImpassable[cell] = false;
					Grid.CritterImpassable[cell] = false;
					Grid.IsTileUnderConstruction[cell] = false;
					Grid.SetSolid(cell, false, solidDestroyEvent);

					for (int layer = 0; layer < numLayers; layer++)
					{
						var existing = Grid.Objects[cell, layer];
						if (existing != null && !IsProtectedSingletonOrStarmap(existing))
							Grid.Objects[cell, layer] = null;
					}

					SimMessages.ClearCellProperties(cell, 0xFF);
					SimMessages.SetInsulation(cell, 1f);
					SimMessages.SetStrength(cell, 1, 1f);
				}
			}

			// Scrub all 6 UtilityNetworkManagers for rect so ZERO stale endpoints/items survive into Phase 4.
			ScrubAllUtilityNetworkManagersForRect(rect);
		}

		private static void ScrubAllUtilityNetworkManagersForRect(WorldRect rect)
		{
			var game = Game.Instance;
			if (game == null)
				return;

			ScrubUtilityNetworkManagerForRect(game.gasConduitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.liquidConduitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.solidConduitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.electricalConduitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.logicCircuitSystem, rect);
			ScrubUtilityNetworkManagerForRect(game.travelTubeSystem, rect);
		}

		private static void ScrubUtilityNetworkManagerForRect(IUtilityNetworkMgr? mgr, WorldRect rect)
		{
			if (mgr == null)
				return;
			try
			{
				int width = Grid.WidthInCells;
				var type = mgr.GetType();
				const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

				void RemoveDictEntries(string fieldName, bool isEndpoint)
				{
					var dict = type.GetField(fieldName, flags)?.GetValue(mgr) as IDictionary;
					if (dict == null || dict.Count == 0)
						return;
					var doomed = new List<KeyValuePair<int, object?>>();
					foreach (DictionaryEntry de in dict)
					{
						if (de.Key is int cell && rect.ContainsCell(cell, width))
							doomed.Add(new KeyValuePair<int, object?>(cell, de.Value));
					}
					for (int i = 0; i < doomed.Count; i++)
					{
						int cell = doomed[i].Key;
						try { mgr.RemoveFromNetworks(cell, doomed[i].Value, isEndpoint); }
						catch { }
						if (dict.Contains(cell))
							dict.Remove(cell);
					}
				}

				RemoveDictEntries("endpoints", isEndpoint: true);
				RemoveDictEntries("items", isEndpoint: false);

				void ClearNodeSet(string fieldName, bool isPhysical)
				{
					var nodes = type.GetField(fieldName, flags)?.GetValue(mgr) as HashSet<int>;
					if (nodes == null || nodes.Count == 0)
						return;
					var doomed = new List<int>();
					foreach (int cell in nodes)
					{
						if (rect.ContainsCell(cell, width))
							doomed.Add(cell);
					}
					for (int i = 0; i < doomed.Count; i++)
					{
						try { mgr.ClearCell(doomed[i], isPhysical); }
						catch { }
					}
				}

				ClearNodeSet("physicalNodes", isPhysical: true);
				ClearNodeSet("visualNodes", isPhysical: false);

				mgr.ForceRebuildNetworks();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] ScrubUtilityNetworkManagerForRect({mgr.GetType().Name}) warning: {ex.Message}");
			}
		}

		private static void Phase3ApplyHistoricalSimAndPrefix(LiveWorldSwapPayload payload)
		{
			WorldRect rect = payload.Rect;
			int w = rect.Width;
			int h = rect.Height;
			int gridWidth = Grid.WidthInCells;
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);

			byte[] mainRect = payload.SimMainRect;
			byte[] diseaseRect = payload.SimDiseaseRect;
			byte[] backwallRect = payload.SimBackwallRect;
			byte[] visRect = payload.GridVisibleRect;
			byte[] spawnRect = payload.GridSpawnableRect;
			byte[] dmgRect = payload.GridDamageRect;

			bool hasVis = visRect != null && visRect.Length == w * h;
			bool hasSpawn = spawnRect != null && spawnRect.Length == w * h;
			bool hasDmg = dmgRect != null && dmgRect.Length == w * h * 4;
			bool hasBackwall = backwallRect != null && backwallRect.Length == w * h * SimSaveSection.BytesPerCellBackwall;

			var diseases = Db.Get()?.Diseases;
			var worldDamage = WorldDamage.Instance;
			ushort vacuumIdx = ElementLoader.GetElementIndex(SimHashes.Vacuum);

			// Cache hash -> Element & diseaseHash -> byte index so inner loop is allocation-free & ultra-fast.
			var elemByHash = new Dictionary<int, Element>(ElementLoader.elements.Count);
			for (int i = 0; i < ElementLoader.elements.Count; i++)
			{
				var el = ElementLoader.elements[i];
				if (el != null)
					elemByHash[(int)el.id] = el;
			}

			var diseaseIdxByHash = new Dictionary<int, byte>();
			byte ResolveDiseaseIdx(int hash)
			{
				if (hash == 0 || hash == -1 || diseases == null)
					return byte.MaxValue;
				if (diseaseIdxByHash.TryGetValue(hash, out byte cached))
					return cached;
				byte idx = diseases.GetIndex(hash);
				diseaseIdxByHash[hash] = idx;
				return idx;
			}

			bool prevBackwallApplying = BackwallSyncPacket.IsApplying;
			BackwallSyncPacket.IsApplying = true;
			try
			{
				for (int y = minY; y < maxY; y++)
				{
					int gridRow = y * gridWidth;
					int localRow = (y - rect.OffsetY) * w;
					for (int x = minX; x < maxX; x++)
					{
						int cell = gridRow + x;
						int localIdx = localRow + (x - rect.OffsetX);

						int mOff = localIdx * SimSaveSection.BytesPerCellMain;
						int elemHash = BitConverter.ToInt32(mainRect, mOff);
						float rawTemp = BitConverter.ToSingle(mainRect, mOff + 4);
						float rawMass = BitConverter.ToSingle(mainRect, mOff + 8);
						float rawRad = BitConverter.ToSingle(mainRect, mOff + 12);

						Element? elem = elemByHash.TryGetValue(elemHash, out var resolvedEl) ? resolvedEl : null;
						ushort elemIdx = elem != null ? elem.idx : vacuumIdx;
						float mass = (rawMass < 0f || float.IsNaN(rawMass) || float.IsInfinity(rawMass)) ? 0f : rawMass;
						bool isZeroTempAllowed = elem != null
							&& (elem.id == SimHashes.Unobtanium || elem.id == SimHashes.Vacuum || elem.id == SimHashes.Void);
						float defaultTemp = elem != null ? elem.defaultValues.temperature : Shared.Sync.CellSyncSanitizer.FallbackTemperatureK;
						float temp = Shared.Sync.CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowed, mass, rawTemp, defaultTemp);

						int dOff = localIdx * SimSaveSection.BytesPerCellDisease;
						int disHash = BitConverter.ToInt32(diseaseRect, dOff);
						int disCount = BitConverter.ToInt32(diseaseRect, dOff + 4);
						byte disIdx = disCount > 0 ? ResolveDiseaseIdx(disHash) : byte.MaxValue;
						if (disIdx == byte.MaxValue)
							disCount = 0;

						if (!Shared.Sync.CellSyncSanitizer.ShouldSkipUnchangedZeroKPositiveMassCell(
							isZeroTempAllowed,
							Grid.ElementIdx[cell],
							elemIdx,
							Grid.Mass[cell],
							mass,
							Grid.Temperature[cell],
							temp))
						{
							SimMessages.ModifyCell(
								cell,
								elemIdx,
								temp,
								mass,
								disIdx,
								disCount,
								SimMessages.ReplaceType.Replace,
								do_vertical_solid_displacement: false,
								callbackIdx: -1);
						}

						// Restore Grid.Solid immediately from SIMSAVE so Phase 4 Pickupable.OnSpawn and Phase 5
						// WorldGenSpawner.AddSpawnable see exact historical solid tiles even while globally paused!
						Grid.SetSolid(cell, elem != null && elem.IsSolid, CellEventLogger.Instance != null ? CellEventLogger.Instance.SimMessagesSolid : default);

						if (!float.IsNaN(rawRad) && !float.IsInfinity(rawRad))
						{
							float radDelta = rawRad - Grid.Radiation[cell];
							if (Mathf.Abs(radDelta) > 0.01f)
								SimMessages.ModifyRadiationOnCell(cell, radDelta);
						}

						if (hasBackwall)
						{
							int bOff = localIdx * SimSaveSection.BytesPerCellBackwall;
							int bwHash = BitConverter.ToInt32(backwallRect, bOff);
							float bwMass = BitConverter.ToSingle(backwallRect, bOff + 4);
							float bwTemp = BitConverter.ToSingle(backwallRect, bOff + 8);
							if (bwMass < 0f || float.IsNaN(bwMass) || float.IsInfinity(bwMass))
								bwMass = 0f;
							ushort bwElemIdx = bwMass > 0f && elemByHash.TryGetValue(bwHash, out var bwEl) ? bwEl.idx : vacuumIdx;
							if (bwMass > 0f && (bwTemp <= 1f || float.IsNaN(bwTemp) || float.IsInfinity(bwTemp)))
								bwTemp = 293.15f;
							else if (bwMass <= 0f)
								bwTemp = 0f;
							SimMessages.SetBackwallData(cell, bwElemIdx, bwMass, bwTemp);
						}

						if (hasVis && Grid.Visible != null && cell < Grid.Visible.Length)
						{
							byte vis = visRect[localIdx];
							Grid.Visible[cell] = vis;
							Grid.Revealed[cell] = vis > 0;
						}

						if (hasSpawn && Grid.Spawnable != null && cell < Grid.Spawnable.Length)
							Grid.Spawnable[cell] = spawnRect[localIdx];

						if (hasDmg && worldDamage != null && Grid.Damage != null && cell < Grid.Damage.Length)
						{
							float dmg = BitConverter.ToSingle(dmgRect, localIdx * 4);
							if (float.IsNaN(dmg) || float.IsInfinity(dmg) || dmg < 0f)
								dmg = 0f;
							if (Mathf.Abs(Grid.Damage[cell] - dmg) > 0.0001f)
								worldDamage.RestoreDamageToValue(cell, dmg);
						}
					}
				}
			}
			finally
			{
				BackwallSyncPacket.IsApplying = prevBackwallApplying;
			}
		}

		private static void Phase4DeserializeHistoricalEntities(LiveWorldSwapPayload payload, bool isHost)
		{
			// 1. Load merged KSerialization directory (strict superset of live templates!).
			if (payload.MergedKSerializationDirectory != null && payload.MergedKSerializationDirectory.Length > 0)
				KSerialization.Manager.DeserializeDirectory(new FastReader(payload.MergedKSerializationDirectory));

			// 1b. Client-side live KPrefabID collision avoidance: long-running clients allocate local KPrefabIDs
			//     (TargetLocator, EntityReconciler, StorageReconciler, etc.) independently of the host. Instead of mutating
			//     the serialized payload (which would break opaque internal Ref<T> fields inside Geyser/StateMachine/etc.),
			//     relocate any colliding already-live client KPrefabID to a fresh ID above both spaces — live Ref<T>s on
			//     W_other already hold direct C# object references and read InstanceID dynamically via UpdateID().
			int effectiveMaxInstanceId = payload.OutputMaxInstanceId;
			if (!isHost)
			{
				var incomingIds = SingleWorldSaveSplicer.CollectPayloadInstanceIds(payload, out int payloadMaxId);
				if (payloadMaxId > effectiveMaxInstanceId)
					effectiveMaxInstanceId = payloadMaxId;
				var liveClientIds = LiveWorldSwapGuard.SnapshotLiveKPrefabIds();
				var kpidMap = LiveWorldSwapGuard.TryGetKPrefabIdMap(KPrefabIDTracker.Get());
				if (liveClientIds.Count > 0 && kpidMap != null)
				{
					int nextId = Math.Max(KPrefabID.NextUniqueID, effectiveMaxInstanceId + 1);
					var plan = LiveWorldSwapRules.PlanClientKPrefabIdRelocations(incomingIds, liveClientIds, ref nextId);
					if (plan.Count > 0)
					{
						int moved = 0;
						foreach (var kv in plan)
						{
							int oldId = kv.Key;
							int freshId = kv.Value;
							if (!kpidMap.TryGetValue(oldId, out var existing))
								continue;
							kpidMap.Remove(oldId);
							if (existing != null && !existing.IsNullOrDestroyed())
							{
								existing.InstanceID = freshId;
								kpidMap[freshId] = existing;
								moved++;
							}
						}
						var proxies = global::Components.MinionAssignablesProxy?.Items;
						if (proxies != null)
						{
							for (int p = 0; p < proxies.Count; p++)
							{
								var proxy = proxies[p];
								if (proxy != null && plan.TryGetValue(proxy.target_instance_id, out int newTid))
									proxy.target_instance_id = newTid;
							}
						}
						if (nextId > effectiveMaxInstanceId)
							effectiveMaxInstanceId = nextId;
						if (moved > 0)
							DebugConsole.Log($"[LiveWorldSwap] Client relocated {moved} colliding live KPrefabID(s) before w{payload.WorldId} swap (nextId={nextId}).");
					}
				}
			}

			// 2. Bump KPrefabID.NextUniqueID strictly above all deduplicated/relocated IDs so future runtime spawns never collide.
			int minNext = effectiveMaxInstanceId + 256;
			if (KPrefabID.NextUniqueID < minNext)
				KPrefabID.NextUniqueID = minNext;

			// 3. Stage WorldTimelineState entry + PendingTimeShiftSeconds BEFORE spawning so Geyser.OnSpawn() and
			//    RecreationTimeMonitor.StartSM() pre-shift automatically on Frame 5 BEFORE StartSM() runs!
			var timeline = WorldTimelineState.Instance;
			if (timeline != null)
			{
				double liveNow = GameClock.Instance != null ? GameClock.Instance.GetTime() : payload.GlobalTimeAtSwap;
				var entry = timeline.Model.GetOrCreate(payload.WorldId, payload.TargetActiveSeconds);
				entry.ActiveSeconds = payload.TargetActiveSeconds;
				entry.TotalPausedSeconds = payload.TargetTotalPausedSeconds;
				entry.PauseReason = WorldPauseReason.Player;
				entry.PausedSinceGlobalTime = liveNow;
				entry.PendingTimeShiftSeconds = Math.Max(0.0, payload.TimeDeltaT1MinusT0);
				WorldTimelineService.RebuildFastLookupFromModel(timeline.Model, timeline.IsEnabled);
			}

			// 4. Spawn Pass 1 (SimCellOccupier) + Pass 2 (Minion -> Proxy -> Regular/Equippable -> Sticker -> UnderConstruction)
			//    in ONE frame via Klei's native SaveLoadRoot.Load(prefab, reader).
			var saveManager = SaveLoader.Instance?.saveManager;
			using var recMs = new MemoryStream(4096);
			using var recW = new BinaryWriter(recMs, Encoding.UTF8, leaveOpen: true);

			int spawnedCount = 0;
			int skippedMissingPrefab = 0;
			for (int g = 0; g < payload.EntityGroups.Count; g++)
			{
				var group = payload.EntityGroups[g];
				if (group.Records == null || group.Records.Count == 0)
					continue;

				Tag tag = TagManager.Create(group.PrefabTag);
				GameObject? prefab = saveManager != null ? saveManager.GetPrefab(tag) : null;
				if (prefab == null)
					prefab = Assets.GetPrefab(tag);
				if (prefab == null)
				{
					skippedMissingPrefab += group.Records.Count;
					DebugConsole.LogWarning($"[LiveWorldSwap] Missing prefab '{group.PrefabTag}' ({group.Records.Count} record(s) skipped).");
					continue;
				}

				for (int i = 0; i < group.Records.Count; i++)
				{
					recMs.SetLength(0);
					SingleWorldSaveSplicer.WriteSaveLoadRoot(recW, group.Records[i]);
					recW.Flush();

					var reader = new FastReader(recMs.ToArray());
					var root = SaveLoadRoot.Load(prefab, reader);
					if (root != null && root.gameObject != null)
					{
						LiveWorldSwapGuard.TrackSpawning(root.gameObject);
						spawnedCount++;
					}
				}
			}

			int totalExpected = spawnedCount + skippedMissingPrefab;
			DebugConsole.Log($"[LiveWorldSwap] Phase 4 deserialized {spawnedCount} entities on w{payload.WorldId} (missingPrefabs={skippedMissingPrefab}).");
			if (totalExpected > 0 && (spawnedCount == 0 || skippedMissingPrefab * 4 >= totalExpected))
			{
				throw new InvalidOperationException($"Phase 4 aborted: too many missing prefabs ({skippedMissingPrefab}/{totalExpected}) on w{payload.WorldId}.");
			}
		}

		private static void Phase5RebuildDerivedSystems(LiveWorldSwapPayload payload, WorldContainer world, bool isHost)
		{
			int worldId = payload.WorldId;
			WorldRect rect = payload.Rect;
			var game = Game.Instance;

			// 0. Slice 4 (Slice 3 review): before the logic networks are rebuilt, a client drops W's pre-swap host logic
			//    values and door stamps (the rebuild would write them over the restored senders); the host sends this
			//    client a fresh logic keyframe once it ACKs (OnHostReceivedClientAck).
			Networking.Synchronization.LogicTickBundleSync.OnWorldLiveSwapped(worldId, rect, isHost);

			// 1. Rebuild utility & conduit networks, then restore W's gas, liquid, and solid conduit contents!
			if (game != null)
			{
				game.gasConduitSystem?.ForceRebuildNetworks();
				game.liquidConduitSystem?.ForceRebuildNetworks();
				game.solidConduitSystem?.ForceRebuildNetworks();
				game.electricalConduitSystem?.ForceRebuildNetworks();
				game.logicCircuitSystem?.ForceRebuildNetworks();
				game.travelTubeSystem?.ForceRebuildNetworks();

				if (game.gasConduitFlow != null)
				{
					game.gasConduitFlow.ForceRebuildNetworks();
					ApplySwappedConduitCells(game.gasConduitFlow, payload.GasConduitsForW);
				}
				if (game.liquidConduitFlow != null)
				{
					game.liquidConduitFlow.ForceRebuildNetworks();
					ApplySwappedConduitCells(game.liquidConduitFlow, payload.LiquidConduitsForW);
				}
				if (game.solidConduitFlow != null)
				{
					game.solidConduitFlow.ForceRebuildNetworks();
					ApplySwappedSolidConduits(game.solidConduitFlow, payload.SolidConduitEntriesForW);
				}
			}

			// Re-apply stateless ConduitTemperatureManager freeze for all paused worlds (including W and any other paused worlds).
			WorldTimelineService.SyncNativeConduitFreezeState();

			// 2. Restore EntombedItemManager, WorldGenSpawner, FallingWater, BubbleManager, UnstableGroundManager, SpaceScannerNetworkManager.
			RestoreGlobalManagersForWorld(payload);

			// 3. Restore WorldImmigrationState for W.
			if (payload.HasImmigrationData && WorldImmigrationState.Instance != null)
			{
				var imm = WorldImmigrationState.Instance;
				int idx = imm.worldIds != null ? imm.worldIds.IndexOf(worldId) : -1;
				if (idx >= 0 && imm.timeRemaining != null && idx < imm.timeRemaining.Count)
				{
					imm.timeRemaining[idx] = payload.ImmigrationTimeRemaining;
					if (imm.spawnIdx != null && idx < imm.spawnIdx.Count)
						imm.spawnIdx[idx] = payload.ImmigrationSpawnIdx;
				}
				if (imm.availableWorldIds != null)
				{
					bool has = imm.availableWorldIds.Contains(worldId);
					if (payload.ImmigrationAvailable && !has)
						imm.availableWorldIds.Add(worldId);
					else if (!payload.ImmigrationAvailable && has)
						imm.availableWorldIds.Remove(worldId);
				}
			}

			// 4. Rebind restored W duplicants to their historical schedules without touching W_other schedules!
			RestoreSchedulesForWorld(payload.ScheduleBindingsForW);

			// 4b. Re-register respawned W duplicants' Equipment with NameDisplayScreen now that MinionAssignablesProxy.OnSpawn()
			//     has resolved RestoreTargetFromInstanceID() (skipped in Phase 4 before deserialization).
			try
			{
				var nds = NameDisplayScreen.Instance;
				if (nds != null)
				{
					var dupes = global::Components.LiveMinionIdentities.GetWorldItems(worldId);
					if (dupes != null)
					{
						for (int i = 0; i < dupes.Count; i++)
						{
							var mi = dupes[i];
							if (mi == null || mi.gameObject == null)
								continue;
							var eq = mi.GetEquipment();
							if (eq != null)
								nds.RegisterComponent(mi.gameObject, eq, force_new_entry: false);
						}
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[LiveWorldSwap] NameDisplayScreen Equipment re-register warning on w{worldId}: {ex.Message}");
			}

			// 5. Apply remaining post-rollback timestamp shift (Geysers & RecreationTimeMonitor already pre-shifted pre-StartSM!).
			var timeline = WorldTimelineState.Instance;
			if (timeline != null && timeline.Model.TryGetEntry(worldId, out var entry) && entry != null)
			{
				double shift = entry.PendingTimeShiftSeconds;
				entry.PendingTimeShiftSeconds = 0.0;
				if (shift > 0.01)
					WorldTimelineService.ApplyTimeShiftToWorld(worldId, shift, shiftScheduler: false, shiftPersisted: true, isRollback: true);
				WorldTimelineService.ClearPreShiftedOnSpawn();
				WorldClockService.ResetBaselines(worldId);
				timeline.MarkDirty();
				if (isHost)
				{
					WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(timeline.Model);
					timeline.BroadcastNow();
				}
				WorldTimelineUi.MarkDirty();
			}

			// 6. Refresh visual chunks, tile meshes, nav grid, rooms, and WorldInventory for W.
			RefreshWorldVisualsAndNavigation(rect, world);

			// 7. Reset mod syncer shadows for W. Protocol 39: W's cell packets get the swap's epoch (host), and the
			// client drops the ones from before the swap and starts W's per-cell order over.
			CellOrder.OnWorldLiveSwapped(worldId, payload.SwapId, rect, isHost);
			if (isHost)
				CellDeltaSyncer.OnWorldLiveSwapped(worldId);
			ConduitFlowSyncer.OnWorldLiveSwapped(worldId);
			Networking.Synchronization.ThermalSync.OnWorldLiveSwapped(worldId, rect, isHost); // ---- Slice 4b: thermal streams ----
			SolidConduitSyncer.OnWorldLiveSwapped(rect, clearClientVisualsInRect: false);
			EntityReconciler.OnWorldLiveSwapped();
			StorageReconciler.OnWorldLiveSwapped();
		}

		private static void ApplySwappedConduitCells(ConduitFlow flow, List<SwappedConduitCell> cells)
		{
			if (flow == null || cells == null || cells.Count == 0)
				return;
			var diseases = Db.Get()?.Diseases;
			for (int i = 0; i < cells.Count; i++)
			{
				var c = cells[i];
				if (!Grid.IsValidCell(c.Cell) || c.Mass <= 0f)
					continue;
				byte disIdx = (c.DiseaseCount > 0 && c.DiseaseHash != 0 && c.DiseaseHash != -1 && diseases != null)
					? diseases.GetIndex(c.DiseaseHash)
					: byte.MaxValue;
				int disCnt = disIdx == byte.MaxValue ? 0 : c.DiseaseCount;
				var contents = new ConduitFlow.ConduitContents((SimHashes)c.ElementHash, c.Mass, c.Temperature, disIdx, disCnt);
				flow.SetContents(c.Cell, contents);
			}
		}

		private static void ApplySwappedSolidConduits(SolidConduitFlow flow, byte[] rawEntries)
		{
			if (flow == null || rawEntries == null || rawEntries.Length < 4)
				return;
			var saveManager = SaveLoader.Instance?.saveManager;
			var entries = SingleWorldSaveSplicer.ReadSolidConduitEntries(rawEntries);
			using var ms = new MemoryStream(2048);
			using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

			for (int i = 0; i < entries.Count; i++)
			{
				var (cell, tagStr, rootRec) = entries[i];
				if (!Grid.IsValidCell(cell))
					continue;
				Tag tag = TagManager.Create(tagStr);
				GameObject? prefab = saveManager != null ? saveManager.GetPrefab(tag) : Assets.GetPrefab(tag);
				if (prefab == null)
					continue;

				ms.SetLength(0);
				SingleWorldSaveSplicer.WriteSaveLoadRoot(w, rootRec);
				w.Flush();

				var root = SaveLoadRoot.Load(prefab, new FastReader(ms.ToArray()));
				if (root != null && root.TryGetComponent<Pickupable>(out var pickupable) && pickupable != null)
				{
					LiveWorldSwapGuard.TrackSpawning(root.gameObject);
					flow.SetContents(cell, pickupable);
				}
			}
		}

		private static void RestoreGlobalManagersForWorld(LiveWorldSwapPayload payload)
		{
			var diseases = Db.Get()?.Diseases;

			// 1. EntombedItemManager
			try
			{
				var eim = SaveGame.Instance != null ? SaveGame.Instance.GetComponent<EntombedItemManager>() : null;
				if (eim != null && payload.EntombedItemsForW != null && payload.EntombedItemsForW.Count > 0)
				{
					for (int i = 0; i < payload.EntombedItemsForW.Count; i++)
					{
						var e = payload.EntombedItemsForW[i];
						byte disIdx = (e.DiseaseCount > 0 && e.DiseaseHash != 0 && e.DiseaseHash != -1 && diseases != null)
							? diseases.GetIndex(e.DiseaseHash)
							: byte.MaxValue;
						eim.cells.Add(e.Cell);
						eim.elementIds.Add(e.ElementId);
						eim.masses.Add(e.Mass);
						eim.temperatures.Add(e.Temperature);
						eim.diseaseIndices.Add(disIdx);
						eim.diseaseCounts.Add(disIdx == byte.MaxValue ? 0 : e.DiseaseCount);
					}
					EntombedPopulateVisualizersMethod?.Invoke(eim, null);
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore EntombedItemManager warning: {ex.Message}"); }

			// 2. WorldGenSpawner
			try
			{
				var wgs = SaveGame.Instance != null ? SaveGame.Instance.worldGenSpawner : null;
				if (wgs != null && payload.WorldGenSpawnersForW != null && payload.WorldGenSpawnersForW.Length > 0 && WorldGenAddSpawnableMethod != null)
				{
					bool prevSplicing = SingleWorldRollbackService.IsSplicingSave;
					SingleWorldRollbackService.IsSplicingSave = true;
					try
					{
						var temp = (WorldGenSpawner)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(WorldGenSpawner));
						Deserializer.DeserializeTypeless(typeof(WorldGenSpawner), temp, new FastReader(payload.WorldGenSpawnersForW));
						if (temp.spawnInfos != null)
						{
							for (int i = 0; i < temp.spawnInfos.Length; i++)
							{
								if (temp.spawnInfos[i] != null)
									WorldGenAddSpawnableMethod.Invoke(wgs, new object[] { temp.spawnInfos[i] });
							}
						}
					}
					finally
					{
						SingleWorldRollbackService.IsSplicingSave = prevSplicing;
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore WorldGenSpawner warning: {ex.Message}"); }

			// 3. FallingWater
			try
			{
				var fw = GetFallingWaterInstance();
				if (fw != null && payload.FallingWaterForW != null && payload.FallingWaterForW.Count > 0)
				{
					for (int i = 0; i < payload.FallingWaterForW.Count; i++)
					{
						var f = payload.FallingWaterForW[i];
						ushort elemIdx = ElementLoader.GetElementIndex((SimHashes)f.ElementHash);
						byte disIdx = (f.DiseaseCount > 0 && f.DiseaseHash != 0 && f.DiseaseHash != -1 && diseases != null)
							? diseases.GetIndex(f.DiseaseHash)
							: byte.MaxValue;
						fw.AddParticle(
							new Vector2(f.PosX, f.PosY),
							elemIdx,
							f.Mass,
							f.Temperature,
							disIdx,
							disIdx == byte.MaxValue ? 0 : f.DiseaseCount,
							skip_sound: true,
							skip_decor: true,
							debug_track: false,
							disable_randomness: true);
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore FallingWater warning: {ex.Message}"); }

			// 4. BubbleManager
			try
			{
				var bm = BubbleManager.instance;
				if (bm != null && payload.BubbleManagerForW != null && payload.BubbleManagerForW.Length > 0)
				{
					bool prevSplicing = SingleWorldRollbackService.IsSplicingSave;
					SingleWorldRollbackService.IsSplicingSave = true;
					try
					{
						var temp = (BubbleManager)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(BubbleManager));
						Deserializer.DeserializeTypeless(typeof(BubbleManager), temp, new FastReader(payload.BubbleManagerForW));
						if (temp.bubbles != null)
						{
							foreach (var kv in temp.bubbles)
							{
								if (kv.Key.worldIdx != payload.WorldId)
									continue;
								bm.bubbles[kv.Key] = kv.Value;
								if (bm.archetypes != null && temp.archetypes != null
									&& !bm.archetypes.ContainsKey(kv.Key.archetype)
									&& temp.archetypes.TryGetValue(kv.Key.archetype, out var arch))
								{
									bm.archetypes[kv.Key.archetype] = arch;
								}
							}
						}
					}
					finally
					{
						SingleWorldRollbackService.IsSplicingSave = prevSplicing;
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore BubbleManager warning: {ex.Message}"); }

			// 5. UnstableGroundManager
			try
			{
				var ugm = Game.Instance != null ? Game.Instance.GetComponent<UnstableGroundManager>() : null;
				if (ugm != null && payload.UnstableGroundForW != null && payload.UnstableGroundForW.Count > 0 && UnstableGroundSpawnOldMethod != null)
				{
					for (int i = 0; i < payload.UnstableGroundForW.Count; i++)
					{
						var u = payload.UnstableGroundForW[i];
						var el = ElementLoader.FindElementByHash((SimHashes)u.ElementHash);
						if (el == null)
							continue;
						byte disIdx = (u.DiseaseCount > 0 && u.DiseaseHash != 0 && u.DiseaseHash != -1 && diseases != null)
							? diseases.GetIndex(u.DiseaseHash)
							: byte.MaxValue;
						UnstableGroundSpawnOldMethod.Invoke(ugm, new object[]
						{
							new Vector3(u.PosX, u.PosY, u.PosZ),
							el,
							u.Mass,
							u.Temperature,
							disIdx,
							disIdx == byte.MaxValue ? 0 : u.DiseaseCount
						});
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore UnstableGroundManager warning: {ex.Message}"); }

			// 6. SpaceScannerNetworkManager
			try
			{
				var ssnm = Game.Instance?.spaceScannerNetworkManager;
				if (ssnm != null && payload.SpaceScannerForW != null && payload.SpaceScannerForW.Length > 0)
				{
					bool prevSplicing = SingleWorldRollbackService.IsSplicingSave;
					SingleWorldRollbackService.IsSplicingSave = true;
					try
					{
						var temp = (SpaceScannerNetworkManager)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(SpaceScannerNetworkManager));
						Deserializer.DeserializeTypeless(typeof(SpaceScannerNetworkManager), temp, new FastReader(payload.SpaceScannerForW));
						if (temp.worldIdToDataMap != null && temp.worldIdToDataMap.TryGetValue(payload.WorldId, out var data))
							ssnm.worldIdToDataMap[payload.WorldId] = data;
						else
							ssnm.worldIdToDataMap?.Remove(payload.WorldId);
					}
					finally
					{
						SingleWorldRollbackService.IsSplicingSave = prevSplicing;
					}
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] Restore SpaceScannerNetworkManager warning: {ex.Message}"); }
		}

		private static void RestoreSchedulesForWorld(List<SwappedScheduleBinding> bindings)
		{
			if (bindings == null || bindings.Count == 0 || ScheduleManager.Instance == null)
				return;

			var schedules = ScheduleManager.Instance.GetSchedules();
			if (schedules == null || schedules.Count == 0)
				return;

			var tracker = KPrefabIDTracker.Get();
			if (tracker == null)
				return;

			for (int i = 0; i < bindings.Count; i++)
			{
				var b = bindings[i];
				var kpid = tracker.GetInstance(b.DupeInstanceId);
				if (kpid == null || !kpid.TryGetComponent<Schedulable>(out var schedulable) || schedulable == null)
					continue;

				Schedule? target = null;
				if (!string.IsNullOrEmpty(b.ScheduleName))
				{
					for (int s = 0; s < schedules.Count; s++)
					{
						if (string.Equals(schedules[s].name, b.ScheduleName, StringComparison.Ordinal))
						{
							target = schedules[s];
							break;
						}
					}
				}
				if (target == null && b.ScheduleIndex >= 0 && b.ScheduleIndex < schedules.Count)
					target = schedules[b.ScheduleIndex];

				if (target != null && !target.IsAssigned(schedulable))
					target.Assign(schedulable);
			}
		}

		private static void RefreshWorldVisualsAndNavigation(WorldRect rect, WorldContainer world)
		{
			int width = Grid.WidthInCells;
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);

			var groundRenderer = global::World.Instance?.groundRenderer;
			var blockTileRenderer = global::World.Instance?.blockTileRenderer;
			var pathfinding = Pathfinding.Instance;

			for (int y = minY; y < maxY; y++)
			{
				int row = y * width;
				for (int x = minX; x < maxX; x++)
				{
					int cell = row + x;
					groundRenderer?.MarkDirty(cell);
					if (blockTileRenderer != null && Grid.Objects[cell, (int)ObjectLayer.FoundationTile] != null)
						blockTileRenderer.Rebuild(ObjectLayer.FoundationTile, cell);
					pathfinding?.AddDirtyNavGridCell(cell);
				}
			}

			try { pathfinding?.UpdateNavGrids(update_all: false); }
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] UpdateNavGrids warning: {ex.Message}"); }

			try { Game.Instance?.roomProber?.Refresh(); }
			catch (Exception ex) { DebugConsole.LogWarning($"[LiveWorldSwap] RoomProber.Refresh warning: {ex.Message}"); }

			try
			{
				if (world.worldInventory != null)
					world.worldInventory.StartCoroutine("InitialRefresh");
			}
			catch { }
		}

		private static FallingWater? GetFallingWaterInstance()
		{
			try
			{
				if (FallingWaterInstanceField != null)
					return FallingWaterInstanceField.GetValue(null) as FallingWater;
			}
			catch { }
			return Game.Instance != null ? Game.Instance.GetComponent<FallingWater>() : null;
		}

		private static AccessTools.FieldRef<T, F>? TryFieldRef<T, F>(string fieldName)
		{
			try { return AccessTools.FieldRefAccess<T, F>(fieldName); }
			catch { return null; }
		}
	}
}
