using System;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools;
using ONI_Together.Networking.Packets.Tools.Attack;
using ONI_Together.Networking.Packets.Tools.Capture;
using Shared.Profiling;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Patches.Critters
{
    /// <summary>
    /// Hooks <see cref="FactionAlignment.SetPlayerTargeted"/> and
    /// <see cref="Capturable.MarkForCapture(bool, PrioritySetting, bool)"/> so attack and capture
    /// orders from side-panel buttons, drag tools, and cancellations sync by entity NetId instead
    /// of relying solely on stale 2D drag rectangles.
    /// </summary>
    internal static class CritterOrderPatches
    {
        [ThreadStatic]
        private static int _suppressDepth;

        [ThreadStatic]
        internal static bool InAttackTool;

        [ThreadStatic]
        internal static bool AttackToolSawUnregistered;

        [ThreadStatic]
        internal static bool InCaptureTool;

        [ThreadStatic]
        internal static bool CaptureToolSawUnregistered;

        private static bool ShouldSuppressOutgoing()
        {
            return _suppressDepth > 0
                || CritterOrderPacket.ProcessingIncoming
                || AttackToolPacket.ProcessingIncoming
                || CaptureToolPacket.ProcessingIncoming
                || GameServerHardSync.IsHardSyncInProgress;
        }

        // --- Suppress internal lifecycle / client-side simulation calls ---

        [HarmonyPatch(typeof(FactionAlignment), "OnSpawn")]
        private static class FactionAlignment_OnSpawn_Patch
        {
            static void Prefix() => _suppressDepth++;
            static Exception Finalizer(Exception __exception)
            {
                _suppressDepth--;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(FactionAlignment), nameof(FactionAlignment.SetPlayerTargetable))]
        private static class FactionAlignment_SetPlayerTargetable_Patch
        {
            static void Prefix(out bool __state)
            {
                // On clients, SwitchAlignment / DeathMonitor locally invoke SetPlayerTargetable(false) ->
                // SetPlayerTargeted(false). Never let client-side simulation clear an active host attack order.
                __state = MultiplayerSession.InActiveSession && MultiplayerSession.IsClient;
                if (__state)
                    _suppressDepth++;
            }

            static Exception Finalizer(Exception __exception, bool __state)
            {
                if (__state)
                    _suppressDepth--;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(Capturable), "OnSpawn")]
        private static class Capturable_OnSpawn_Patch
        {
            static void Prefix() => _suppressDepth++;
            static Exception Finalizer(Exception __exception)
            {
                _suppressDepth--;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(Capturable), "OnTagsChanged")]
        private static class Capturable_OnTagsChanged_Patch
        {
            static void Prefix(out bool __state)
            {
                __state = MultiplayerSession.InActiveSession && MultiplayerSession.IsClient;
                if (__state)
                    _suppressDepth++;
            }

            static Exception Finalizer(Exception __exception, bool __state)
            {
                if (__state)
                    _suppressDepth--;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(Capturable), "OnDeath")]
        private static class Capturable_OnDeath_Patch
        {
            static void Prefix(out bool __state)
            {
                __state = MultiplayerSession.InActiveSession && MultiplayerSession.IsClient;
                if (__state)
                    _suppressDepth++;
            }

            static Exception Finalizer(Exception __exception, bool __state)
            {
                if (__state)
                    _suppressDepth--;
                return __exception;
            }
        }

        // --- Track drag-tool scope so priority rides atomically with the NetId order ---

        [HarmonyPatch(typeof(AttackTool), nameof(AttackTool.MarkForAttack))]
        private static class AttackTool_MarkForAttack_Scope_Patch
        {
            static void Prefix()
            {
                InAttackTool = true;
                AttackToolSawUnregistered = false;
            }

            static Exception Finalizer(Exception __exception)
            {
                InAttackTool = false;
                return __exception;
            }
        }

        [HarmonyPatch(typeof(CaptureTool), nameof(CaptureTool.MarkForCapture))]
        private static class CaptureTool_MarkForCapture_Scope_Patch
        {
            static void Prefix()
            {
                InCaptureTool = true;
                CaptureToolSawUnregistered = false;
            }

            static Exception Finalizer(Exception __exception)
            {
                InCaptureTool = false;
                return __exception;
            }
        }

        // --- Outgoing order sync ---

        [HarmonyPatch(typeof(FactionAlignment), nameof(FactionAlignment.SetPlayerTargeted))]
        private static class FactionAlignment_SetPlayerTargeted_Patch
        {
            static void Prefix(FactionAlignment __instance, out bool __state)
            {
                __state = __instance != null && __instance.IsPlayerTargeted();
            }

            static void Postfix(FactionAlignment __instance, bool state, bool __state)
            {
                using var _ = Profiler.Scope();

                if (!MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
                    return;

                if (ShouldSuppressOutgoing())
                    return;

                bool nowTargeted = __instance.IsPlayerTargeted();
                bool changed = nowTargeted != __state;
                bool toolRefresh = InAttackTool && state && nowTargeted;
                if (!changed && !toolRefresh)
                    return;

                if (!__instance.TryGetComponent<NetworkIdentity>(out var identity) || identity.NetId == 0)
                {
                    if (InAttackTool)
                        AttackToolSawUnregistered = true;
                    return;
                }

                var payload = new CritterOrderPayload
                {
                    NetId = identity.NetId,
                    Kind = CritterOrderKind.Attack,
                    Enabled = nowTargeted,
                };

                if (nowTargeted)
                {
                    if (InAttackTool && ToolMenu.Instance?.PriorityScreen != null)
                    {
                        var prio = ToolMenu.Instance.PriorityScreen.GetLastSelectedPriority();
                        payload.HasPriority = true;
                        payload.PriorityClass = (int)prio.priority_class;
                        payload.PriorityValue = prio.priority_value;
                    }
                    else if (__instance.TryGetComponent<Prioritizable>(out var prioritizable))
                    {
                        var prio = prioritizable.GetMasterPriority();
                        payload.HasPriority = true;
                        payload.PriorityClass = (int)prio.priority_class;
                        payload.PriorityValue = prio.priority_value;
                    }
                }

                PacketSender.SendToAllOtherPeers(new CritterOrderPacket { Payload = payload });
            }
        }

        [HarmonyPatch(typeof(Capturable), nameof(Capturable.MarkForCapture),
            new[] { typeof(bool), typeof(PrioritySetting), typeof(bool) })]
        private static class Capturable_MarkForCapture_Patch
        {
            private struct CaptureState
            {
                public bool Marked;
                public bool HasPriority;
                public PrioritySetting Priority;
            }

            static void Prefix(Capturable __instance, out CaptureState __state)
            {
                __state = default;
                if (__instance == null)
                    return;

                __state.Marked = __instance.IsMarkedForCapture;
                if (__instance.TryGetComponent<Prioritizable>(out var prio))
                {
                    __state.HasPriority = true;
                    __state.Priority = prio.GetMasterPriority();
                }
            }

            static void Postfix(Capturable __instance, bool mark, PrioritySetting priority, bool updateMarkedPriority, CaptureState __state)
            {
                using var _ = Profiler.Scope();

                if (!MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
                    return;

                if (ShouldSuppressOutgoing())
                    return;

                bool nowMarked = __instance.IsMarkedForCapture;
                bool changed = nowMarked != __state.Marked;
                bool prioChanged = nowMarked && updateMarkedPriority
                    && __instance.TryGetComponent<Prioritizable>(out var prioComp)
                    && (!__state.HasPriority || !prioComp.GetMasterPriority().Equals(__state.Priority));
                bool toolRefresh = InCaptureTool && mark && nowMarked;

                if (!changed && !prioChanged && !toolRefresh)
                    return;

                if (!__instance.TryGetComponent<NetworkIdentity>(out var identity) || identity.NetId == 0)
                {
                    if (InCaptureTool)
                        CaptureToolSawUnregistered = true;
                    return;
                }

                var payload = new CritterOrderPayload
                {
                    NetId = identity.NetId,
                    Kind = CritterOrderKind.Capture,
                    Enabled = nowMarked,
                    HasPriority = nowMarked,
                    UpdateMarkedPriority = updateMarkedPriority,
                    PriorityClass = (int)priority.priority_class,
                    PriorityValue = priority.priority_value,
                };

                PacketSender.SendToAllOtherPeers(new CritterOrderPacket { Payload = payload });
            }
        }
    }
}
