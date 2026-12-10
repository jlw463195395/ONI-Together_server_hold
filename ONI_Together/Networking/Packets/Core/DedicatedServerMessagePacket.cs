using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Core
{
    public class DedicatedServerMessagePacket : IPacket, IAllowedWithoutWorldPacket
    {
        private const int MaxPacketBytes = 8 * 1024 * 1024;

        public int PacketID;
        public byte[] PacketData;
        public int SendType; // Reliable, Unreliable

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();

            writer.Write(PacketID);
            writer.Write(SendType);
            var data = PacketData ?? Array.Empty<byte>();
            writer.Write(data.Length);
            writer.Write(data);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();

            PacketID = reader.ReadInt32();
            SendType = reader.ReadInt32();
            int length = reader.ReadInt32();
            if (length < 0 || length > MaxPacketBytes)
            {
                PacketData = null;
                return;
            }
            var bytes = reader.ReadBytes(length);
            PacketData = bytes.Length == length ? bytes : null;
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (!PacketRegistry.HasRegisteredPacket(PacketID))
            {
                DebugConsole.LogWarning("Received a non-registered packet from the dedicated server");
                return;
            }

            if (PacketData == null)
            {
                DebugConsole.LogWarning("[DedicatedServerMessagePacket] Dropping packet with missing or oversized payload: " + PacketID);
                return;
            }

            DebugConsole.Log("Recieved a packet from a dedicated server with packet id: " + PacketID);

            var packet = PacketRegistry.Create(PacketID);

            try
            {
                using (var ms = new MemoryStream(PacketData))
                using (var reader = new BinaryReader(ms))
                {
                    packet.Deserialize(reader);
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedServerMessagePacket] Failed to deserialize inner packet {PacketID}: {ex.Message}");
                return;
            }

            if (!PacketHandler.CanDispatch(packet))
                return;

            packet.OnDispatched();
        }
    }
}
