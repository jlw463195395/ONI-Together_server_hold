using System;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.OxySync;
using ONI_Together.Networking.States;
using Shared.Profiling;
using System.Collections.Generic;
using Shared;
using UnityEngine;
using YamlDotNet.Core;
using Object = UnityEngine.Object;

namespace ONI_Together.Networking
{
	public static class MultiplayerSession
	{

		public static bool ShouldHostAfterLoad = false;

        /// <summary>
        /// HOST ONLY - Returns a list of connected players
		/// <para>For clients use NetworkConfig.GetConnectedClients() instead</para>
        /// </summary>
        public static readonly Dictionary<ulong, MultiplayerPlayer> ConnectedPlayers = new Dictionary<ulong, MultiplayerPlayer>();

		[API_Method]
		public static ulong LocalUserID => NetworkConfig.GetLocalID();

		[System.Obsolete] //Keep for api compatibility
		public static ulong LocalSteamID => LocalUserID;
		[System.Obsolete] //Keep for api compatibility
		public static ulong HostSteamID => HostUserID;

		[API_Method]
		public static ulong HostUserID { get; set; } = Utils.NilUlong();

		public static string ServerIp { get; set; } = "127.0.0.1";
		public static int ServerPort { get; set; } = 7777;

		public static bool IsQuitting { get; set; } = false;

		private static bool _inActiveSession = false;
		public static bool InActiveSession
		{
			get => _inActiveSession;
			set
			{
				_inActiveSession = value;
				InSession = value;
				Game.Instance?.Trigger(MP_HASHES.OnInSessionChanged, value ? BoxedBools.True : BoxedBools.False);
			}
		}
		//[Obsolete] 
		[API_Method] private static bool InSession = false;
		
		public static bool IsDedicatedServer =>
			IsHost && ONI_Together.SharedUniverse.SharedUniverseSettings.IsDedicatedServer;

		/// <summary>HOST: number of connected remote players (excludes internal HostUserID routing entry).</summary>
		public static int RemotePlayerCount
		{
			get
			{
				int count = 0;
				ulong hostId = HostUserID;
				foreach (var kv in ConnectedPlayers)
				{
					if (kv.Key != hostId)
						count++;
				}
				return count;
			}
		}

		/// <summary>
		/// HOST: number of connected remote players who have finished loading and are actively in-game (<c>Ready</c>).
		/// Excludes clients still in the main menu downloading/loading the save so empty/post-QuickSL dedicated servers
		/// do not unpause simulation prematurely before any player is actually in game.
		/// </summary>
		public static int ReadyRemotePlayerCount
		{
			get
			{
				int count = 0;
				ulong hostId = HostUserID;
				foreach (var kv in ConnectedPlayers)
				{
					if (kv.Key != hostId
						&& kv.Value != null
						&& kv.Value.Connection != null
						&& kv.Value.readyState == ClientReadyState.Ready)
					{
						count++;
					}
				}
				return count;
			}
		}

		/// <summary>HOST: true when at least one remote client (Key != HostUserID) is connected.</summary>
		public static bool HasRemotePlayers
		{
			get
			{
				ulong hostId = HostUserID;
				foreach (var kv in ConnectedPlayers)
				{
					if (kv.Key != hostId)
						return true;
				}
				return false;
			}
		}

		public static bool SessionHasPlayers => InActiveSession && (IsHost ? HasRemotePlayers : ConnectedPlayers.Count > 1);
		public static bool NotInSession => !InActiveSession;

		public static int PlayerCount => Shared.Networking.SessionPlayerCounter.VisiblePlayerCount(
			ConnectedPlayers.Count,
			RemotePlayerCount,
			IsHost,
			IsDedicatedServer);

		[API_Method]
		public static bool IsHost { get; set; } //HostUserID == LocalUserID;

		[API_Method]
		public static bool IsClient => InActiveSession && !IsHost;

