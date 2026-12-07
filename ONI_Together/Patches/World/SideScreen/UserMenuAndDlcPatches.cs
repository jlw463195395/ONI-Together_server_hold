using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// High-frequency UserMenu action patches and DLC1-DLC5 side-screen patches:
	/// SubstanceChunk.OnRelease (client-intercepted), DropAllWorkable, Compostable, Demolishable,
	/// Dumpable, HarvestDesignatable, Repairable, Desalinator, Carvable, LogicBitSelectorSideScreen,
	/// LogicBroadcastReceiver, CreatureLure, RailGunSideScreen, WarpPortal, GeneShuffler.
	/// </summary>
	public static class UserMenuAndDlcPatches
	{
		// --- SubstanceChunk.OnRelease: NEVER run SimMessages.AddRemoveSubstance locally on client ---
		[HarmonyPatch(typeof(SubstanceChunk), "OnRelease")]
		public static class SubstanceChunk_OnRelease_Patch
		{
			public static bool Prefix(SubstanceChunk __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					SideScreenSyncHelper.SendConfig(__instance.gameObject, "SubstanceRelease", 1f, BuildingConfigType.Float);
					return false; // Host executes OnRelease authoritatively; Sim + cleanup sync to clients
				}

				return true;
			}
		}

		[System.ThreadStatic] private static int _dropAllOnSpawnDepth;
		[System.ThreadStatic] private static int _carvableOnSpawnDepth;
		[System.ThreadStatic] private static int _logicBroadcastSuppressDepth;
		[System.ThreadStatic] private static int _demolishableOnSpawnDepth;
		[System.ThreadStatic] private static int _geneShufflerRechargeDepth;

		[HarmonyPatch(typeof(DropAllWorkable), "OnSpawn")]
		public static class DropAllWorkable_OnSpawn_Patch
		{
			public static void Prefix() => _dropAllOnSpawnDepth++;
			public static void Finalizer() { if (_dropAllOnSpawnDepth > 0) _dropAllOnSpawnDepth--; }
		}

		// --- DropAllWorkable (empty StorageLocker / Refrigerator / RationBox / CargoBay) ---
		[HarmonyPatch(typeof(DropAllWorkable), nameof(DropAllWorkable.DropAll))]
		public static class DropAllWorkable_DropAll_Patch
		{
			public static void Prefix(DropAllWorkable __instance, out bool __state)
			{
				__state = __instance != null && __instance.markedForDrop;
			}

			public static void Postfix(DropAllWorkable __instance, bool __state)
			{
				using var _ = Profiler.Scope();

				if (_dropAllOnSpawnDepth > 0 || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;
				if (__instance.markedForDrop == __state)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "DropAllWorkable", __instance.markedForDrop ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		// --- Compostable (mark/unmark food, rot piles, seeds, polluted dirt for compost) ---
		// OnToggleCompost splits into a new prefab and deletes the old object without mutating
		// isMarkedForCompost on __instance. Intercept on clients so only the host splits/deletes.
		[HarmonyPatch(typeof(Compostable), "OnToggleCompost")]
		public static class Compostable_OnToggleCompost_Patch
		{
			public static bool Prefix(Compostable __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					SideScreenSyncHelper.SendConfig(__instance.gameObject, "Compostable", !__instance.isMarkedForCompost ? 1f : 0f, BuildingConfigType.Boolean);
					return false;
				}

				return true;
			}
		}

		// --- TemporalTearOpener.Instance.FireTemporalTearOpener (confirmed launch, not dialog open) ---
		[HarmonyPatch(typeof(TemporalTearOpener.Instance), nameof(TemporalTearOpener.Instance.FireTemporalTearOpener))]
		public static class TemporalTearOpener_Fire_Patch
		{
			public static bool Prefix(TemporalTearOpener.Instance __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					var go = SidescreenButtonPatches.ResolveTargetGameObject(__instance);
					if (go != null)
						SideScreenSyncHelper.SendConfig(go, "FireTemporalTear", 1f, BuildingConfigType.Float);
					return false;
				}

				return true;
			}

			public static void Postfix(TemporalTearOpener.Instance __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost || __instance == null)
					return;

				var go = SidescreenButtonPatches.ResolveTargetGameObject(__instance);
				if (go != null)
					SideScreenSyncHelper.SendConfig(go, "FireTemporalTear", 1f, BuildingConfigType.Float);
			}
		}

		[HarmonyPatch(typeof(Demolishable), "OnSpawn")]
		public static class Demolishable_OnSpawn_Patch
		{
			public static void Prefix() => _demolishableOnSpawnDepth++;
			public static void Finalizer() { if (_demolishableOnSpawnDepth > 0) _demolishableOnSpawnDepth--; }
		}

		// --- Demolishable (POI ruins furniture / doors / lockers demolish & cancel) ---
		[HarmonyPatch(typeof(Demolishable), nameof(Demolishable.QueueDemolition))]
		public static class Demolishable_QueueDemolition_Patch
		{
			public static void Prefix(Demolishable __instance, out bool __state)
			{
				__state = __instance != null && __instance.isMarkedForDemolition;
			}

			public static void Postfix(Demolishable __instance, bool __state)
			{
				using var _ = Profiler.Scope();

				if (_demolishableOnSpawnDepth > 0 || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				if (__state == __instance.isMarkedForDemolition)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "Demolishable", 1f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(Demolishable), nameof(Demolishable.CancelDemolition))]
		public static class Demolishable_CancelDemolition_Patch
		{
			public static void Prefix(Demolishable __instance, out bool __state)
			{
				__state = __instance != null && __instance.isMarkedForDemolition;
			}

			public static void Postfix(Demolishable __instance, bool __state)
			{
				using var _ = Profiler.Scope();

				if (_demolishableOnSpawnDepth > 0 || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				if (__state == __instance.isMarkedForDemolition)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "Demolishable", 0f, BuildingConfigType.Boolean);
			}
		}

		// --- Dumpable (empty bottled liquid / canister on ground) ---
		[HarmonyPatch(typeof(Dumpable), nameof(Dumpable.ToggleDumping))]
		public static class Dumpable_ToggleDumping_Patch
		{
			public static void Postfix(Dumpable __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "Dumpable", __instance.isMarkedForDumping ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		// --- HarvestDesignatable (auto-harvest toggle on plants) ---
		[HarmonyPatch(typeof(HarvestDesignatable), nameof(HarvestDesignatable.SetHarvestWhenReady))]
		public static class HarvestDesignatable_SetHarvestWhenReady_Patch
		{
			public static void Prefix(HarvestDesignatable __instance, out bool __state)
			{
				__state = __instance != null && __instance.HarvestWhenReady;
			}

			public static void Postfix(HarvestDesignatable __instance, bool state, bool __state)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || PlantLifecycleSyncer.IsApplyingState
					|| CommandGuards.Applying || CommandGuards.InLocalTool
					|| !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				if (__state == state)
					return;
				// Host Growing plants already replicate HarvestWhenReady reliably via PlantSyncer [SyncVar];
				// skipping redundant host-side Growing SM auto-resets avoids 50+ BuildingConfigPacket floods.
				if (MultiplayerSession.IsHost && __instance.GetComponent<PlantSyncer>() != null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "HarvestWhenReady", state ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		// --- Repairable (enable/disable auto-repair button on buildings) ---
		[HarmonyPatch(typeof(Repairable), nameof(Repairable.AllowRepair))]
		public static class Repairable_AllowRepair_Patch
		{
			public static void Postfix(Repairable __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "Repairable", 1f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(Repairable), nameof(Repairable.CancelRepair))]
		public static class Repairable_CancelRepair_Patch
		{
			public static void Postfix(Repairable __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "Repairable", 0f, BuildingConfigType.Boolean);
			}
		}

		// --- Desalinator (empty salt button; ignore state-machine auto transitions & cleanup on unspawned buildings) ---
		[HarmonyPatch(typeof(Desalinator.StatesInstance), nameof(Desalinator.StatesInstance.CreateEmptyChore))]
		public static class Desalinator_CreateEmptyChore_Patch
		{
			public static void Postfix(Desalinator.StatesInstance __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession
					|| __instance == null || __instance.master == null || !__instance.master.isSpawned
					|| !__instance.IsRunning())
					return;
				if (MultiplayerSession.IsClient && __instance.gameObject.IsNullOrDestroyed())
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "DesalinatorEmpty", 1f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(Desalinator.StatesInstance), nameof(Desalinator.StatesInstance.CancelEmptyChore))]
		public static class Desalinator_CancelEmptyChore_Patch
		{
			public static void Postfix(Desalinator.StatesInstance __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession
					|| __instance == null || __instance.master == null || !__instance.master.isSpawned
					|| !__instance.IsRunning())
					return;
				if (MultiplayerSession.IsClient && __instance.gameObject.IsNullOrDestroyed())
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "DesalinatorEmpty", 0f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(Carvable), "OnSpawn")]
		public static class Carvable_OnSpawn_Patch
		{
			public static void Prefix() => _carvableOnSpawnDepth++;
			public static void Finalizer() { if (_carvableOnSpawnDepth > 0) _carvableOnSpawnDepth--; }
		}

		// --- Carvable (DLC2/DLC4/DLC5 amber, fossil, ice carving & cancel) ---
		[HarmonyPatch(typeof(Carvable), nameof(Carvable.MarkForCarve))]
		public static class Carvable_MarkForCarve_Patch
		{
			public static void Prefix(Carvable __instance, out bool __state)
			{
				__state = __instance != null && __instance.isMarkedForCarve;
			}

			public static void Postfix(Carvable __instance, bool __state)
			{
				using var _ = Profiler.Scope();

				if (_carvableOnSpawnDepth > 0 || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;
				if (__instance.isMarkedForCarve == __state)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "Carvable", 1f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(Carvable), "OnClickCancelCarve")]
		public static class Carvable_CancelCarve_Patch
		{
			public static void Postfix(Carvable __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "Carvable", 0f, BuildingConfigType.Boolean);
			}
		}

		// --- LogicBitSelectorSideScreen (Ribbon Reader / Writer bit selection) ---
		[HarmonyPatch(typeof(LogicBitSelectorSideScreen), nameof(LogicBitSelectorSideScreen.SelectToggle))]
		public static class LogicBitSelectorSideScreen_SelectToggle_Patch
		{
			public static void Postfix(LogicBitSelectorSideScreen __instance, int bit)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				var targetGo = SidescreenButtonPatches.ResolveTargetGameObject(__instance.target);
				if (targetGo == null)
					return;

				SideScreenSyncHelper.SendConfig(targetGo, "LogicBitSelect", bit, BuildingConfigType.Float);
			}
		}

		// --- LogicBroadcastReceiver (DLC1 Interplanetary Signal Channel binding) ---
		[HarmonyPatch(typeof(LogicBroadcastReceiver), "OnSpawn")]
		public static class LogicBroadcastReceiver_OnSpawn_Patch
		{
			public static void Prefix() => _logicBroadcastSuppressDepth++;
			public static void Finalizer() { if (_logicBroadcastSuppressDepth > 0) _logicBroadcastSuppressDepth--; }
		}

		[HarmonyPatch(typeof(LogicBroadcastReceiver), "OnCleanUp")]
		public static class LogicBroadcastReceiver_OnCleanUp_Patch
		{
			public static void Prefix() => _logicBroadcastSuppressDepth++;
			public static void Finalizer() { if (_logicBroadcastSuppressDepth > 0) _logicBroadcastSuppressDepth--; }
		}

		[HarmonyPatch(typeof(LogicBroadcastReceiver), nameof(LogicBroadcastReceiver.SetChannel))]
		public static class LogicBroadcastReceiver_SetChannel_Patch
		{
			public static void Prefix() => _logicBroadcastSuppressDepth++;

			public static void Postfix(LogicBroadcastReceiver __instance, LogicBroadcaster broadcaster)
			{
				using var _ = Profiler.Scope();

				// Only broadcast outermost user-initiated SetChannel (depth == 1 excludes OnSpawn/OnCleanUp).
				if (_logicBroadcastSuppressDepth != 1 || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.IsNullOrDestroyed())
					return;

				int broadcasterNetId = -1;
				if (broadcaster != null)
				{
					var bid = broadcaster.gameObject.AddOrGet<NetworkIdentity>();
					if (bid.NetId == 0)
						bid.RegisterIdentity();
					broadcasterNetId = bid.NetId;
				}

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "LogicBroadcastChannel", 1f, BuildingConfigType.SliderIndex, "", broadcasterNetId);
			}

			public static void Finalizer() { if (_logicBroadcastSuppressDepth > 0) _logicBroadcastSuppressDepth--; }
		}

		[HarmonyPatch(typeof(LogicBroadcastReceiver), nameof(LogicBroadcastReceiver.ClearChannel))]
		public static class LogicBroadcastReceiver_ClearChannel_Patch
		{
			public static void Postfix(LogicBroadcastReceiver __instance)
			{
				using var _ = Profiler.Scope();

				// Suppress ClearChannel when invoked internally by SetChannel, OnSpawn, or OnCleanUp.
				if (_logicBroadcastSuppressDepth > 0 || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.IsNullOrDestroyed())
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "LogicBroadcastChannel", 0f, BuildingConfigType.SliderIndex, "", -1);
			}
		}

		// --- CreatureLure (LureSideScreen bait selection) ---
		[HarmonyPatch(typeof(CreatureLure), nameof(CreatureLure.ChangeBaitSetting))]
		public static class CreatureLure_ChangeBaitSetting_Patch
		{
			public static void Prefix(CreatureLure __instance, Tag baitSetting, out bool __state)
			{
				__state = __instance != null && __instance.activeBaitSetting != baitSetting;
			}

			public static void Postfix(CreatureLure __instance, Tag baitSetting, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "CreatureLureBait", 0f, BuildingConfigType.String, baitSetting.IsValid ? baitSetting.Name : string.Empty);
			}
		}

		// --- RailGunSideScreen (DLC1 Interplanetary Launcher payload slider) ---
		[HarmonyPatch(typeof(RailGunSideScreen), "UpdateMaxCapacity")]
		public static class RailGunSideScreen_UpdateMaxCapacity_Patch
		{
			public static void Postfix(RailGunSideScreen __instance, float newValue)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.selectedGun == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.selectedGun.gameObject, "RailGunLaunchMass", __instance.selectedGun.launchMass, BuildingConfigType.Float);
			}
		}

		// --- WarpPortal (DLC1 Teleporter Transmitter start/cancel) ---
		[HarmonyPatch(typeof(WarpPortal), nameof(WarpPortal.StartWarpSequence))]
		public static class WarpPortal_StartWarpSequence_Patch
		{
			public static void Postfix(WarpPortal __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "WarpPortalAction", 1f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(WarpPortal), nameof(WarpPortal.CancelAssignment))]
		public static class WarpPortal_CancelAssignment_Patch
		{
			public static void Postfix(WarpPortal __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "WarpPortalAction", 0f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(GeneShuffler), nameof(GeneShuffler.Recharge))]
		public static class GeneShuffler_Recharge_GuardPatch
		{
			public static void Prefix() => _geneShufflerRechargeDepth++;
			public static void Finalizer() { if (_geneShufflerRechargeDepth > 0) _geneShufflerRechargeDepth--; }
		}

		// --- GeneShuffler (Neural Vacillator recharge request) ---
		[HarmonyPatch(typeof(GeneShuffler), nameof(GeneShuffler.RequestRecharge))]
		public static class GeneShuffler_RequestRecharge_Patch
		{
			public static void Prefix(GeneShuffler __instance, out bool __state)
			{
				__state = __instance != null && __instance.RechargeRequested;
			}

			public static void Postfix(GeneShuffler __instance, bool request, bool __state)
			{
				using var _ = Profiler.Scope();

				if (_geneShufflerRechargeDepth > 0 || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				if (__state == request)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "GeneShufflerRecharge", request ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}
	}
}
