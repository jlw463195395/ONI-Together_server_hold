using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.DuplicantActions;
using ONI_Together.SharedUniverse;
using Shared.Profiling;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.Patches.DuplicantActions
{
    [HarmonyPatch(typeof(ConsumablesTableScreen), nameof(ConsumablesTableScreen.set_value_consumable_info))]
    public static class ConsumablesTableScreenPatch
    {
        private static int _refusedWarnings;

        /// <summary>
        /// Client: a duplicant row edit the host could never apply (the duplicant has no NetId) is not made here either,
        /// so the table never shows a value that the next rejoin or server restart would take back.
        /// </summary>
        public static bool Prefix(GameObject widget_go, ConsumablesTableScreen __instance)
        {
            try
            {
                if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsHost || ConsumablePermissionPacket.IsApplying || __instance == null)
                    return true;
                TableRow row = __instance.GetWidgetRow(widget_go);
                if (row == null || !IsDuplicantRow(row.rowType))
                    return true;
                int id = ResolveIdentityNetId(row.GetIdentity());
                if (ConsumablePermissionRules.ClassifyEdit(true, false, false, true, id) != ConsumableEdit.Refuse)
                    return true;
                if (_refusedWarnings++ < 5)
                    DebugConsole.LogWarning($"[ConsumablePermission] {row.GetIdentity()?.GetProperName()} has no NetId yet; the change is not made until the host knows the duplicant.");
                return false;
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[ConsumablePermission] client check failed: {ex.Message}");
                return true;
            }
        }

        public static void Postfix(GameObject widget_go, TableScreen.ResultValues new_value, ConsumablesTableScreen __instance, bool __runOriginal)
        {
            using var _ = Profiler.Scope();

            if (!__runOriginal)
                return;

            if (!MultiplayerSession.InActiveSession || ConsumablePermissionPacket.IsApplying)
                return;

            try
            {
                TableRow                  widgetRow    = __instance.GetWidgetRow(widget_go);
                ConsumableInfoTableColumn widgetColumn = __instance.GetWidgetColumn(widget_go) as ConsumableInfoTableColumn;
                if (widgetRow == null || widgetColumn == null || widgetColumn.consumable_info == null)
                    return;

                // Default row is routed per-player through PlayerDefaultsState in shared-universe mode;
                // Header row already cascades into Default + visible Minion rows.
                if (widgetRow.rowType == TableRow.RowType.Header)
                    return;
                if (widgetRow.rowType == TableRow.RowType.Default && PlayerDefaultsState.Active)
                    return;

                IConsumableUIItem consumableInfo = widgetColumn.consumable_info;
                int id = ConsumablePermissionRules.UnassignedNetId;
                if (IsDuplicantRow(widgetRow.rowType))
                {
                    id = ResolveIdentityNetId(widgetRow.GetIdentity());
                    // Negative NetIds are real ones; only 0 means "none" (an `id <= 0` test here dropped about half of all duplicants).
                    if (ConsumablePermissionRules.ClassifyEdit(true, MultiplayerSession.IsHost, false, true, id) != ConsumableEdit.Send)
                        return;
                }

                PacketSender.SendToAllOtherPeers(new ConsumablePermissionPacket(widgetRow.rowType, consumableInfo.ConsumableId, new_value, id));
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[ConsumablePermission] send failed: {ex.Message}");
            }
        }

        internal static bool IsDuplicantRow(TableRow.RowType rowType) =>
            rowType == TableRow.RowType.Minion || rowType == TableRow.RowType.StoredMinon;

        /// <summary>The duplicant's NetId, or <see cref="ConsumablePermissionRules.UnassignedNetId"/> (0) when it has none.</summary>
        internal static int ResolveIdentityNetId(IAssignableIdentity identity)
        {
            if (identity == null)
                return ConsumablePermissionRules.UnassignedNetId;

            if (identity is MinionIdentity mi && mi != null)
            {
                var net = mi.GetComponent<NetworkIdentity>();
                if (net != null && ConsumablePermissionRules.IsAssignedNetId(net.NetId))
                    return net.NetId;
                var proxyNet = mi.assignableProxy?.Get()?.GetComponent<NetworkIdentity>();
                if (proxyNet != null && ConsumablePermissionRules.IsAssignedNetId(proxyNet.NetId))
                    return proxyNet.NetId;
            }
            else if (identity is StoredMinionIdentity smi && smi != null)
            {
                var net = smi.GetComponent<NetworkIdentity>();
                if (net != null && ConsumablePermissionRules.IsAssignedNetId(net.NetId))
                    return net.NetId;
                var proxyNet = smi.assignableProxy?.Get()?.GetComponent<NetworkIdentity>();
                if (proxyNet != null && ConsumablePermissionRules.IsAssignedNetId(proxyNet.NetId))
                    return proxyNet.NetId;
            }
            else if (identity is MinionAssignablesProxy proxy && proxy != null)
            {
                var target = proxy.GetTargetGameObject();
                var targetNet = target != null ? target.GetComponent<NetworkIdentity>() : null;
                if (targetNet != null && ConsumablePermissionRules.IsAssignedNetId(targetNet.NetId))
                    return targetNet.NetId;
                var proxyNet = proxy.GetComponent<NetworkIdentity>();
                if (proxyNet != null && ConsumablePermissionRules.IsAssignedNetId(proxyNet.NetId))
                    return proxyNet.NetId;
            }
            else if (identity is Component comp && comp != null)
            {
                var net = comp.GetComponent<NetworkIdentity>();
                if (net != null && ConsumablePermissionRules.IsAssignedNetId(net.NetId))
                    return net.NetId;
            }

            return ConsumablePermissionRules.UnassignedNetId;
        }
    }
}
