using System.IO;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// Client to host (M5 high-tick sync): the world the player is looking at (ClusterManager.activeWorldId).
    /// The host sends that world's duplicants at full rate and scans its cells first (DupeWorldInterest,
    /// CellDeltaSyncer). Sent on change and every two seconds (WorldViewRegistry.ClientTick).
    /// Wire format: ulong PlayerId, int ActiveWorldId. New packet type: changes the registry fingerprint.
    /// </summary>
    public class ClientViewPacket : IPacket
    {
        public ulong PlayerId;
        public int ActiveWorldId;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(PlayerId);
            writer.Write(ActiveWorldId);
        }

        public void Deserialize(BinaryReader reader)
        {
            PlayerId = reader.ReadUInt64();
            ActiveWorldId = reader.ReadInt32();
        }

        public void OnDispatched()
        {
            if (!MultiplayerSession.IsHost)
                return;
            WorldViewRegistry.SetActiveWorld(PlayerId, ActiveWorldId);
        }
    }
}