		/// <summary>
		/// P0-6: True throughout the entire client lifecycle — including <c>SaveLoader.Load</c>,
		/// <c>Game.OnSpawn</c>, and the async UDP/Steam reconnect window before <c>ClientState.InGame</c> —
		/// so client Sim guards and snapshot hooks are never bypassed during save load or reconnect.
		/// Never true for hosts or singleplayer loads.
		/// </summary>
		public static bool IsClientOrLoadingMultiplayer =>
			!IsHost && (
				IsClient
				|| SaveHelper.IsLoadingMultiplayerSave
				|| GameClient.HasCachedConnection()
				|| GameClient.State == ClientState.LoadingWorld
				|| GameClient.State == ClientState.Connecting
				|| GameClient.State == ClientState.Connected
				|| GameClient.IsWaitingForHostReload
			);

		public static bool IsHostInSession => IsHost && InActiveSession;

		public static readonly Dictionary<ulong, PlayerCursor> PlayerCursors = new Dictionary<ulong, PlayerCursor>();

		public static readonly Dictionary<ulong, string> KnownPlayerNames = new Dictionary<ulong, string>();

		[API_Method]
		public static bool TryGetPlayerCursorPos(ulong playerId, out Vector3 cursorPos)
		{
			cursorPos = default;
			if(!PlayerCursors.TryGetValue(playerId, out var cursor)) 
				return false;
			cursorPos = cursor.transform.position;
			return true;
		}
		[API_Method]
		public static bool TryGetPlayerColor(ulong playerId, out Color color)
		{
			color = default;
			if (!PlayerCursors.TryGetValue(playerId, out var cursor))
				return false;
			color = cursor.PlayerColor;
			return true;
		}
		

		public static void Clear()
		{
			using var _ = Profiler.Scope();

			ConnectedPlayers.Clear();
			InterestGroupManager.Clear();
			ONI_Together.SharedUniverse.PlayerIdentityService.OnSessionCleared();
			KnownPlayerNames.Clear();
			HostUserID = Utils.NilUlong();
			WorkProgressPatch.ClearTracking();
			RemoteProgressRegistry.ClearAll();
			ONI_Together.Networking.Packets.Animation.StandardWorker_WorkingState_Packet.ClearState();
			ONI_Together.Networking.Packets.Core.ChunkedPacket.Clear();
			ONI_Together.Networking.Components.DuplicantChoreBroadcaster.Clear();
			PacketSender.ClearBulkQueues();
			ONI_Together.Misc.World.SaveChunkAssembler.Clear();
			SaveFileTransferManager.Clear();
			ONI_Together.Networking.Packets.World.SaveFileRequestPacket.ResetOnSessionClear();
			ONI_Together.ServerMode.JoinReplayManager.ClearAll();
			ONI_Together.ServerMode.DedicatedCommandHandler.ClearPendingKicks();
			ONI_Together.Networking.OxySync.Components.GameSpeedSyncer.ResetGovernance();
			GameServerHardSync.Reset();
			ONI_Together.Networking.Packets.World.SyncProgressPacket.Clear();
			ONI_Together.Networking.OxySync.DupeWorldInterest.ResetOnLevelLoad();
			ONI_Together.Networking.OxySync.Components.PlantBranchSync.ResetOnLevelLoad();
			ONI_Together.Commands.CommandHost.ResetOnLevelLoad();
			ONI_Together.Commands.CommandClient.ResetOnLevelLoad();
			ONI_Together.Patches.World.SideScreen.PlayerControlledTogglePatchState.HadPendingToggle.Clear();
			ONI_Together.Misc.World.InstantiationBatcher.ResetOnLevelLoad();
			ONI_Together.Misc.World.WorldUpdateBatcher.ResetOnLevelLoad();
			ONI_Together.Networking.Synchronization.WorldViewRegistry.ResetOnLevelLoad();
			ONI_Together.SharedUniverse.HomeClaimClient.ResetOnLevelLoad();
			ONI_Together.Networking.Components.StatusBroadcaster.ResetOnLevelLoad();
			ONI_Together.Patches.Duplicant.SendWhenRegistered.ResetOnLevelLoad();
			ONI_Together.Networking.Synchronization.DeferredDrops.ResetOnLevelLoad();
			ONI_Together.Patches.World.Buildings.ComplexFabricator_Patches.ResetOnLevelLoad();
			ONI_Together.Networking.OxySync.Components.OxySyncChat.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.World.ReceptacleOccupantPacket.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.World.Buildings.RequestOperationalStatePacket.ResetOnLevelLoad();
			ONI_Together.Patches.Duplicant.EffectsPatch.ResetOnLevelLoad();
			ONI_Together.Patches.Navigation.NavigatorExtensions.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.Core.NavigatorPathPacket.ResetOnLevelLoad();
			ONI_Together.Patches.World.WorldDamagePatch.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.Bionics.BionicSyncManager.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.World.PrinterceptorSyncManager.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.World.ClusterHazardSyncManager.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.World.MutantPlantSyncManager.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.World.CritterScaleAndSicknessSyncManager.ResetOnLevelLoad();
			ONI_Together.Networking.Packets.World.CosmeticsAndUserMenuSyncManager.ResetOnLevelLoad();
			ONI_Together.SharedUniverse.SingleWorldSwapChunkPacket.ResetOnLevelLoad();
			ONI_Together.SharedUniverse.LiveWorldSwapService.ResetOnLevelLoad();

			IsQuitting = false;

			DebugConsole.Log("[MultiplayerSession] Session cleared.");
		}

