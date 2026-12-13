using System.Text;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Host-side glue between handshakes/disconnects and the pure <see cref="PlayerRegistry"/> of the loaded save
	/// (<see cref="SharedUniverseState"/>). Connection ids stay the routing ids; the registry adds the persistent key.
	/// </summary>
	public static class PlayerIdentityService
	{
		// Only used if no save is loaded (a host always has one); keeps callers null-free.
		private static readonly PlayerRegistry _detached = new PlayerRegistry();

		public static PlayerRegistry Registry => SharedUniverseState.Instance != null ? SharedUniverseState.Instance.Model.Players : _detached;

		/// <summary>HOST: a client passed the protocol check in <c>GameStateRequestPacket</c>.</summary>
		public static void OnClientHandshake(ulong connectionId, string claimedKey, string displayName)
		{
			if (!MultiplayerSession.IsHost)
				return;

			EnsureHostRegistered();
			string key = ResolveKey(connectionId, claimedKey);
			var result = Registry.Bind(key, connectionId, displayName);
			switch (result.Outcome)
			{
				case BindOutcome.Rejected:
					DebugConsole.LogWarning($"[SharedUniverse] Could not register connection {connectionId} (key '{key}').");
					return;
				case BindOutcome.Refreshed:
					return; // second handshake of the same connection
				case BindOutcome.Moved:
					DebugConsole.Log($"[SharedUniverse] {PlayerKey.Abbreviate(result.Key)} moved from connection {result.PreviousConnectionId} to {connectionId}.");
					break;
				default:
					DebugConsole.Log($"[SharedUniverse] {result.Outcome}: {PlayerKey.Abbreviate(result.Key)} '{PlayerRegistry.SanitizeName(displayName, null)}' on connection {connectionId}.");
					break;
			}

			if (result.DisplacedKey != null)
				DebugConsole.Log($"[SharedUniverse] Connection {connectionId} was still bound to {PlayerKey.Abbreviate(result.DisplacedKey)}; marked offline.");
		}

		/// <summary>HOST: binds the local player (listen server) so it shows up beside the clients.</summary>
		public static void EnsureHostRegistered()
		{
			if (!MultiplayerSession.IsHost)
				return;

			SharedUniverseState.Instance?.EnsureClaimableWorldsResolved();
			if (MultiplayerSession.IsDedicatedServer)
				return;

			ulong hostId = MultiplayerSession.HostUserID;
			if (hostId == Utils.NilUlong())
				return;

			string key = LocalPlayerKey.Get();
			if (Registry.TryGetKey(hostId, out string bound) && bound == key)
				return;
			Registry.Bind(key, hostId, Utils.GetLocalPlayerName());
		}

		/// <summary>HOST: a connection closed (all transports end in <c>MultiplayerSession.RemoveConnectedPlayer</c>).</summary>
		public static void OnConnectionClosed(ulong connectionId)
		{
			if (Registry.Unbind(connectionId, out string key))
				DebugConsole.Log($"[SharedUniverse] {PlayerKey.Abbreviate(key)} went offline (connection {connectionId}).");
			HomeClaimService.OnConnectionClosed(connectionId);
		}

		/// <summary>Session ended: everyone offline, nobody forgotten (names and homes stay in the save).</summary>
		public static void OnSessionCleared()
		{
			Registry.UnbindAll();
			_detached.Clear();
			HomeClaimService.Reset();
			HomeClaimClient.Reset();
		}

		public static bool TryGetPlayerKey(ulong connectionId, out string key) => Registry.TryGetKey(connectionId, out key);

		/// <summary>
		/// Steam: the SteamID is the key, whatever the client claims (a mismatch is only logged; this is not authentication).
		/// LAN/custom: the client's GUID key; a peer without one gets a session-only <c>conn:</c> key.
		/// </summary>
		private static string ResolveKey(ulong connectionId, string claimedKey)
		{
			PlayerKey.TryNormalize(claimedKey, out string claimed);
			if (NetworkConfig.IsSteamConfig() && connectionId != 0 && connectionId != Utils.NilUlong())
			{
				string steamKey = PlayerKey.FromSteamId(connectionId);
				if (claimed != null && claimed != steamKey)
					DebugConsole.LogWarning($"[SharedUniverse] Steam client {connectionId} sent key {PlayerKey.Abbreviate(claimed)}; using its SteamID.");
				return steamKey;
			}

			if (claimed != null && PlayerKey.IsPersistent(claimed))
				return claimed;

			DebugConsole.LogWarning($"[SharedUniverse] Connection {connectionId} sent no usable player key ('{claimedKey}'); using a session-only key.");
			return PlayerKey.ForConnection(connectionId);
		}

		/// <summary>One line for the TestHarness <c>universe</c> command and logs.</summary>
		public static string Describe()
		{
			var state = SharedUniverseState.Instance;
			if (state != null)
				state.EnsureClaimableWorldsResolved();

			var sb = new StringBuilder();
			sb.Append("localKey=").Append(PlayerKey.Abbreviate(LocalPlayerKey.Get()));
			sb.Append(" cluster=").Append(SharedUniverseState.CurrentClusterId() ?? "?");
			sb.Append(" sharedUniverse=").Append(state != null && state.IsSharedUniverse);
			sb.Append(" saved=").Append(state != null);
			var registry = Registry;
			sb.Append(" players=").Append(registry.Count).Append(" online=").Append(registry.OnlineCount).Append(" [");
			bool first = true;
			foreach (var p in registry.Snapshot())
			{
				if (!first) sb.Append("; ");
				first = false;
				int home = -1;
				if (state != null) state.Model.Claims.TryGetHome(p.Key, out home);
				sb.Append(PlayerKey.Abbreviate(p.Key)).Append('=').Append(p.DisplayName)
					.Append(p.IsOnline ? $"@{p.ConnectionId}" : "@offline")
					.Append(" home=").Append(home);
			}
			sb.Append(']');
			if (state != null)
			{
				sb.Append(" claimable=[").Append(string.Join(",", state.Model.Claims.GetClaimableWorlds())).Append(']');
				sb.Append(" unclaimed=[").Append(string.Join(",", state.Model.Claims.GetUnclaimedWorlds())).Append(']');
			}
			return sb.ToString();
		}
	}
}
