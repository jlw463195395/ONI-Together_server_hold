using ONI_Together.Networking.Packets.Architecture;
using System.IO;
using ONI_Together.Networking.Components;
using ONI_Together.SharedUniverse;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.DuplicantActions
{
    public class ConsumablePermissionPacket : IPacket
    {
        public static bool IsApplying;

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
                            return;

                        var targetGo = identity.gameObject;
                        var proxy = identity.GetComponent<MinionAssignablesProxy>();
                        if (proxy != null)
                        {
                            var resolved = proxy.GetTargetGameObject();
                            if (resolved != null)
                                targetGo = resolved;
                        }

                        bool can_consume = NewValue is TableScreen.ResultValues.True or TableScreen.ResultValues.ConditionalGroup;
                        ConsumableConsumer component = targetGo.GetComponent<ConsumableConsumer>();
                        if (component != null)
                        {
                            component.SetPermitted(ConsumableID, can_consume);
                        }
                        else
                        {
                            var stored = targetGo.GetComponent<StoredMinionIdentity>();
                            if (stored != null && stored.forbiddenTagSet != null)
                            {
                                Tag tag = ConsumableID.ToTag();
                                if (can_consume)
                                    stored.forbiddenTagSet.Remove(tag);
                                else
                                    stored.forbiddenTagSet.Add(tag);
                            }
                        }

                        appliedVisible = TableOwnerUi.IsMinionVisible(targetGo);
                        break;
                    }
                }
            }
            finally
            {
                IsApplying = false;
            }

            if (appliedVisible && ManagementMenu.Instance?.consumablesScreen != null)
                ManagementMenu.Instance.consumablesScreen.MarkRowsDirty();
        }
    }
}