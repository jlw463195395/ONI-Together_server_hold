using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Synchronization;

namespace ONI_Together.Patches.World
{
    /// <summary>
    /// Slice 3c hooks of <see cref="LogicTickBundleSync"/> (protocol 39). With bundle mode off, or no session, each one is
    /// a couple of flag checks. They coexist with WorldTimelineSimPatches (per-world pause) and SimEdgeSyncPatches.
    /// </summary>
    internal static class LogicTickBundlePatches
    {
        /// <summary>
        /// Runs first, so even when WorldTimelineSimPatches' prefix replaces the original (paused worlds) the tick is counted
        /// and scanned (host) or held (frozen client). The finalizer clears the client's hold and records the host's edges.
        /// </summary>
        [HarmonyPatch(typeof(LogicCircuitManager), "PropagateSignals")]
        internal static class LogicCircuitManager_PropagateSignals_BundlePatch
        {
            [HarmonyPriority(Priority.First)]
            private static void Prefix(bool force_send_events) => LogicTickBundleSync.BeforePropagate(force_send_events);

            private static void Finalizer() => LogicTickBundleSync.AfterPropagate();
        }

        /// <summary>Game.Update calls it once per frame (not while loading): every logic tick of the frame is done.</summary>
        [HarmonyPatch(typeof(LogicCircuitManager), nameof(LogicCircuitManager.RenderEveryTick))]
        internal static class LogicCircuitManager_RenderEveryTick_BundlePatch
        {
            private static void Postfix() => LogicTickBundleSync.AfterLogicFrame();
        }

        /// <summary>A frozen client's own clock tick leaves the networks alone (also inside WorldTimeline's filtered loop).</summary>
        [HarmonyPatch(typeof(LogicCircuitNetwork), nameof(LogicCircuitNetwork.UpdateLogicValue))]
        internal static class LogicCircuitNetwork_UpdateLogicValue_BundlePatch
        {
            private static bool Prefix() => !LogicTickBundleSync.NativeSkip || LogicTickBundleSync.Replaying;
        }

        [HarmonyPatch(typeof(LogicCircuitNetwork), nameof(LogicCircuitNetwork.SendLogicEvents))]
        internal static class LogicCircuitNetwork_SendLogicEvents_BundlePatch
        {
            private static bool Prefix() => !LogicTickBundleSync.NativeSkip || LogicTickBundleSync.Replaying;
        }

        /// <summary>Every port sender (sensors, switches, counters, memory, ribbons, demultiplexer outputs) writes here.</summary>
        [HarmonyPatch(typeof(LogicEventSender), nameof(LogicEventSender.SetValue))]
        internal static class LogicEventSender_SetValue_BundlePatch
        {
            private static bool Prefix(LogicEventSender __instance, ref int value) => LogicTickBundleSync.AllowSetValue(__instance, ref value);
        }

        /// <summary>UpdateState and the buffer/filter OnDelay end in RefreshAnimation after they wrote the gate's outputs.</summary>
        [HarmonyPatch(typeof(LogicGate), "RefreshAnimation")]
        internal static class LogicGate_RefreshAnimation_BundlePatch
        {
            private static void Prefix(LogicGate __instance) => LogicTickBundleSync.RestoreGate(__instance);
        }

        /// <summary>The door patches go through AccessTools at Db.Initialize, like DoorPatches.cs (no typeof(Door) attribute).</summary>
        [HarmonyPatch(typeof(Db), nameof(Db.Initialize))]
        internal static class Db_Initialize_LogicTickBundlePatch
        {
            private static void Postfix() => Door_LogicTickBundle_Patches.ExecutePatch();
        }

        /// <summary>
        /// Door.Sim200ms (host): a pending logic latch that changed the control state becomes a DoorLogicState event.
        /// Door.OnLogicValueChanged (frozen client): ignored, the door follows the host's door events. A separate class from
        /// Door_Sim200ms_Patch (client melt check) and the 3a Door.SetWorldState hook.
        /// </summary>
        internal static class Door_LogicTickBundle_Patches
        {
            private static bool _patched;

            public static void ExecutePatch()
            {
                if (_patched) return;
                _patched = true;
                var sim = AccessTools.Method("Door, Assembly-CSharp:Sim200ms");
                var onLogic = AccessTools.Method("Door, Assembly-CSharp:OnLogicValueChanged");
                var simPrefix = AccessTools.Method(typeof(Door_LogicTickBundle_Patches), nameof(Sim200msPrefix));
                var simPostfix = AccessTools.Method(typeof(Door_LogicTickBundle_Patches), nameof(Sim200msPostfix));
                var logicPrefix = AccessTools.Method(typeof(Door_LogicTickBundle_Patches), nameof(OnLogicValueChangedPrefix));
                if (sim != null)
                    MultiplayerMod.Harmony.Patch(sim, new HarmonyMethod(simPrefix), new HarmonyMethod(simPostfix));
                else
                    DebugConsole.LogWarning("[LogicTickBundle] Door.Sim200ms not found: door logic latches are not sent");
                if (onLogic != null)
                    MultiplayerMod.Harmony.Patch(onLogic, new HarmonyMethod(logicPrefix));
                else
                    DebugConsole.LogWarning("[LogicTickBundle] Door.OnLogicValueChanged not found: client doors keep their own latch");
            }

            public static void Sim200msPrefix(Door __instance, out int __state) => __state = LogicTickBundleSync.DoorLatchBefore(__instance);

            public static void Sim200msPostfix(Door __instance, int __state) => LogicTickBundleSync.DoorLatchAfter(__instance, __state);

            public static bool OnLogicValueChangedPrefix(object data) => LogicTickBundleSync.AllowDoorLatch(data);
        }
    }
}
