using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.States;
using ONI_Together.Networking.Transport.Lan;
using ONI_Together.Networking.Transport.Steamworks;
using Steamworks;
using Shared.Profiling;

namespace ONI_Together.Networking
{
	public class ReadyManager
	{

		public static void SetupListeners()
		{
			using var _ = Profiler.Scope();

			SteamLobby.OnLobbyMembersRefreshed += UpdateReadyStateTracking;
		}

		public static void SendAllReadyPacket(ulong excludePlayerId = 0)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
				return;

			//CoroutineRunner.RunOne(DelayAllReadyBroadcast());
			if (excludePlayerId != 0)
				PacketSender.SendToAllExcluding(new AllClientsReadyPacket(), new System.Collections.Generic.HashSet<ulong> { excludePlayerId });
			else
				PacketSender.SendToAllClients(new AllClientsReadyPacket());
			AllClientsReadyPacket.ProcessAllReady();
		}

		public static void SendStatusUpdatePacketToClients()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
				return;

			string text = GetScreenText();
			var packet = new ClientReadyStatusUpdatePacket
			{
				Message = text
			};
			PacketSender.SendToAllClients(packet);
		}

		public static void SendReadyStatusPacket(ClientReadyState state)
		{
			using var _ = Profiler.Scope();

			// Host is always considered ready so it doesn't send these
			if (MultiplayerSession.IsHost)
				return;

			var packet = new ClientReadyStatusPacket
			{
				SenderId = NetworkConfig.GetLocalID(),
				Status = state,
				PlayerName = Utils.GetLocalPlayerName()
			};
			if (state == ClientReadyState.Ready && Utils.IsInGame())
			{
				if (ClusterManager.Instance != null)
					packet.ActiveWorldId = ClusterManager.Instance.activeWorldId;
				if (ONI_Together.Networking.Components.WorldStateSyncer.TryGetLocalViewport(out var rect, margin: 0))
				{
					packet.HasViewport = true;
					packet.ViewMinX = rect.xMin;
					packet.ViewMinY = rect.yMin;
					packet.ViewMaxX = rect.xMax;
					packet.ViewMaxY = rect.yMax;
				}
			}
			PacketSender.SendToHost(packet);
		}

		public static void MarkAllAsUnready()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
				return;

			if (MultiplayerSession.ConnectedPlayers.TryGetValue(MultiplayerSession.HostUserID, out var host))
				host.readyState = ClientReadyState.Ready; // Host is always ready

			foreach (MultiplayerPlayer player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (player.PlayerId == MultiplayerSession.HostUserID)
					continue;

				player.readyState = ClientReadyState.Unready;
			}
			RefreshScreen();
		}

		public static void SetPlayerReadyState(MultiplayerPlayer player, ClientReadyState state)
		{
			using var _ = Profiler.Scope();

			if (player.PlayerId == MultiplayerSession.HostUserID)
				return;

			player.readyState = state;
		}

		public static void RefreshScreen()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession)
				return;

			string text = GetScreenText();
			MultiplayerOverlay.Show(text);
		}

		private static string GetScreenText()
		{
			using var _ = Profiler.Scope();

			var pendingLanNames = GetPendingLanLoadingNames();
			bool dedicated = MultiplayerSession.IsDedicatedServer;
			bool includeImplicitHost = !dedicated && MultiplayerSession.IsHost && !MultiplayerSession.ConnectedPlayers.ContainsKey(MultiplayerSession.HostUserID);
			int readyCount = GetReadyCount() + (includeImplicitHost ? 1 : 0);
			int playerRowCount = 0;
			foreach (MultiplayerPlayer player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (dedicated && player.PlayerId == MultiplayerSession.HostUserID)
					continue;
				playerRowCount++;
			}
			int maxPlayers = playerRowCount + pendingLanNames.Count + (includeImplicitHost ? 1 : 0);
			string message = string.Format(STRINGS.UI.MP_OVERLAY.SYNC.WAITING_FOR_PLAYERS_SYNC, readyCount, maxPlayers);
			if (includeImplicitHost)
			{
				message += $"{Utils.GetLocalPlayerName()}: {GetReadyText(ClientReadyState.Ready)}\n";
			}
			foreach (MultiplayerPlayer player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (dedicated && player.PlayerId == MultiplayerSession.HostUserID)
					continue;
				message += $"{player.PlayerName}: {GetReadyText(player.readyState)}\n";
			}
			foreach (string loadingName in pendingLanNames)
			{
				message += $"{loadingName}: {GetReadyText(ClientReadyState.Loading)}\n";
			}
			return message;
		}

		private static System.Collections.Generic.List<string> GetPendingLanLoadingNames()
		{
			return NetworkConfig.TransportServer?.GetPendingLoadingClientNames()
				?? new System.Collections.Generic.List<string>();
		}

		private static bool HasPendingLanLoadingClients()
		{
			return NetworkConfig.TransportServer != null && NetworkConfig.TransportServer.HasPendingLoadingClients();
		}

		private static int GetReadyCount()
		{
			using var _ = Profiler.Scope();

			bool dedicated = MultiplayerSession.IsDedicatedServer;
			int count = 0;
			foreach (MultiplayerPlayer player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (dedicated && player.PlayerId == MultiplayerSession.HostUserID)
					continue;
				if (player.readyState.Equals(ClientReadyState.Ready))
				{
					count++;
				}
			}
			return count;
		}

		private static string GetReadyText(ClientReadyState readyState)
		{
			using var _ = Profiler.Scope();

			switch (readyState)
			{
				case ClientReadyState.Ready:
					return STRINGS.UI.MP_OVERLAY.SYNC.READYSTATE.READY;
				case ClientReadyState.Unready:
				case ClientReadyState.Loading:
					return STRINGS.UI.MP_OVERLAY.SYNC.READYSTATE.UNREADY;
			}
			return STRINGS.UI.MP_OVERLAY.SYNC.READYSTATE.UNKNOWN;
		}

		private static void UpdateReadyStateTracking(CSteamID id)
		{
			using var _ = Profiler.Scope();

			DebugConsole.LogAssert($"Update ready state tracking for {id}");
			if (!MultiplayerSession.IsHost)
				return;
			if (MultiplayerOverlay.IsOpen)
				RefreshScreen();
		}

		/// <summary>
		/// HOST ONLY - Check if all connected clients are ready
		/// </summary>
		/// <returns></returns>
		public static bool IsEveryoneReady()
		{
			using var _ = Profiler.Scope();

			if (HasPendingLanLoadingClients())
				return false;

			bool dedicated = MultiplayerSession.IsDedicatedServer;
			bool result = true;
			foreach (MultiplayerPlayer player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (dedicated && player.PlayerId == MultiplayerSession.HostUserID)
					continue;
				if (player.readyState != ClientReadyState.Ready)
				{
					result = false;

					break;
				}
			}
			return result;
		}

		private static bool HasAnyRemotePlayers()
		{
			return MultiplayerSession.HasRemotePlayers;
		}

		internal static void RefreshReadyState(ulong excludeAllReadyPlayerId = 0)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession)
				return;

			if (MultiplayerSession.IsQuitting)
				return;

			DebugConsole.Log("Refreshing ready state...");
			if (!HasAnyRemotePlayers() && !HasPendingLanLoadingClients())
			{
				AllClientsReadyPacket.ProcessAllReady();//bypass sending packet if its just the host left
				return;
			}

			bool allReady = ReadyManager.IsEveryoneReady();
			if (allReady)
			{
				ReadyManager.SendAllReadyPacket(excludeAllReadyPlayerId);
			}
			else
			{
				// During Zero-Pause Hot-Join, never cover live playing teammates' screens with a blocking waiting overlay.
				if (ONI_Together.ServerMode.JoinReplayManager.ShouldSuppressHostWaitingOverlay())
				{
					return;
				}

				if (MultiplayerSession.IsHost && MultiplayerOverlay.IsOpen)
					ReadyManager.RefreshScreen();

				// Broadcast updated overlay message to all clients
				ReadyManager.SendStatusUpdatePacketToClients();
			}
		}
	}
}
