using HarmonyLib;
using ONI_Together.Networking.Synchronization;
using Shared.Sync;

namespace ONI_Together.Patches.World
{
    /// <summary>
    /// Slice 4a (protocol 39): B0 client native mirror (ClientNativeMirror) and the central sim write whitelist
    /// (ClientSimWriteFilter). Every prefix starts with ClientNativeMirror.Enabled / Active, so off (or on the host) it is
    /// one static read and the call runs as before.
    /// <list type="bullet">
    /// <item>SimMessages.NewGameFrame, Priority.Last (after WorldTimelineSimPatches took paused worlds' regions out):
    /// elapsed 0 on a mirror client, regions untouched.</item>
    /// <item>The SimMessages calls that write cells (ModifyCell, which AddRemoveSubstance / ModifyMass / ReplaceElement /
    /// ReplaceAndDisplaceElement all end in, told apart by replace type; Dig; both ConsumeMass; EmitMass; ModifyEnergy;
    /// ModifyDiseaseOnCell; ModifyRadiationOnCell) and building / chunk energy (ModifyBuildingEnergy,
    /// ModifyElementChunkEnergy): Priority.First, ask the filter.</item>
    /// <item>Structural scopes: SimCellOccupier.OnSpawn / DestroySelf (tiles); the Door sim state is opened in
    /// DoorPatches.Door_SetWorldState_Patch (Door may not be patched by attribute).</item>
    /// <item>BackwallManager.UpdateFromSim postfix (inside Game.StepTheSim): the dropped calls' completion handles, once per
    /// native frame.</item>
    /// </list>
    /// </summary>
    internal static class ClientNativeMirrorPatches
    {
        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.NewGameFrame))]
        internal static class SimMessages_NewGameFrame_NativeMirrorPatch
        {
            [HarmonyPriority(Priority.Last)]
            private static void Prefix(ref float elapsed_seconds)
            {
                if (ClientNativeMirror.Enabled)
                    ClientNativeMirror.OnNewGameFrame(ref elapsed_seconds);
            }
        }

        /// <summary>
        /// Inside Game.StepTheSim, once per native frame, before the frame's own callbacks are processed (the same hook as
        /// SimNativeProbe: patching StepTheSim itself, which returns a pointer, is avoided).
        /// </summary>
        [HarmonyPatch(typeof(BackwallManager), nameof(BackwallManager.UpdateFromSim))]
        internal static class BackwallManager_UpdateFromSim_NativeMirrorPatch
        {
            private static void Postfix()
            {
                if (ClientNativeMirror.Active || ClientSimWriteFilter.Callbacks.Count > 0)
                    ClientSimWriteFilter.OnNativeFrame();
                if (ClientNativeMirror.Active)
                    ThermalSync.OnNativeFrame(); // Slice 4b: the host's radiation into the re-pointed Grid.radiation
            }
        }

        // ---- the write filter ----

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ModifyCell))]
        internal static class SimMessages_ModifyCell_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(int gameCell, ushort elementIdx, float temperature, float mass, SimMessages.ReplaceType replace_type, int callbackIdx) =>
                !ClientNativeMirror.Active
                || ClientSimWriteFilter.Allow(MirrorWriteRules.CellKind((int)replace_type), gameCell, callbackIdx, elementIdx, mass, temperature);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.Dig))]
        internal static class SimMessages_Dig_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(int gameCell, int callbackIdx) =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.Dig, gameCell, callbackIdx);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ConsumeMass), new[] { typeof(int), typeof(SimHashes), typeof(float), typeof(byte), typeof(int) })]
        internal static class SimMessages_ConsumeMassRadius_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(int gameCell, SimHashes element, int callbackIdx) =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.ConsumeMass, gameCell, callbackIdx,
                    SimMessages.GetElementIndex(element), 0f, Grid.IsValidCell(gameCell) ? Grid.Temperature[gameCell] : 0f);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ConsumeMass), new[] { typeof(int), typeof(SimHashes), typeof(float), typeof(byte), typeof(byte), typeof(int) })]
        internal static class SimMessages_ConsumeMassBox_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(int gameCell, SimHashes element, int callbackIdx) =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.ConsumeMass, gameCell, callbackIdx,
                    SimMessages.GetElementIndex(element), 0f, Grid.IsValidCell(gameCell) ? Grid.Temperature[gameCell] : 0f);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.EmitMass))]
        internal static class SimMessages_EmitMass_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(int gameCell, ushort element_idx, float mass, float temperature, int callbackIdx) =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.EmitMass, gameCell, callbackIdx, element_idx, mass, temperature);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ModifyEnergy))]
        internal static class SimMessages_ModifyEnergy_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(int gameCell) =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.Energy, gameCell, -1);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ModifyDiseaseOnCell))]
        internal static class SimMessages_ModifyDiseaseOnCell_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(int gameCell) =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.Disease, gameCell, -1);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ModifyRadiationOnCell))]
        internal static class SimMessages_ModifyRadiationOnCell_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix(int gameCell) =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.Radiation, gameCell, -1);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ModifyBuildingEnergy))]
        internal static class SimMessages_ModifyBuildingEnergy_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix() =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.BuildingEnergy, -1, -1);
        }

        [HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ModifyElementChunkEnergy))]
        internal static class SimMessages_ModifyElementChunkEnergy_MirrorPatch
        {
            [HarmonyPriority(Priority.First)]
            private static bool Prefix() =>
                !ClientNativeMirror.Active || ClientSimWriteFilter.Allow(MirrorWriteKind.ChunkEnergy, -1, -1);
        }

        // ---- structural scopes ----

        [HarmonyPatch(typeof(SimCellOccupier), "OnSpawn")]
        internal static class SimCellOccupier_OnSpawn_MirrorScope
        {
            private static void Prefix(out bool __state)
            {
                __state = ClientNativeMirror.Active;
                if (__state) ClientSimWriteFilter.Push(MirrorWriteScope.Structural);
            }

            private static void Finalizer(bool __state)
            {
                if (__state) ClientSimWriteFilter.Pop(MirrorWriteScope.Structural);
            }
        }

        [HarmonyPatch(typeof(SimCellOccupier), nameof(SimCellOccupier.DestroySelf))]
        internal static class SimCellOccupier_DestroySelf_MirrorScope
        {
            private static void Prefix(out bool __state)
            {
                __state = ClientNativeMirror.Active;
                if (__state) ClientSimWriteFilter.Push(MirrorWriteScope.Structural);
            }

            private static void Finalizer(bool __state)
            {
                if (__state) ClientSimWriteFilter.Pop(MirrorWriteScope.Structural);
            }
        }

        /// <summary>Door.SetWorldState (Door.SetSimState: the dig / displace with OnSimDoorOpened / Closed callbacks), via DoorPatches.</summary>
        internal static void DoorStatePrefix(out bool __state)
        {
            __state = ClientNativeMirror.Active;
            if (__state) ClientSimWriteFilter.Push(MirrorWriteScope.Structural);
        }

        internal static void DoorStateFinalizer(bool __state)
        {
            if (__state) ClientSimWriteFilter.Pop(MirrorWriteScope.Structural);
        }
    }
}
