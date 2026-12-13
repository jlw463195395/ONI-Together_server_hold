using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.OxySync.StateMachines;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
    internal static class StructureSyncIdentityHelper
    {
        public static void EnsureIdentity(UnityEngine.GameObject go)
        {
            if (go == null)
                return;
            var identity = go.AddOrGet<NetworkIdentity>();
            if (identity.NetId == 0)
                identity.RegisterIdentity();
        }
    }

    [HarmonyPatch(typeof(Battery), nameof(Battery.OnSpawn))]
    public static class BatterySpawnPatch
    {
        public static void Postfix(Battery __instance)
        {
            StructureSyncIdentityHelper.EnsureIdentity(__instance.gameObject);
            __instance.gameObject.AddOrGet<BatterySyncer>();
        }
    }

    [HarmonyPatch(typeof(Generator), nameof(Generator.OnSpawn))]
    public static class GeneratorSpawnPatch
    {
        public static void Postfix(Generator __instance)
        {
            StructureSyncIdentityHelper.EnsureIdentity(__instance.gameObject);
            if (__instance.gameObject.TryGetComponent<EnergyGenerator>(out _))
            {
                //EnergyGeneratorSyncer egenSyncer = __instance.gameObject.AddOrGet<EnergyGeneratorSyncer>();
                __instance.gameObject.AddOrGet<EnergyGeneratorSyncer>();
				// Fuel is real Storage state, not only a visual percentage. Replicating the
				// storage also fixes the amount shown by generator details side screens.
				__instance.gameObject.AddOrGet<StorageSyncer>();
                return;
            }

            //GenericGeneratorSyncer syncer = __instance.gameObject.AddOrGet<GenericGeneratorSyncer>();
            __instance.gameObject.AddOrGet<GenericGeneratorSyncer>();
        }
    }

    [HarmonyPatch]
    public static class StorageBuildingPatches
    {
        [HarmonyPostfix]
        public static void Postfix(object __instance)
        {
            using var _ = Profiler.Scope();
            var go = ((KMonoBehaviour)__instance).gameObject;
            StructureSyncIdentityHelper.EnsureIdentity(go);
            go.AddOrGet<StorageSyncer>();
        }

        [HarmonyTargetMethods]
        internal static IEnumerable<MethodBase> TargetMethods()
        {
            const string name = nameof(KMonoBehaviour.OnSpawn);
            yield return AccessTools.Method(typeof(StorageLocker), name);
            yield return AccessTools.Method(typeof(RationBox), name);
			yield return AccessTools.Method(typeof(Refrigerator), name);
            yield return AccessTools.Method(typeof(CargoBay), name);
            yield return AccessTools.Method(typeof(CargoBayCluster), name);
            yield return AccessTools.Method(typeof(Reservoir), name);
        }
    }

    /* Not scalable, patch buildings that we want storage syncing on
    [HarmonyPatch(typeof(Storage), nameof(Storage.OnSpawn))]
    public static class StorageLocker_OnSpawn_Patch
    {
        public static void Postfix(Storage __instance)
        {
            using var _ = Profiler.Scope();
            StorageStateSyncer syncer = __instance.gameObject.AddOrGet<StorageStateSyncer>();
        }
    }

    }
    */

    [HarmonyPatch(typeof(FlushToilet), nameof(FlushToilet.OnSpawn))]
    public static class FlushToiletSpawnPatch
    {
        public static void Postfix(FlushToilet __instance)
        {
            using var _ = Profiler.Scope();
            StructureSyncIdentityHelper.EnsureIdentity(__instance.gameObject);
            __instance.gameObject.AddOrGet<ToiletStructureSyncer>();
        }
    }

    [HarmonyPatch(typeof(Toilet), nameof(Toilet.OnSpawn))]
    public static class ToiletSpawnPatch
    {
        public static void Postfix(Toilet __instance)
        {
            using var _ = Profiler.Scope();
            StructureSyncIdentityHelper.EnsureIdentity(__instance.gameObject);
            __instance.gameObject.AddOrGet<ToiletStructureSyncer>();
        }
    }

    [HarmonyPatch(typeof(Reactor), nameof(Reactor.OnSpawn))]
    public static class ReactorSpawnPatch
    {
        public static void Postfix(Reactor __instance)
        {
            using var _ = Profiler.Scope();
            StructureSyncIdentityHelper.EnsureIdentity(__instance.gameObject);
            __instance.gameObject.AddOrGet<NuclearReactorSyncer>();
        }
    }

    [HarmonyPatch(typeof(HighEnergyParticleStorage), "OnSpawn")]
    public static class HighEnergyParticleStorageSpawnPatch
    {
        public static void Postfix(HighEnergyParticleStorage __instance)
        {
            using var _ = Profiler.Scope();
            if (__instance == null) return;
            StructureSyncIdentityHelper.EnsureIdentity(__instance.gameObject);
            __instance.gameObject.AddOrGet<HighEnergyParticleStorageSyncer>();
        }
    }

    [HarmonyPatch(typeof(Growing), nameof(Growing.OnSpawn))]
    public static class Growing_OnSpawn_OxySync_Patch
    {
        public static void Postfix(Growing __instance)
        {
            using var _ = Profiler.Scope();

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();
			__instance.gameObject.AddOrGet<AnimStateSyncer>().EnsureRegistered();
            __instance.gameObject.AddOrGet<PlantSyncer>();
        }
    }

    [HarmonyPatch(typeof(WiltCondition), "OnSpawn")]
    public static class WiltCondition_OnSpawn_OxySync_Patch
    {
        public static void Postfix(WiltCondition __instance)
        {
            using var _ = Profiler.Scope();
            if (__instance == null || __instance.gameObject == null) return;
            if (__instance.GetComponent<EntityPreview>() != null) return;

            var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
            if (identity.NetId == 0)
                identity.RegisterIdentity();
            if (__instance.GetComponent<KBatchedAnimController>() != null)
                __instance.gameObject.AddOrGet<AnimStateSyncer>().EnsureRegistered();
            __instance.gameObject.AddOrGet<PlantSyncer>();
        }
    }

    [HarmonyPatch(typeof(Geyser), "OnSpawn")]
    public static class Geyser_OnSpawn_OxySync_Patch
    {
        public static void Postfix(Geyser __instance)
        {
            using var _ = Profiler.Scope();
            if (__instance == null || __instance.gameObject == null) return;

            var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
            if (identity.NetId == 0)
                identity.RegisterIdentity();
            if (__instance.GetComponent<KBatchedAnimController>() != null)
                __instance.gameObject.AddOrGet<AnimStateSyncer>().EnsureRegistered();
        }
    }

    [HarmonyPatch(typeof(Telepad), nameof(Telepad.OnSpawn))]
    public static class TelepadSyncPatch
    {
        public static void Postfix(Telepad __instance)
        {
            using var _ = Profiler.Scope();
            __instance.gameObject.AddOrGet<PrintingPodSyncer>();
        }
    }
}