		public static void SetHost(ulong host)
		{
			using var _ = Profiler.Scope();

			HostUserID = host;
			DebugConsole.Log($"[MultiplayerSession] Host set to: {host}");
		}

        /// <summary>
        /// HOST ONLY - Get the multiplayer instance of the player with the given ID. Returns null if not found
        /// </summary>
        /// <param name="id"></param>
        /// <returns></returns>
        public static MultiplayerPlayer GetPlayer(ulong id)
		{
			using var _ = Profiler.Scope();

			return ConnectedPlayers.TryGetValue(id, out var player) ? player : null;
		}

		/// <summary>
		/// HOST ONLY - Forgets a player who left, including their interest-group subscriptions.
		/// LAN ids are reused (peer id + 2), so stale subscriptions would leak to the next player.
		/// </summary>
		public static bool RemoveConnectedPlayer(ulong id, bool isLoadingReconnect = false)
		{
			ONI_Together.SharedUniverse.PlayerIdentityService.TryGetPlayerKey(id, out string removedKey);
			if (ConnectedPlayers.TryGetValue(id, out var existing) && existing?.Connection != null)
				PacketSender.ForgetConnection(existing.Connection);
			InterestGroupManager.ClearPlayer(id);
			ONI_Together.SharedUniverse.PlayerIdentityService.OnConnectionClosed(id);
			ONI_Together.Networking.Synchronization.WorldViewRegistry.Forget(id);
			ONI_Together.Networking.OxySync.DupeWorldInterest.ForgetPlayer(id);
			ONI_Together.Networking.Components.WorldStateSyncer.Instance?.ForgetPlayer(id);
			ONI_Together.Commands.CommandHost.ForgetPlayer(id);
			ONI_Together.Networking.Packets.Core.ChunkedPacket.ForgetPlayer(id);
			ONI_Together.Networking.Components.DuplicantChoreBroadcaster.ForgetPlayer(id);
			ONI_Together.Networking.Synchronization.CellDeltaSyncer.ForgetPlayer(id);
			ONI_Together.Networking.Components.ConduitFlowSyncer.ForgetPlayer(id);
			ONI_Together.Networking.Components.SolidConduitSyncer.ForgetPlayer(id);
			SaveFileTransferManager.ForgetPlayer(id);
			ONI_Together.Networking.Packets.World.SyncProgressPacket.RemoveClientProgress(id, closeOverlay: !ONI_Together.ServerMode.JoinReplayManager.ShouldSuppressHostWaitingOverlay());
			ONI_Together.ServerMode.DedicatedCommandHandler.ClearPendingKick(id);
			bool removed = ConnectedPlayers.Remove(id);
			// Preserve the player's speed preference across expected save-load disconnect/reconnect cycles so
			// reconnecting players never drag active 2x/3x teammates down to 1x!
			if (!isLoadingReconnect && !string.IsNullOrEmpty(removedKey))
				ONI_Together.Networking.OxySync.Components.GameSpeedSyncer.OnPlayerDisconnected(removedKey);
			return removed;
		}

