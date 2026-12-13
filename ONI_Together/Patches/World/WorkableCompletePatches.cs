using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Protocol 30 host-authoritative completion hooks for persistent <see cref="Workable"/> subclasses.
	/// Broadcasts compact <see cref="WorkableCompleteSyncPacket"/> snapshots when host duplicants complete
	/// persistent interactions so clients never stay stuck on stale icons, stages, flows, or chores.
	/// </summary>
	internal static class WorkableCompletePatches
	{
		[HarmonyPatch(typeof(Disinfectable), "OnCompleteWork")]
		internal static class Disinfectable_OnCompleteWork_Patch
		{
			static void Postfix(Disinfectable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.Disinfectable);
			}
		}

		[HarmonyPatch(typeof(AutoDisinfectable), "OnCompleteWork")]
		internal static class AutoDisinfectable_OnCompleteWork_Patch
		{
			static void Postfix(AutoDisinfectable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.AutoDisinfectable);
			}
		}

		[HarmonyPatch(typeof(DropAllWorkable), "OnCompleteWork")]
		internal static class DropAllWorkable_OnCompleteWork_Patch
		{
			static void Postfix(DropAllWorkable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.DropAllWorkable);
			}
		}

		[HarmonyPatch(typeof(Dumpable), "OnCompleteWork")]
		internal static class Dumpable_OnCompleteWork_Patch
		{
			static void Postfix(Dumpable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.Dumpable);
			}
		}

		[HarmonyPatch(typeof(Artable), nameof(Artable.SetStage), new[] { typeof(string), typeof(bool) })]
		internal static class Artable_SetStage_Patch
		{
			static void Postfix(Artable __instance, string stage_id, bool skip_effect)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || WorkableCompleteSyncPacket.IsApplying || __instance == null)
					return;
				if (Game.Instance == null || !Game.Instance.isSpawned)
					return;
				WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.ArtableStage, flag: skip_effect, strVal: stage_id);
			}
		}

		[HarmonyPatch(typeof(Valve), nameof(Valve.UpdateFlow))]
		internal static class Valve_UpdateFlow_Patch
		{
			static void Postfix(Valve __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null && __instance.valveBase != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.ValveFlow, floatVal: __instance.valveBase.CurrentFlow);
			}
		}

		[HarmonyPatch(typeof(Activatable), "OnCompleteWork")]
		internal static class Activatable_OnCompleteWork_Patch
		{
			static void Postfix(Activatable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.Activatable, flag: __instance.IsActivated);
			}
		}

		[HarmonyPatch(typeof(Unsealable), "OnCompleteWork")]
		internal static class Unsealable_OnCompleteWork_Patch
		{
			static void Postfix(Unsealable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.Unsealable, flag: __instance.unsealed);
			}
		}

		[HarmonyPatch(typeof(Capturable), "OnCompleteWork")]
		internal static class Capturable_OnCompleteWork_Patch
		{
			static void Postfix(Capturable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.Capturable);
			}
		}

		[HarmonyPatch(typeof(Repairable), "OnCompleteWork")]
		internal static class Repairable_OnCompleteWork_Patch
		{
			static void Postfix(Repairable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.Repairable);
			}
		}

		[HarmonyPatch(typeof(Tinkerable), "OnCompleteWork")]
		internal static class Tinkerable_OnCompleteWork_Patch
		{
			static void Postfix(Tinkerable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance == null)
					return;
				float remaining = 0f;
				if (__instance.effects != null && !string.IsNullOrEmpty(__instance.addedEffect))
				{
					var inst = __instance.effects.Get(__instance.addedEffect);
					if (inst != null)
						remaining = inst.timeRemaining;
				}
				WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.Tinkerable, floatVal: remaining, strVal: __instance.addedEffect);
			}
		}

		[HarmonyPatch(typeof(POITechItemUnlockWorkable), "OnCompleteWork")]
		internal static class POITechItemUnlockWorkable_OnCompleteWork_Patch
		{
			static void Postfix(POITechItemUnlockWorkable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.POITechUnlock);
			}
		}

		[HarmonyPatch(typeof(FossilBits), nameof(FossilBits.OnSidescreenButtonPressed))]
		internal static class FossilBits_OnSidescreenButtonPressed_Patch
		{
			static void Postfix(FossilBits __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.FossilBitsMarked, flag: __instance.MarkedForDig);
			}
		}

		[HarmonyPatch(typeof(FossilBits), "OnCompleteWork")]
		internal static class FossilBits_OnCompleteWork_Patch
		{
			static void Prefix(FossilBits __instance)
			{
				using var _ = Profiler.Scope();
				// Broadcast BEFORE OnCompleteWork calls KDestroyGameObject on the host.
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.FossilBitsComplete);
			}
		}

		[HarmonyPatch(typeof(MajorFossilDigSite.Instance), nameof(MajorFossilDigSite.Instance.UnlockFossilMine))]
		internal static class MajorFossilDigSite_UnlockFossilMine_Patch
		{
			static void Postfix(MajorFossilDigSite.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance == null || __instance.gameObject == null)
					return;
				bool questDone = __instance.sm != null && __instance.sm.IsQuestCompleted.Get(__instance);
				WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.FossilDigSiteComplete, flag: questDone);
			}
		}

		[HarmonyPatch(typeof(MinorFossilDigSite.Instance), nameof(MinorFossilDigSite.Instance.OnQuestCompleted))]
		internal static class MinorFossilDigSite_OnQuestCompleted_Patch
		{
			static void Postfix(MinorFossilDigSite.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance == null || __instance.gameObject == null)
					return;
				WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.FossilDigSiteComplete, flag: true);
			}
		}

		[HarmonyPatch(typeof(SetLocker), nameof(SetLocker.CompleteChore))]
		internal static class SetLocker_CompleteChore_Patch
		{
			static void Postfix(SetLocker __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.SetLocker, flag: __instance.used);
			}
		}

		[HarmonyPatch(typeof(GravitasLocker.Instance), nameof(GravitasLocker.Instance.Open))]
		internal static class GravitasLocker_Open_Patch
		{
			static void Postfix(GravitasLocker.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null && __instance.gameObject != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.GravitasLocker, flag: true);
			}
		}

		[HarmonyPatch(typeof(GravitasLocker.Instance), nameof(GravitasLocker.Instance.Close))]
		internal static class GravitasLocker_Close_Patch
		{
			static void Postfix(GravitasLocker.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null && __instance.gameObject != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.GravitasLocker, flag: false);
			}
		}

		[HarmonyPatch(typeof(CryoTank), nameof(CryoTank.DropContents))]
		internal static class CryoTank_DropContents_HostSyncPatch
		{
			static void Postfix(CryoTank __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.CryoTank, flag: true);
			}
		}

		[HarmonyPatch(typeof(WarpReceiver), nameof(WarpReceiver.CompleteChore))]
		internal static class WarpReceiver_CompleteChore_Patch
		{
			static void Postfix(WarpReceiver __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.WarpReceiver, flag: __instance.Used);
			}
		}

		[HarmonyPatch(typeof(BuildingInternalConstructorWorkable), "OnCompleteWork")]
		internal static class BuildingInternalConstructorWorkable_OnCompleteWork_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClientOrLoadingMultiplayer;

			static void Postfix(BuildingInternalConstructorWorkable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.BuildingInternalConstructor);
			}
		}

		[HarmonyPatch(typeof(ClamHarvestable), "OnCompleteWork")]
		internal static class ClamHarvestable_OnCompleteWork_Patch
		{
			static void Postfix(ClamHarvestable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.ClamHarvestable, flag: __instance.hasBeenOpened);
			}
		}

		[HarmonyPatch(typeof(SandboxWorkable), nameof(SandboxWorkable.SetStage), new[] { typeof(string) })]
		internal static class SandboxWorkable_SetStage_Patch
		{
			static void Postfix(SandboxWorkable __instance, string stage_id)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || WorkableCompleteSyncPacket.IsApplying || __instance == null)
					return;
				if (Game.Instance == null || !Game.Instance.isSpawned)
					return;
				WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.SandboxStage, strVal: stage_id);
			}
		}

		[HarmonyPatch(typeof(ArtifactAnalysisStationWorkable), "OnCompleteWork")]
		internal static class ArtifactAnalysisStationWorkable_OnCompleteWork_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClientOrLoadingMultiplayer;

			static void Postfix(ArtifactAnalysisStationWorkable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.ArtifactAnalysisStation);
			}
		}

		[HarmonyPatch(typeof(DesalinatorWorkableEmpty), "OnCompleteWork")]
		internal static class DesalinatorWorkableEmpty_OnCompleteWork_Patch
		{
			static void Postfix(DesalinatorWorkableEmpty __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.DesalinatorEmpty, intVal: __instance.timesCleaned);
			}
		}

		[HarmonyPatch(typeof(Carvable), "Carve")]
		internal static class Carvable_Carve_Patch
		{
			static bool Prefix(Carvable __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsClientOrLoadingMultiplayer)
					return false;
				// Broadcast BEFORE Carve() destroys the object on the host.
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.Carvable);
				return true;
			}
		}

		[HarmonyPatch(typeof(ArmTrapWorkable), "OnCompleteWork")]
		internal static class ArmTrapWorkable_OnCompleteWork_Patch
		{
			static void Postfix(ArmTrapWorkable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.ArmTrapWorkable, flag: __instance.WorkInPstAnimation);
			}
		}

		[HarmonyPatch(typeof(StorageTileSwitchItemWorkable), "OnCompleteWork")]
		internal static class StorageTileSwitchItemWorkable_OnCompleteWork_Patch
		{
			static void Postfix(StorageTileSwitchItemWorkable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance != null)
					WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.StorageTileSwitchItem, intVal: __instance.LastCellWorkerUsed);
			}
		}

		[HarmonyPatch(typeof(MissionControlWorkable), "OnCompleteWork")]
		internal static class MissionControlWorkable_OnCompleteWork_Patch
		{
			static void Postfix(MissionControlWorkable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance == null) return;
				int craftId = __instance.TargetSpacecraft != null ? __instance.TargetSpacecraft.id : -1;
				WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.MissionControl, intVal: craftId);
			}
		}

		[HarmonyPatch(typeof(MissionControlClusterWorkable), "OnCompleteWork")]
		internal static class MissionControlClusterWorkable_OnCompleteWork_Patch
		{
			static void Postfix(MissionControlClusterWorkable __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance == null) return;
				int craftNetId = __instance.TargetClustercraft != null ? (__instance.TargetClustercraft.GetExistingNetIdentity()?.NetId ?? 0) : 0;
				WorkableCompleteSyncPacket.Broadcast(__instance.gameObject, WorkableCompleteKind.MissionControlCluster, intVal: craftNetId);
			}
		}
	}
}
