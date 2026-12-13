#nullable enable
using System;
using HarmonyLib;
using ONI_Together.DebugTools;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// P1-2: Prevents headless Steam UGC reconciliation (<c>KMod.Manager.Sanitize</c> -> <c>Unsubscribe</c>)
    /// from uninstalling/deleting loaded mods in <c>mods/Steam</c> (e.g. <c>DGSM_Scripts.dll</c>) or
    /// corrupting <c>mods.json</c> when running with <c>--dedicated-server</c> without a live Steam client.
    /// </summary>
    internal static class DedicatedModGuardPatches
    {
        private static bool _installed;
        private static long _blockedUnsubscribeCount;

        public static long BlockedUnsubscribeCount => _blockedUnsubscribeCount;

        public static void Install(Harmony? harmony)
        {
            if (_installed || harmony == null)
                return;
            _installed = true;

            try
            {
                var unsubscribe = AccessTools.Method(
                    typeof(KMod.Manager),
                    nameof(KMod.Manager.Unsubscribe),
                    new[] { typeof(KMod.Label), typeof(object) });
                if (unsubscribe != null)
                {
                    var prefix = new HarmonyMethod(typeof(DedicatedModGuardPatches), nameof(KMod_Manager_Unsubscribe_Prefix))
                    {
                        priority = Priority.First,
                    };
                    harmony.Patch(unsubscribe, prefix: prefix);
                }
                else
                {
                    DebugConsole.LogWarning("[DedicatedModGuard] KMod.Manager.Unsubscribe(Label, object) not found.");
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedModGuard] Failed to patch KMod.Manager.Unsubscribe: {ex.Message}");
            }
        }

        private static bool IsDedicatedModeEarlySafe()
        {
            if (DedicatedServerConfig.HasDedicatedLaunchFlag)
                return true;
            try
            {
                return DedicatedServerConfig.IsDedicatedProcess;
            }
            catch
            {
                return false;
            }
        }

        private static bool KMod_Manager_Unsubscribe_Prefix(KMod.Label label)
        {
            if (!IsDedicatedModeEarlySafe())
                return true;

            long count = ++_blockedUnsubscribeCount;
            DebugConsole.Log($"[DedicatedModGuard] Blocked KMod.Manager.Unsubscribe (#{count}) for '{label}' in dedicated server mode.");
            return false;
        }
    }
}
