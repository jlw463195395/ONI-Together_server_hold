using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.DuplicantActions;
using ONI_Together.SharedUniverse;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.DuplicantActions
{
    [HarmonyPatch(typeof(ConsumablesTableScreen), nameof(ConsumablesTableScreen.set_value_consumable_info))]
    public static class ConsumablesTableScreenPatch
    {
        public static void Postfix(GameObject widget_go, TableScreen.ResultValues new_value, ConsumablesTableScreen __instance, bool __runOriginal)
        {
            using var _ = Profiler.Scope();

            if (!__runOriginal)
                return;

            if (!MultiplayerSession.InActiveSession || ConsumablePermissionPacket.IsApplying)
                return;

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
            int id = -1;
            if (widgetRow.rowType == TableRow.RowType.Minion || widgetRow.rowType == TableRow.RowType.StoredMinon)
            {
                id = ResolveIdentityNetId(widgetRow.GetIdentity());
                if (id <= 0)
                    return;
            }

            PacketSender.SendToAllOtherPeers(new ConsumablePermissionPacket(widgetRow.rowType, consumableInfo.ConsumableId, new_value, id));
        }

        private static int ResolveIdentityNetId(IAssignableIdentity identity)
        {
            if (identity == null)
                return -1;

            if (identity is MinionIdentity mi && mi != null)
            {
                var net = mi.GetComponent<NetworkIdentity>();
                if (net != null && net.NetId != 0)
                    return net.NetId;
                var proxyNet = mi.assignableProxy?.Get()?.GetComponent<NetworkIdentity>();
                if (proxyNet != null && proxyNet.NetId != 0)
                    return proxyNet.NetId;
            }
            else if (identity is StoredMinionIdentity smi && smi != null)
            {
                var net = smi.GetComponent<NetworkIdentity>();
                if (net != null && net.NetId != 0)
                    return net.NetId;
                var proxyNet = smi.assignableProxy?.Get()?.GetComponent<NetworkIdentity>();
                if (proxyNet != null && proxyNet.NetId != 0)
                    return proxyNet.NetId;
            }
            else if (identity is MinionAssignablesProxy proxy && proxy != null)
            {
                var target = proxy.GetTargetGameObject();
                var targetNet = target != null ? target.GetComponent<NetworkIdentity>() : null;
                if (targetNet != null && targetNet.NetId != 0)
                    return targetNet.NetId;
                var proxyNet = proxy.GetComponent<NetworkIdentity>();
                if (proxyNet != null && proxyNet.NetId != 0)
                    return proxyNet.NetId;
            }
            else if (identity is Component comp && comp != null)
            {
                var net = comp.GetComponent<NetworkIdentity>();
                if (net != null && net.NetId != 0)
                    return net.NetId;
            }

            return -1;
        }
    }
}