using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Patches.World.SideScreen;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
    [HarmonyPatch(typeof(Toggleable), nameof(Toggleable.Toggle))]
    public static class QueueToggleable
    {
        static void Postfix(Toggleable __instance, int targetIdx)
        {
            using var _ = Profiler.Scope();

            if (!MultiplayerSession.InActiveSession) return;

            bool expectedQueue = __instance.IsToggleQueued(targetIdx);
            SideScreenSyncHelper.SyncQueueToggleable(__instance.gameObject, expectedQueue, targetIdx);
        }
    }

    [HarmonyPatch(typeof(Toggleable), "OnCompleteWork")]
    public static class ToggleableCompleteWorkPatch
    {
        static void Prefix(Toggleable __instance, out (IToggleHandler Handler, int TargetIdx) __state, WorkerBase worker)
        {
            using var _ = Profiler.Scope();

            // Get the toggle handler and target index for the completed work (multi-handler buildings: ObjectDispenser, Gantry).
            int targetForWorker = __instance.GetTargetForWorker(worker);
            var handler = targetForWorker >= 0 && targetForWorker < __instance.targets.Count
                ? __instance.targets[targetForWorker].Key
                : null;
            __state = (handler, targetForWorker);
        }

        static void Postfix(Toggleable __instance, (IToggleHandler Handler, int TargetIdx) __state)
        {
            using var _ = Profiler.Scope();

            if (!MultiplayerSession.InActiveSession) return;

            if (__state.Handler != null)
            {
                bool isOn = __state.Handler.IsHandlerOn();
                DebugConsole.Log($"[ToggleablePatch] Toggleable for {__instance.gameObject.name} (idx={__state.TargetIdx}) Changed");
                SideScreenSyncHelper.SyncToggleableState(__instance.gameObject, isOn, __state.TargetIdx);
            }
        }
    }
}
