using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ONI_Together.DebugTools;
using Shared.OxySync;

namespace ONI_Together.Patches.OxySync
{
    [HarmonyPatch(typeof(StateMachine.Instance), nameof(StateMachine.Instance.GoTo), typeof(string))]
    public static class StateMachineGoToFreeze_Patch
    {
        public static bool Prepare()
        {
            FrozenStateMachineTracker.OnFrozenType = StateMachineGoToBaseStateFreeze_Patch.EnsurePatched;
            return true;
        }

        public static bool Prefix(StateMachine.Instance __instance, string state_name)
        {
            if (!FrozenStateMachineTracker.IsFrozen(__instance))
                return true;

            if (StateMachineGoToBaseStateFreeze_Patch.IsAllowedFrozenTransition(__instance, state_name))
                return true;

            return false;
        }
    }

    // NOTE: Do NOT Harmony-patch closed generic StateMachine`4+GenericInstance<...>.GoTo(BaseState).
    // On .NET 10 CoreCLR (Moono), all reference-type GenericInstance instantiations share a single
    // __Canon native body; detouring one closed instantiation redirects every other StateMachine
    // (e.g. Diggable.Instance) into that strongly-typed wrapper and throws InvalidCastException.
    // All critical synced buildings (BottleEmptier, Reactor, Electrolyzer/ElementConverter, etc.)
    // already block client sim/storage mutations explicitly in ClientSimGuardPatches.
    public static class StateMachineGoToBaseStateFreeze_Patch
    {
        public static void EnsurePatched(Type smiType)
        {
            // Intentionally a no-op to preserve CoreCLR (.NET 10 / Moono) __Canon generic-sharing safety.
        }

        internal static bool IsAllowedFrozenTransition(StateMachine.Instance instance, string targetStateName)
        {
            if (instance is Reactor.StatesInstance)
            {
                if (!string.IsNullOrEmpty(targetStateName) && targetStateName.EndsWith("meltdown.loop", StringComparison.Ordinal))
                    return true;

                string currentName = instance.GetCurrentState()?.name;
                if (!string.IsNullOrEmpty(currentName) && currentName.EndsWith("meltdown.pre", StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }
}
