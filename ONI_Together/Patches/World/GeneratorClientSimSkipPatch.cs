using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using static EnergyGenerator;
using static STRINGS.BUILDINGS.PREFABS;

namespace ONI_Together.Patches.World
{
    internal static class GeneratorClientSimSkipPatch
    {
        private static bool SkipOnClient()
        {
            using var _ = Profiler.Scope();
            return MultiplayerSession.IsClientOrLoadingMultiplayer;
        }

        [HarmonyPatch(typeof(EnergyGenerator), nameof(EnergyGenerator.EnergySim200ms), typeof(float))]
        public static class EnergyGenerator_EnergySim200ms_Patch
        {
            public static bool Prefix(EnergyGenerator __instance, float dt)
            {
                if (!SkipOnClient()) return true;

                // Client: run only essential visual/flag updates.
                // Skip fuel consumption, power generation, and waste emission
                // (those are synced from host via EnergyGeneratorSyncer).

                __instance.CheckConnectionStatus();

                // GeneratorFuelSyncer owns the client meter. Reading the unsimulated
                // local storage here overwrote the authoritative host value with zero.

                ushort circuitID = __instance.CircuitID;
                __instance.operational.SetFlag(Generator.wireConnectedFlag, circuitID != ushort.MaxValue);

                return false;
            }
        }

        [HarmonyPatch(typeof(Generator), nameof(Generator.ConsumeEnergy), typeof(float))]
        public static class Generator_ConsumeEnergy_Patch
        {
            public static bool Prefix(Generator __instance, float joules)
            {
                return !SkipOnClient();
            }
        }

        // CircuitManager.PowerFromGenerator / ChargeBatteriesFromGenerator call ApplyDeltaJoules (not ConsumeEnergy).
        [HarmonyPatch(typeof(Generator), nameof(Generator.ApplyDeltaJoules), typeof(float), typeof(bool))]
        public static class Generator_ApplyDeltaJoules_Patch
        {
            public static bool Prefix() => !SkipOnClient();
        }

        [HarmonyPatch(typeof(Generator), nameof(Generator.GenerateJoules), typeof(float), typeof(bool))]
        public static class Generator_GenerateJoules_Patch
        {
            public static bool Prefix() => !SkipOnClient();
        }

        // SolarPanel.EnergySim200ms mutates no world cells or storage, and Generator.GenerateJoules is
        // already blocked above. Letting SolarPanel.EnergySim200ms run keeps its meter and wattage
        // status item live on clients.

        [HarmonyPatch(typeof(ManualGenerator), nameof(ManualGenerator.EnergySim200ms), typeof(float))]
        public static class ManualGenerator_EnergySim200ms_Patch
        {
            public static bool Prefix(ManualGenerator __instance)
            {
                if (!SkipOnClient()) return true;
                if (__instance != null)
                {
                    var gen = __instance.GetComponent<Generator>();
                    if (gen != null)
                    {
                        gen.CheckConnectionStatus();
                        if (gen.operational != null)
                            gen.operational.SetFlag(Generator.wireConnectedFlag, gen.CircuitID != ushort.MaxValue);
                    }
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(PowerTransformer), nameof(PowerTransformer.EnergySim200ms), typeof(float))]
        public static class PowerTransformer_EnergySim200ms_Patch
        {
            public static bool Prefix(PowerTransformer __instance)
            {
                if (!SkipOnClient()) return true;
                if (__instance != null)
                {
                    __instance.CheckConnectionStatus();
                    __instance.operational.SetFlag(Generator.wireConnectedFlag, __instance.CircuitID != ushort.MaxValue);
                }
                return false;
            }
        }

        [HarmonyPatch(typeof(PowerTransformer), nameof(PowerTransformer.ApplyDeltaJoules), typeof(float), typeof(bool))]
        public static class PowerTransformer_ApplyDeltaJoules_Patch
        {
            public static bool Prefix() => !SkipOnClient();
        }

        // CircuitManager.ChargeBatteries loops while (ChargeBatteriesFromGenerator(...)) until
        // generator.JoulesAvailable drains or batteries fill. Because Battery.AddEnergy and
        // Generator.ApplyDeltaJoules are skipped on clients, letting ChargeBatteries run causes
        // a 100% CPU infinite loop on the first unpaused Sim200msLast frame on clients.
        [HarmonyPatch(typeof(CircuitManager), "ChargeBatteries")]
        public static class CircuitManager_ChargeBatteries_Patch
        {
            public static bool Prefix(ref float joules_used)
            {
                if (!SkipOnClient()) return true;
                joules_used = 0f;
                return false;
            }
        }

        [HarmonyPatch(typeof(CircuitManager), "ChargeBatteriesFromGenerator")]
        public static class CircuitManager_ChargeBatteriesFromGenerator_Patch
        {
            public static bool Prefix(ref float joules_used, ref bool __result)
            {
                if (!SkipOnClient()) return true;
                joules_used = 0f;
                __result = false;
                return false;
            }
        }

        // Prevent phantom wire/ribbon overload warnings and spark schedules on clients (host sends BuildingHP & notifications).
        [HarmonyPatch(typeof(ElectricalUtilityNetwork), nameof(ElectricalUtilityNetwork.UpdateOverloadTime))]
        public static class ElectricalUtilityNetwork_UpdateOverloadTime_Patch
        {
            public static bool Prefix() => !SkipOnClient();
        }

        [HarmonyPatch(typeof(LogicCircuitNetwork), nameof(LogicCircuitNetwork.UpdateOverloadTime))]
        public static class LogicCircuitNetwork_UpdateOverloadTime_Patch
        {
            public static bool Prefix() => !SkipOnClient();
        }
    }
}
