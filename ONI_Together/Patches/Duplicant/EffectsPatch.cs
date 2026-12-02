using HarmonyLib;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.DuplicantActions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;

namespace ONI_Together.Patches.Duplicant
{
	internal class EffectsPatch
	{
		private static bool TogglingEffectFromPacket = false;
		private static readonly HashedString RecTimeEffectHash = new HashedString("RecTimeEffect");

		public static void AddEffect(Effects minionEffects, string effectId, bool shouldSave)
		{
			using var _ = Profiler.Scope();

			TogglingEffectFromPacket = true;

			Effect newEffect = Db.Get().effects.TryGet(effectId);
			if (newEffect != null)
			{
				minionEffects.Add(newEffect, shouldSave);
			}
			else if (!string.Equals(effectId, "RecTimeEffect", StringComparison.Ordinal))
			{
				DebugConsole.LogWarning("Could not find effect with id " + effectId);
			}

			TogglingEffectFromPacket = false;
		}
		public static void RemoveEffect(Effects minionEffects, HashedString effectId)
		{
			using var _ = Profiler.Scope();

			TogglingEffectFromPacket = true;

			minionEffects.Remove(effectId);

			TogglingEffectFromPacket = false;
		}



		[HarmonyPatch(typeof(Effects), nameof(Effects.Add), [typeof(Effect), typeof(bool), typeof(Func<string, object, string>)])]
		public class TargetType_TargetMethod_Patch
		{
			private const float RefreshBroadcastMinDeltaSec = 2.0f;

			public static bool Prefix(Effects __instance, Effect newEffect, out bool __state)
			{
				using var _ = Profiler.Scope();
				__state = false;

				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
					return true;
				if (newEffect == null || !__instance.HasTag(GameTags.BaseMinion))
					return true;
				if (__instance.TryGetComponent<MinionIdentity>(out var minion) && !minion.addToIdentityList)
					return true;
				if (__instance.GetNetId() == 0)
					return true;
				// Dynamic per-instance effects (e.g. RecreationTimeMonitor's "RecTimeEffect") are not
				// registered in Db.Get().effects and are simulated locally by clients; skip broadcasting.
				if (string.IsNullOrEmpty(newEffect.Id) || Db.Get().effects.TryGet(newEffect.Id) == null)
					return true;

				// Clients also run Effects.Add locally: several game state machines
				// use the returned EffectInstance directly (e.g. BionicOilMonitor.noOil,
				// RoomType.TriggerRoomEffects, Clinic), so returning null crashes them.
				// On the host, avoid broadcasting no-op refreshes of already-active untimed
				// effects and sub-2s timer resets on continuous timed effects.
				EffectInstance existing = __instance.Get(newEffect);
				__state = existing == null || (newEffect.duration > 0f && (newEffect.duration - existing.timeRemaining) >= RefreshBroadcastMinDeltaSec);
				return true;
			}

			public static void Postfix(Effects __instance, Effect newEffect, bool should_save, EffectInstance __result, bool __state)
			{
				using var _ = Profiler.Scope();

				if (__state && __result != null && MultiplayerSession.InActiveSession && MultiplayerSession.IsHost)
					PacketSender.SendToAllClients(new ToggleEffectPacket(__instance, newEffect, should_save));
			}
		}

		[HarmonyPatch(typeof(Effects), nameof(Effects.Remove), [typeof(HashedString)])]
		public class Effects_Remove_Patch
		{
			public static bool Prefix(Effects __instance, HashedString effect_id)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession) return true;
				if (effect_id == RecTimeEffectHash)
					return true;
				if (MultiplayerSession.IsClient && !TogglingEffectFromPacket)
					return false;

				if (!__instance.HasTag(GameTags.BaseMinion))
					return true;
				if (__instance.TryGetComponent<MinionIdentity>(out var minion) && !minion.addToIdentityList)
					return true;

				// Klei calls Effects.Remove even when the minion does not have the effect;
				// skip broadcasting no-op removals to save bandwidth.
				if (MultiplayerSession.IsHost && __instance.GetNetId() != 0 && __instance.HasEffect(effect_id))
					PacketSender.SendToAllClients(new ToggleEffectPacket(__instance, effect_id));

				return true;
			}
		}
	}
}
