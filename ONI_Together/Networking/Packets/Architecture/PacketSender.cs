using Epic.OnlineServices.P2P;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Transport;
using ONI_Together.Networking.Transport.Steam;
using Shared.Interfaces.Networking;
using Steamworks;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Shared.Profiling;
using Shared.Time;
using UnityEngine;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync;
using ONI_Together.Networking.Overlay;

namespace ONI_Together.Networking
{
	public static class PacketSender
	{
		private class PacketUpdateRunner
		{
			private readonly double _updateIntervalS;
			private readonly Dictionary<object, double> _lastDispatchTime = [];
			private readonly List<object> _staleConns = [];
			private double _nextSweepTime;

			public PacketUpdateRunner(int packetId, uint updateInterval)
			{
				_updateIntervalS = updateInterval / 1000.0;
			}

			public bool CanDispatchNext(object connection)
			{
				using var _ = Profiler.Scope();

				if (!_lastDispatchTime.TryGetValue(connection, out var lastDispatchTime))
					return true;

				return MonotonicClock.Seconds - lastDispatchTime >= _updateIntervalS;
			}

			public void RecordDispatch(object connection)
			{
				using var _ = Profiler.Scope();

				double now = MonotonicClock.Seconds;
				_lastDispatchTime[connection] = now;
				if (_lastDispatchTime.Count > 16 && now >= _nextSweepTime)
				{
					_nextSweepTime = now + 60.0;
					_staleConns.Clear();
					foreach (var kv in _lastDispatchTime)
						if (now - kv.Value > 120.0)
							_staleConns.Add(kv.Key);
					for (int i = 0; i < _staleConns.Count; i++)
						_lastDispatchTime.Remove(_staleConns[i]);
					_staleConns.Clear();
				}
			}

			public void ForgetConnection(object connection)
			{
				if (connection != null)
					_lastDispatchTime.Remove(connection);
			}

			public void Clear()
			{
				_lastDispatchTime.Clear();
				_staleConns.Clear();
			}
		}

		// Kilobytes
        public static float MAX_PACKET_SIZE_LAN = 0.5f; // 512 bytes (is multipled by 1024)
        public static int MAX_PACKET_SIZE_RELIABLE = 512;
		public static int MAX_PACKET_SIZE_UNRELIABLE = 1024;

		private static readonly System.Text.UTF8Encoding Utf8NoBom = new System.Text.UTF8Encoding(false, false);

		[ThreadStatic]
		private static System.IO.MemoryStream _tlsSendStream;
		[ThreadStatic]
		private static System.IO.BinaryWriter _tlsSendWriter;
		[ThreadStatic]
		private static bool _tlsSendBusy;

        public static byte[] SerializePacketForSending(IPacket packet)
		{
			using var _ = Profiler.Scope();

			int packet_type = PacketRegistry.GetPacketId(packet);
			if (!_tlsSendBusy)
			{
				_tlsSendBusy = true;
				try
				{
					var ms = _tlsSendStream;
					var writer = _tlsSendWriter;
					if (ms == null)
					{
						ms = new System.IO.MemoryStream(256);
						writer = new System.IO.BinaryWriter(ms, Utf8NoBom, leaveOpen: true);
						_tlsSendStream = ms;
						_tlsSendWriter = writer;
					}
					else
					{
						ms.Position = 0;
						ms.SetLength(0);
					}
					writer.Write(packet_type);
					packet.Serialize(writer);
					writer.Flush();
					byte[] result = ms.ToArray();
					// Release oversized pooled buffer after a huge packet (e.g. save chunk)
					if (ms.Capacity > 65536)
					{
						_tlsSendStream = null;
						_tlsSendWriter = null;
					}
					return result;
				}
				finally
				{
					_tlsSendBusy = false;
				}
			}

			using (var fallbackMs = new System.IO.MemoryStream(256))
			using (var fallbackWriter = new System.IO.BinaryWriter(fallbackMs, Utf8NoBom))
			{
				fallbackWriter.Write(packet_type);
				packet.Serialize(fallbackWriter);
				return fallbackMs.ToArray();
			}
		}

