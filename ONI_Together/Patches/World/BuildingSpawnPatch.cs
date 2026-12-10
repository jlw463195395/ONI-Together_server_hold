using System;
using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	// Adds NetworkIdentity to buildings that need it for BuildingConfigPacket or other interactions
	// Adds NetworkIdentity to buildings that need it
	[HarmonyPatch(typeof(Building), "OnSpawn")]
	public static class BuildingSpawnPatch
	{
        private static readonly List<Type> IdentityRequiredComponents = new()
        {
            typeof(LogicSwitch),
            typeof(Valve),
            typeof(IThresholdSwitch),
            typeof(IActivationRangeTarget),
            typeof(ISliderControl),
            typeof(ISingleSliderControl),
            typeof(ICheckboxControl),
            typeof(IUserControlledCapacity),
            typeof(ISidescreenButtonControl),
            typeof(Door),
            typeof(LimitValve),
            typeof(Compost),
            typeof(StorageLocker),
            typeof(Refrigerator),
            typeof(RationBox),
            typeof(Assignable),
            typeof(DropAllWorkable),
            typeof(Demolishable),
            typeof(Repairable),
            typeof(Desalinator),
            typeof(Carvable),
            typeof(CreatureLure),
            typeof(LogicBroadcastReceiver),
            typeof(LogicBroadcaster),
            typeof(WarpPortal),
            typeof(GeneShuffler),
            typeof(RailGun),
            typeof(IHighEnergyParticleDirection),
            typeof(ILogicRibbonBitSelector),
            typeof(FewOptionSideScreen.IFewOptionSideScreen),
            typeof(ITurboModeControl),
            typeof(RemoteWorkerDock),
            typeof(LaunchConditionManager),
            typeof(SpiceGrinderWorkable),
            typeof(Tinkerable),
            typeof(TravelTubeEntrance),
            typeof(RocketControlStation),
            typeof(LogicClusterLocationSensor),
            typeof(ClusterDestinationSelector),
            typeof(LaunchPad)
        };

        public static void Postfix(Building __instance)
		{
			using var _ = Profiler.Scope();
			try
			{
                HandlePostfix(__instance);
            }
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[BuildingSpawnPatch] {ex}");
			}
		}

        private static void HandlePostfix(Building building)
        {
            if (building is not BuildingComplete)
                return;

            var go = building.gameObject;

            if (!RequiresNetworkIdentity(go))
                return;

			go.AddOrGet<NetworkIdentity>().RegisterIdentity();

			if (AnimSyncEligibility.IsAnimatedBuilding(go))
				go.AddOrGet<AnimStateSyncer>().EnsureRegistered();
        }

        private static bool RequiresNetworkIdentity(GameObject go)
        {
            if (AnimSyncEligibility.IsAnimatedBuilding(go))
                return true;

            foreach (var type in IdentityRequiredComponents)
            {
                if (go.GetComponent(type) != null)
                    return true;
            }

            return false;
        }
    }
}
