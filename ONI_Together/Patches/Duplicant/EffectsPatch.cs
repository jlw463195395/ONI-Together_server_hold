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
	public class EffectsPatch
	{
		private static bool TogglingEffectFromPacket = false;
		private static readonly HashedString RecTimeEffectHash = new HashedString("RecTimeEffect");
		private static readonly HashedString MourningEffectHash = new HashedString("Mourning");

		public static void ResetOnLevelLoad()
		{
			Effects_Remove_Patch.ClearCache();
		}

		public static void AddEffect(Effects minionEffects, string effectId, bool shouldSave)
		{
			using var _ = Profiler.Scope();
			if (minionEffects == null || string.IsNullOrEmpty(effectId))
				return;

			TogglingEffectFromPacket = true;
			try
			{
				Effect newEffect = Db.Get().effects.TryGet(effectId);
				if (newEffect != null)
				{
					minionEffects.Add(newEffect, shouldSave);
				}
				else if (!string.Equals(effectId, "RecTimeEffect", StringComparison.Ordinal))
				{
					DebugConsole.LogWarning("Could not find effect with id " + effectId);
				}
			}
			finally
			{
				TogglingEffectFromPacket = false;
			}
		}

		public static void RemoveEffect(Effects minionEffects, string effectId)
		{
			using var _ = Profiler.Scope();
			if (minionEffects == null || string.IsNullOrEmpty(effectId))
				return;

			TogglingEffectFromPacket = true;
			try
			{
				if (Shared.Sync.EffectSyncRules.TryParseRawHashToken(effectId, out int rawHash))
				{
					minionEffects.Remove(new HashedString(rawHash));
				}
				else
				{
					minionEffects.Remove(new HashedString(effectId));
					if (minionEffects.HasEffect(effectId))
						minionEffects.Remove(effectId);
				}
			}
			finally
			{
				TogglingEffectFromPacket = false;
			}

			if (MultiplayerSession.IsClient && minionEffects.HasTag(GameTags.BaseMinion))
				ResetClientMonitorsAfterEffectRemoval(minionEffects);
		}

		private static void ResetClientMonitorsAfterEffectRemoval(Effects minionEffects)
		{
			if (!minionEffects.HasEffect(MourningEffectHash))
			{
				var mournSmi = minionEffects.GetSMI<MournMonitor.Instance>();
				if (mournSmi != null && mournSmi.sm != null
					&& Shared.Sync.EffectSyncRules.ShouldResetClientMournMonitor(
						mournSmi.IsInsideState(mournSmi.sm.needsToMourn), hasMourningEffect: false))
				{
					mournSmi.GoTo(mournSmi.sm.idle);
				}
			}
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
				if (newEffect == null)
					return true;
				bool isMinion = __instance.HasTag(GameTags.BaseMinion);
				bool isCritter = !isMinion && (__instance.HasTag(GameTags.Creature) || __instance.GetComponent<CreatureBrain>() != null);
				if (!isMinion && !isCritter)
					return true;
				if (isMinion && __instance.TryGetComponent<MinionIdentity>(out var minion) && !minion.addToIdentityList)
					return true;
				if (__instance.GetNetId() == 0)
					return true;
				// Dynamic per-instance effects (e.g. RecreationTimeMonitor's "RecTimeEffect") are not
				// registered in Db.Get().effects and are simulated locally by clients; skip broadcasting.
				bool registered = !string.IsNullOrEmpty(newEffect.Id) && Db.Get().effects.TryGet(newEffect.Id) != null;
				if (!registered)
					return true;
				if (isCritter && !Shared.Sync.CritterVisibilityRules.ShouldSyncCritterEffect(isCritter, registered, newEffect.duration))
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
			// Klei calls Effects.Remove every frame for effects a duplicant does not have.
			// Removals of active effects go out immediately; removals of absent effects are throttled
			// to once per 8s per (effects instance, effect hash) so stray client-only effects clear out
			// without causing packet storms.
			private const float AbsentRemoveInterval = 8f;
			private static readonly Dictionary<(int, int), float> lastAbsentRemove = new Dictionary<(int, int), float>();

			public static void ClearCache()
			{
				lastAbsentRemove.Clear();
			}

			private static bool ShouldSendRemove(Effects effects, int effectHash, bool hasActiveEffect)
			{
				if (hasActiveEffect)
					return true;

				var key = (effects.GetInstanceID(), effectHash);
				float now = UnityEngine.Time.unscaledTime;
				if (lastAbsentRemove.TryGetValue(key, out float last) && now - last < AbsentRemoveInterval)
					return false;

				lastAbsentRemove[key] = now;
				return true;
			}

			internal static bool HandleRemovePrefix(Effects __instance, HashedString hashId, string explicitStringId)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession) return true;
				if (hashId == RecTimeEffectHash)
					return true;

				EffectInstance active = explicitStringId != null ? __instance.Get(explicitStringId) : __instance.Get(hashId);
				Effect dbEffect = explicitStringId != null ? Db.Get()?.effects?.TryGet(explicitStringId) : Db.Get()?.effects?.TryGet(hashId);
				Effect effectDef = active?.effect ?? dbEffect;
				bool isRegistered = dbEffect != null && !string.IsNullOrEmpty(dbEffect.Id);
				string wireId = Shared.Sync.EffectSyncRules.ResolveRemovalWireId(
					active?.effect?.Id ?? dbEffect?.Id ?? explicitStringId,
					hashId.HashValue);

				// Never suppress client removal on critters/non-minions (otherwise Overcrowded/Confined freeze permanently);
				// on the host, still broadcast removal of synced timed critter effects (e.g. Ranched expiration).
				bool isMinion = __instance.HasTag(GameTags.BaseMinion);
				if (!isMinion)
				{
					if (MultiplayerSession.IsHost
						&& (__instance.HasTag(GameTags.Creature) || __instance.GetComponent<CreatureBrain>() != null)
						&& __instance.GetNetId() != 0
						&& effectDef != null
						&& active != null
						&& Shared.Sync.CritterVisibilityRules.ShouldSyncCritterEffect(true, isRegistered, effectDef.duration))
					{
						PacketSender.SendToAllClients(new ToggleEffectPacket(__instance, wireId));
					}
					return true;
				}
				if (__instance.TryGetComponent<MinionIdentity>(out var minion) && !minion.addToIdentityList)
					return true;
				if (!isRegistered)
					return true;

				if (MultiplayerSession.IsClient && !TogglingEffectFromPacket)
					return false;

				if (MultiplayerSession.IsHost && __instance.GetNetId() != 0 && ShouldSendRemove(__instance, hashId.HashValue, active != null))
					PacketSender.SendToAllClients(new ToggleEffectPacket(__instance, wireId));

				return true;
			}

			public static bool Prefix(Effects __instance, HashedString effect_id)
			{
				return HandleRemovePrefix(__instance, effect_id, null);
			}
		}

		// Klei.AI.Effects.Remove(string) is a separate implementation that does NOT call Remove(HashedString)
		// and is used by GameStateMachine.State.ToggleEffect(string) (e.g. BladderMonitor "FullBladder").
		[HarmonyPatch(typeof(Effects), nameof(Effects.Remove), [typeof(string)])]
		public class Effects_RemoveString_Patch
		{
			public static bool Prefix(Effects __instance, string effect_id)
			{
				if (string.IsNullOrEmpty(effect_id))
					return true;
				return Effects_Remove_Patch.HandleRemovePrefix(__instance, new HashedString(effect_id), effect_id);
			}
		}
	}
}