		static Dictionary<int, PacketUpdateRunner> UpdateRunners = [];
		static Dictionary<object, Dictionary<int, List<byte[]>>> WaitingBulkPacketsPerReceiver = [];
		// Running byte total per (receiver, packetId) so LAN capacity checks stay O(1) per append.
		static Dictionary<object, Dictionary<int, int>> WaitingBulkPacketBytes = [];
		// Packet ids that belong to DragToolPacket subclasses — tagged lazily on first append
		// so the bulk flush site can record SyncStats.DragTool without needing the typed instance.
		static HashSet<int> DragToolBulkPacketIds = new HashSet<int>();
		static readonly List<object> _emptyBulkConnectionsScratch = new List<object>();
		static readonly List<int> _bulkPacketIdsScratch = new List<int>();
		public static void ForgetConnection(object conn)
		{
			if (conn == null)
				return;
			WaitingBulkPacketsPerReceiver.Remove(conn);
			WaitingBulkPacketBytes.Remove(conn);
			foreach (var runner in UpdateRunners.Values)
				runner.ForgetConnection(conn);
			NetworkConfig.TransportPacketSender?.ForgetConnection(conn);
		}

		public static void ClearBulkQueues()
		{
			WaitingBulkPacketsPerReceiver.Clear();
			WaitingBulkPacketBytes.Clear();
			foreach (var runner in UpdateRunners.Values)
				runner.Clear();
			NetworkConfig.TransportPacketSender?.ClearQueues();
		}

		public static void DispatchPendingBulkPackets()
		{
			DispatchPendingBulkPacketsInternal(onlyConnection: null, respectIntervals: true);
		}

		/// <summary>
		/// Forces every queued bulk packet (optionally scoped to one connection) to flush onto Channel 0
		/// immediately, ignoring per-type interval timers. Used right before Hot-Join replay and right
		/// before AllClientsReadyPacket so no bulk tail packets can arrive after promotion.
		/// </summary>
		public static void FlushAllPendingBulkPackets(object onlyConnection = null)
		{
			DispatchPendingBulkPacketsInternal(onlyConnection, respectIntervals: false);
		}

		private static void DispatchPendingBulkPacketsInternal(object onlyConnection, bool respectIntervals)
		{
			using var _ = Profiler.Scope();

			if (WaitingBulkPacketsPerReceiver.Count == 0)
				return;

			_emptyBulkConnectionsScratch.Clear();
			foreach (var kvp in WaitingBulkPacketsPerReceiver)
			{
				var conn = kvp.Key;
				if (onlyConnection != null && !ReferenceEquals(conn, onlyConnection))
					continue;
				_bulkPacketIdsScratch.Clear();
				foreach (int pid in kvp.Value.Keys)
					_bulkPacketIdsScratch.Add(pid);
				for (int i = 0; i < _bulkPacketIdsScratch.Count; i++)
				{
					try
					{
						DispatchPendingBulkPacketOfType(conn, _bulkPacketIdsScratch[i], respectIntervals);
					}
					catch (Exception ex)
					{
						long n = ++_sendErrorCount;
						if (n <= 5 || n % 100 == 0)
							DebugConsole.LogError($"[PacketSender] Bulk flush failed for packetId={_bulkPacketIdsScratch[i]} (#{n}): {ex.Message}");
					}
				}

				if (kvp.Value.Count == 0)
					_emptyBulkConnectionsScratch.Add(conn);
			}

			for (int i = 0; i < _emptyBulkConnectionsScratch.Count; i++)
			{
				var conn = _emptyBulkConnectionsScratch[i];
				WaitingBulkPacketsPerReceiver.Remove(conn);
				WaitingBulkPacketBytes.Remove(conn);
			}
			_emptyBulkConnectionsScratch.Clear();
			_bulkPacketIdsScratch.Clear();
		}