		public static MultiplayerPlayer LocalPlayer => GetPlayer(LocalUserID);

		public static IEnumerable<MultiplayerPlayer> AllPlayers => ConnectedPlayers.Values;

		// New player cursors are created automatically if one doesn't exist
		public static void CreateNewPlayerCursor(ulong steamID, States.CursorState cursorState, Color color)
		{
			using var _ = Profiler.Scope();

			if (PlayerCursors.ContainsKey(steamID))
				return;

			var canvasGO = GameScreenManager.Instance.ssCameraCanvas;
			if (canvasGO == null)
			{
				DebugConsole.LogError("[MultiplayerSession] ssCameraCanvas is null, cannot create cursor.");
				return;
			}

			var cursorGO = new GameObject($"Cursor_{steamID}");
			cursorGO.transform.SetParent(canvasGO.transform, false);
			cursorGO.layer = LayerMask.NameToLayer("UI");

			var playerCursor = cursorGO.AddComponent<PlayerCursor>();

			playerCursor.AssignPlayer(steamID);
			playerCursor.Init();
			playerCursor.SetState(cursorState);
			playerCursor.SetColor(color);

			PlayerCursors[steamID] = playerCursor;
			DebugConsole.Log($"[MultiplayerSession] Created new cursor for {steamID}");

			Game.Instance?.Trigger(MP_HASHES.OnPlayerCursorCreated, Boxed<ulong>.Get(steamID));
		}

		public static void CreateConnectedPlayerCursors()
		{
			//using var _ = Profiler.Scope();

			//var members = NetworkConfig.GetConnectedClients();
			//foreach (var playerId in members)
			//{
			//	if (playerId == LocalUserID)
			//		continue;

			//	if (!PlayerCursors.ContainsKey(playerId))
			//	{
			//		CreateNewPlayerCursor(playerId);
			//	}
			//}
		}

		public static void RemovePlayerCursor(ulong playerId)
		{
			using var _ = Profiler.Scope();

			if (!PlayerCursors.TryGetValue(playerId, out var cursor))
				return;

			if (cursor != null && cursor.gameObject != null)
			{
				cursor.RemoveBuildingVisualizer();
				cursor.StopAllCoroutines();
				Object.Destroy(cursor.gameObject);
			}

			PlayerCursors.Remove(playerId);
			DebugConsole.Log($"[MultiplayerSession] Removed player cursor for {playerId}");
		}

		public static void RemoveAllPlayerCursors()
		{
			using var _ = Profiler.Scope();

			foreach (var kvp in PlayerCursors)
			{
				var cursor = kvp.Value;
				if (cursor != null && cursor.gameObject != null)
				{
					cursor.RemoveBuildingVisualizer(); // Remove the building visualizer if there is one
					cursor.StopAllCoroutines();
					Object.Destroy(cursor.gameObject);
				}
			}

			PlayerCursors.Clear();
			DebugConsole.Log("[MultiplayerSession] Removed all player cursors.");
		}

		public static void RefreshAllPlayerCursors()
		{
			using var _ = Profiler.Scope();
			if(Utils.IsInGame())
			{
				RemoveAllPlayerCursors();
				CreateConnectedPlayerCursors();
			}
		}

		public static bool TryGetCursorObject(ulong steamID, out PlayerCursor cursorGO)
		{
			using var _ = Profiler.Scope();

			if (PlayerCursors.TryGetValue(steamID, out var cursor) && cursor != null)
			{
				cursorGO = cursor;
				return true;
			}

			cursorGO = null;
			return false;
		}


	}
}
