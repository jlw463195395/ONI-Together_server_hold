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

		// --- GeneShufflerSideScreen.OnButtonClick (complete vacillation when WorkComplete) ---
		[HarmonyPatch(typeof(GeneShufflerSideScreen), "OnButtonClick")]
		public static class GeneShufflerSideScreen_OnButtonClick_Patch
		{
			public static bool Prefix(GeneShufflerSideScreen __instance, GeneShuffler ___target, out bool __state)
			{
				__state = false;
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || ___target == null)
					return true;
				if (!___target.WorkComplete)
					return true;

				__state = true;
				if (MultiplayerSession.IsClient)
				{
					SideScreenSyncHelper.SendConfig(___target.gameObject, "GeneShufflerComplete", 1f, BuildingConfigType.Float);
					return false;
				}
				return true;
			}

			public static void Postfix(GeneShuffler ___target, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost || ___target == null)
					return;

				SideScreenSyncHelper.SendConfig(___target.gameObject, "GeneShufflerComplete", 1f, BuildingConfigType.Float);
			}
		}

		// --- StorageTile (DLC2 single-item target selection) ---
		[HarmonyPatch(typeof(StorageTile.Instance), nameof(StorageTile.Instance.SetTargetItem))]
		public static class StorageTile_SetTargetItem_Patch
		{
			public static void Prefix(StorageTile.Instance __instance, Tag tag, out bool __state)
			{
				__state = __instance != null && __instance.IsRunning() && __instance.TargetTag != tag;
			}

			public static void Postfix(StorageTile.Instance __instance, Tag tag, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "StorageTileTarget", 0f, BuildingConfigType.String, tag.IsValid ? tag.Name : string.Empty);
			}
		}

		// --- SpiceGrinderWorkable (spice recipe option selection) ---
		[HarmonyPatch(typeof(SpiceGrinderWorkable), nameof(SpiceGrinderWorkable.SetSelectedOption))]
		public static class SpiceGrinderWorkable_SetSelectedOption_Patch
		{
			public static void Prefix(SpiceGrinderWorkable __instance, IConfigurableConsumerOption option, out bool __state)
			{
				__state = false;
				if (__instance == null || !__instance.isSpawned)
					return;
				Tag prev = __instance.GetSelectedOption()?.GetID() ?? Tag.Invalid;
				Tag next = option?.GetID() ?? Tag.Invalid;
				__state = prev != next;
			}

			public static void Postfix(SpiceGrinderWorkable __instance, IConfigurableConsumerOption option, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				Tag next = option?.GetID() ?? Tag.Invalid;
				SideScreenSyncHelper.SendConfig(__instance.gameObject, "SpiceGrinderOption", 0f, BuildingConfigType.String, next.IsValid ? next.Name : string.Empty);
			}
		}

		// --- GeneticAnalysisStation (forbid mutant seed toggle) ---
		[HarmonyPatch(typeof(GeneticAnalysisStation.StatesInstance), nameof(GeneticAnalysisStation.StatesInstance.SetSeedForbidden))]
		public static class GeneticAnalysisStation_SetSeedForbidden_Patch
		{
			public static void Prefix(GeneticAnalysisStation.StatesInstance __instance, Tag seedID, bool forbidden, out bool __state)
			{
				__state = __instance != null && __instance.IsRunning() && __instance.GetSeedForbidden(seedID) != forbidden;
			}

			public static void Postfix(GeneticAnalysisStation.StatesInstance __instance, Tag seedID, bool forbidden, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "GeneticSeedForbidden", forbidden ? 1f : 0f, BuildingConfigType.String, seedID.IsValid ? seedID.Name : string.Empty);
			}
		}

		// --- Tinkerable (Power Control Station / Farm Station tinker toggle) ---
		[HarmonyPatch(typeof(Tinkerable), "OnClickToggleTinker")]
		public static class Tinkerable_OnClickToggleTinker_Patch
		{
			public static void Postfix(Tinkerable __instance, bool ___userMenuAllowed)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "TinkerAllowed", ___userMenuAllowed ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		// --- TravelTubeEntrance (wax lubrication toggle; never DropAll locally on client) ---
		[HarmonyPatch(typeof(TravelTubeEntrance), nameof(TravelTubeEntrance.SetWaxUse))]
		public static class TravelTubeEntrance_SetWaxUse_Patch
		{
			public static bool Prefix(TravelTubeEntrance __instance, bool usingWax, bool ___deliverAndUseWax, out bool __state)
			{
				__state = false;
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return true;
				if (___deliverAndUseWax == usingWax)
					return true;

				__state = true;
				if (MultiplayerSession.IsClient)
				{
					SideScreenSyncHelper.SendConfig(__instance.gameObject, "TravelTubeWax", usingWax ? 1f : 0f, BuildingConfigType.Boolean);
					return false;
				}
				return true;
			}

			public static void Postfix(TravelTubeEntrance __instance, bool usingWax, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost || __instance == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "TravelTubeWax", usingWax ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		// --- CancellableMove (UserMenu cancel Move-To order) ---
		[HarmonyPatch(typeof(CancellableMove), nameof(CancellableMove.CancelAll))]
		public static class CancellableMove_CancelAll_Patch
		{
			public static bool Prefix(CancellableMove __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					SideScreenSyncHelper.SendConfig(__instance.gameObject, "CancellableMoveCancel", 1f, BuildingConfigType.Float);
					return false;
				}
				return true;
			}

			public static void Postfix(CancellableMove __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost || __instance == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "CancellableMoveCancel", 1f, BuildingConfigType.Float);
			}
		}

		// --- TemporalTear (entering the Temporal Tear; host-authoritative) ---
		[HarmonyPatch(typeof(TemporalTear), nameof(TemporalTear.ConsumeCraft))]
		public static class TemporalTear_ConsumeCraft_Patch
		{
			public static bool Prefix(TemporalTear __instance, Clustercraft craft)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					if (craft != null)
					{
						var craftId = craft.gameObject.AddOrGet<NetworkIdentity>();
						if (craftId.NetId == 0)
							craftId.RegisterIdentity();
						SideScreenSyncHelper.SendConfig(__instance.gameObject, "TemporalTearConsume", 1f, BuildingConfigType.SliderIndex, string.Empty, craftId.NetId);
					}
					return false;
				}
				return true;
			}
		}

		// --- FishFeeder (forbid mutant seeds toggle + block client local chunk split) ---
		[HarmonyPatch(typeof(FishFeeder.Instance), nameof(FishFeeder.Instance.ForbidMutantSeeds), MethodType.Setter)]
		public static class FishFeeder_ForbidMutantSeeds_Patch
		{
			public static void Prefix(FishFeeder.Instance __instance, bool value, out bool __state)
			{
				__state = __instance != null && __instance.IsRunning() && __instance.ForbidMutantSeeds != value;
			}

			public static void Postfix(FishFeeder.Instance __instance, bool value, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "FishFeederMutantSeeds", value ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(FishFeeder.FishFeederBot), nameof(FishFeeder.FishFeederBot.RefreshStorage))]
		public static class FishFeederBot_RefreshStorage_ClientBlockPatch
		{
			private static readonly KAnimHashedString HashFeedball = new KAnimHashedString("feedball");

			public static bool Prefix(Storage ___botStorage, KBatchedAnimController ___anim)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				// When botStorage is empty, vanilla RefreshStorage splits a chunk from topStorage via Pickupable.Take
				// and stores it locally. Skip that local split on clients while still allowing visual refresh when host syncs items.
				if (___botStorage != null && ___botStorage.IsEmpty())
				{
					if (___anim != null)
						___anim.SetSymbolVisiblity(HashFeedball, false);
					return false;
				}
				return true;
			}
		}

		// --- RocketControlStation (RestrictWhenGrounded toggle) ---
		[HarmonyPatch(typeof(RocketControlStation), nameof(RocketControlStation.RestrictWhenGrounded), MethodType.Setter)]
		public static class RocketControlStation_RestrictWhenGrounded_Patch
		{
			public static void Prefix(RocketControlStation __instance, bool value, out bool __state)
			{
				__state = __instance != null && __instance.isSpawned && __instance.RestrictWhenGrounded != value;
			}

			public static void Postfix(RocketControlStation __instance, bool value, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "RocketRestrictGrounded", value ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		// --- LogicClusterLocationSensor (Starmap Location Sensor space & hex filters) ---
		[HarmonyPatch(typeof(LogicClusterLocationSensor), nameof(LogicClusterLocationSensor.SetSpaceEnabled))]
		public static class LogicClusterLocationSensor_SetSpaceEnabled_Patch
		{
			public static void Prefix(LogicClusterLocationSensor __instance, bool setting, out bool __state)
			{
				__state = __instance != null && __instance.isSpawned && __instance.ActiveInSpace != setting;
			}

			public static void Postfix(LogicClusterLocationSensor __instance, bool setting, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "ClusterLocSpace", setting ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(LogicClusterLocationSensor), nameof(LogicClusterLocationSensor.SetLocationEnabled))]
		public static class LogicClusterLocationSensor_SetLocationEnabled_Patch
		{
			public static void Postfix(LogicClusterLocationSensor __instance, AxialI location, bool setting)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "ClusterLocHex", setting ? 1f : 0f, BuildingConfigType.String, $"{location.Q},{location.R}");
			}
		}

		// --- SelfDestructButtonSideScreen (confirmed 2nd click -> host triggers RocketSelfDestructRequested) ---
		[HarmonyPatch(typeof(SelfDestructButtonSideScreen), "TriggerDestruct")]
		public static class SelfDestructButtonSideScreen_TriggerDestruct_Patch
		{
			private static readonly System.Reflection.MethodInfo RefreshMethod =
				AccessTools.Method(typeof(SelfDestructButtonSideScreen), "Refresh");

			public static bool Prefix(SelfDestructButtonSideScreen __instance, ref bool ___acknowledgeWarnings, CraftModuleInterface ___craftInterface)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
					return true;
				// First click only flips acknowledgeWarnings = true to arm the confirmation button; intercept the confirmed click.
				if (!___acknowledgeWarnings || ___craftInterface == null)
					return true;

				SideScreenSyncHelper.SendConfig(___craftInterface.gameObject, "RocketSelfDestruct", 1f, BuildingConfigType.Float);
				___acknowledgeWarnings = false;
				RefreshMethod?.Invoke(__instance, null);
				return false;
			}
		}

		// --- AutoRocketUtility.StartAutoRocket (host-authoritative instant auto-rocket assembly) ---
		[HarmonyPatch(typeof(AutoRocketUtility), nameof(AutoRocketUtility.StartAutoRocket))]
		public static class AutoRocketUtility_StartAutoRocket_Patch
		{
			public static bool Prefix(LaunchPad selectedPad)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
					return true;
				if (selectedPad != null)
					SideScreenSyncHelper.SendConfig(selectedPad.gameObject, "AutoRocketStart", 1f, BuildingConfigType.Float);
				return false;
			}
		}

		// --- ModuleFlightUtilitySideScreen targets: JettisonableCargoModule & OrbitalDeployCargoModule ---
		[HarmonyPatch(typeof(JettisonableCargoModule.StatesInstance), nameof(JettisonableCargoModule.StatesInstance.AutoDeploy), MethodType.Setter)]
		public static class JettisonableCargoModule_AutoDeploy_Patch
		{
			public static void Prefix(JettisonableCargoModule.StatesInstance __instance, bool value, out bool __state)
			{
				__state = __instance != null && __instance.IsRunning() && __instance.AutoDeploy != value;
			}

			public static void Postfix(JettisonableCargoModule.StatesInstance __instance, bool value, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "CargoAutoDeploy", value ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(JettisonableCargoModule.StatesInstance), nameof(JettisonableCargoModule.StatesInstance.ChosenDuplicant), MethodType.Setter)]
		public static class JettisonableCargoModule_ChosenDuplicant_Patch
		{
			public static void Prefix(JettisonableCargoModule.StatesInstance __instance, MinionIdentity value, out bool __state)
			{
				__state = __instance != null && __instance.IsRunning() && __instance.ChosenDuplicant != value;
			}

			public static void Postfix(JettisonableCargoModule.StatesInstance __instance, MinionIdentity value, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				int dupeNetId = -1;
				if (value != null)
				{
					var dupeId = value.gameObject.AddOrGet<NetworkIdentity>();
					if (dupeId.NetId == 0)
						dupeId.RegisterIdentity();
					dupeNetId = dupeId.NetId;
				}
				SideScreenSyncHelper.SendConfig(__instance.gameObject, "CargoChosenDupe", 0f, BuildingConfigType.SliderIndex, string.Empty, dupeNetId);
			}
		}

		[HarmonyPatch(typeof(JettisonableCargoModule.StatesInstance), "OnLanderPlaced")]
		public static class JettisonableCargoModule_OnLanderPlaced_Patch
		{
			public static bool Prefix(JettisonableCargoModule.StatesInstance __instance, int cell)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || __instance == null)
					return true;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "CargoLanderCell", 1f, BuildingConfigType.SliderIndex, string.Empty, cell);
				if (ManagementMenu.Instance != null)
					ManagementMenu.Instance.ToggleClusterMap();
				return false;
			}
		}

		[HarmonyPatch(typeof(JettisonableCargoModule.StatesInstance), nameof(JettisonableCargoModule.StatesInstance.FinalDeploy))]
		public static class JettisonableCargoModule_FinalDeploy_ClientBlockPatch
		{
			public static bool Prefix(JettisonableCargoModule.StatesInstance __instance, out GameObject __state)
			{
				__state = null;
				if (MultiplayerSession.IsClient)
				{
					return __instance != null
						&& __instance.gameObject != null
						&& __instance.gameObject.TryGetComponent<ONI_Together.Rockets.LanderDeploySyncer>(out var syncer)
						&& syncer.ClientMayDeploy;
				}
				if (MultiplayerSession.IsHostInSession && __instance != null && __instance.landerContainer != null)
				{
					__state = __instance.landerContainer.FindFirst(__instance.def.landerPrefabID);
					ONI_Together.Rockets.LanderDeploySyncer.HostDeployStarts();
				}
				return true;
			}

			public static void Postfix(JettisonableCargoModule.StatesInstance __instance, GameObject __state)
			{
				if (__state != null && MultiplayerSession.IsHostInSession && __instance != null && __instance.gameObject != null
					&& __instance.gameObject.TryGetComponent<ONI_Together.Rockets.LanderDeploySyncer>(out var syncer))
				{
					syncer.HostDeployed(__instance, __state);
				}
			}

			public static void Finalizer() => ONI_Together.Rockets.LanderDeploySyncer.HostDeployEnds();
		}

		[HarmonyPatch(typeof(OrbitalDeployCargoModule.StatesInstance), nameof(OrbitalDeployCargoModule.StatesInstance.AutoDeploy), MethodType.Setter)]
		public static class OrbitalDeployCargoModule_AutoDeploy_Patch
		{
			public static void Prefix(OrbitalDeployCargoModule.StatesInstance __instance, bool value, out bool __state)
			{
				__state = __instance != null && __instance.IsRunning() && __instance.AutoDeploy != value;
			}

			public static void Postfix(OrbitalDeployCargoModule.StatesInstance __instance, bool value, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "CargoAutoDeploy", value ? 1f : 0f, BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(OrbitalDeployCargoModule.StatesInstance), nameof(OrbitalDeployCargoModule.StatesInstance.EmptyCargo))]
		public static class OrbitalDeployCargoModule_EmptyCargo_Patch
		{
			public static bool Prefix(OrbitalDeployCargoModule.StatesInstance __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || __instance == null)
					return true;

				SideScreenSyncHelper.SendConfig(__instance.gameObject, "CargoEmpty", 1f, BuildingConfigType.Float);
				return false;
			}
		}

		[HarmonyPatch(typeof(OrbitalDeployCargoModule.StatesInstance), nameof(OrbitalDeployCargoModule.StatesInstance.DeployCargoPods))]
		public static class OrbitalDeployCargoModule_DeployCargoPods_ClientBlockPatch
		{
			public static bool Prefix() => !MultiplayerSession.IsClient;
		}

		// --- Non-rocket ClusterDestinationSelector (Interplanetary Launcher / RailGun, EntityClusterDestinationSelector) ---
		[HarmonyPatch(typeof(ClusterDestinationSelector), nameof(ClusterDestinationSelector.SetDestination))]
		public static class ClusterDestinationSelector_SetDestination_Patch
		{
			public static void Postfix(ClusterDestinationSelector __instance, AxialI location)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				// Rockets have their own dedicated authoritative RocketFlightOps path.
				if (__instance is RocketClusterDestinationSelector)
					return;

				string locStr = location == AxialI.INVALID ? "INVALID" : $"{location.Q},{location.R}";
				SideScreenSyncHelper.SendConfig(__instance.gameObject, "ClusterDestination", 0f, BuildingConfigType.String, locStr);
			}
		}
	}
}
