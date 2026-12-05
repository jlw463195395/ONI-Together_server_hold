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
            writer.Write(ConsumableID);
            writer.Write((int)NewValue);

            if (RowType == TableRow.RowType.Minion)
                writer.Write(NetId);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            RowType      = (TableRow.RowType)reader.ReadInt32();
            ConsumableID = reader.ReadString();
            NewValue     = (TableScreen.ResultValues)reader.ReadInt32();

            if (RowType == TableRow.RowType.Minion)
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
                    {
                        NetworkIdentity identity;
                        if (!NetworkIdentityRegistry.TryGet(NetId, out identity) || identity == null)
                            return;

                        ConsumableConsumer component   = identity.GetComponent<ConsumableConsumer>();
                        bool               can_consume = NewValue is TableScreen.ResultValues.True or TableScreen.ResultValues.ConditionalGroup;

                        component?.SetPermitted(ConsumableID, can_consume);
                        appliedVisible = TableOwnerUi.IsMinionVisible(identity.gameObject);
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