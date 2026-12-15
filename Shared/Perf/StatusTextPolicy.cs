using System.Collections.Generic;

namespace Shared.Perf
{
    /// <summary>
    /// Status items the host always formats, although the client resolves their item and data object: their text reads
    /// state the client does not simulate (ClientSimGuardPatches and PlantLifecyclePatches block it on clients), so a
    /// line the client formats itself comes out empty or stale. Host text, when an entry carries it, wins on the client.
    /// </summary>
    public static class StatusTextPolicy
    {
        public static readonly string[] HostFormattedIds =
        {
            // {Reasons} = WiltCondition.WiltCausesString(): the wilt conditions and the cause state machines
            // (TemperatureVulnerable, PressureVulnerable, DrowningMonitor ...) are host-only, so a client printed only
            // "stopped growing due to". WiltingNonGrowingDomestic reuses the id "WiltingNonGrowing".
            "Wilting",
            "WiltingDomestic",
            "WiltingNonGrowing",
            // AirConditioner.lastGasTemp / lastEnvTemp are set in AirConditioner.UpdateState (host-only).
            "CoolingStalledColdGas",
            "CoolingStalledColdLiquid",
            "CoolingStalledHotEnv",
            "CoolingStalledHotLiquid",
            // SteamTurbine: the client only estimates the output; BlockedInputs is counted in SteamTurbine.Pump (host-only).
            "SteamTurbineWattage",
            "TURBINE_ACTIVE_WATTAGE",
            "TURBINE_PARTIALLY_BLOCKED_INPUT",
            // HighEnergyParticleSpawner.PredictedPerCycleConsumptionRate is updated in LauncherUpdate (host-only).
            "CollectingHEP",
            // HighEnergyParticle.payload drains while the particle moves (host-only).
            "HighEnergyParticleCount",
        };

        /// <summary>The host's starting text policy: these ids carry formatted text from the first snapshot.</summary>
        public static HashSet<string> NewTextRequiredSet()
        {
            var set = new HashSet<string>(System.StringComparer.Ordinal);
            foreach (var id in HostFormattedIds)
                set.Add(id);
            return set;
        }

        /// <summary>
        /// Client: show the item "live" (ONI formats it from the client's own state) only when the item and its data
        /// object resolve and the host sent no text for it. Host text means the host knows the client cannot format it.
        /// </summary>
        public static bool ShowLive(bool itemResolved, StatusDataKind kind, bool dataResolved, bool hasHostText)
            => !hasHostText && itemResolved && kind != StatusDataKind.Opaque && dataResolved;
    }
}
