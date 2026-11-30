using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;

namespace ONI_Together.Networking
{
	internal static class ProtocolCompatibility
	{
		// Version 2 introduces deterministic OxySync field/RPC hashes, dedicated
		// TargetRpc dispatch, and bounded/null-aware RPC and Variant framing.
		// Version 1 peers must not connect because their wire identifiers differ.
		// Version 3 was used by two branches with different wire formats:
		// - liweijin M3 added the entity reconciliation packets (EntityDigestPacket,
		//   EntityResyncRequestPacket, EntityChunkStatePacket) and host re-announcements of known items;
		// - m4/foundations appended the persistent player key and display name to
		//   GameStateRequestPacket and changed chunk interest-group ids to bit-packed (world, chunk)
		//   ids (Shared/OxySync/InterestGroupIds.cs).
		// Version 4 was used twice as well: liweijin for the merge of both (M3 + foundations), and
		// m4/claim-flow (foundations only) for the home-claim packets (SharedUniverseInfoPacket,
		// HomeClaimRequestPacket, HomeClaimResultPacket; Shared/SharedUniverse/UniverseInfo.cs and
		// HomeClaimRules.cs hold their payloads).
		// Version 5 is liweijin with the claim flow merged in, so a peer built from either version-4
		// branch is rejected. Version 2 and 3 peers are rejected by the version check as before.
		// Version 6 is liweijin with m4/claim-ui merged in. The wire format is that of version 5, but the
		// behaviour differs: a listen-server host claims the start world itself and homeless clients
		// get the home picker, so neither a version-5 peer nor an m4/claim-ui (version 4) peer may join.
		// Version 7 is liweijin with m4/immigration merged in: every claimed home has its own printing
		// timer. PrintingPodSyncer gains two reliable SyncVars (_printablesAvailable, _printIndex) and
		// _timeBeforeSpawn now carries the pod's own world; a version-6 peer would tick the global
		// timer itself and overwrite it with every pod's time, so it must not join.
		// Version 8 is liweijin with m3/commands merged in: clients send their tool actions and side-screen
		// changes as sequenced commands the host acknowledges. Four new packets (PlayerCommandPacket,
		// PlayerCommandResultPacket, PlayerCommandAppliedPacket, PlayerCommandModePacket; payloads in
		// Shared/Commands/) change the packet registry, and BuildPacket / UtilityBuildPacket now place on
		// any world, not only the host's active one. m5/high-tick had planned 8 and takes 9 when it merges,
		// m4/rockets 10, m3/storage 11.
		// Version 9 is liweijin with m5/high-tick merged in: a new ClientViewPacket (client -> host, the
		// world the player looks at) changes the packet registry; WorldUpdatePacket is sent per player
		// (and may carry temperature-only changes), and players looking at another world receive the
		// host's duplicants as low-rate SyncVarBatchPacket snapshots instead of 30 Hz deltas.
		// Version 10 is fix/playtest-1 (play test 2026-11-30): DiagnosticPacket carries the world id and the
		// diagnostic's own id (world int32 first, then id, opinion, message), so a version-9 peer would read
		// it misaligned. m4/rockets and m3/storage, which had planned 10 and 11, move to 11 and 12.
		// Version 12 is m6/per-player (per-player research and schedules, based on the friends' play-test build,
		// protocol 10): three new packets (PlayerResearchStatePacket, PlayerResearchRequestPacket,
		// ScheduleOwnershipPacket; payloads in Shared/SharedUniverse/PlayerResearch.cs and PlayerSchedules.cs) change the
		// packet registry, and ScheduleAddPacket appends the new schedule's owner key. The integration branch
		// (integration/20261130b) is on 11; when m6 merges there the result keeps 12, and m3/storage (planned 12) moves on.
		// Version 13 is m6/pod-mail (printing-pod mail between claimed homes, on m6/per-player): two new packets
		// (PodMailStatePacket with Shared/SharedUniverse/PodMailSnapshot.cs, PodMailArrivalPacket) change the packet registry,
		// and every printing pod now carries an outbox and a transit storage whose contents only those packets mirror (a
		// version-12 peer would keep the pod's items of the old prefab layout and never see a shipment arrive).
		public const int CurrentProtocolVersion = 13;

		private static int? _packetFingerprint;
		private static string _modVersion;

		public static int PacketFingerprint
		{
			get
			{
				using var _ = Profiler.Scope();

				return _packetFingerprint ??= PacketRegistry.GetRegisteredPacketFingerprint();
			}
		}

		public static string ModVersion
		{
			get
			{
				using var _ = Profiler.Scope();

				return _modVersion ??= ONI_Together.ModUpdater.Updater.GetVersion();
			}
		}

		public static bool Matches(int protocolVersion, int packetFingerprint)
		{
			using var _ = Profiler.Scope();

			return protocolVersion == CurrentProtocolVersion
				&& packetFingerprint == PacketFingerprint;
		}

		public static string BuildMismatchReason(int remoteProtocolVersion, int remotePacketFingerprint, string remoteModVersion, bool hasMetadata)
		{
			using var _ = Profiler.Scope();

            if (!hasMetadata)
            {
                return STRINGS.UI.PROTOCOL.NO_METADATA;
            }

            if (remoteProtocolVersion != CurrentProtocolVersion)
            {
                return string.Format(STRINGS.UI.PROTOCOL.PROTOCOL_MISMATCH, CurrentProtocolVersion, remoteProtocolVersion);
            }

            if (remotePacketFingerprint != PacketFingerprint)
            {
                return string.Format(STRINGS.UI.PROTOCOL.PACKET_REGISTRY_MISMATCH, PacketFingerprint, remotePacketFingerprint);
            }

            if (!string.IsNullOrEmpty(remoteModVersion) && remoteModVersion != ModVersion)
            {
                return string.Format(STRINGS.UI.PROTOCOL.MOD_VERSION_MISMATCH, ModVersion, remoteModVersion);
            }

            return STRINGS.UI.PROTOCOL.INCOMPATIBLE;
        }
	}
}
