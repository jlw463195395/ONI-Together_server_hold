using HarmonyLib;
using Klei.AI;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Client suppression and host authoritative synchronization for:
	/// 1. ScaleGrowthMonitor / WellFedShearable critter scales & shearing
	/// 2. GermExposureMonitor / Sicknesses / SicknessInstance / SlimeSickness
	/// 3. MinionResume (UnmasterSkill, ResetSkillLevels, GrantSkill, UngrantSkill, ApplyTargetHat)
	/// 4. ClusterTelescope (ConsumeGas, TelescopeTarget marker sync)
	/// </summary>
	internal static class CritterScaleAndSicknessPatches
	{
		// =========================================================================
		// 1. ScaleGrowthMonitor & WellFedShearable
		// =========================================================================

		private static void BroadcastCritterScale(GameObject go, CritterScaleKind kind, int level, float value)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || go == null)
				return;

			var nid = go.GetComponent<NetworkIdentity>();
			if (nid == null || nid.NetId == 0)
				return;

			PacketSender.SendToAllClients(new CritterScaleSyncPacket
			{
				NetId = nid.NetId,
				Kind = (byte)kind,
				Level = level,
				Value = value,
			});
		}

		[HarmonyPatch(typeof(ScaleGrowthMonitor), "UpdateScales")]
		public static class ScaleGrowthMonitor_UpdateScales_Patch
		{
			static bool Prefix(ScaleGrowthMonitor.Instance smi, out int __state)
			{
				__state = smi != null ? smi.currentScaleLevel : -1;
				return !MultiplayerSession.IsClient;
			}

			static void Postfix(ScaleGrowthMonitor.Instance smi, int __state)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || smi == null || smi.currentScaleLevel == __state)
					return;
				float val = smi.scaleGrowth != null ? smi.scaleGrowth.value : 0f;
				BroadcastCritterScale(smi.gameObject, CritterScaleKind.ScaleGrowthMonitor, smi.currentScaleLevel, val);
			}
		}

		[HarmonyPatch(typeof(ScaleGrowthMonitor.Instance), nameof(ScaleGrowthMonitor.Instance.Shear))]
		public static class ScaleGrowthMonitor_Shear_Patch
		{
			static void Postfix(ScaleGrowthMonitor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || __instance == null)
					return;
				BroadcastCritterScale(__instance.gameObject, CritterScaleKind.ScaleGrowthMonitor, 0, 0f);
			}
		}

		[HarmonyPatch(typeof(WellFedShearable), "UpdateScales")]
		public static class WellFedShearable_UpdateScales_Patch
		{
			static bool Prefix(WellFedShearable.Instance smi, out int __state)
			{
				__state = smi != null ? smi.currentScaleLevel : -1;
				return !MultiplayerSession.IsClient;
			}

			static void Postfix(WellFedShearable.Instance smi, int __state)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || smi == null || smi.currentScaleLevel == __state)
					return;
				float val = smi.scaleGrowth != null ? smi.scaleGrowth.value : 0f;
				BroadcastCritterScale(smi.gameObject, CritterScaleKind.WellFedShearable, smi.currentScaleLevel, val);
			}
		}

		[HarmonyPatch(typeof(WellFedShearable.Instance), nameof(WellFedShearable.Instance.Shear))]
		public static class WellFedShearable_Shear_Patch
		{
			static void Postfix(WellFedShearable.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || __instance == null)
					return;
				BroadcastCritterScale(__instance.gameObject, CritterScaleKind.WellFedShearable, 0, 0f);
			}
		}

		[HarmonyPatch(typeof(MilkProductionMonitor.Instance), nameof(MilkProductionMonitor.Instance.OnCaloriesConsumed), new[] { typeof(object) })]
		public static class MilkProductionMonitor_OnCaloriesConsumed_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MilkProductionMonitor.Instance), "RemoveMilk", new[] { typeof(float) })]
		public static class MilkProductionMonitor_RemoveMilk_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(MilkProductionMonitor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || __instance == null || __instance.milkAmountInstance == null)
					return;
				BroadcastCritterScale(
					__instance.gameObject,
					CritterScaleKind.MilkProductionMonitor,
					__instance.IsFull ? 1 : 0,
					__instance.milkAmountInstance.value);
			}
		}

		[HarmonyPatch(typeof(MilkProductionMonitor.Instance), nameof(MilkProductionMonitor.Instance.MilkingComplete), new[] { typeof(Storage) })]
		public static class MilkProductionMonitor_MilkingComplete_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(MilkProductionMonitor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || __instance == null || __instance.milkAmountInstance == null)
					return;
				BroadcastCritterScale(
					__instance.gameObject,
					CritterScaleKind.MilkProductionMonitor,
					__instance.IsFull ? 1 : 0,
					__instance.milkAmountInstance.value);
			}
		}

		// =========================================================================
		// 2. GermExposureMonitor, Sicknesses, SicknessInstance & SlimeSickness
		// =========================================================================

		[HarmonyPatch(typeof(GermExposureMonitor.Instance), nameof(GermExposureMonitor.Instance.TryInjectDisease))]
		public static class GermExposureMonitor_TryInjectDisease_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GermExposureMonitor.Instance), nameof(GermExposureMonitor.Instance.InjectDisease))]
		public static class GermExposureMonitor_InjectDisease_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GermExposureMonitor.Instance), nameof(GermExposureMonitor.Instance.InfectImmediately))]
		public static class GermExposureMonitor_InfectImmediately_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GermExposureMonitor.Instance), nameof(GermExposureMonitor.Instance.OnSleepFinished))]
		public static class GermExposureMonitor_OnSleepFinished_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(SicknessInstance.StatesInstance), nameof(SicknessInstance.StatesInstance.UpdateProgress))]
		public static class SicknessInstance_UpdateProgress_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(SlimeSickness.SlimeLungComponent.StatesInstance), "ProduceSlime")]
		public static class SlimeSickness_ProduceSlime_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(Sicknesses), nameof(Sicknesses.Infect))]
		public static class Sicknesses_Infect_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient || SicknessSyncPacket.IsApplying;

			static void Postfix(Sicknesses __instance, SicknessExposureInfo exposure_info)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || SicknessSyncPacket.IsApplying)
					return;
				if (__instance == null || __instance.gameObject == null || string.IsNullOrEmpty(exposure_info.sicknessID))
					return;

				var nid = __instance.gameObject.GetComponent<NetworkIdentity>();
				if (nid == null || nid.NetId == 0)
					return;

				PacketSender.SendToAllClients(new SicknessSyncPacket
				{
					NetId = nid.NetId,
					SicknessId = exposure_info.sicknessID,
					SourceInfo = exposure_info.sourceInfo ?? string.Empty,
					Action = (byte)SicknessSyncAction.Infect,
					PercentCured = 0f,
				});
			}
		}

		[HarmonyPatch(typeof(SicknessInstance), nameof(SicknessInstance.Cure))]
		public static class SicknessInstance_Cure_Patch
		{
			static bool Prefix(SicknessInstance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsClient && !SicknessSyncPacket.IsApplying)
					return false;

				if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers && !SicknessSyncPacket.IsApplying
					&& __instance != null && __instance.gameObject != null && __instance.modifier != null)
				{
					var nid = __instance.gameObject.GetComponent<NetworkIdentity>();
					if (nid != null && nid.NetId != 0)
					{
						PacketSender.SendToAllClients(new SicknessSyncPacket
						{
							NetId = nid.NetId,
							SicknessId = __instance.modifier.Id,
							SourceInfo = string.Empty,
							Action = (byte)SicknessSyncAction.Cure,
							PercentCured = 1f,
						});
					}
				}
				return true;
			}
		}

		// =========================================================================
		// 3. MinionResume (UnmasterSkill, ResetSkillLevels, GrantSkill, UngrantSkill, ApplyTargetHat)
		// =========================================================================

		private static void SendResumePacket(MinionResume resume, MinionResumeSyncOp op, string skillId = "", bool returnPoints = false, bool bidirectional = false)
		{
			if (MinionResumeSyncPacket.IsApplying || !MultiplayerSession.InActiveSession || resume == null || resume.gameObject == null)
				return;
			if (!bidirectional && !MultiplayerSession.IsHostInSession)
				return;

			var nid = resume.gameObject.GetComponent<NetworkIdentity>();
			if (nid == null || nid.NetId == 0)
				return;

			var pkt = new MinionResumeSyncPacket
			{
				NetId = nid.NetId,
				Op = (byte)op,
				SkillId = skillId ?? string.Empty,
				CurrentHat = resume.CurrentHat ?? string.Empty,
				TargetHat = resume.TargetHat ?? string.Empty,
				ReturnSkillPoints = returnPoints,
			};

			if (MultiplayerSession.IsHost)
			{
				if (MultiplayerSession.SessionHasPlayers)
					PacketSender.SendToAllClients(pkt);
			}
			else if (bidirectional)
			{
				PacketSender.SendToHost(pkt);
			}
		}

		[HarmonyPatch(typeof(MinionResume), nameof(MinionResume.UnmasterSkill))]
		public static class MinionResume_UnmasterSkill_Patch
		{
			static void Postfix(MinionResume __instance, string skillId)
			{
				using var _ = Profiler.Scope();
				SendResumePacket(__instance, MinionResumeSyncOp.UnmasterSkill, skillId: skillId, bidirectional: true);
			}
		}

		[HarmonyPatch(typeof(MinionResume), nameof(MinionResume.ResetSkillLevels))]
		public static class MinionResume_ResetSkillLevels_Patch
		{
			static void Postfix(MinionResume __instance, bool returnSkillPoints)
			{
				using var _ = Profiler.Scope();
				SendResumePacket(__instance, MinionResumeSyncOp.ResetSkillLevels, returnPoints: returnSkillPoints, bidirectional: false);
			}
		}

		[HarmonyPatch(typeof(MinionResume), nameof(MinionResume.GrantSkill))]
		public static class MinionResume_GrantSkill_Patch
		{
			static void Postfix(MinionResume __instance, string skillId)
			{
				using var _ = Profiler.Scope();
				SendResumePacket(__instance, MinionResumeSyncOp.GrantSkill, skillId: skillId, bidirectional: false);
			}
		}

		[HarmonyPatch(typeof(MinionResume), nameof(MinionResume.UngrantSkill))]
		public static class MinionResume_UngrantSkill_Patch
		{
			static void Postfix(MinionResume __instance, string skillId)
			{
				using var _ = Profiler.Scope();
				SendResumePacket(__instance, MinionResumeSyncOp.UngrantSkill, skillId: skillId, bidirectional: false);
			}
		}

		[HarmonyPatch(typeof(MinionResume), nameof(MinionResume.ApplyTargetHat))]
		public static class MinionResume_ApplyTargetHat_Patch
		{
			static void Postfix(MinionResume __instance)
			{
				using var _ = Profiler.Scope();
				SendResumePacket(__instance, MinionResumeSyncOp.ApplyTargetHat, bidirectional: false);
			}
		}

		// =========================================================================
		// 4. ClusterTelescope & TelescopeTarget
		// =========================================================================

		private static readonly FieldInfo RevealTargetField =
			AccessTools.Field(typeof(ClusterTelescope.ClusterTelescopeWorkable), "currentTarget");
		private static readonly FieldInfo RevealMarkerField =
			AccessTools.Field(typeof(ClusterTelescope.ClusterTelescopeWorkable), "telescopeTargetMarker");
		private static readonly FieldInfo MeteorTargetField =
			AccessTools.Field(typeof(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable), "currentTarget");
		private static readonly FieldInfo MeteorMarkerField =
			AccessTools.Field(typeof(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable), "telescopeTargetMarker");

		[HarmonyPatch(typeof(ClusterTelescope.ClusterTelescopeWorkable), nameof(ClusterTelescope.ClusterTelescopeWorkable.ConsumeGas))]
		public static class ClusterTelescopeWorkable_ConsumeGas_Patch
		{
			static bool Prefix(ClusterTelescope.ClusterTelescopeWorkable __instance, ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = __instance != null && __instance.HasOxygen();
				return false;
			}
		}

		[HarmonyPatch(typeof(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable), nameof(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable.ConsumeGas))]
		public static class ClusterTelescopeIdentifyMeteorWorkable_ConsumeGas_Patch
		{
			static bool Prefix(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable __instance, ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = __instance != null && __instance.HasOxygen();
				return false;
			}
		}

		[HarmonyPatch(typeof(ClusterTelescope.ClusterTelescopeWorkable), "OnWorkTick")]
		public static class ClusterTelescopeWorkable_OnWorkTick_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable), "OnWorkTick")]
		public static class ClusterTelescopeIdentifyMeteorWorkable_OnWorkTick_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(ClusterTelescope.ClusterTelescopeWorkable), "OnWorkableEvent")]
		public static class ClusterTelescopeWorkable_OnWorkableEvent_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(ClusterTelescope.ClusterTelescopeWorkable __instance, Workable.WorkableEvent ev)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.gameObject == null)
					return;
				if (ev != Workable.WorkableEvent.WorkStarted && ev != Workable.WorkableEvent.WorkStopped)
					return;

				var nid = __instance.gameObject.AddOrGet<NetworkIdentity>();
				if (nid.NetId == 0)
					nid.RegisterIdentity();

				bool active = ev == Workable.WorkableEvent.WorkStarted
					&& RevealMarkerField?.GetValue(__instance) is GameObject m && m != null && !m.IsNullOrDestroyed();
				AxialI hex = RevealTargetField != null ? (AxialI)RevealTargetField.GetValue(__instance) : AxialI.ZERO;

				PacketSender.SendToAllClients(new TelescopeTargetPacket
				{
					TelescopeNetId = nid.NetId,
					TelescopeCell = Grid.PosToCell(__instance.gameObject),
					Active = active,
					TargetQ = hex.Q,
					TargetR = hex.R,
					MeteorShowerNetId = 0,
				});
			}
		}

		[HarmonyPatch(typeof(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable), "OnWorkableEvent")]
		public static class ClusterTelescopeIdentifyMeteorWorkable_OnWorkableEvent_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable __instance, Workable.WorkableEvent ev)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.gameObject == null)
					return;
				if (ev != Workable.WorkableEvent.WorkStarted && ev != Workable.WorkableEvent.WorkStopped)
					return;

				var nid = __instance.gameObject.AddOrGet<NetworkIdentity>();
				if (nid.NetId == 0)
					nid.RegisterIdentity();

				bool active = ev == Workable.WorkableEvent.WorkStarted
					&& MeteorMarkerField?.GetValue(__instance) is GameObject m && m != null && !m.IsNullOrDestroyed();
				var shower = MeteorTargetField?.GetValue(__instance) as ClusterMapMeteorShower.Instance;
				AxialI hex = shower != null ? shower.ClusterGridPosition() : AxialI.ZERO;
				int showerNetId = 0;
				if (shower != null && shower.gameObject != null)
				{
					var snid = shower.gameObject.GetComponent<NetworkIdentity>();
					if (snid != null)
						showerNetId = snid.NetId;
				}

				PacketSender.SendToAllClients(new TelescopeTargetPacket
				{
					TelescopeNetId = nid.NetId,
					TelescopeCell = Grid.PosToCell(__instance.gameObject),
					Active = active,
					TargetQ = hex.Q,
					TargetR = hex.R,
					MeteorShowerNetId = showerNetId,
				});
			}
		}
	}
}