		static void DispatchPendingBulkPacketOfType(object conn, int packetId, bool intervalRun = false)
		{
			using var _ = Profiler.Scope();

			if (!WaitingBulkPacketsPerReceiver.TryGetValue(conn, out var allPendingPackets)
				|| !allPendingPackets.TryGetValue(packetId, out var pendingPackets)
				|| pendingPackets.Count == 0)
			{
				return;
			}
			if (intervalRun && UpdateRunners.TryGetValue(packetId, out var intervalRunner) && !intervalRunner.CanDispatchNext(conn))
				return;

			int flushCount = pendingPackets.Count;
			int flushBytes = 0;
			WaitingBulkPacketBytes.TryGetValue(conn, out var byteTotals);
			if (byteTotals != null && byteTotals.TryGetValue(packetId, out var bt))
				flushBytes = bt;

			// Detach pendingPackets ownership BEFORE sending so EnablePacketQueue never sees a cleared list.
			allPendingPackets.Remove(packetId);
			if (byteTotals != null)
				byteTotals.Remove(packetId);

			long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			SendToConnection(conn, new BulkSenderPacket(packetId, pendingPackets), PacketSendMode.ReliableImmediate);
			float elapsedMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);

			if (UpdateRunners.TryGetValue(packetId, out var runner))
				runner.RecordDispatch(conn);
			if (DragToolBulkPacketIds.Contains(packetId))
				SyncStats.RecordSync(SyncStats.DragTool, flushCount, flushBytes, elapsedMs);
		}
		public static void AppendPendingBulkPacket(object conn, IPacket packet, IBulkablePacket bp)
		{
			byte[] serialized = null;
			AppendPendingBulkPacket(conn, packet, bp, ref serialized);
		}

		private static void AppendPendingBulkPacket(object conn, IPacket packet, IBulkablePacket bp, ref byte[] cachedSerialized)
		{
			using var _ = Profiler.Scope();

			int packetId = PacketRegistry.GetPacketId(packet);
			int maxPacketNumberPerPacket = bp.MaxPackSize;

			if (packet is ONI_Together.Networking.Packets.Tools.DragToolPacket)
				DragToolBulkPacketIds.Add(packetId);

			if (!UpdateRunners.ContainsKey(packetId))
			{
				UpdateRunners[packetId] = new PacketUpdateRunner(packetId, bp.IntervalMs);
			}

			if (!WaitingBulkPacketsPerReceiver.TryGetValue(conn, out var bulkPacketWaitingData))
			{
				WaitingBulkPacketsPerReceiver[conn] = [];
				bulkPacketWaitingData = WaitingBulkPacketsPerReceiver[conn];
			}
			if (!bulkPacketWaitingData.TryGetValue(packetId, out var pendingPackets))
			{
				bulkPacketWaitingData[packetId] = new List<byte[]>(maxPacketNumberPerPacket);
				pendingPackets = bulkPacketWaitingData[packetId];
			}
			var serialized = cachedSerialized ??= packet.SerializeToByteArray();

			var tracker = NetIdActivityTracker.Instance;
			if (tracker != null)
			{
				int netId = NetIdActivityTracker.GetNetIdFromPacket(packet);
				if (netId != 0)
					tracker.RecordActivity(netId, serialized.Length + 4);
			}

			pendingPackets.Add(serialized);

			if (!WaitingBulkPacketBytes.TryGetValue(conn, out var byteTotals))
			{
				byteTotals = [];
				WaitingBulkPacketBytes[conn] = byteTotals;
			}
			if (!byteTotals.TryGetValue(packetId, out var runningTotal))
				runningTotal = 4; // +4 for the packetId int header
			runningTotal += serialized.Length;
			byteTotals[packetId] = runningTotal;

			bool atCapacity = false;
			if (NetworkConfig.IsLanConfig())
			{
				float maxSize = MAX_PACKET_SIZE_LAN * 1024f;
				if (runningTotal >= maxSize)
				{
					atCapacity = true;
				}
			}

			if (pendingPackets.Count >= maxPacketNumberPerPacket || atCapacity)
			{
				DispatchPendingBulkPacketOfType(conn, packetId);
			}
		}
		public static byte[] SerializeToByteArray(this IPacket packet)
		{
			using var _ = Profiler.Scope();

			if (!_tlsSendBusy)
			{
				_tlsSendBusy = true;
				try
				{
					var ms = _tlsSendStream;
					var writer = _tlsSendWriter;
					if (ms == null)
					{
						ms = new System.IO.MemoryStream(256);
						writer = new System.IO.BinaryWriter(ms, Utf8NoBom, leaveOpen: true);
						_tlsSendStream = ms;
						_tlsSendWriter = writer;
					}
					else
					{
						ms.Position = 0;
						ms.SetLength(0);
					}
					packet.Serialize(writer);
					writer.Flush();
					byte[] result = ms.ToArray();
					if (ms.Capacity > 65536)
					{
						_tlsSendStream = null;
						_tlsSendWriter = null;
					}
					return result;
				}
				finally
				{
					_tlsSendBusy = false;
				}
			}

			using var fallbackMs = new System.IO.MemoryStream(256);
			using var fallbackWriter = new System.IO.BinaryWriter(fallbackMs, Utf8NoBom);
			packet.Serialize(fallbackWriter);
			return fallbackMs.ToArray();
		}

