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

    // U60: StateMachine.Instance.GoTo(StateMachine.BaseState) is abstract (RVA=0) with parameter name 'state',
    // while concrete implementations live on closed StateMachine`4+GenericInstance subclasses.
    // Lazily patch each frozen SMI's concrete non-abstract GoTo(StateMachine.BaseState) method once.
    public static class StateMachineGoToBaseStateFreeze_Patch
    {
        private static readonly HashSet<Type> _patchedTypes = new HashSet<Type>();
        private static readonly HashSet<MethodBase> _patchedMethods = new HashSet<MethodBase>();
        private static readonly HashSet<Type> _patchedCoreClrGenericDefs = new HashSet<Type>();
        private static readonly bool _isCoreClr = Type.GetType("Mono.Runtime") == null;
        private static readonly MethodInfo _prefixMethod =
            typeof(StateMachineGoToBaseStateFreeze_Patch).GetMethod(
                nameof(PrefixGoToBaseState),
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

        public static void EnsurePatched(Type smiType)
        {
            if (smiType == null || smiType.IsAbstract || smiType.ContainsGenericParameters)
                return;
            if (!_patchedTypes.Add(smiType))
                return;

            var method = smiType.GetMethod(
                nameof(StateMachine.Instance.GoTo),
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                null,
                new[] { typeof(StateMachine.BaseState) },
                null);

            if (method == null || method.IsAbstract || method.ContainsGenericParameters)
                return;
            if (method.DeclaringType != null)
            {
                if (method.DeclaringType.ContainsGenericParameters)
                    return;
                // Harmony requires the method reflected from its DeclaringType (e.g. GenericInstance<...>),
                // not the derived StatesInstance subclass.
                if (method.ReflectedType != method.DeclaringType)
                {
                    method = method.DeclaringType.GetMethod(
                        nameof(StateMachine.Instance.GoTo),
                        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly,
                        null,
                        new[] { typeof(StateMachine.BaseState) },
                        null) ?? method;
                }
                // On CoreCLR (.NET 10 / Moono), all reference-type instantiations of StateMachine`4+GenericInstance
                // share one __Canon native body; patch the generic definition once to avoid duplicate detours.
                if (_isCoreClr && method.DeclaringType.IsGenericType
                    && !_patchedCoreClrGenericDefs.Add(method.DeclaringType.GetGenericTypeDefinition()))
                    return;
            }
            if (!_patchedMethods.Add(method))
                return;

            var harmony = MultiplayerMod.Harmony;
            if (harmony == null || _prefixMethod == null)
                return;

            try
            {
                harmony.Patch(method, prefix: new HarmonyMethod(_prefixMethod));
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[StateMachineGoToFreeze] Failed to lazily patch GoTo(BaseState) on {smiType.FullName}: {ex.Message}");
            }
        }

        public static bool PrefixGoToBaseState(StateMachine.Instance __instance, StateMachine.BaseState __0)
        {
            if (!FrozenStateMachineTracker.IsFrozen(__instance))
                return true;

            if (IsAllowedFrozenTransition(__instance, __0?.name))
                return true;

            return false;
        }

        internal static bool IsAllowedFrozenTransition(StateMachine.Instance instance, string targetStateName)
        {
            if (instance is Reactor.StatesInstance)
            {
                // NuclearReactorSyncer transitions to meltdown.pre and relies on vanilla's
                // OnAnimQueueComplete self-transition meltdown.pre -> meltdown.loop.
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
