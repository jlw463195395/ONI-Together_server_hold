using ONI_Together.Networking.Packets.Architecture;
using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.SharedUniverse;
using Shared.Profiling;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.Networking.Packets.DuplicantActions
{
    public class ConsumablePermissionPacket : IPacket
    {
        public static bool IsApplying;

        private const int MaxLoggedDuplicants = 64;
        private static readonly HashSet<int> _loggedHostApplies = new HashSet<int>();
        private static int _missingWarnings;

        private TableRow.RowType         RowType;
        private string                   ConsumableID;
        private TableScreen.ResultValues NewValue;
        private int                      NetId;

        public ConsumablePermissionPacket()
        {
        }

        public ConsumablePermissionPacket(TableRow.RowType rowType, string consumableID, TableScreen.ResultValues newValue, int netId)
        {
            using var _ = Profiler.Scope();

            RowType      = rowType;
            ConsumableID = consumableID;
            NewValue     = newValue;
            NetId        = netId;
        }

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();

            writer.Write((int)RowType);
            writer.Write(ConsumableID ?? string.Empty);
            writer.Write((int)NewValue);

            if (RowType == TableRow.RowType.Minion || RowType == TableRow.RowType.StoredMinon)
                writer.Write(NetId);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            RowType      = (TableRow.RowType)reader.ReadInt32();
            ConsumableID = reader.ReadString() ?? string.Empty;
            NewValue     = (TableScreen.ResultValues)reader.ReadInt32();

            if (RowType == TableRow.RowType.Minion || RowType == TableRow.RowType.StoredMinon)
                NetId = reader.ReadInt32();
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            bool appliedVisible = false;
            IsApplying = true;
            try
            {
                switch (RowType)
                {
                    case TableRow.RowType.Default:
                    {
                        // In per-player shared universe mode, default forbidden consumables are isolated per owner
                        // via PlayerDefaultsState and must not overwrite ConsumerManager's global list.
                        if (PlayerDefaultsState.Active)
                            return;

                        var tag = ConsumableID.ToTag();
                        if (NewValue == TableScreen.ResultValues.True)
                        {
                            ConsumerManager.instance.DefaultForbiddenTagsList.Remove(tag);
                        }
                        else if (!ConsumerManager.instance.DefaultForbiddenTagsList.Contains(tag))
                        {
                            ConsumerManager.instance.DefaultForbiddenTagsList.Add(tag);
                        }
                        appliedVisible = true;
                        break;
                    }
                    case TableRow.RowType.Minion:
                    case TableRow.RowType.StoredMinon:
                    {
                        NetworkIdentity identity;
                        if (!NetworkIdentityRegistry.TryGet(NetId, out identity) || identity == null)
                        {
                            if (MultiplayerSession.IsHost && _missingWarnings++ < 5)
                                DebugConsole.LogWarning($"[ConsumablePermission] Host has no duplicant with NetId {NetId}; {ConsumableID} is not changed.");
                            return;
                        }

                        var targetGo = identity.gameObject;
                        var proxy = identity.GetComponent<MinionAssignablesProxy>();
                        if (proxy != null)
                        {
                            var resolved = proxy.GetTargetGameObject();
                            if (resolved != null)
                                targetGo = resolved;
                        }

                        bool can_consume = NewValue is TableScreen.ResultValues.True or TableScreen.ResultValues.ConditionalGroup;
                        Tag tag = ConsumableID.ToTag();
                        bool applied = false;
                        bool storedRow = false;
                        bool permittedNow = can_consume;
                        ConsumableConsumer component = targetGo.GetComponent<ConsumableConsumer>();
                        if (component != null)
                        {
                            // SetPermitted keeps diet restrictions (a bionic never gets food), so read back what it stored.
                            component.SetPermitted(ConsumableID, can_consume);
                            permittedNow = component.forbiddenTagSet == null || !component.forbiddenTagSet.Contains(tag);
                            applied = true;
                        }
                        else
                        {
                            var stored = targetGo.GetComponent<StoredMinionIdentity>();
                            if (stored != null && stored.forbiddenTagSet != null)
                            {
                                if (can_consume)
                                    stored.forbiddenTagSet.Remove(tag);
                                else
                                    stored.forbiddenTagSet.Add(tag);
                                permittedNow = !stored.forbiddenTagSet.Contains(tag);
                                applied = true;
                                storedRow = true;
                            }
                        }

                        // The host's set is what the save keeps; tell every client (the one that asked included) when it
                        // ended up different from the request, so no client keeps a value the next rejoin would take back.
                        if (applied && MultiplayerSession.IsHost)
                        {
                            NoteHostApplied(targetGo, permittedNow);
                            if (ConsumablePermissionRules.ShouldEchoHostResult(storedRow, can_consume, permittedNow))
                                PacketSender.SendToAllClients(new ConsumablePermissionPacket(RowType, ConsumableID,
                                    permittedNow ? TableScreen.ResultValues.True : TableScreen.ResultValues.False, NetId));
                        }

                        appliedVisible = TableOwnerUi.IsMinionVisible(targetGo);
                        break;
                    }
                }
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[ConsumablePermission] apply failed for NetId {NetId} {ConsumableID}: {ex.Message}");
            }
            finally
            {
                IsApplying = false;
            }

            if (appliedVisible && ManagementMenu.Instance?.consumablesScreen != null)
                ManagementMenu.Instance.consumablesScreen.MarkRowsDirty();
        }

        /// <summary>One line per duplicant (first 64), so the host log shows whose permissions a client really changed.</summary>
        private void NoteHostApplied(GameObject target, bool permitted)
        {
            if (_loggedHostApplies.Count >= MaxLoggedDuplicants || !_loggedHostApplies.Add(NetId))
                return;
            string name = target != null ? target.GetProperName() : "?";
            DebugConsole.Log($"[ConsumablePermission] Host applied a client's change for {name} (NetId {NetId}): {ConsumableID}={(permitted ? "allowed" : "forbidden")}");
        }
    }
}
