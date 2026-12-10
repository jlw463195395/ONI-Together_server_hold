using HarmonyLib;
using Klei.AI;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using System;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Client suppression and host authoritative synchronization for GameplaySeasonManager,
	/// MeteorShowerEvent, Comets (Comet/MiniComet/GassyMooComet/SpaceTreeSeededComet/LargeComet),
	/// DLC4 Demolior (LargeImpactorEvent/LargeImpactorStatus/ClusterMapLargeImpactor),
	/// ClusterMapMeteorShower, ClusterMapLongRangeMissile, and MissileLauncher/Projectiles.
	/// </summary>
	internal static class ClusterHazardSyncPatches
	{
		// =========================================================================
		// 1. GameplaySeasonManager & MeteorShowerEvent
		// =========================================================================

		[HarmonyPatch(typeof(GameplaySeasonManager.Instance), nameof(GameplaySeasonManager.Instance.Update))]
		public static class GameplaySeasonManager_Update_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GameplaySeasonManager.Instance), nameof(GameplaySeasonManager.Instance.StartNewSeason))]
		public static class GameplaySeasonManager_StartNewSeason_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GameplaySeasonInstance), nameof(GameplaySeasonInstance.StartEvent))]
		public static class GameplaySeasonInstance_StartEvent_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(MeteorShowerEvent.States), nameof(MeteorShowerEvent.States.CreateClusterMapMeteorShower))]
		public static class MeteorShowerEvent_CreateClusterMapMeteorShower_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MeteorShowerEvent.StatesInstance), nameof(MeteorShowerEvent.StatesInstance.Bombarding))]
		public static class MeteorShowerEvent_Bombarding_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MeteorShowerEvent.StatesInstance), "SpawnBombard")]
		public static class MeteorShowerEvent_SpawnBombard_Patch
		{
			static bool Prefix(ref GameObject __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = null;
				return false;
			}
		}

		// =========================================================================
		// 2. Comets (Comet, GassyMooComet, SpaceTreeSeededComet, MiniComet, LargeComet)
		// =========================================================================

		[HarmonyPatch(typeof(Comet), nameof(Comet.Sim33ms))]
		public static class Comet_Sim33ms_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(Comet), "Explode", new[] { typeof(Vector3), typeof(int), typeof(int), typeof(Element) })]
		public static class Comet_Explode4_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(Comet), nameof(Comet.Explode), new Type[0])]
		public static class Comet_Explode0_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(Comet), "DepositTiles")]
		public static class Comet_DepositTiles_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(Comet), "SpawnCraterPrefabs")]
		public static class Comet_SpawnCraterPrefabs_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(Comet), "DamageTiles")]
		public static class Comet_DamageTiles_Patch
		{
			static bool Prefix(ref float __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = 0f;
				return false;
			}
		}

		[HarmonyPatch(typeof(Comet), "DamageThings")]
		public static class Comet_DamageThings_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GassyMooComet), "SpawnCraterPrefabs")]
		public static class GassyMooComet_SpawnCraterPrefabs_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(SpaceTreeSeededComet), "DepositTiles")]
		public static class SpaceTreeSeededComet_DepositTiles_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(SpaceTreeSeededComet), "PlantTreeOnSolidTileCreated")]
		public static class SpaceTreeSeededComet_PlantTree_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MiniComet), nameof(MiniComet.Sim33ms))]
		public static class MiniComet_Sim33ms_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MiniComet), "Explode", new[] { typeof(Vector3), typeof(int), typeof(int), typeof(Element) })]
		public static class MiniComet_Explode4_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MiniComet), nameof(MiniComet.Explode), new Type[0])]
		public static class MiniComet_Explode0_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(LargeComet), nameof(LargeComet.DestroyCell))]
		public static class LargeComet_DestroyCell_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(LargeComet), nameof(LargeComet.ClearCellPickupables))]
		public static class LargeComet_ClearCellPickupables_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(LargeComet), "Explode")]
		public static class LargeComet_Explode_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		// =========================================================================
		// 3. DLC4 Demolior (LargeImpactorEvent, LargeImpactorStatus, ClusterMapLargeImpactor)
		// =========================================================================

		[HarmonyPatch(typeof(LargeImpactorEvent), nameof(LargeImpactorEvent.CreateImpactorInstance))]
		public static class LargeImpactorEvent_CreateImpactorInstance_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(LargeImpactorEvent.StatesInstance smi)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && smi != null && smi.impactorInstance != null)
					ClusterHazardSyncManager.BroadcastHazard(smi.impactorInstance, ClusterHazardPhase.Active);
			}
		}

		[HarmonyPatch(typeof(LargeImpactorEvent), "HandleInterception")]
		public static class LargeImpactorEvent_HandleInterception_Patch
		{
			static bool Prefix(LargeImpactorEvent.StatesInstance smi)
			{
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && smi != null && smi.impactorInstance != null)
					ClusterHazardSyncManager.BroadcastHazard(smi.impactorInstance, ClusterHazardPhase.Destroyed);
				return true;
			}
		}

		[HarmonyPatch(typeof(LargeImpactorEvent), "SpawnIridiumShowers")]
		public static class LargeImpactorEvent_SpawnIridiumShowers_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(LargeImpactorEvent), "InitializeLandingSequence")]
		public static class LargeImpactorEvent_InitializeLandingSequence_Patch
		{
			static bool Prefix(LargeImpactorEvent.StatesInstance smi)
			{
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && smi != null && smi.impactorInstance != null)
					ClusterHazardSyncManager.BroadcastHazard(smi.impactorInstance, ClusterHazardPhase.Arrived);
				return true;
			}
		}

		[HarmonyPatch(typeof(LargeImpactorDestroyedSequence), "SpawnKeepsake")]
		public static class LargeImpactorDestroyedSequence_SpawnKeepsake_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(LargeImpactorStatus), "HandleIncommingDamage")]
		public static class LargeImpactorStatus_HandleIncommingDamage_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(LargeImpactorStatus.Instance), nameof(LargeImpactorStatus.Instance.DealDamage))]
		public static class LargeImpactorStatus_Instance_DealDamage_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient || ClusterMapHazardPacket.IsApplying;

			static void Postfix(LargeImpactorStatus.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && __instance != null && __instance.gameObject != null)
				{
					var phase = __instance.Health <= 0 ? ClusterHazardPhase.Destroyed : ClusterHazardPhase.Active;
					ClusterHazardSyncManager.BroadcastHazard(__instance.gameObject, phase);
				}
			}
		}

		[HarmonyPatch(typeof(LargeImpactorStatus), "CheckArrivalUpdate")]
		public static class LargeImpactorStatus_CheckArrivalUpdate_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(ClusterMapLargeImpactor.Instance), nameof(ClusterMapLargeImpactor.Instance.Setup))]
		public static class ClusterMapLargeImpactor_Setup_Patch
		{
			static void Postfix(ClusterMapLargeImpactor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && __instance != null)
					ClusterHazardSyncManager.BroadcastHazard(__instance.gameObject, ClusterHazardPhase.Active);
			}
		}

		[HarmonyPatch(typeof(ClusterMapLargeImpactor.Instance), "OnTravellerMoved")]
		public static class ClusterMapLargeImpactor_OnTravellerMoved_Patch
		{
			static void Postfix(ClusterMapLargeImpactor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && __instance != null)
					ClusterHazardSyncManager.BroadcastHazard(__instance.gameObject, ClusterHazardPhase.Active);
			}
		}

		// =========================================================================
		// 4. ClusterMapMeteorShower & ClusterMapLongRangeMissile
		// =========================================================================

		[HarmonyPatch(typeof(ClusterMapMeteorShower), nameof(ClusterMapMeteorShower.DestinationReached))]
		public static class ClusterMapMeteorShower_DestinationReached_Patch
		{
			static bool Prefix(ClusterMapMeteorShower.Instance smi)
			{
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && smi != null && smi.gameObject != null)
					ClusterHazardSyncManager.BroadcastHazard(smi.gameObject, ClusterHazardPhase.Arrived);
				return true;
			}
		}

		[HarmonyPatch(typeof(ClusterMapMeteorShower), nameof(ClusterMapMeteorShower.HandleDestruction))]
		public static class ClusterMapMeteorShower_HandleDestruction_Patch
		{
			static bool Prefix(ClusterMapMeteorShower.Instance smi)
			{
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && smi != null && smi.gameObject != null)
					ClusterHazardSyncManager.BroadcastHazard(smi.gameObject, ClusterHazardPhase.Destroyed);
				return true;
			}
		}

		[HarmonyPatch(typeof(ClusterMapMeteorShower.Instance), nameof(ClusterMapMeteorShower.Instance.ProgressIdentifiction))]
		public static class ClusterMapMeteorShower_ProgressIdentifiction_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(ClusterMapMeteorShower.Instance __instance)
			{
				using var _ = Profiler.Scope();
				ClusterHazardSyncManager.BroadcastIdentifyProgressThrottled(__instance);
			}
		}

		[HarmonyPatch(typeof(ClusterMapMeteorShower.Instance), nameof(ClusterMapMeteorShower.Instance.Identify))]
		public static class ClusterMapMeteorShower_Identify_Patch
		{
			static void Postfix(ClusterMapMeteorShower.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && __instance != null)
					ClusterHazardSyncManager.BroadcastHazard(__instance.gameObject, ClusterHazardPhase.Active);
			}
		}

		[HarmonyPatch(typeof(ClusterMapMeteorShower.Instance), nameof(ClusterMapMeteorShower.Instance.Setup))]
		public static class ClusterMapMeteorShower_Setup_Patch
		{
			static void Postfix(ClusterMapMeteorShower.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && __instance != null)
					ClusterHazardSyncManager.BroadcastHazard(__instance.gameObject, ClusterHazardPhase.Active);
			}
		}

		[HarmonyPatch(typeof(ClusterMapMeteorShower.Instance), "OnTravellerMoved")]
		public static class ClusterMapMeteorShower_OnTravellerMoved_Patch
		{
			static void Postfix(ClusterMapMeteorShower.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && __instance != null)
					ClusterHazardSyncManager.BroadcastHazard(__instance.gameObject, ClusterHazardPhase.Active);
			}
		}

		[HarmonyPatch(typeof(ClusterMapLongRangeMissile), nameof(ClusterMapLongRangeMissile.TriggerDamage))]
		public static class ClusterMapLongRangeMissile_TriggerDamage_Patch
		{
			static bool Prefix(ClusterMapLongRangeMissile.StatesInstance smi)
			{
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && smi != null && smi.gameObject != null)
					ClusterHazardSyncManager.BroadcastHazard(smi.gameObject, ClusterHazardPhase.Destroyed);
				return true;
			}
		}

		[HarmonyPatch(typeof(ClusterMapLongRangeMissile.StatesInstance), nameof(ClusterMapLongRangeMissile.StatesInstance.Setup))]
		public static class ClusterMapLongRangeMissile_Setup_Patch
		{
			static void Postfix(ClusterMapLongRangeMissile.StatesInstance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && __instance != null)
					ClusterHazardSyncManager.BroadcastHazard(__instance.gameObject, ClusterHazardPhase.Active);
			}
		}

		[HarmonyPatch(typeof(ClusterTraveler), nameof(ClusterTraveler.AdvancePathOneStep))]
		public static class ClusterTraveler_AdvancePathOneStep_Hazard_Patch
		{
			static void Postfix(ClusterTraveler __instance, bool __result)
			{
				using var _ = Profiler.Scope();
				if (!__result || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null)
					return;
				if (__instance.GetSMI<ClusterMapLongRangeMissile.StatesInstance>() != null)
					ClusterHazardSyncManager.BroadcastHazard(__instance.gameObject, ClusterHazardPhase.Active);
			}
		}

		// =========================================================================
		// 5. MissileLauncher, MissileProjectile, MissileLongRangeProjectile
		// =========================================================================

		[HarmonyPatch(typeof(MissileLauncher.Instance), "FindMeteor")]
		public static class MissileLauncher_FindMeteor_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(MissileLauncher.Instance), "FindLongRangeTarget")]
		public static class MissileLauncher_FindLongRangeTarget_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		private static void BroadcastLauncherFire(MissileLauncher.Instance smi, bool isLongRange, Vector3 targetPos)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.gameObject == null)
				return;

			var nid = smi.gameObject.AddOrGet<NetworkIdentity>();
			if (nid.NetId == 0)
				nid.RegisterIdentity();

			PacketSender.SendToAllClients(new MissileLauncherFirePacket
			{
				LauncherNetId = nid.NetId,
				LauncherCell = Grid.PosToCell(smi.gameObject),
				IsLongRange = isLongRange,
				CannonRotation = smi.cannonRotation,
				TargetPosX = targetPos.x,
				TargetPosY = targetPos.y,
				TargetPosZ = targetPos.z,
				LaunchSpeed = smi.def != null ? smi.def.launchSpeed : 0f,
			});
		}

		[HarmonyPatch(typeof(MissileLauncher.Instance), nameof(MissileLauncher.Instance.LaunchMissile))]
		public static class MissileLauncher_LaunchMissile_Patch
		{
			static bool Prefix(MissileLauncher.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && __instance != null && __instance.sm != null)
				{
					var target = __instance.sm.meteorTarget.Get(__instance);
					var pos = target != null ? target.transform.position : Vector3.zero;
					BroadcastLauncherFire(__instance, isLongRange: false, pos);
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(MissileLauncher.Instance), nameof(MissileLauncher.Instance.LaunchLongRangeMissile))]
		public static class MissileLauncher_LaunchLongRangeMissile_Patch
		{
			static bool Prefix(MissileLauncher.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && __instance != null && __instance.sm != null)
				{
					var target = __instance.sm.longRangeTarget.Get(__instance);
					var pos = target != null ? target.transform.position : Vector3.zero;
					BroadcastLauncherFire(__instance, isLongRange: true, pos);
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(MissileLauncher.Instance), nameof(MissileLauncher.Instance.SpawnOre))]
		public static class MissileLauncher_SpawnOre_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MissileLauncher.Instance), "DropAmmunitionFromStorage")]
		public static class MissileLauncher_DropAmmunitionFromStorage_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MissileLauncher.Instance), nameof(MissileLauncher.Instance.OnRowToggleClick))]
		public static class MissileLauncher_OnRowToggleClick_Patch
		{
			static void Postfix(MissileLauncher.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MissileRowTogglePacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				var nid = __instance.gameObject.AddOrGet<NetworkIdentity>();
				if (nid.NetId == 0)
					nid.RegisterIdentity();

				var pkt = new MissileRowTogglePacket
				{
					LauncherNetId = nid.NetId,
					LauncherCell = Grid.PosToCell(__instance.gameObject),
				};

				if (MultiplayerSession.IsHost)
					PacketSender.SendToAllClients(pkt);
				else
					PacketSender.SendToHost(pkt);
			}
		}

		[HarmonyPatch(typeof(MissileProjectile.StatesInstance), "SpawnMeteorResources")]
		public static class MissileProjectile_SpawnMeteorResources_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MissileLongRangeProjectile.StatesInstance), nameof(MissileLongRangeProjectile.StatesInstance.ExitWorldEnterStarmap))]
		public static class MissileLongRangeProjectile_ExitWorldEnterStarmap_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}
	}
}
