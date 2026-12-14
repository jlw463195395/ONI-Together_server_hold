using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Handlers;
using Shared.Interfaces.Networking;
using Shared.Sync;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// The reef geyser (BreathingGeyser: SmallReefGeyser, and the ReefGenerator that follows its GeyserExhaling tag and
	/// its anims) alternates between inhaling the liquid around it and exhaling what it stored. The phase is the
	/// state machine's exhaleFlowDirection parameter, flipped by StopInhaling / StopExhaling when the storage is full,
	/// empty, or the geyser falls dry. Clients ran those flips themselves, from a storage that only follows the host
	/// through reconciliation (they neither consume nor emit), so their phase drifted: snapshot 2026-12-15 had host
	/// exhale_loop against client inhale_loop, host inhale_pre against client exhale_loop, and the generator's
	/// mode/anim/foreground meter along with them.
	///
	/// Now only the host flips the phase and tells the clients (BuildingConfigPacket, a new config hash, no wire
	/// change); a client waits in inhale.done / exhale.done until that arrives.
	/// </summary>
	internal static class BreathingGeyserPhaseSync
	{
		public const string ConfigKey = "BreathingGeyserExhaling";

		internal static readonly int ConfigHash = Shared.Helpers.DeterministicHash.Hash32(ConfigKey);

		/// <summary>While exhaling the host repeats the phase this often, for a client that missed the flip.</summary>
		private const float RefreshSeconds = 20f;

		private static readonly Dictionary<int, float> NextRefreshAt = new Dictionary<int, float>();
		private static bool _warned;

		internal static int Announced, Applied;

		private static void Warn(string where, System.Exception ex)
		{
			if (_warned)
				return;
			_warned = true;
			DebugConsole.LogWarning($"[BreathingGeyserPhase] {where}: {ex.Message}");
		}

		internal static void HostAnnounce(BreathingGeyser.Instance smi, bool exhaling)
		{
			try
			{
				if (!MultiplayerSession.IsHostInSession || smi == null || smi.isMasterNull)
					return;
				var go = smi.gameObject;
				if (go == null)
					return;
				var identity = go.GetNetIdentity();
				if (identity == null || identity.NetId == 0)
					return;
				NextRefreshAt[identity.NetId] = Time.unscaledTime + RefreshSeconds;
				PacketSender.SendToAllClients(new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(go),
					ConfigHash = ConfigHash,
					ConfigType = BuildingConfigType.Float,
					Value = BreathingGeyserPhaseRules.Encode(exhaling)
				}, PacketSendMode.Reliable);
				Announced++;
			}
			catch (System.Exception ex)
			{
				Warn("announce", ex);
			}
		}

		private static void HostRefreshWhileExhaling(BreathingGeyser.Instance smi)
		{
			try
			{
				if (!MultiplayerSession.IsHostInSession || smi == null || smi.isMasterNull)
					return;
				var identity = smi.gameObject.GetExistingNetIdentity();
				if (identity == null || identity.NetId == 0)
					return;
				float now = Time.unscaledTime;
				if (NextRefreshAt.TryGetValue(identity.NetId, out float due) && !BreathingGeyserPhaseRules.RefreshDue(now, due, RefreshSeconds))
					return;
				HostAnnounce(smi, smi.sm.exhaleFlowDirection.Get(smi));
			}
			catch (System.Exception ex)
			{
				Warn("refresh", ex);
			}
		}

		internal static bool ClientApply(GameObject go, bool exhaling)
		{
			if (go == null)
				return false;
			var smi = go.GetSMI<BreathingGeyser.Instance>();
			if (smi == null)
				return false;
			if (smi.sm.exhaleFlowDirection.Get(smi) != exhaling)
			{
				// The parameter's own transitions move the machine (active.inhale <-> active.exhale).
				smi.sm.exhaleFlowDirection.Set(exhaling, smi);
				Applied++;
			}
			return true;
		}

		[HarmonyPatch(typeof(BreathingGeyser), nameof(BreathingGeyser.StopInhaling))]
		internal static class BreathingGeyser_StopInhaling_PhasePatch
		{
			public static bool Prefix() => BreathingGeyserPhaseRules.AllowLocalFlip(MultiplayerSession.IsClientOrLoadingMultiplayer);

			public static void Postfix(BreathingGeyser.Instance smi) => HostAnnounce(smi, exhaling: true);
		}

		[HarmonyPatch(typeof(BreathingGeyser), nameof(BreathingGeyser.StopExhaling))]
		internal static class BreathingGeyser_StopExhaling_PhasePatch
		{
			public static bool Prefix() => BreathingGeyserPhaseRules.AllowLocalFlip(MultiplayerSession.IsClientOrLoadingMultiplayer);

			public static void Postfix(BreathingGeyser.Instance smi) => HostAnnounce(smi, exhaling: false);
		}

		[HarmonyPatch(typeof(BreathingGeyser.Instance), nameof(BreathingGeyser.Instance.ExhaleUpdate), new[] { typeof(float) })]
		internal static class BreathingGeyser_ExhaleUpdate_PhaseRefreshPatch
		{
			public static void Postfix(BreathingGeyser.Instance __instance) => HostRefreshWhileExhaling(__instance);
		}
	}

	/// <summary>Client: the host's reef geyser phase (see <see cref="BreathingGeyserPhaseSync"/>).</summary>
	public sealed class BreathingGeyserPhaseHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = { BreathingGeyserPhaseSync.ConfigHash };

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			if (packet == null || packet.ConfigHash != BreathingGeyserPhaseSync.ConfigHash)
				return false;
			// Host is the authority: it never takes a phase from a packet.
			if (MultiplayerSession.IsHost)
				return go != null && go.GetSMI<BreathingGeyser.Instance>() != null;
			return BreathingGeyserPhaseSync.ClientApply(go, BreathingGeyserPhaseRules.Decode(packet.Value));
		}
	}
}