		/// <summary>
		/// Send to one connection by HSteamNetConnection handle.
		/// </summary>
		///

		public static bool SendToConnection(object conn, IPacket packet, PacketSendMode sendType = PacketSendMode.ReliableImmediate)
		{
			using var _ = Profiler.Scope();

			if (packet is IBulkablePacket bp)
			{
				AppendPendingBulkPacket(conn, packet, bp);
				return true;
			}

			return NetworkConfig.TransportPacketSender.SendToConnection(conn, packet, sendType);
		}

		private static bool SendPreSerializedToConnection(object conn, IPacket packet, ref byte[] cachedBytes, PacketSendMode sendType)
		{
			if (packet is IBulkablePacket bp)
			{
				AppendPendingBulkPacket(conn, packet, bp, ref cachedBytes);
				return true;
			}
			var transport = NetworkConfig.TransportPacketSender;
			if (!transport.ShouldBypassQueue(packet, sendType))
				return transport.SendToConnection(conn, packet, sendType);
			cachedBytes ??= SerializePacketForSending(packet);
			return transport.SendSerializedPacket(conn, packet, cachedBytes, sendType);
		}

		internal static bool SendPreSerializedToPlayer(MultiplayerPlayer player, IPacket packet, ref byte[] cachedBytes, PacketSendMode sendType = PacketSendMode.ReliableImmediate)
		{
			if (player == null || player.Connection == null)
				return false;
			if (MultiplayerSession.IsHost && player.PlayerId == MultiplayerSession.HostUserID)
				return false;
			if (ShouldHoldTargetedSend(player.PlayerId, packet))
				return false;
			return SendPreSerializedToConnection(player.Connection, packet, ref cachedBytes, sendType);
		}

		private static long _targetedSwapHeld;

		/// <summary>Targeted sends dropped by the LiveWorldSwap hold since start (diagnostics).</summary>
		internal static long TargetedSwapHeld => _targetedSwapHeld;

		/// <summary>
		/// Phase 1 (2026-12-18): targeted sends get the protocol 38 LiveWorldSwap hold that <see cref="CanBroadcastTo"/> gives
		/// broadcasts: the world-scoped packets it recognizes (SyncVar, SyncVarBatch, ClientRpc, BuildingConfig, viewport-cullable)
		/// for a planet this client has not acknowledged yet are dropped; the swap completion resyncs that planet. Only that
		/// hold: targeted sends also carry the handshake and the save transfer (before ProtocolVerified, during a hot join),
		/// so the other broadcast filters stay with the senders.
		/// </summary>
		private static bool ShouldHoldTargetedSend(ulong playerId, IPacket packet)
		{
			if (!MultiplayerSession.IsHost || packet == null || !ONI_Together.SharedUniverse.LiveWorldSwapService.HasAnyPendingClientAcks)
				return false;
			if (!ONI_Together.SharedUniverse.LiveWorldSwapService.ShouldSuppressBroadcastToClient(playerId, packet))
				return false;
			_targetedSwapHeld++;
			return true;
		}

