using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.ServerMode;
using ONI_Together.SharedUniverse;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.Profiling;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Handshake
{
	public class GameStateRequestPacket : IPacket, IAllowedWithoutWorldPacket
	{
		public GameStateRequestPacket() { }
		public GameStateRequestPacket(ulong steamID)
		{
			ClientId = steamID;
		}

		private const int MaxDlcCount = 128;
		private const int MaxModCount = 4096;
		private static readonly DiagnosticLogRateLimiter<(ulong PeerId, string Reason)> HandshakeRejectLogLimiter =
			new DiagnosticLogRateLimiter<(ulong, string)>(64);

		public ulong ClientId;
		public HashSet<string> ActiveDlcIds = [];
		public List<ulong> ActiveModIds = [];
		public int ProtocolVersion;
		public int PacketRegistryFingerprint;
		public string ModVersion = string.Empty;
		public bool ProtocolAccepted = true;
		public string ProtocolFailureReason = string.Empty;
		// Protocol 3: persistent player key (steam:<id> / guid:<hex>) and display name of the sender.
		public string PlayerKey = string.Empty;
		public string PlayerName = string.Empty;

		public bool HasProtocolMetadata { get; private set; }

		public static GameStateRequestPacket CreateClientRequest(ulong clientId)
		{
			using var _ = Profiler.Scope();

			var packet = new GameStateRequestPacket(clientId);
			packet.PopulateProtocolMetadata();
			packet.PopulateIdentity();
			return packet;
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(ClientId);
			writer.Write(ActiveDlcIds != null ? ActiveDlcIds.Count : 0);
			if (ActiveDlcIds != null)
			{
				foreach (var id in ActiveDlcIds)
				{
					writer.Write(id ?? string.Empty);
				}
			}
			writer.Write(ActiveModIds != null ? ActiveModIds.Count : 0);
			if (ActiveModIds != null)
			{
				foreach (var id in ActiveModIds)
				{
					writer.Write(id);
				}
			}

			writer.Write(ProtocolVersion);
			writer.Write(PacketRegistryFingerprint);
			writer.Write(ModVersion ?? string.Empty);
			writer.Write(ProtocolAccepted);
			writer.Write(ProtocolFailureReason ?? string.Empty);
			writer.Write(PlayerKey ?? string.Empty);
			writer.Write(PlayerName ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			ClientId = reader.ReadUInt64();
			int count = reader.ReadInt32();
			if (count < 0 || count > MaxDlcCount)
				throw new InvalidDataException($"[GameStateRequestPacket] Invalid DLC count: {count}");
			ActiveDlcIds = new HashSet<string>(count);
			for (int i = 0; i < count; i++)
			{
				ActiveDlcIds.Add(reader.ReadString());
			}

			count = reader.ReadInt32();
			if (count < 0 || count > MaxModCount)
				throw new InvalidDataException($"[GameStateRequestPacket] Invalid mod count: {count}");
			ActiveModIds = new List<ulong>(count);
			for (int i = 0; i < count; i++)
			{
				ActiveModIds.Add(reader.ReadUInt64());
			}

			HasProtocolMetadata = false;
			ProtocolAccepted = true;
			ProtocolFailureReason = string.Empty;
			if (reader.BaseStream.Position >= reader.BaseStream.Length)
			{
				return;
			}

			ProtocolVersion = reader.ReadInt32();
			PacketRegistryFingerprint = reader.ReadInt32();
			ModVersion = reader.ReadString();
			ProtocolAccepted = reader.ReadBoolean();
			ProtocolFailureReason = reader.ReadString();
			HasProtocolMetadata = true;

			// Protocol 2 peers stop here; they fail the version check, so an empty key is never used.
			PlayerKey = string.Empty;
			PlayerName = string.Empty;
			if (reader.BaseStream.Position >= reader.BaseStream.Length)
			{
				return;
			}

			PlayerKey = reader.ReadString();
			PlayerName = reader.ReadString();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession)
				return;

			if (MultiplayerSession.IsHost)
			{
				HandleHostRequest();
			}
			else
			{
				ConsumeStateResponse();
			}
		}

		private void HandleHostRequest()
		{
			using var _ = Profiler.Scope();

			ulong metricPeerId = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : ClientId;
			DedicatedDiagnostics.GetPeerEndpointAndRtt(metricPeerId, out string ip, out int rttMs);
			string safeName = DedicatedHealthFormatter.SanitizeInline(PlayerName, 40, $"Player#{ClientId}");
			string shortKey = !string.IsNullOrWhiteSpace(PlayerKey) ? Shared.SharedUniverse.PlayerKey.Abbreviate(PlayerKey) : "none";
			string safeMod = DedicatedHealthFormatter.SanitizeInline(ModVersion, 32, "unknown");

			if (!IsProtocolCompatible(out string reason))
			{
				string safeReason = DedicatedHealthFormatter.SanitizeInline(reason, 160, "incompatible");
				if (HandshakeRejectLogLimiter.ShouldEmit((metricPeerId, safeReason), MonotonicClock.Seconds, 2.0, out int suppressed))
					DebugConsole.LogWarning($"[Handshake] Rejected conn={ClientId} name='{safeName}' key={shortKey} ip={ip} rttMs={rttMs} clientProto={ProtocolVersion} clientMod='{safeMod}' reason='{safeReason}'{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
				RejectClient(reason);
				return;
			}

			MarkClientAsProtocolVerified();
			PlayerIdentityService.OnClientHandshake(ClientId, PlayerKey, PlayerName);
			string boundKey = PlayerIdentityService.TryGetPlayerKey(ClientId, out string resolved) && !string.IsNullOrEmpty(resolved)
				? Shared.SharedUniverse.PlayerKey.Abbreviate(resolved)
				: shortKey;
			DebugConsole.Log($"[Handshake] Accepted conn={ClientId} name='{safeName}' key={boundKey} ip={ip} rttMs={rttMs} proto={ProtocolVersion} mod='{safeMod}' dlcs={ActiveDlcIds?.Count ?? 0} mods={ActiveModIds?.Count ?? 0}");
			CreateStateResponse();
		}

		private void CreateStateResponse()
		{
			using var _ = Profiler.Scope();

			PacketSender.SendToPlayer(ClientId, AccumulateStateInfo());
		}

		private static GameStateRequestPacket AccumulateStateInfo(bool protocolAccepted = true, string protocolFailureReason = "")
		{
			using var _ = Profiler.Scope();

			var packet = new GameStateRequestPacket();
			packet.PopulateProtocolMetadata();
			packet.PopulateIdentity(); // the host's own key, for clients that want to show who hosts
			packet.ProtocolAccepted = protocolAccepted;
			packet.ProtocolFailureReason = protocolFailureReason ?? string.Empty;

			if (!protocolAccepted)
			{
				return packet;
			}

			packet.ActiveDlcIds = SaveLoader.Instance.GameInfo.dlcIds.ToHashSet();
			packet.ActiveModIds.Clear();

			KMod.Manager modManager = Global.Instance.modManager;
			var snapshots = new List<Shared.ServerMode.ModEntrySnapshot>(modManager.mods.Count);
			foreach (var mod in modManager.mods)
			{
				bool isSteamOrLocal = mod.label.distribution_platform == KMod.Label.DistributionPlatform.Steam
					|| mod.label.distribution_platform == KMod.Label.DistributionPlatform.Local;
				snapshots.Add(new Shared.ServerMode.ModEntrySnapshot(isSteamOrLocal, mod.label.id, mod.IsEnabledForActiveDlc()));
			}
			packet.ActiveModIds.AddRange(Shared.ServerMode.WorkshopModSyncRules.CollectActiveWorkshopIds(snapshots));
			return packet;
		}

		private void ConsumeStateResponse()
		{
			using var _ = Profiler.Scope();

			GameClient.OnHostResponseReceived(this);
		}

		private void PopulateProtocolMetadata()
		{
			using var _ = Profiler.Scope();

			ProtocolVersion = ProtocolCompatibility.CurrentProtocolVersion;
			PacketRegistryFingerprint = ProtocolCompatibility.PacketFingerprint;
			ModVersion = ProtocolCompatibility.ModVersion;
			HasProtocolMetadata = true;
		}

		private void PopulateIdentity()
		{
			PlayerKey = LocalPlayerKey.Get();
			PlayerName = Utils.GetLocalPlayerName();
		}

		private bool IsProtocolCompatible(out string reason)
		{
			using var _ = Profiler.Scope();

            if (Configuration.Instance.Network.BypassProtocolCompatibilityChecks)
            {
				reason = string.Empty;
                return true;
			}

			if (!HasProtocolMetadata)
			{
				reason = ProtocolCompatibility.BuildMismatchReason(ProtocolVersion, PacketRegistryFingerprint, ModVersion, false);
				return false;
			}

			if (!ProtocolCompatibility.Matches(ProtocolVersion, PacketRegistryFingerprint))
			{
				reason = ProtocolCompatibility.BuildMismatchReason(ProtocolVersion, PacketRegistryFingerprint, ModVersion, true);
				return false;
			}

			reason = string.Empty;
			return true;
		}

		private void MarkClientAsProtocolVerified()
		{
			using var _ = Profiler.Scope();

			var player = MultiplayerSession.GetPlayer(ClientId);
			if (player != null)
			{
				player.ProtocolVerified = true;
			}
		}

		private void RejectClient(string reason)
		{
			using var _ = Profiler.Scope();

			var player = MultiplayerSession.GetPlayer(ClientId);
			if (player != null)
			{
				player.ProtocolVerified = false;
			}

			if (HasProtocolMetadata)
			{
				PacketSender.SendToPlayer(ClientId, AccumulateStateInfo(protocolAccepted: false, protocolFailureReason: reason), PacketSendMode.ReliableImmediate);
			}

			if (Game.Instance != null)
			{
				Game.Instance.StartCoroutine(DelayedKick(ClientId, HasProtocolMetadata ? 0.25f : 0f));
				return;
			}

			NetworkConfig.TransportServer?.KickClient(ClientId);
		}

		private static IEnumerator DelayedKick(ulong clientId, float delay)
		{
			if (delay > 0f)
			{
				yield return new WaitForSecondsRealtime(delay);
			}

			NetworkConfig.TransportServer?.KickClient(clientId);
		}
	}
}
