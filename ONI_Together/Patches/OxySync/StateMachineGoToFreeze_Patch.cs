using HarmonyLib;
using Shared.OxySync;

namespace ONI_Together.Patches.OxySync
{
    [HarmonyPatch(typeof(StateMachine.Instance), nameof(StateMachine.Instance.GoTo), typeof(string))]
    public static class StateMachineGoToFreeze_Patch
    {
        public static bool Prefix(StateMachine.Instance __instance, string state_name)
        {
            return !FrozenStateMachineTracker.IsFrozen(__instance);
        }
    }

    // U60: almost all vanilla transitions (522 callers vs 2 for string overload) call GoTo(StateMachine.BaseState).
    [HarmonyPatch(typeof(StateMachine.Instance), nameof(StateMachine.Instance.GoTo), typeof(StateMachine.BaseState))]
    public static class StateMachineGoToBaseStateFreeze_Patch
    {
        public static bool Prefix(StateMachine.Instance __instance, StateMachine.BaseState base_state)
        {
            return !FrozenStateMachineTracker.IsFrozen(__instance);
        }
    }
}
