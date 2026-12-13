using HarmonyLib;
using ONI_Together.Networking;

namespace ONI_Together.Patches.Bionics
{
	internal class BionicPatches
	{
		// --- GunkEmptierWorkable room effects (host-authoritative via ToggleEffectPacket) ---

		[HarmonyPatch(typeof(GunkEmptierWorkable), "TriggerRoomEffects")]
		public static class GunkEmptierWorkable_TriggerRoomEffects_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		// --- BionicOilMonitor client guards & null-safety ---

		public static class BionicOilMonitor_OilAmountInstanceWatcherUpdate_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			public static void ExecutePatch()
			{
				// Patch post-Db.Initialize so referencing BionicOilMonitor doesn't trigger its .cctor early.
				var target = AccessTools.Method(typeof(BionicOilMonitor), nameof(BionicOilMonitor.OilAmountInstanceWatcherUpdate));
				var prefix = AccessTools.Method(typeof(BionicOilMonitor_OilAmountInstanceWatcherUpdate_Patch), nameof(Prefix));
				if (target != null && prefix != null)
					MultiplayerMod.Harmony.Patch(target, new HarmonyMethod(prefix));
			}
		}

		[HarmonyPatch(typeof(BionicOilMonitor.Instance), nameof(BionicOilMonitor.Instance.ReportOilTankFilled))]
		public static class BionicOilMonitor_ReportOilTankFilled_Patch
		{
			static bool Prefix(BionicOilMonitor.Instance __instance)
			{
				if (MultiplayerSession.IsClient)
					return false;

				if (__instance == null)
					return false;

				if (__instance.sm == null || __instance.sm.OilFilledSignal == null)
					return false;

				if (__instance.gameObject == null)
					return false;

				return true;
			}
		}

		[HarmonyPatch(typeof(BionicOilMonitor.Instance), nameof(BionicOilMonitor.Instance.ReportOilRanOut))]
		public static class BionicOilMonitor_ReportOilRanOut_Patch
		{
			static bool Prefix(BionicOilMonitor.Instance __instance)
			{
				if (MultiplayerSession.IsClient)
					return false;

				if (__instance == null)
					return false;

				if (__instance.sm == null || __instance.sm.OilRanOutSignal == null)
					return false;

				if (__instance.gameObject == null)
					return false;

				return true;
			}
		}

		[HarmonyPatch(typeof(BionicOilMonitor.Instance), nameof(BionicOilMonitor.Instance.ReportOilValueChanged))]
		public static class BionicOilMonitor_ReportOilValueChanged_Patch
		{
			static bool Prefix(BionicOilMonitor.Instance __instance, float delta)
			{
				if (MultiplayerSession.IsClient)
					return false;

				if (__instance == null)
					return false;

				if (__instance.sm == null || __instance.sm.OilValueChanged == null)
					return false;

				if (__instance.gameObject == null)
					return false;

				if (__instance.OnOilValueChanged == null)
					return false;

				return true;
			}
		}

		[HarmonyPatch(typeof(BionicOilMonitor.Instance), nameof(BionicOilMonitor.Instance.StartSM))]
		public static class BionicOilMonitor_Instance_StartSM_Patch
		{
			static bool Prefix(BionicOilMonitor.Instance __instance)
			{
				if (MultiplayerSession.IsClient || __instance == null)
					return false;

				// This is what crashes in noOil.Enter
				if (__instance.effects == null)
					return false;

				if (__instance.resume == null)
					return false;

				if (__instance.gameObject == null)
					return false;

				var sensors = __instance.GetComponent<Sensors>();
				if (sensors == null || sensors.GetSensor<ClosestLubricantSensor>() == null)
					return false;

				return true;
			}
		}

		[HarmonyPatch(typeof(BionicOilMonitor.Instance), nameof(BionicOilMonitor.Instance.GetEffect))]
		public static class BionicOilMonitor_Instance_GetEffect_Patch
		{
			static bool Prefix(BionicOilMonitor.Instance __instance, ref string __result)
			{
				if (__instance?.resume == null)
				{
					__result = "NoLubricationMajor";
					return false;
				}
				return true;
			}
		}

		// --- BionicMicrochipMonitor: host-only microchip spawns ---

		[HarmonyPatch(typeof(BionicMicrochipMonitor.Instance), nameof(BionicMicrochipMonitor.Instance.CreateMicrochip))]
		public static class BionicMicrochipMonitor_CreateMicrochip_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.IsClient;
			}
		}

		// --- BionicOxygenTankMonitor: host-only oxygen storage consumption & initial fill ---

		[HarmonyPatch(typeof(BionicOxygenTankMonitor.Instance), nameof(BionicOxygenTankMonitor.Instance.ConsumeGas))]
		public static class BionicOxygenTankMonitor_ConsumeGas_Patch
		{
			static bool Prefix(BionicOxygenTankMonitor.Instance __instance, ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;

				__result = __instance != null && !__instance.IsEmpty;
				return false;
			}
		}

		[HarmonyPatch(typeof(BionicOxygenTankMonitor.Instance), nameof(BionicOxygenTankMonitor.Instance.AddFirstTimeSpawnedOxygen))]
		public static class BionicOxygenTankMonitor_AddFirstTimeSpawnedOxygen_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.IsClient;
			}
		}

		// --- GunkMonitor: host-only gunk accumulation & expulsion (VitalStatsSyncer syncs Gunk amount) ---

		[HarmonyPatch(typeof(GunkMonitor.Instance), "OnOilValueChanged")]
		public static class GunkMonitor_OnOilValueChanged_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.IsClient;
			}
		}

		[HarmonyPatch(typeof(GunkMonitor.Instance), nameof(GunkMonitor.Instance.ExpellGunk))]
		public static class GunkMonitor_Instance_ExpellGunk_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.IsClient;
			}
		}

		[HarmonyPatch(typeof(GunkMonitor.Instance), nameof(GunkMonitor.Instance.ExpellAllGunk))]
		public static class GunkMonitor_Instance_ExpellAllGunk_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.IsClient;
			}
		}

		[HarmonyPatch(typeof(GunkMonitor), nameof(GunkMonitor.ExpellAllGunk))]
		public static class GunkMonitor_Static_ExpellAllGunk_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.IsClient;
			}
		}

		// --- BionicWaterDamageMonitor: suppress client-side suffering & zap reactable (EffectsPatch syncs BionicWaterStress) ---

		[HarmonyPatch(typeof(BionicWaterDamageMonitor), "IsSuffering")]
		public static class BionicWaterDamageMonitor_IsSuffering_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;

				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(BionicWaterDamageMonitor), "ZapReactable")]
		public static class BionicWaterDamageMonitor_ZapReactable_Patch
		{
			static bool Prefix(ref Reactable __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;

				__result = null;
				return false;
			}
		}

		// --- RemoteWorkerSM: host-only resource ticking & explosion ---

		[HarmonyPatch(typeof(RemoteWorkerSM), nameof(RemoteWorkerSM.TickResources))]
		public static class RemoteWorkerSM_TickResources_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.IsClient;
			}
		}

		[HarmonyPatch(typeof(RemoteWorkerSM.States), nameof(RemoteWorkerSM.States.Explode))]
		public static class RemoteWorkerSM_States_Explode_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.IsClient;
			}
		}
	}
}
