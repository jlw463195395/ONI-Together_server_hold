using HarmonyLib;
using ONI_Together.Networking;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.Reflection;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Protocol 26 master client-simulation guards: prevents clients from mutating world cells,
	/// building storages, solid rails, or radbolt payloads locally while the host owns cell/storage/entity sync.
	/// </summary>
	internal static class ClientSimGuardPatches
	{
		private static bool IsClientInSession() => MultiplayerSession.InActiveSession && MultiplayerSession.IsClient;

		// --- State-machine Update callbacks that mutate world cells/storages even when synced ---

		[HarmonyPatch(typeof(BottleEmptier.StatesInstance), nameof(BottleEmptier.StatesInstance.Emit))]
		internal static class BottleEmptier_Emit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Reactor), "DumpSpentFuel")]
		internal static class Reactor_DumpSpentFuel_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Reactor), "React")]
		internal static class Reactor_React_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Reactor), "Cool")]
		internal static class Reactor_Cool_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Building mass conversion & solid drops (34+ buildings) ---

		[HarmonyPatch(typeof(ElementConverter), "ConvertMass")]
		internal static class ElementConverter_ConvertMass_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ElementDropper), "OnStorageChanged")]
		internal static class ElementDropper_OnStorageChanged_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch]
		internal static class Polymerizer_TryEmit_ClientPatch
		{
			private static IEnumerable<MethodBase> TargetMethods()
			{
				var m0 = AccessTools.Method(typeof(Polymerizer), "TryEmit", Type.EmptyTypes);
				if (m0 != null) yield return m0;
				var m1 = AccessTools.Method(typeof(Polymerizer), "TryEmit", new[] { typeof(PrimaryElement) });
				if (m1 != null) yield return m1;
			}

			private static bool Prefix() => !IsClientInSession();
		}

		// --- Conduit phase damage, Thermo Aquatuner/Regulator & pipe spill protection ---

		[HarmonyPatch(typeof(AirConditioner), "UpdateState")]
		internal static class AirConditioner_UpdateState_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ConduitTemperatureManager), nameof(ConduitTemperatureManager.Sim200ms))]
		internal static class ConduitTemperatureManager_Sim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Conduit), "OnConduitFrozen")]
		internal static class Conduit_OnConduitFrozen_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Conduit), "OnConduitBoiling")]
		internal static class Conduit_OnConduitBoiling_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ConduitFlow), "DumpPipeContents")]
		internal static class ConduitFlow_DumpPipeContents_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Direct grid emitters / consumers / offgassing ---

		[HarmonyPatch(typeof(Sublimates), nameof(Sublimates.Sim200ms))]
		internal static class Sublimates_Sim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SteamTurbine), "Pump")]
		internal static class SteamTurbine_Pump_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SteamTurbine), nameof(SteamTurbine.EnergySim200ms))]
		internal static class SteamTurbine_EnergySim200ms_ClientPatch
		{
			private static bool Prefix(SteamTurbine __instance)
			{
				if (!IsClientInSession())
					return true;
				if (__instance != null)
				{
					__instance.CheckConnectionStatus();
					__instance.operational.SetFlag(Generator.wireConnectedFlag, __instance.CircuitID != ushort.MaxValue);
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(ElementEmitter), "OnSimActivate")]
		internal static class ElementEmitter_OnSimActivate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ElementEmitter), nameof(ElementEmitter.ForceEmit))]
		internal static class ElementEmitter_ForceEmit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(BuildingElementEmitter), "UpdateSimState")]
		internal static class BuildingElementEmitter_UpdateSimState_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(GeothermalVent), "unsafeSim200ms")]
		internal static class GeothermalVent_UnsafeSim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ColdBreather), "Exhale")]
		internal static class ColdBreather_Exhale_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(IceKettle.Instance), nameof(IceKettle.Instance.MeltNextBatch))]
		internal static class IceKettle_MeltNextBatch_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Auto-Sweeper, Robo-Miner & Solid Conveyor Rails ---

		[HarmonyPatch(typeof(SolidTransferArm), "Sim")]
		internal static class SolidTransferArm_Sim_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidTransferArm), "OnSpawn")]
		internal static class SolidTransferArm_OnSpawn_ClientPatch
		{
			private static void Postfix(SolidTransferArm __instance)
			{
				if (!IsClientInSession() || __instance == null)
					return;
				if (__instance.TryGetComponent<ChoreDriver>(out var driver))
					driver.enabled = false;
				if (__instance.TryGetComponent<ChoreConsumer>(out var consumer))
					consumer.enabled = false;
			}
		}

		[HarmonyPatch(typeof(AutoMiner), "DoDigTick")]
		internal static class AutoMiner_DoDigTick_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidConduitDispenser), nameof(SolidConduitDispenser.ConduitUpdate))]
		internal static class SolidConduitDispenser_ConduitUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidConduitConsumer), nameof(SolidConduitConsumer.ConduitUpdate))]
		internal static class SolidConduitConsumer_ConduitUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidConduitDropper), "Update")]
		internal static class SolidConduitDropper_Update_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidConduitBridge), nameof(SolidConduitBridge.ConduitUpdate))]
		internal static class SolidConduitBridge_ConduitUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- High Energy Particles (Radbolts): block client Nuclear Fallout & local damage/generation ---

		[HarmonyPatch(typeof(HighEnergyParticle.States), nameof(HighEnergyParticle.States.EmitRemainingPayload))]
		internal static class HighEnergyParticle_EmitRemainingPayload_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HighEnergyParticle), nameof(HighEnergyParticle.CheckCollision))]
		internal static class HighEnergyParticle_CheckCollision_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HighEnergyParticleSpawner), "LauncherUpdate")]
		internal static class HighEnergyParticleSpawner_LauncherUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HEPBattery), nameof(HEPBattery.LauncherUpdate))]
		internal static class HEPBattery_LauncherUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Interplanetary Automation Receiver: host LogicStateSyncer owns signal on clients ---

		[HarmonyPatch(typeof(LogicBroadcastReceiver), "SyncWithBroadcast")]
		internal static class LogicBroadcastReceiver_SyncWithBroadcast_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}
	}
}
