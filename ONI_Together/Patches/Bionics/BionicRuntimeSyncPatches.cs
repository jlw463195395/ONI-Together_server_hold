using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Bionics;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.Bionics
{
	/// <summary>
	/// Full runtime synchronization and client simulation suppression for DLC3 Bionics:
	/// BionicBatteryMonitor, BionicUpgradesMonitor, Electrobank, SelfChargingElectrobank,
	/// ElectrobankDischarger, and ElectrobankCharger.
	/// </summary>
	internal static class BionicRuntimeSyncPatches
	{
		// =========================================================================
		// 1. BionicBatteryMonitor
		// =========================================================================

		[HarmonyPatch(typeof(BionicBatteryMonitor), nameof(BionicBatteryMonitor.DischargeUpdate))]
		public static class BionicBatteryMonitor_DischargeUpdate_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BionicBatteryMonitor.Instance), nameof(BionicBatteryMonitor.Instance.SpawnAndInstallInitialElectrobanks))]
		public static class BionicBatteryMonitor_SpawnInitial_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BionicBatteryMonitor.Instance), nameof(BionicBatteryMonitor.Instance.ConsumePower))]
		public static class BionicBatteryMonitor_ConsumePower_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BionicBatteryMonitor.Instance), nameof(BionicBatteryMonitor.Instance.AutomaticallyDropAllDepletedElectrobanks))]
		public static class BionicBatteryMonitor_AutoDropDepleted_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BionicBatteryMonitor.Instance), nameof(BionicBatteryMonitor.Instance.DropAllDischargedElectrobanks))]
		public static class BionicBatteryMonitor_DropDischarged_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BionicBatteryMonitor.Instance), nameof(BionicBatteryMonitor.Instance.CreateWorkableChore))]
		public static class BionicBatteryMonitor_CreateWorkableChore_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BionicBatteryMonitor.Instance), "OnBatteryCapacityChanged")]
		public static class BionicBatteryMonitor_OnBatteryCapacityChanged_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BionicBatteryMonitor.Instance), nameof(BionicBatteryMonitor.Instance.SetOnlineState))]
		public static class BionicBatteryMonitor_SetOnlineState_Patch
		{
			static void Postfix(BionicBatteryMonitor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (BionicBatterySyncPacket.IsApplying)
					return;
				BionicSyncManager.BroadcastBatteryIfChanged(__instance);
			}
		}

		[HarmonyPatch(typeof(BionicBatteryMonitor.Instance), nameof(BionicBatteryMonitor.Instance.RefreshCharge))]
		public static class BionicBatteryMonitor_RefreshCharge_Patch
		{
			static void Postfix(BionicBatteryMonitor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (BionicBatterySyncPacket.IsApplying)
					return;
				BionicSyncManager.BroadcastBatteryIfChanged(__instance);
			}
		}

		// =========================================================================
		// 2. BionicUpgradesMonitor & UpgradeComponentSlot
		// =========================================================================

		[HarmonyPatch(typeof(BionicUpgradesMonitor), nameof(BionicUpgradesMonitor.SpawnAndInstallInitialUpgrade))]
		public static class BionicUpgradesMonitor_SpawnInitialUpgrade_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BionicUpgradesMonitor.UpgradeComponentSlot), nameof(BionicUpgradesMonitor.UpgradeComponentSlot.InternalInstall))]
		public static class BionicUpgradeSlot_InternalInstall_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient || BionicUpgradeSlotPacket.IsApplying;
		}

		[HarmonyPatch(typeof(BionicUpgradesMonitor.UpgradeComponentSlot), nameof(BionicUpgradesMonitor.UpgradeComponentSlot.InternalUninstall))]
		public static class BionicUpgradeSlot_InternalUninstall_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient || BionicUpgradeSlotPacket.IsApplying;
		}

		private static int FindSlotIndex(BionicUpgradesMonitor.Instance smi, BionicUpgradesMonitor.UpgradeComponentSlot slot)
		{
			if (smi == null || smi.upgradeComponentSlots == null || slot == null)
				return -1;
			for (int i = 0; i < smi.upgradeComponentSlots.Length; i++)
			{
				if (ReferenceEquals(smi.upgradeComponentSlots[i], slot))
					return i;
			}
			return -1;
		}

		private static void BroadcastUpgradeOp(
			BionicUpgradesMonitor.Instance smi,
			int slotIndex,
			BionicUpgradeSlotOp op,
			BionicUpgradeComponent booster = null)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || BionicUpgradeSlotPacket.IsApplying)
				return;
			if (smi == null || smi.gameObject == null || slotIndex < 0 || slotIndex >= BionicUpgradeSlotPacket.MaxSlots)
				return;

			var nid = smi.gameObject.GetComponent<NetworkIdentity>();
			if (nid == null || nid.NetId == 0)
				return;

			int boosterNetId = 0;
			string boosterTag = string.Empty;
			if (booster != null && booster.gameObject != null)
			{
				var bnid = booster.gameObject.AddOrGet<NetworkIdentity>();
				if (bnid.NetId == 0)
					bnid.RegisterIdentity();
				boosterNetId = bnid.NetId;
				boosterTag = booster.PrefabID().Name;
			}

			PacketSender.SendToAllClients(new BionicUpgradeSlotPacket
			{
				MinionNetId = nid.NetId,
				Op = (byte)op,
				SlotIndex = (byte)slotIndex,
				BoosterNetId = boosterNetId,
				BoosterPrefabTag = boosterTag,
			});
		}

		[HarmonyPatch(typeof(BionicUpgradesMonitor.Instance), nameof(BionicUpgradesMonitor.Instance.InstallUpgrade))]
		public static class BionicUpgradesMonitor_InstallUpgrade_Patch
		{
			static void Postfix(BionicUpgradesMonitor.Instance __instance, BionicUpgradeComponent upgradeComponent)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || BionicUpgradeSlotPacket.IsApplying || __instance == null || __instance.upgradeComponentSlots == null || upgradeComponent == null)
					return;

				for (int i = 0; i < __instance.upgradeComponentSlots.Length; i++)
				{
					var slot = __instance.upgradeComponentSlots[i];
					if (slot != null && slot.installedUpgradeComponent == upgradeComponent)
					{
						BroadcastUpgradeOp(__instance, i, BionicUpgradeSlotOp.Install, upgradeComponent);
						return;
					}
				}
			}
		}

		[HarmonyPatch(typeof(BionicUpgradesMonitor.Instance), nameof(BionicUpgradesMonitor.Instance.UninstallUpgrade))]
		public static class BionicUpgradesMonitor_UninstallUpgrade_Patch
		{
			static void Prefix(BionicUpgradesMonitor.Instance __instance, BionicUpgradesMonitor.UpgradeComponentSlot slot, out int __state)
			{
				__state = (MultiplayerSession.IsHostInSession && !BionicUpgradeSlotPacket.IsApplying && slot != null && slot.HasUpgradeInstalled)
					? FindSlotIndex(__instance, slot)
					: -1;
			}

			static void Postfix(BionicUpgradesMonitor.Instance __instance, BionicUpgradesMonitor.UpgradeComponentSlot slot, int __state)
			{
				using var _ = Profiler.Scope();
				if (__state >= 0 && slot != null && !slot.HasUpgradeInstalled)
					BroadcastUpgradeOp(__instance, __state, BionicUpgradeSlotOp.Uninstall);
			}
		}

		[HarmonyPatch(typeof(BionicUpgradesMonitor.Instance), nameof(BionicUpgradesMonitor.Instance.LockSlot))]
		public static class BionicUpgradesMonitor_LockSlot_Patch
		{
			static void Postfix(BionicUpgradesMonitor.Instance __instance, BionicUpgradesMonitor.UpgradeComponentSlot slot)
			{
				using var _ = Profiler.Scope();
				int idx = FindSlotIndex(__instance, slot);
				if (idx >= 0)
					BroadcastUpgradeOp(__instance, idx, BionicUpgradeSlotOp.Lock);
			}
		}

		[HarmonyPatch(typeof(BionicUpgradesMonitor.Instance), nameof(BionicUpgradesMonitor.Instance.UnlockSlot))]
		public static class BionicUpgradesMonitor_UnlockSlot_Patch
		{
			static void Postfix(BionicUpgradesMonitor.Instance __instance, BionicUpgradesMonitor.UpgradeComponentSlot slot)
			{
				using var _ = Profiler.Scope();
				int idx = FindSlotIndex(__instance, slot);
				if (idx >= 0)
					BroadcastUpgradeOp(__instance, idx, BionicUpgradeSlotOp.Unlock);
			}
		}

		// =========================================================================
		// 3. Electrobank & SelfChargingElectrobank
		// =========================================================================

		[HarmonyPatch(typeof(Electrobank), "EvaluateWaterDamage")]
		public static class Electrobank_EvaluateWaterDamage_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(Electrobank), nameof(Electrobank.RemovePower))]
		public static class Electrobank_RemovePower_Patch
		{
			static bool Prefix(ref float __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = 0f;
				return false;
			}

			static void Postfix(Electrobank __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastElectrobankIfChanged(__instance);
			}
		}

		[HarmonyPatch(typeof(Electrobank), nameof(Electrobank.AddPower))]
		public static class Electrobank_AddPower_Patch
		{
			static bool Prefix(ref float __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = 0f;
				return false;
			}

			static void Postfix(Electrobank __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastElectrobankIfChanged(__instance);
			}
		}

		[HarmonyPatch(typeof(Electrobank), nameof(Electrobank.Damage))]
		public static class Electrobank_Damage_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(Electrobank __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastElectrobankIfChanged(__instance, force: true);
			}
		}

		[HarmonyPatch(typeof(Electrobank), nameof(Electrobank.FullyCharge))]
		public static class Electrobank_FullyCharge_Patch
		{
			static void Postfix(Electrobank __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastElectrobankIfChanged(__instance, force: true);
			}
		}

		[HarmonyPatch(typeof(Electrobank), "Replace")]
		public static class Electrobank_Replace_Patch
		{
			static bool Prefix(ref GameObject __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = null;
				return false;
			}
		}

		[HarmonyPatch(typeof(Electrobank), "OnEmpty")]
		public static class Electrobank_OnEmpty_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(Electrobank), nameof(Electrobank.Explode))]
		public static class Electrobank_Explode_Patch
		{
			static bool Prefix(Electrobank __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers && __instance != null && __instance.gameObject != null)
				{
					var pos = __instance.gameObject.transform.position;
					var nid = __instance.gameObject.GetComponent<NetworkIdentity>();
					PacketSender.SendToAllClients(new ElectrobankExplodePacket
					{
						NetId = nid != null ? nid.NetId : 0,
						PosX = pos.x,
						PosY = pos.y,
						PosZ = pos.z,
						IsSelfCharging = false,
					});
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(SelfChargingElectrobank), nameof(SelfChargingElectrobank.Sim200ms))]
		public static class SelfChargingElectrobank_Sim200ms_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(SelfChargingElectrobank __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastElectrobankIfChanged(__instance);
			}
		}

		[HarmonyPatch(typeof(SelfChargingElectrobank), nameof(SelfChargingElectrobank.Explode))]
		public static class SelfChargingElectrobank_Explode_Patch
		{
			static bool Prefix(SelfChargingElectrobank __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers && __instance != null && __instance.gameObject != null)
				{
					var pos = __instance.gameObject.transform.position;
					var nid = __instance.gameObject.GetComponent<NetworkIdentity>();
					PacketSender.SendToAllClients(new ElectrobankExplodePacket
					{
						NetId = nid != null ? nid.NetId : 0,
						PosX = pos.x,
						PosY = pos.y,
						PosZ = pos.z,
						IsSelfCharging = true,
					});
				}
				return true;
			}
		}

		// =========================================================================
		// 4. ElectrobankDischarger & ElectrobankCharger
		// =========================================================================

		[HarmonyPatch(typeof(ElectrobankDischarger), nameof(ElectrobankDischarger.EnergySim200ms))]
		public static class ElectrobankDischarger_EnergySim200ms_Patch
		{
			static bool Prefix(ElectrobankDischarger __instance)
			{
				if (!MultiplayerSession.IsClient)
					return true;

				// Keep wireConnectedFlag updated for accurate client UI without draining electrobanks or generating joules.
				if (__instance != null && __instance.TryGetComponent<Operational>(out var op) && op != null)
					op.SetFlag(Generator.wireConnectedFlag, __instance.CircuitID != ushort.MaxValue);
				return false;
			}
		}

		[HarmonyPatch(typeof(ElectrobankCharger.Instance), nameof(ElectrobankCharger.Instance.ChargeInternal))]
		public static class ElectrobankCharger_ChargeInternal_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(ElectrobankCharger.Instance __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastChargerIfChanged(__instance);
			}
		}

		[HarmonyPatch(typeof(ElectrobankCharger.Instance), nameof(ElectrobankCharger.Instance.TransferChargeToElectrobank))]
		public static class ElectrobankCharger_TransferCharge_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(ElectrobankCharger.Instance __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastChargerIfChanged(__instance, force: true);
			}
		}

		[HarmonyPatch(typeof(ElectrobankCharger.Instance), nameof(ElectrobankCharger.Instance.QueueElectrobank))]
		public static class ElectrobankCharger_QueueElectrobank_Patch
		{
			static void Postfix(ElectrobankCharger.Instance __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastChargerIfChanged(__instance, force: true);
			}
		}

		[HarmonyPatch(typeof(ElectrobankCharger.Instance), nameof(ElectrobankCharger.Instance.DequeueElectrobank))]
		public static class ElectrobankCharger_DequeueElectrobank_Patch
		{
			static void Postfix(ElectrobankCharger.Instance __instance)
			{
				using var _ = Profiler.Scope();
				BionicSyncManager.BroadcastChargerIfChanged(__instance, force: true);
			}
		}
	}
}
