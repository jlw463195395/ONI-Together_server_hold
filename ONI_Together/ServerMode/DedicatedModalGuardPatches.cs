#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Thread-static ref-counted authorization guard for legitimate dedicated-server pauses
    /// (<see cref="MultiplayerPauseHold"/>, <see cref="ONI_Together.SharedUniverse.WorldTimelineService"/>,
    /// <see cref="ONI_Together.Networking.OxySync.Components.GameSpeedSyncer"/>, and OP <c>/pause</c>).
    /// Any other call to <see cref="SpeedControlScreen.Pause"/> on a dedicated server (achievements, story events,
    /// tutorial popups, etc.) is blocked by <see cref="DedicatedModalGuardPatches"/>.
    /// </summary>
    public static class DedicatedPauseGuard
    {
        [ThreadStatic]
        private static int _depth;

        public static bool IsAuthorized => _depth > 0;

        public static Scope AuthorizedScope() => new Scope(active: true);

        public struct Scope : IDisposable
        {
            private bool _active;

            internal Scope(bool active)
            {
                _active = active;
                if (active)
                    _depth++;
            }

            public void Dispose()
            {
                if (_active)
                {
                    _active = false;
                    if (_depth > 0)
                        _depth--;
                }
            }
        }
    }

    /// <summary>
    /// P0-2: Prevents unattended modal dialogs, achievement notifications, story events, or videos from
    /// auto-pausing or blocking a dedicated server.
    /// </summary>
    internal static class DedicatedModalGuardPatches
    {
        private static bool _installed;
        private static long _blockedPauseCount;
        private static double _lastBlockedLogTime = -1000.0;
        private static long _dismissedModalCount;

        public static long BlockedPauseCount => _blockedPauseCount;
        public static long DismissedModalCount => _dismissedModalCount;

        public static void Install(Harmony? harmony)
        {
            if (_installed || harmony == null)
                return;
            _installed = true;

            try
            {
                var pauseMethod = AccessTools.Method(typeof(SpeedControlScreen), nameof(SpeedControlScreen.Pause), new[] { typeof(bool), typeof(bool) });
                if (pauseMethod != null)
                {
                    var prefix = new HarmonyMethod(typeof(DedicatedModalGuardPatches), nameof(SpeedControlScreen_Pause_Prefix))
                    {
                        priority = Priority.First,
                    };
                    harmony.Patch(pauseMethod, prefix: prefix);
                }
                else
                {
                    DebugConsole.LogWarning("[DedicatedModalGuard] SpeedControlScreen.Pause(bool, bool) not found.");
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedModalGuard] Failed to patch SpeedControlScreen.Pause: {ex.Message}");
            }

            // Prevent KModalScreen.OnShow from pausing or (critically!) stealing an Unpause on close when
            // SpeedControlScreen.Pause was blocked while shown was still set to true.
            try
            {
                var modalOnShow = AccessTools.DeclaredMethod(typeof(KModalScreen), nameof(KModalScreen.OnShow), new[] { typeof(bool) });
                if (modalOnShow != null)
                {
                    var prefix = new HarmonyMethod(typeof(DedicatedModalGuardPatches), nameof(KModalScreen_OnShow_Prefix))
                    {
                        priority = Priority.First,
                    };
                    harmony.Patch(modalOnShow, prefix: prefix);
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedModalGuard] Failed to patch KModalScreen.OnShow: {ex.Message}");
            }

            // Null-safe modal auto-dismiss hooks for unattended dedicated server operation.
            TryPatchModalPostfix(harmony, "InfoDialogScreen", "OnShow", new[] { typeof(bool) }, nameof(Modal_OnShow_Postfix));
            TryPatchModalPostfix(harmony, "ConfirmDialogScreen", "PopupConfirmDialog", null, nameof(ConfirmDialog_Popup_Postfix));
            TryPatchModalPostfix(harmony, "EventInfoScreen", "ShowPopup", null, nameof(EventInfoScreen_ShowPopup_Postfix));
            TryPatchModalPostfix(harmony, "RetiredColonyInfoScreen", "OnShow", new[] { typeof(bool) }, nameof(SingletonModal_OnShow_Postfix));
            TryPatchModalPostfix(harmony, "VideoScreen", "OnShow", new[] { typeof(bool) }, nameof(VideoScreen_OnShow_Postfix));
            TryPatchModalPostfix(harmony, "VideoOverlay", "SetText", new[] { typeof(List<string>) }, nameof(VideoOverlay_SetText_Postfix));
        }

        private static void KModalScreen_OnShow_Prefix(KModalScreen __instance, bool show)
        {
            if (__instance == null || !ShouldGuardModals())
                return;

            // Disarm KModalScreen's automatic Pause/Unpause pair before base KModalScreen.OnShow runs
            // so closing a modal can NEVER call SpeedControlScreen.Unpause() and steal an authorized pause.
            __instance.pause = false;
            if (!show)
                __instance.shown = false;
        }

        private static bool ShouldGuardModals()
        {
            return MultiplayerSession.IsDedicatedServer
                || (DedicatedServerConfig.IsDedicatedProcess && DedicatedServerConfig.Current.EnableHeadlessPatches);
        }

        private static bool SpeedControlScreen_Pause_Prefix(bool playSound, bool isCrashed)
        {
            if (!MultiplayerSession.IsDedicatedServer || isCrashed || DedicatedPauseGuard.IsAuthorized)
                return true;

            long count = ++_blockedPauseCount;
            double now = MonotonicClock.Seconds;
            if (count <= 10 || now - _lastBlockedLogTime >= 30.0)
            {
                _lastBlockedLogTime = now;
                string caller = CaptureCallerSummary();
                DebugConsole.LogWarning($"[DedicatedModalGuard] Blocked unauthorized SpeedControlScreen.Pause (#{count}, playSound={playSound}) from {caller}");
            }
            return false;
        }

        private static string CaptureCallerSummary()
        {
            try
            {
                var st = new StackTrace(skipFrames: 2, fNeedFileInfo: false);
                int maxFrames = Math.Min(st.FrameCount, 6);
                var parts = new List<string>(maxFrames);
                for (int i = 0; i < maxFrames; i++)
                {
                    var m = st.GetFrame(i)?.GetMethod();
                    if (m == null)
                        continue;
                    string typeName = m.DeclaringType?.Name ?? "?";
                    if (typeName.Contains("DedicatedModalGuard") || typeName.Contains("DMD<"))
                        continue;
                    parts.Add($"{typeName}.{m.Name}");
                    if (parts.Count >= 3)
                        break;
                }
                return parts.Count > 0 ? string.Join(" <- ", parts) : "unknown";
            }
            catch
            {
                return "unknown";
            }
        }

        private static void TryPatchModalPostfix(Harmony harmony, string typeName, string methodName, Type[]? paramTypes, string postfixName)
        {
            try
            {
                Type? targetType = AccessTools.TypeByName(typeName);
                if (targetType == null)
                    return;

                MethodInfo? targetMethod = paramTypes != null
                    ? AccessTools.Method(targetType, methodName, paramTypes)
                    : AccessTools.Method(targetType, methodName);
                if (targetMethod == null || targetMethod.DeclaringType != targetType)
                    return;

                var postfix = new HarmonyMethod(typeof(DedicatedModalGuardPatches), postfixName);
                harmony.Patch(targetMethod, postfix: postfix);
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedModalGuard] Optional patch {typeName}.{methodName} skipped: {ex.Message}");
            }
        }

        private static void Modal_OnShow_Postfix(KScreen __instance, bool show)
        {
            if (!show || __instance == null || !ShouldGuardModals())
                return;
            ScheduleSafeDismiss(__instance, __instance.GetType().Name);
        }

        private static void ConfirmDialog_Popup_Postfix(KScreen __instance)
        {
            if (__instance == null || !ShouldGuardModals())
                return;
            ScheduleSafeDismiss(__instance, "ConfirmDialogScreen");
        }

        private static void EventInfoScreen_ShowPopup_Postfix(KScreen __result)
        {
            if (__result == null || !ShouldGuardModals())
                return;
            ScheduleSafeDismiss(__result, "EventInfoScreen");
        }

        private static void SingletonModal_OnShow_Postfix(KScreen __instance, bool show)
        {
            if (!show || __instance == null || !ShouldGuardModals())
                return;
            ScheduleSafeDismiss(__instance, __instance.GetType().Name, hideInsteadOfDeactivate: true);
        }

        private static void VideoScreen_OnShow_Postfix(KScreen __instance, bool show)
        {
            if (!show || __instance == null || !ShouldGuardModals())
                return;
            ScheduleSafeDismiss(__instance, "VideoScreen", stopVideo: true, hideInsteadOfDeactivate: true);
        }

        private static void VideoOverlay_SetText_Postfix(Component __instance)
        {
            if (__instance == null || !ShouldGuardModals())
                return;
            ScheduleHideComponent(__instance, "VideoOverlay");
        }

        private static void ScheduleSafeDismiss(KScreen screen, string label, bool stopVideo = false, bool hideInsteadOfDeactivate = false)
        {
            System.Action dismiss = () =>
            {
                try
                {
                    if (screen == null || screen.gameObject == null)
                        return;
                    if (screen is KModalScreen modal)
                    {
                        modal.pause = false;
                        modal.shown = false;
                    }
                    if (stopVideo && screen is VideoScreen vs)
                    {
                        try { vs.Stop(); }
                        catch { }
                    }
                    if (screen.IsActive() || screen.gameObject.activeInHierarchy)
                    {
                        if (hideInsteadOfDeactivate)
                            screen.Show(false);
                        else
                            screen.Deactivate();
                        long n = ++_dismissedModalCount;
                        if (n <= 20 || n % 25 == 0)
                            DebugConsole.Log($"[DedicatedModalGuard] Auto-dismissed unattended modal '{label}' (#{n}).");
                    }
                }
                catch (Exception ex)
                {
                    DebugConsole.LogWarning($"[DedicatedModalGuard] Safe dismiss of '{label}' failed: {ex.Message}");
                }
            };

            if (MainThreadExecutor.dispatcher != null)
                MainThreadExecutor.dispatcher.QueueEvent(dismiss);
            else
                dismiss();
        }

        private static void ScheduleHideComponent(Component comp, string label)
        {
            System.Action hide = () =>
            {
                try
                {
                    if (comp == null || comp.gameObject == null)
                        return;
                    if (comp.gameObject.activeSelf)
                    {
                        comp.gameObject.SetActive(false);
                        long n = ++_dismissedModalCount;
                        if (n <= 20 || n % 25 == 0)
                            DebugConsole.Log($"[DedicatedModalGuard] Auto-hid unattended overlay '{label}' (#{n}).");
                    }
                }
                catch (Exception ex)
                {
                    DebugConsole.LogWarning($"[DedicatedModalGuard] Safe hide of '{label}' failed: {ex.Message}");
                }
            };

            if (MainThreadExecutor.dispatcher != null)
                MainThreadExecutor.dispatcher.QueueEvent(hide);
            else
                hide();
        }
    }
}
