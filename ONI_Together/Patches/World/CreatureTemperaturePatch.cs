using HarmonyLib;
using ONI_Together.Networking;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World
{
    [HarmonyPatch(typeof(CreatureSimTemperatureTransfer), nameof(CreatureSimTemperatureTransfer.Update))]
    internal static class CreatureTemperaturePatch
    {
        public static unsafe bool Prefix(CreatureSimTemperatureTransfer __instance)
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsClient) return false;
            
            var simData = Game.Instance?.simData;
            if (simData == null || simData.elementChunks == null) return false;
            if (__instance.average_kilowatts_exchanged == null) return false;

            __instance.unsafeUpdateAverageKiloWattsExchanged(Time.deltaTime);
            return false;
        }
    }
}
