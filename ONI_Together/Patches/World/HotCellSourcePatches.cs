using HarmonyLib;
using ONI_Together.Networking.Synchronization;
using Shared.Sync;

namespace ONI_Together.Patches.World
{
    /// <summary>
    /// Slice 3a, host: the event sources of the hot-cell set (<see cref="HotCells"/>; doors through DoorPatches'
    /// Door_SetWorldState_Patch, accepted commands in CommandHost.Finish, phase jumps and Fine-state cells by the cell scan). Every postfix returns at once unless the hot lane is on
    /// and this is the host; promotions are O(cells) and allocation-free.
    /// </summary>
    internal static class HotCellSourcePatches
    {
        /// <summary>
        /// A door changed its sim state (Door.SetWorldState with updateSim, host): its cells and their ring are Critical for 10
        /// steps. Called from DoorPatches' Door_SetWorldState_Patch: Door is only ever patched through AccessTools after
        /// Db.Initialize (static-init ordering of typeof(Door), see DoorPatches.cs).
        /// </summary>
        internal static void OnDoorWorldState(Door door)
        {
            if (!HotCells.Enabled || door == null) return;
            var building = door.GetComponent<Building>();
            var cells = building != null ? building.PlacementCells : null;
            if (cells != null && cells.Length > 0)
                HotCells.PromoteCells(cells, 1, HotClass.Critical, HotCellThresholds.CriticalSteps, HotSource.Door);
        }

        /// <summary>A pump that is pumping (once per game second): its intake square and ring stay Hot until the next one.</summary>
        [HarmonyPatch(typeof(Pump), nameof(Pump.Sim1000ms))]
        internal static class Pump_Sim1000ms_HotPatch
        {
            private static void Postfix(Pump __instance)
            {
                if (!HotCells.Enabled || __instance == null) return;
                var operational = __instance.GetComponent<Operational>();
                if (operational == null || !operational.IsActive) return;
                int cell = Grid.PosToCell(__instance.transform.GetPosition());
                if (!Grid.IsValidCell(cell)) return;
                var consumer = __instance.GetComponent<ElementConsumer>();
                int radius = consumer != null ? System.Math.Max(1, System.Math.Min(3, (int)consumer.consumptionRadius)) : 1;
                // Pump.IsPumpable samples cell + j + width * i for i, j in [0, radius): that square, each with its ring.
                int width = Grid.WidthInCells;
                for (int i = 0; i < radius; i++)
                    for (int j = 0; j < radius; j++)
                    {
                        int c = cell + j + width * i;
                        if (Grid.IsValidCell(c))
                            HotCells.Promote(c, 1, HotClass.Hot, HotCellThresholds.RenewedSteps, HotSource.Pump);
                    }
            }
        }

        /// <summary>A gas or liquid vent that is emitting (checked every 0.2 s): its output cell and ring are Hot.</summary>
        [HarmonyPatch(typeof(Exhaust), nameof(Exhaust.Sim200ms))]
        internal static class Exhaust_Sim200ms_HotPatch
        {
            private static void Postfix(Exhaust __instance)
            {
                if (!HotCells.Enabled || __instance == null || !__instance.IsAnimating()) return;
                int cell = Grid.PosToCell(__instance.transform.GetPosition());
                if (Grid.IsValidCell(cell))
                    HotCells.Promote(cell, 1, HotClass.Hot, HotCellThresholds.RenewedSteps, HotSource.Vent);
            }
        }

        /// <summary>A falling droplet reached the grid on the host: the landing cell and its ring are Hot for 5 steps.</summary>
        [HarmonyPatch(typeof(FallingWater), "AddToSim")]
        internal static class FallingWater_AddToSim_HotPatch
        {
            private static void Postfix(int cell)
            {
                if (!HotCells.Enabled || !Grid.IsValidCell(cell)) return;
                HotCells.Promote(cell, 1, HotClass.Hot, HotCellThresholds.FallingWaterSteps, HotSource.FallingWater);
            }
        }

        /// <summary>Pressure, temperature and element sensors read their own cell every 0.2 s: that cell is Fine.</summary>
        [HarmonyPatch(typeof(LogicPressureSensor), nameof(LogicPressureSensor.Sim200ms))]
        internal static class LogicPressureSensor_Sim200ms_HotPatch
        {
            private static void Postfix(LogicPressureSensor __instance) => SensorCell(__instance);
        }

        [HarmonyPatch(typeof(LogicTemperatureSensor), nameof(LogicTemperatureSensor.Sim200ms))]
        internal static class LogicTemperatureSensor_Sim200ms_HotPatch
        {
            private static void Postfix(LogicTemperatureSensor __instance) => SensorCell(__instance);
        }

        [HarmonyPatch(typeof(LogicElementSensor), nameof(LogicElementSensor.Sim200ms))]
        internal static class LogicElementSensor_Sim200ms_HotPatch
        {
            private static void Postfix(LogicElementSensor __instance) => SensorCell(__instance);
        }

        private static void SensorCell(KMonoBehaviour sensor)
        {
            if (!HotCells.Enabled || sensor == null) return;
            int cell = Grid.PosToCell(sensor);
            if (Grid.IsValidCell(cell))
                HotCells.Promote(cell, 0, HotClass.Fine, HotCellThresholds.RenewedSteps, HotSource.Sensor);
        }
    }
}