		internal static bool SendRawReplayBytesToPlayer(ulong playerId, byte[] rawBytes, PacketSendMode sendType = PacketSendMode.Reliable)
		{
			if (rawBytes == null || rawBytes.Length == 0)
				return false;
			if (MultiplayerSession.IsHost && playerId == MultiplayerSession.HostUserID)
				return false;
			if (!MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var player) || player?.Connection == null)
				return false;
			return NetworkConfig.TransportPacketSender != null
				&& NetworkConfig.TransportPacketSender.SendRawBytes(player.Connection, rawBytes, sendType);
		}

		/// <summary>
		/// Send a packet to a player by their SteamID.
		/// </summary>
		public static bool SendToPlayer(ulong steamID, IPacket packet, PacketSendMode sendType = PacketSendMode.ReliableImmediate)
		{
			using var _ = Profiler.Scope();

			// Prevent host from sending packets to itself (can cause loops and errors)
			if (MultiplayerSession.IsHost && steamID == MultiplayerSession.HostUserID)
			{
				DebugConsole.LogWarning($"[PacketSender] Host attempted to send packet {packet.GetType().Name} to itself - blocked");
				return false;
			}

			if (!MultiplayerSession.ConnectedPlayers.TryGetValue(steamID, out var player) || player.Connection == null)
			{
				DebugConsole.LogWarning($"[PacketSender] No connection found for SteamID {steamID}");
				return false;
			}

			if (ShouldHoldTargetedSend(steamID, packet))
				return false;

			return SendToConnection(player.Connection, packet, sendType);
		}

		internal static bool CanBroadcastTo(MultiplayerPlayer player, IPacket packet = null, int groupId = -1)
		{
			using var _ = Profiler.Scope();

			if (player == null || player.Connection == null)
			{
				return false;
			}

			if (!MultiplayerSession.IsHost || player.PlayerId == MultiplayerSession.HostUserID)
			{
				return true;
			}

			if (!player.ProtocolVerified)
				return false;

			// Hold live world-state broadcasts out of a hot-joining client's socket while their replay buffer is active,
			// preventing out-of-order future packets + duplicates between GameStateRequestPacket and ClientReadyStatusPacket(Ready).
			if (ONI_Together.ServerMode.JoinReplayManager.HasActiveSessions
				&& !(packet is IAllowedWithoutWorldPacket)
				&& ONI_Together.ServerMode.JoinReplayManager.IsHotJoinActiveFor(player.PlayerId, player.PlayerName))
			{
				return false;
			}

			// Protocol 38: suppress broadcasts belonging to a planet undergoing LiveWorldSwap until this client ACKs it,
			// avoiding transient NetId lookup storms while keeping all other planets' traffic 100% live.
			if (ONI_Together.SharedUniverse.LiveWorldSwapService.HasAnyPendingClientAcks
				&& ONI_Together.SharedUniverse.LiveWorldSwapService.ShouldSuppressBroadcastToClient(player.PlayerId, packet, groupId))
			{
				return false;
			}

			return true;
		}

		public static void SendToHost(IPacket packet, PacketSendMode sendType = PacketSendMode.ReliableImmediate)
		{
			using var _ = Profiler.Scope();
			// A setting or an assignment about an object that is being destroyed is no player action (TeardownGuard).
			if (TeardownGuard.ShouldDrop(packet))
				return;

			if (!MultiplayerSession.HostUserID.IsValid())
			{
				DebugConsole.LogWarning($"[PacketSender] Failed to send to host. Host is invalid.");
				return;
			}
			// M3 command pipeline: a side-screen change goes out as an acknowledged Setting command.
			if (packet is ONI_Together.Networking.Packets.World.BuildingConfigPacket config && ONI_Together.Commands.SettingCommandHandler.TryRoute(config))
				return;
			SendToPlayer(MultiplayerSession.HostUserID, packet, sendType);
		}

		// Throttle counter for per-connection send failures so a transport storm
		// does not flood the log. First 5 errors are logged in full, then 1/100 after.
		private static long _sendErrorCount;

		private static void TrySendToConnection(MultiplayerPlayer player, IPacket packet, ref byte[] cachedBytes, PacketSendMode sendType)
		{
			try
			{
				SendPreSerializedToConnection(player.Connection, packet, ref cachedBytes, sendType);
			}
			catch (Exception ex)
			{
				long n = ++_sendErrorCount;
				if (n <= 5 || n % 100 == 0)
				{
					DebugConsole.LogError($"[PacketSender] Send to player {player.PlayerId} failed (packet={packet.GetType().Name}, #{n}): {ex}");
				}
			}
		}

		/// Original single-exclude overload
		public static void SendToAll(IPacket packet, ulong? exclude = null, PacketSendMode sendType = PacketSendMode.Reliable)
		{
			using var _ = Profiler.Scope();
			// A setting or an assignment about an object that is being destroyed is no player action (TeardownGuard).
			if (TeardownGuard.ShouldDrop(packet))
				return;
			byte[] cachedBytes = null;

			if (MultiplayerSession.IsHost && ONI_Together.ServerMode.JoinReplayManager.HasActiveSessions)
				ONI_Together.ServerMode.JoinReplayManager.RecordBroadcast(packet, sendType, ref cachedBytes);

            // Only send this packet if its being observed by a someone
            if (packet is IViewportCullable vp && WorldStateSyncer.Instance != null)
            {
                int cell = vp.GetViewportCell();
                foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
                {
                    if (exclude.HasValue && player.PlayerId == exclude.Value) continue;
                    if (!CanBroadcastTo(player, packet)) continue;
                    if (WorldStateSyncer.Instance.IsCellInPlayerViewport(player.PlayerId, cell))
                        TrySendToConnection(player, packet, ref cachedBytes, sendType);
                }
                return;
            }

            foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (exclude.HasValue && player.PlayerId == exclude.Value)
					continue;

				if (CanBroadcastTo(player, packet))
					TrySendToConnection(player, packet, ref cachedBytes, sendType);
			}
		}

        public static void SendToGroup(int groupId, IPacket packet, PacketSendMode sendType = PacketSendMode.Reliable)
        {
            using var _ = Profiler.Scope();
            // A setting or an assignment about an object that is being destroyed is no player action (TeardownGuard).
            if (TeardownGuard.ShouldDrop(packet))
                return;

            if (!MultiplayerSession.IsHost)
            {
                DebugConsole.LogWarning("[PacketSender] Only the host can send to groups. Tried sending: " + packet.GetType());
                return;
            }

            if (groupId == -1)
            {
                SendToAll(packet, MultiplayerSession.HostUserID, sendType);
                return;
            }

            byte[] cachedBytes = null;
            if (ONI_Together.ServerMode.JoinReplayManager.HasActiveSessions)
                ONI_Together.ServerMode.JoinReplayManager.RecordBroadcast(packet, sendType, ref cachedBytes);

            foreach (var playerId in InterestGroupManager.GetGroupMembersDirect(groupId))
            {
                if (playerId == MultiplayerSession.HostUserID) continue;
                if (!MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var player)) continue;
                if (!CanBroadcastTo(player, packet, groupId)) continue;
                TrySendToConnection(player, packet, ref cachedBytes, sendType);
            }
        }

        public static void SendToAllClients(IPacket packet, PacketSendMode sendType = PacketSendMode.Reliable)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
			{
				DebugConsole.LogWarning("[PacketSender] Only the host can send to all clients. Tried sending: " + packet.GetType());
				return;
			}
			SendToAll(packet, MultiplayerSession.HostUserID, sendType);
		}

		public static void SendToAllExcluding(IPacket packet, HashSet<ulong> excludedIds, PacketSendMode sendType = PacketSendMode.Reliable)
		{
			using var _ = Profiler.Scope();
			// A setting or an assignment about an object that is being destroyed is no player action (TeardownGuard).
			if (TeardownGuard.ShouldDrop(packet))
				return;
			byte[] cachedBytes = null;

			if (MultiplayerSession.IsHost && ONI_Together.ServerMode.JoinReplayManager.HasActiveSessions)
				ONI_Together.ServerMode.JoinReplayManager.RecordBroadcast(packet, sendType, ref cachedBytes);

            if (packet is IViewportCullable vp && WorldStateSyncer.Instance != null)
            {
                int cell = vp.GetViewportCell();
                foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
                {
                    if (excludedIds != null && excludedIds.Contains(player.PlayerId)) continue;
                    if (!CanBroadcastTo(player, packet)) continue;
                    if (WorldStateSyncer.Instance.IsCellInPlayerViewport(player.PlayerId, cell))
                        TrySendToConnection(player, packet, ref cachedBytes, sendType);
                }
                return;
            }

            foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (excludedIds != null && excludedIds.Contains(player.PlayerId))
					continue;

				if (CanBroadcastTo(player, packet))
					TrySendToConnection(player, packet, ref cachedBytes, sendType);
			}
		}

		/// <summary>
		/// Sends a packet to all other players.
		/// Forces the packet origin to be on the host itself
		/// if sent from the host, it goes to all clients.
		/// otherwise it is wrapped in a HostBroadcastPacket and sent to the host for rebroadcasting.
		///
		/// </summary>
		/// <param name="packet"></param>
		public static void SendToAllOtherPeersFromHost(IPacket packet)
		{
			using var _ = Profiler.Scope();
			// A setting or an assignment about an object that is being destroyed is no player action (TeardownGuard).
			if (TeardownGuard.ShouldDrop(packet))
				return;

			if (!MultiplayerSession.InActiveSession)
			{
				DebugConsole.LogWarning("[PacketSender] Not in a multiplayer session, cannot send to other peers");
				return;
			}
			//DebugConsole.Log("[PacketSender] Sending packet to all other peers: " + packet.GetType().Name + " from host");

			if (MultiplayerSession.IsHost)
				SendToAllClients(packet);
			else
				SendToHost(new HostBroadcastPacket(packet, Utils.NilUlong()));
		}

		public static void SendToAllOtherPeersFromHost_API(object api_packet)
		{
			using var _ = Profiler.Scope();

			var type = api_packet.GetType();
			if (!PacketRegistry.HasRegisteredPacket(type))
			{
				DebugConsole.LogError($"[PacketSender] Attempted to send unregistered packet type: {type.Name}");
				return;
			}
			if (!API_Helper.WrapApiPacket(api_packet, out var packet))
			{
				DebugConsole.LogError($"[PacketSender] Failed to wrap API packet of type: {type.Name}");
				return;
			}
			SendToAllOtherPeersFromHost(packet);
		}


		/// <summary>
		/// Sends a packet to all other players.
		/// if sent from the host, it goes to all clients.
		/// otherwise it is wrapped in a HostBroadcastPacket and sent to the host for rebroadcasting.
		/// </summary>
		/// <param name="packet"></param>
		public static void SendToAllOtherPeers(IPacket packet)
		{
			using var _ = Profiler.Scope();
			// A setting or an assignment about an object that is being destroyed is no player action (TeardownGuard).
			if (TeardownGuard.ShouldDrop(packet))
				return;

			if (!MultiplayerSession.InActiveSession)
			{
				DebugConsole.LogWarning("[PacketSender] Not in a multiplayer session, cannot send to other peers");
				return;
			}
			//DebugConsole.Log("[PacketSender] Sending packet to all other peers: " + packet.GetType().Name);

			if (MultiplayerSession.IsHost)
				SendToAllClients(packet);
			else if (packet is IBulkablePacket && packet is not IClientRelayable)
				SendToHost(packet);
			else
				SendToHost(new HostBroadcastPacket(packet, MultiplayerSession.LocalUserID));
		}

		public static void SendToAllOtherPeers_API(object api_packet)
		{
			using var _ = Profiler.Scope();

			var type = api_packet.GetType();
			if (!PacketRegistry.HasRegisteredPacket(type))
			{
				DebugConsole.LogError($"[PacketSender] Attempted to send unregistered packet type: {type.Name}");
				return;
			}
			if (!API_Helper.WrapApiPacket(api_packet, out var packet))
			{
				DebugConsole.LogError($"[PacketSender] Failed to wrap API packet of type: {type.Name}");
				return;
			}
			SendToAllOtherPeers(packet);
		}

		/// <summary>
		/// custom types, interfaces and enums are not directly usable across assembly boundaries
		/// </summary>
		/// <param name="api_packet">data object of the packet class that got registered with a ModApiPacket wrapper earlier</param>
		/// <param name="exclude"></param>
		/// <param name="sendType"></param>
		public static void SendToAll_API(object api_packet, ulong? exclude = null, int sendType = (int)PacketSendMode.Reliable)
		{
			using var _ = Profiler.Scope();

			var type = api_packet.GetType();
			if (!PacketRegistry.HasRegisteredPacket(type))
			{
				DebugConsole.LogError($"[PacketSender] Attempted to send unregistered packet type: {type.Name}");
				return;
			}
			if (!API_Helper.WrapApiPacket(api_packet, out var packet))
			{
				DebugConsole.LogError($"[PacketSender] Failed to wrap API packet of type: {type.Name}");
				return;
			}
			SendToAll(packet, exclude, (PacketSendMode)sendType);
		}

		public static void SendToAllClients_API(object api_packet, int sendType = (int)PacketSendMode.Reliable)
		{
			using var _ = Profiler.Scope();

			var type = api_packet.GetType();
			if (!PacketRegistry.HasRegisteredPacket(type))
			{
				DebugConsole.LogError($"[PacketSender] Attempted to send unregistered packet type: {type.Name}");
				return;
			}

			if (!API_Helper.WrapApiPacket(api_packet, out var packet))
			{
				DebugConsole.LogError($"[PacketSender] Failed to wrap API packet of type: {type.Name}");
				return;
			}
			SendToAllClients(packet, (PacketSendMode)sendType);
		}

		public static void SendToAllExcluding_API(object api_packet, HashSet<ulong> excludedIds, int sendType = (int)PacketSendMode.Reliable)
		{
			using var _ = Profiler.Scope();

			var type = api_packet.GetType();
			if (!PacketRegistry.HasRegisteredPacket(type))
			{
				DebugConsole.LogError($"[PacketSender] Attempted to send unregistered packet type: {type.Name}");
				return;
			}

			if (!API_Helper.WrapApiPacket(api_packet, out var packet))
			{
				DebugConsole.LogError($"[PacketSender] Failed to wrap API packet of type: {type.Name}");
				return;
			}
			SendToAllExcluding(packet, excludedIds, (PacketSendMode)sendType);
		}

		public static void SendToPlayer_API(ulong steamID, object api_packet, int sendType = (int)PacketSendMode.ReliableImmediate)
		{
			using var _ = Profiler.Scope();

			var type = api_packet.GetType();
			if (!PacketRegistry.HasRegisteredPacket(type))
			{
				DebugConsole.LogError($"[PacketSender] Attempted to send unregistered packet type: {type.Name}");
				return;
			}

			if (!API_Helper.WrapApiPacket(api_packet, out var packet))
			{
				DebugConsole.LogError($"[PacketSender] Failed to wrap API packet of type: {type.Name}");
				return;
			}
			SendToPlayer(steamID, packet, (PacketSendMode)sendType);
		}

		public static void SendToHost_API(object api_packet, int sendType = (int)PacketSendMode.ReliableImmediate)
		{
			using var _ = Profiler.Scope();

			var type = api_packet.GetType();
			if (!PacketRegistry.HasRegisteredPacket(type))
			{
				DebugConsole.LogError($"[PacketSender] Attempted to send unregistered packet type: {type.Name}");
				return;
			}

			if (!API_Helper.WrapApiPacket(api_packet, out var packet))
			{
				DebugConsole.LogError($"[PacketSender] Failed to wrap API packet of type: {type.Name}");
				return;
			}
			SendToHost(packet, (PacketSendMode)sendType);
		}

	}
}
