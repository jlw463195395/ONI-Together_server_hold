using System.Collections.Generic;
using System.IO;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using Shared.Sync;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// Host to client (M5 chunk resync, reliable): digest these chunks of world <see cref="WorldId"/> now
    /// (<see cref="CellResyncClient.OnRequest"/>). Chunks are indices into the 16x16 chunk grid of a grid
    /// <see cref="GridWidth"/> cells wide (<c>EntityDigest.ChunkIndex</c>); a client with another grid ignores it.
    /// Wire format: ushort RequestId, int WorldId, int GridWidth, ushort Count, int[Count] Chunks.
    /// </summary>
    public class CellDigestRequestPacket : IPacket
    {
        public const int MaxChunks = 1024;

        public ushort RequestId;
        public int WorldId;
        public int GridWidth;
        public int[] Chunks = new int[0];

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(RequestId);
            writer.Write(WorldId);
            writer.Write(GridWidth);
            writer.Write((ushort)Chunks.Length);
            foreach (int chunk in Chunks) writer.Write(chunk);
        }

        public void Deserialize(BinaryReader reader)
        {
            RequestId = reader.ReadUInt16();
            WorldId = reader.ReadInt32();
            GridWidth = reader.ReadInt32();
            int count = reader.ReadUInt16();
            Chunks = new int[count > MaxChunks ? 0 : count];
            for (int i = 0; i < Chunks.Length; i++) Chunks[i] = reader.ReadInt32();
        }

        public void OnDispatched()
        {
            if (MultiplayerSession.IsHost) return;
            CellResyncClient.OnRequest(this);
        }
    }

    /// <summary>
    /// Client to host (M5 chunk resync, reliable): the digests of a <see cref="CellDigestRequestPacket"/>, computed when
    /// it arrived. Wire format: ulong PlayerId, ushort RequestId, int WorldId, int GridWidth, ushort Count, then per chunk
    /// int Chunk + <see cref="CellResyncDigest"/> (74 bytes): 78 bytes a chunk, 12 chunks stay under one 1000-byte packet.
    /// </summary>
    public class CellDigestReplyPacket : IPacket
    {
        public ulong PlayerId;
        public ushort RequestId;
        public int WorldId;
        public int GridWidth;
        public List<int> Chunks = new List<int>();
        public List<CellResyncDigest> Digests = new List<CellResyncDigest>();

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(PlayerId);
            writer.Write(RequestId);
            writer.Write(WorldId);
            writer.Write(GridWidth);
            writer.Write((ushort)Chunks.Count);
            for (int i = 0; i < Chunks.Count; i++)
            {
                writer.Write(Chunks[i]);
                Digests[i].Write(writer);
            }
        }

        public void Deserialize(BinaryReader reader)
        {
            PlayerId = reader.ReadUInt64();
            RequestId = reader.ReadUInt16();
            WorldId = reader.ReadInt32();
            GridWidth = reader.ReadInt32();
            int count = reader.ReadUInt16();
            if (count > CellDigestRequestPacket.MaxChunks) count = 0;
            Chunks = new List<int>(count);
            Digests = new List<CellResyncDigest>(count);
            for (int i = 0; i < count; i++)
            {
                Chunks.Add(reader.ReadInt32());
                Digests.Add(CellResyncDigest.Read(reader));
            }
        }

        public void OnDispatched()
        {
            if (!MultiplayerSession.IsHost) return;
            CellDeltaSyncer.OnDigestReply(PlayerId, this);
        }
    }

    /// <summary>
    /// Host to client (M5 chunk resync, reliable): the host's full state of every cell world <see cref="WorldId"/> owns in
    /// one 16x16 chunk, written on the client through the cell-delta path (<see cref="WorldUpdatePacket"/>).
    /// Wire format: int WorldId, int Chunk, int GridWidth, ushort Reasons (<see cref="CellResyncReason"/>), byte Attempt
    /// (repairs of this chunk in a row), int PayloadLength, byte[] Payload (<see cref="CellResyncPayload"/>: deflated
    /// ushort count, then per cell byte index in the chunk, ushort element, float mass, float temperature, byte disease,
    /// int disease count). Protocol 39 appends uint HostFrame and byte WorldEpoch (the order of the host cell stream,
    /// CellOrder), so a repair and the deltas around it pass the same per-cell order filter on the client.
    /// </summary>
    public class CellChunkResyncPacket : IPacket
    {
        public const int MaxPayloadBytes = 64 * 1024;

        public int WorldId;
        public int Chunk;
        public int GridWidth;
        public ushort Reasons;
        public byte Attempt;
        public byte[] Payload = new byte[0];
        /// <summary>The host's native frame number of the Grid the repair was read from (SimEdge.HostFrame).</summary>
        public uint HostFrame;
        public byte WorldEpoch;

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(WorldId);
            writer.Write(Chunk);
            writer.Write(GridWidth);
            writer.Write(Reasons);
            writer.Write(Attempt);
            writer.Write(Payload.Length);
            writer.Write(Payload);
            writer.Write(HostFrame);
            writer.Write(WorldEpoch);
        }

        public void Deserialize(BinaryReader reader)
        {
            WorldId = reader.ReadInt32();
            Chunk = reader.ReadInt32();
            GridWidth = reader.ReadInt32();
            Reasons = reader.ReadUInt16();
            Attempt = reader.ReadByte();
            int length = reader.ReadInt32();
            Payload = length < 0 || length > MaxPayloadBytes ? new byte[0] : reader.ReadBytes(length);
            HostFrame = reader.ReadUInt32();
            WorldEpoch = reader.ReadByte();
        }

        public void OnDispatched()
        {
            if (MultiplayerSession.IsHost) return;
            CellResyncClient.OnRepair(this);
        }
    }
}
