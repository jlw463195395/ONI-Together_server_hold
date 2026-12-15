using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.States;
using ONI_Together.Networking.Transport.Lan;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.UI;
using System.IO;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Core
{
	class ClientReadyStatusPacket : IPacket, IPriorityPacket, IAllowedWithoutWorldPacket
	{
		public ulong SenderId;
		public ClientReadyState Status = ClientReadyState.Unready;
		public string PlayerName = string.Empty;
		public int ActiveWorldId = -1;
		public bool HasViewport;
		public int ViewMinX;
		public int ViewMinY;
		public int ViewMaxX;
		public int ViewMaxY;

		public ClientReadyStatusPacket() { }

		public ClientReadyStatusPacket(ulong senderId, ClientReadyState status)
		{
			using var _ = Profiler.Scope();

			SenderId = senderId;
			Status = status;
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write((int)Status);
			writer.Write(SenderId);
			writer.Write(PlayerName ?? string.Empty);
			writer.Write(ActiveWorldId);
			writer.Write(HasViewport);
			if (HasViewport)
			{
				writer.Write(ViewMinX);
				writer.Write(ViewMinY);
				writer.Write(ViewMaxX);
				writer.Write(ViewMaxY);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			Status = (ClientReadyState)reader.ReadInt32();
			SenderId = reader.ReadUInt64();
			PlayerName = reader.ReadString();
			ActiveWorldId = reader.ReadInt32();
			HasViewport = reader.ReadBoolean();
			if (HasViewport)
			{
				ViewMinX = reader.ReadInt32();
				ViewMinY = reader.ReadInt32();
				ViewMaxX = reader.ReadInt32();
				ViewMaxY = reader.ReadInt32();
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
			{
				if (string.IsNullOrEmpty(PlayerName))
					return;

				MultiplayerSession.KnownPlayerNames[SenderId] = PlayerName;

				if (SenderId == MultiplayerSession.HostUserID)
				{
					var host = MultiplayerSession.GetPlayer(SenderId);
					if (host != null)
					{
						host.PlayerName = PlayerName;
					}
				}
				else
				{
					var client = NetworkConfig.TransportClient;
					bool isLoading = client != null && SenderId == MultiplayerSession.LocalUserID && client.IsLoadingReconnect;
					if (isLoading)
					{
						client.IsLoadingReconnect = false;
					}
					else
					{
					OxySyncChat.AddSystemMessage(
						string.Format(STRINGS.UI.MP_CHATWINDOW.CHAT_CLIENT_JOINED, PlayerName));
					}
				}
				return;
			}

			MultiplayerPlayer player;
			MultiplayerSession.ConnectedPlayers.TryGetValue(SenderId, out player);

			if (player == null)
			{
				// Normal while joining: the client sends Loading and closes its first connection to load the save, and the
				// host may handle the status after the disconnect removed that player (188: about every other join). It used
				// to be a soft "-[ERROR]" log line, which the runtime scenarios count as a failure.
				DebugConsole.Log($"[ClientReadyStatusPacket] {Status} from {SenderId}, who is no longer connected; ignored");
				return;
			}

			if (Status == ClientReadyState.Loading)
			{
				ReadyManager.SetPlayerReadyState(player, ClientReadyState.Loading);
				NetworkConfig.TransportServer?.MarkClientLoading(SenderId, player.PlayerName);
				if (!ONI_Together.ServerMode.JoinReplayManager.ShouldSuppressHostWaitingOverlay()
					&& !ONI_Together.ServerMode.JoinReplayManager.IsHotJoinActiveFor(SenderId, player.PlayerName))
				{
					ReadyManager.RefreshScreen();
					ReadyManager.SendStatusUpdatePacketToClients();
				}
				return;
			}

			bool nameChanged = !string.IsNullOrEmpty(PlayerName) && player.PlayerName != PlayerName;
			if (nameChanged)
			{
				player.PlayerName = PlayerName;
				MultiplayerSession.KnownPlayerNames[SenderId] = PlayerName;
			}

			ReadyManager.SetPlayerReadyState(player, Status);
			ONI_Together.ServerMode.DedicatedDiagnostics.GetPeerEndpointAndRtt(SenderId, out string peerIp, out int peerRttMs);
			string actor = ONI_Together.ServerMode.DedicatedDiagnostics.FormatActor(SenderId, player.PlayerName);
			DebugConsole.Log($"[ClientReadyStatusPacket] actor={actor} status={Status} ip={peerIp} rttMs={peerRttMs}");

			bool consumedLoadingReconnect = false;
			if (Status == ClientReadyState.Ready)
			{
				SyncProgressPacket.RemoveClientProgress(SenderId, closeOverlay: false);
				if (NetworkConfig.TransportServer != null)
					consumedLoadingReconnect = NetworkConfig.TransportServer.ConsumeReconnectFromLoad(SenderId, player.PlayerName);
			}

			if (nameChanged)
			{
				// Only consume a pending loading-reconnect flag on Ready (never on Unready),
				// so duplicate "joined" system messages are properly suppressed on reconnect.
				bool isLoadingReconnect = consumedLoadingReconnect;

				if (!isLoadingReconnect)
				{
					OxySyncChat.AddSystemMessage(
						string.Format(STRINGS.UI.MP_CHATWINDOW.CHAT_CLIENT_JOINED, player.PlayerName));
				}

				PacketSender.SendToAllClients(new ClientReadyStatusPacket
				{
					SenderId = MultiplayerSession.HostUserID,
					PlayerName = Utils.GetLocalPlayerName()
				});

				if (!isLoadingReconnect)
				{
					PacketSender.SendToAllClients(new ClientReadyStatusPacket
					{
						SenderId = SenderId,
						PlayerName = player.PlayerName
					});
				}
				else
				{
					// Still inform the reconnecting client itself (clears IsLoadingReconnect) without re-spamming teammates' chat.
					PacketSender.SendToPlayer(SenderId, new ClientReadyStatusPacket
					{
						SenderId = SenderId,
						PlayerName = player.PlayerName
					});
				}
			}

			bool hotJoinReplayed = false;
			if (Status == ClientReadyState.Ready)
			{
				// Register the joining client's active world + initial camera viewport BEFORE replay & catch-up
				// so OxySyncManager.SendDirtyCatchUpToPlayer and CellDeltaSyncer immediately target their exact view!
				if (ActiveWorldId >= 0 || HasViewport)
				{
					SafeJoinStep("InitialViewport", () => PlayerCursorPacket.ApplyInitialViewport(SenderId, ActiveWorldId, HasViewport, ViewMinX, ViewMinY, ViewMaxX, ViewMaxY));
				}

				// Zero-Pause Buffered Hot-Join: replay buffered reliable broadcasts synchronously on Channel 0,
				// or retry a fresh zero-pause hot-join snapshot before ever falling back to standard pause.
				if (ONI_Together.ServerMode.JoinReplayManager.TryCompleteOnClientReady(SenderId, player.PlayerName, out hotJoinReplayed, out bool requiresFallbackSnapshot)
					&& requiresFallbackSnapshot)
				{
					ONI_Together.SharedUniverse.PlayerIdentityService.TryGetPlayerKey(SenderId, out string fallbackKey);
					int retry = ONI_Together.ServerMode.JoinReplayManager.IncrementFallbackRetryCount(SenderId, fallbackKey, player.PlayerName);
					bool keepZeroPause = ONI_Together.ServerMode.DedicatedServerConfig.Current.HotJoinEnabled
						&& ONI_Together.ServerMode.JoinReplayManager.HasOtherActiveRunningPlayers(SenderId)
						&& retry <= ONI_Together.ServerMode.JoinReplayManager.MaxZeroPauseFallbackRetries;
					DebugConsole.LogWarning($"[ClientReadyStatusPacket] Hot-join fallback for {actor}: retry={retry}/{ONI_Together.ServerMode.JoinReplayManager.MaxZeroPauseFallbackRetries}, mode={(keepZeroPause ? "zero-pause-retry" : "standard-pause")}.");
					ReadyManager.SetPlayerReadyState(player, ClientReadyState.Loading);
					NetworkConfig.TransportServer?.MarkClientLoading(SenderId, player.PlayerName);
					SaveFileRequestPacket.SendSaveFile(SenderId, forceStandardPause: !keepZeroPause);
					return;
				}

				// Seed speed preference for unvoted newcomers joining an actively running 2x/3x server so they
				// never throttle existing teammates down to 1x before pressing any speed button.
				SafeJoinStep("GameSpeedSyncer", () => ONI_Together.Networking.OxySync.Components.GameSpeedSyncer.SeedNewPlayerSpeedIfUnset(SenderId));

				// Send feature flags, shared-universe ownership, player defaults, commands, and rocket state
				// BEFORE RefreshReadyState() broadcasts AllClientsReadyPacket to drop the client loading overlay,
				// preventing a ~600ms window where UI tables treat other players' worlds as unowned.
				// Isolate every manager snapshot so a single faulty component can never abort AllClientsReadyPacket.
				SafeJoinStep("FeatureFlags", () => ONI_Together.Networking.Synchronization.FeatureFlags.OnClientReady(SenderId));
				SafeJoinStep("HomeClaimService", () => ONI_Together.SharedUniverse.HomeClaimService.OnClientReady(SenderId));
				SafeJoinStep("CommandHost", () => ONI_Together.Commands.CommandHost.OnClientReady(SenderId));
				SafeJoinStep("RocketCraftStateSync", () => ONI_Together.Rockets.RocketCraftStateSync.OnClientReady(SenderId));
				SafeJoinStep("BionicSyncManager", () => ONI_Together.Networking.Packets.Bionics.BionicSyncManager.SendJoinSnapshot(SenderId));
				SafeJoinStep("PrinterceptorSyncManager", () => ONI_Together.Networking.Packets.World.PrinterceptorSyncManager.SendJoinSnapshot(SenderId));
				SafeJoinStep("ClusterHazardSyncManager", () => ONI_Together.Networking.Packets.World.ClusterHazardSyncManager.SendJoinSnapshot(SenderId));
				SafeJoinStep("MutantPlantSyncManager", () => ONI_Together.Networking.Packets.World.MutantPlantSyncManager.SendJoinSnapshot(SenderId));
				SafeJoinStep("CritterScaleAndSicknessSyncManager", () => ONI_Together.Networking.Packets.World.CritterScaleAndSicknessSyncManager.SendJoinSnapshot(SenderId));
				SafeJoinStep("CosmeticsAndUserMenuSyncManager", () => ONI_Together.Networking.Packets.World.CosmeticsAndUserMenuSyncManager.SendJoinSnapshot(SenderId));
				// Protocol 30+: push operational states, active worker lasers, logic states, suit tanks,
				// building visuals, and duplicant attribute levels before dropping the ready overlay
				// so late join & Hard Sync converge on the very first frame.
				SafeJoinStep("RequestOperationalStatePacket", () => ONI_Together.Networking.Packets.World.Buildings.RequestOperationalStatePacket.SendAllToPlayer(SenderId));
				SafeJoinStep("StandardWorker_Patches", () => ONI_Together.Patches.DuplicantActions.StandardWorker_Patches.SendActiveWorkersSnapshotToPlayer(SenderId));
				SafeJoinStep("LogicStateSyncer", () => ONI_Together.Networking.Components.LogicStateSyncer.Instance?.SendAllStatesToPlayer(SenderId));
				SafeJoinStep("SuitTankSyncManager", () => ONI_Together.Networking.Packets.World.SuitTankSyncManager.SendJoinSnapshot(SenderId));
				SafeJoinStep("BuildingMeterVisualSyncManager", () => ONI_Together.Networking.Packets.World.BuildingMeterVisualSyncManager.SendJoinSnapshot(SenderId));
				SafeJoinStep("AttributeLevelsSyncManager", () => ONI_Together.Networking.Packets.World.AttributeLevelsSyncManager.SendJoinSnapshot(SenderId));
				SafeJoinStep("PlantSyncer", () => ONI_Together.Networking.OxySync.Components.PlantSyncer.SendWiltingJoinSnapshot(SenderId));

				// P1-8: Immediately arm cell & conduit sync when a player reaches Ready so the first
				// joining player never experiences a 5-second initial sync blackout.
				SafeJoinStep("WorldStateSyncer", () => ONI_Together.Networking.Components.WorldStateSyncer.NotifyPlayerReady(SenderId));
				SafeJoinStep("ConduitFlowSyncer", () => ONI_Together.Networking.Components.ConduitFlowSyncer.ForceRefreshForPlayer(SenderId));
				SafeJoinStep("SolidConduitSyncer", () => ONI_Together.Networking.Components.SolidConduitSyncer.ForceRefreshForPlayer(SenderId));

				// Re-evaluate dedicated idle/unpause policy now that ReadyRemotePlayerCount increased.
				SafeJoinStep("WorldTimelineService", () => ONI_Together.SharedUniverse.WorldTimelineService.PollDedicatedIdleCheck());

				if (hotJoinReplayed)
				{
					// P1-6: Force-flush ALL pending bulk packets for this client onto Channel 0 FIRST (ignoring interval timers),
					// then send AllClientsReadyPacket on Reliable Ordered Channel 0 so strict causal FIFO arrival is guaranteed.
					PacketSender.FlushAllPendingBulkPackets(player.Connection);
					byte[] readyBytes = PacketSender.SerializePacketForSending(new AllClientsReadyPacket());
					PacketSender.SendRawReplayBytesToPlayer(SenderId, readyBytes, PacketSendMode.Reliable);
				}
			}

			bool allReady = ReadyManager.IsEveryoneReady();
			DebugConsole.Log($"[ClientReadyStatusPacket] Is everyone ready? {allReady}");
			if (hotJoinReplayed && allReady
				&& !ONI_Together.ServerMode.MultiplayerPauseHold.HasTransientOperationalHold)
			{
				if (ONI_Together.Menus.MultiplayerOverlay.IsOpen)
					ONI_Together.Menus.MultiplayerOverlay.Close();
				// AllClientsReadyPacket was already sent directly to the hot-joining client above;
				// never broadcast a redundant overlay-flickering AllClientsReadyPacket to live teammates.
				ONI_Together.ServerMode.MultiplayerPauseHold.OnAllClientsReady();
				return;
			}
			if (!allReady && !ONI_Together.ServerMode.JoinReplayManager.ShouldSuppressHostWaitingOverlay())
			{
				ReadyManager.RefreshScreen();
			}
			ReadyManager.RefreshReadyState(excludeAllReadyPlayerId: hotJoinReplayed ? SenderId : 0);
		}

		private void SafeJoinStep(string step, System.Action action)
		{
			try
			{
				action();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[ClientReadyStatusPacket] Join step '{step}' failed for sender={SenderId}: {ex.GetType().Name}: {ex.Message}");
			}
		}
	}
}
