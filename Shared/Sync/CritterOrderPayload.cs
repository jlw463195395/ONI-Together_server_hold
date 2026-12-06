using System.IO;

namespace Shared.Sync
{
    public enum CritterOrderKind : byte
    {
        Attack = 1,
        Capture = 2,
    }

    /// <summary>
    /// Wire payload for NetId-addressed critter attack and capture orders (unit side-panel buttons,
    /// drag tools, and cancellations).
    /// </summary>
    public struct CritterOrderPayload
    {
        private const byte FlagEnabled = 1 << 0;
        private const byte FlagHasPriority = 1 << 1;
        private const byte FlagUpdateMarkedPriority = 1 << 2;

        public int NetId;
        public CritterOrderKind Kind;
        public bool Enabled;
        public bool HasPriority;
        public bool UpdateMarkedPriority;
        public int PriorityClass;
        public int PriorityValue;

        public void Write(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write((byte)Kind);
            byte flags = 0;
            if (Enabled) flags |= FlagEnabled;
            if (HasPriority) flags |= FlagHasPriority;
            if (UpdateMarkedPriority) flags |= FlagUpdateMarkedPriority;
            writer.Write(flags);
            if (HasPriority)
            {
                writer.Write(PriorityClass);
                writer.Write(PriorityValue);
            }
        }

        public static CritterOrderPayload Read(BinaryReader reader)
        {
            var payload = new CritterOrderPayload
            {
                NetId = reader.ReadInt32(),
                Kind = (CritterOrderKind)reader.ReadByte(),
            };
            byte flags = reader.ReadByte();
            payload.Enabled = (flags & FlagEnabled) != 0;
            payload.HasPriority = (flags & FlagHasPriority) != 0;
            payload.UpdateMarkedPriority = (flags & FlagUpdateMarkedPriority) != 0;
            if (payload.HasPriority)
            {
                payload.PriorityClass = reader.ReadInt32();
                payload.PriorityValue = reader.ReadInt32();
            }
            return payload;
        }
    }
}
