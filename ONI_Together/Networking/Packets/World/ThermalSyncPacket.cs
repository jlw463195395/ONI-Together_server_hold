using System.Collections.Generic;
using System.IO;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// Slice 4b (protocol 39, 2026-12-19): host -> one native-mirror client, unreliable, a few per stream and second (1 Hz
    /// scans): building temperatures, item temperatures with the host's rot state, or the DLC1 radiation field of the
    /// client's viewport (layout: <see cref="ThermalCodec"/>, under ThermalSyncRules.MaxBodyBytes). The host encodes the body
    /// up front (<see cref="Encode"/>): a queued send never sees later lists. Applied by ThermalSync.OnPacket.
    /// </summary>
    public class ThermalSyncPacket : IPacket
    {
        /// <summary>Host: the encoded body.</summary>
        internal byte[] Body;

        public ThermalStream Stream;
        public uint ScanSeq;
        public List<ThermalRecord> Records = new List<ThermalRecord>();

        internal static ThermalSyncPacket Encode(ThermalStream stream, uint scanSeq, List<ThermalRecord> records, int start, int count)
        {
            using var ms = new MemoryStream(16 + count * 4);
            using (var w = new BinaryWriter(ms))
                ThermalCodec.Write(w, stream, scanSeq, records, start, count);
            return new ThermalSyncPacket { Stream = stream, ScanSeq = scanSeq, Body = ms.ToArray() };
        }

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();
            if (Body != null)
                writer.Write(Body);
            else
                ThermalCodec.Write(writer, Stream, ScanSeq, Records, 0, Records.Count);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();
            Records = new List<ThermalRecord>();
            Stream = ThermalCodec.Read(reader, out ScanSeq, Records);
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();
            if (MultiplayerSession.IsHost) return;
            Synchronization.ThermalSync.OnPacket(this);
        }
    }
}
