using System;
using System.Collections.Generic;
using System.IO;

namespace Shared.Commands
{
    /// <summary>
    /// One player command on its way from a client to the host: who sent it, its place in that client's session
    /// (a per-session monotonic sequence starting at 1), what it does and the kind-specific payload.
    /// </summary>
    public sealed class CommandEnvelope
    {
        public const byte FormatVersion = 1;
        public const int MaxPayloadBytes = 256 * 1024;

        /// <summary>The sender's connection id (MultiplayerSession.LocalUserID); routing only, not a security boundary.</summary>
        public ulong PlayerId;

        /// <summary>Random per client session (one game join); sequences restart at 1 with a new session.</summary>
        public uint Session;

        public uint Sequence;
        public PlayerCommandKind Kind;
        public byte[] Payload = Array.Empty<byte>();

        public void Write(BinaryWriter writer)
        {
            byte[] payload = Payload ?? Array.Empty<byte>();
            if (payload.Length > MaxPayloadBytes)
                throw new InvalidDataException($"command payload of {payload.Length} bytes (max {MaxPayloadBytes})");
            writer.Write(FormatVersion);
            writer.Write(PlayerId);
            writer.Write(Session);
            writer.Write(Sequence);
            writer.Write((ushort)Kind);
            writer.Write(payload.Length);
            writer.Write(payload);
        }

        /// <summary>Reads what <see cref="Write"/> wrote; throws <see cref="InvalidDataException"/> on a malformed block.</summary>
        public static CommandEnvelope Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"command format {version}, expected {FormatVersion}");
            var envelope = new CommandEnvelope
            {
                PlayerId = reader.ReadUInt64(),
                Session = reader.ReadUInt32(),
                Sequence = reader.ReadUInt32(),
                Kind = (PlayerCommandKind)reader.ReadUInt16(),
            };
            envelope.Payload = Blob.Read(reader, MaxPayloadBytes);
            return envelope;
        }

        public override string ToString()
        {
            return $"{CommandText.Describe(Kind)}#{Sequence}@{Session:x8}";
        }
    }

    /// <summary>
    /// Payload of the cell-based commands: a kind-specific header (filters, priority, options shared by every entry)
    /// and one entry per cell the player touched, with the client's prediction of the cell's state after its own
    /// local application and the entry's kind-specific data. The host compares its own state after applying each entry
    /// with the prediction, so it only reports cells the client has to correct.
    /// </summary>
    public sealed class CellCommandPayload
    {
        public const byte FormatVersion = 1;
        public const int MaxEntries = 4096;
        public const int MaxBlobBytes = 16 * 1024;

        public byte[] Header = Array.Empty<byte>();
        public readonly List<CellCommandEntry> Entries = new List<CellCommandEntry>();

        public byte[] ToBytes()
        {
            if (Entries.Count > MaxEntries)
                throw new InvalidDataException($"command lists {Entries.Count} cells (max {MaxEntries})");
            using var ms = new MemoryStream();
            using (var writer = new BinaryWriter(ms))
            {
                writer.Write(FormatVersion);
                Blob.Write(writer, Header, MaxBlobBytes);
                writer.Write(Entries.Count);
                foreach (var entry in Entries)
                {
                    writer.Write(entry.Cell);
                    Blob.Write(writer, entry.Predicted, MaxBlobBytes);
                    Blob.Write(writer, entry.Data, MaxBlobBytes);
                }
            }
            return ms.ToArray();
        }

        public static CellCommandPayload FromBytes(byte[] bytes)
        {
            using var ms = new MemoryStream(bytes ?? Array.Empty<byte>());
            using var reader = new BinaryReader(ms);
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"cell payload format {version}, expected {FormatVersion}");
            var payload = new CellCommandPayload { Header = Blob.Read(reader, MaxBlobBytes) };
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxEntries)
                throw new InvalidDataException($"cell payload lists {count} cells (max {MaxEntries})");
            for (int i = 0; i < count; i++)
            {
                payload.Entries.Add(new CellCommandEntry
                {
                    Cell = reader.ReadInt32(),
                    Predicted = Blob.Read(reader, MaxBlobBytes),
                    Data = Blob.Read(reader, MaxBlobBytes),
                });
            }
            return payload;
        }

        /// <summary>The distinct cells of the entries, sorted (for the client's pending table).</summary>
        public int[] DistinctCells()
        {
            var set = new SortedSet<int>();
            foreach (var entry in Entries)
                set.Add(entry.Cell);
            var cells = new int[set.Count];
            set.CopyTo(cells);
            return cells;
        }
    }

    public sealed class CellCommandEntry
    {
        public int Cell;

        /// <summary>The client's state of the cell after its own application (kind-specific "core" blob).</summary>
        public byte[] Predicted = Array.Empty<byte>();

        /// <summary>Kind-specific data the host needs to apply the entry (and a client to redo it).</summary>
        public byte[] Data = Array.Empty<byte>();
    }

    /// <summary>Length-prefixed byte blobs with an upper bound, and blob equality.</summary>
    public static class Blob
    {
        public static void Write(BinaryWriter writer, byte[]? blob, int max)
        {
            byte[] data = blob ?? Array.Empty<byte>();
            if (data.Length > max)
                throw new InvalidDataException($"blob of {data.Length} bytes (max {max})");
            writer.Write(data.Length);
            writer.Write(data);
        }

        public static byte[] Read(BinaryReader reader, int max)
        {
            int length = reader.ReadInt32();
            if (length < 0 || length > max)
                throw new InvalidDataException($"blob of {length} bytes (max {max})");
            byte[] data = reader.ReadBytes(length);
            if (data.Length != length)
                throw new InvalidDataException($"blob truncated: {data.Length} of {length} bytes");
            return data;
        }

        public static bool Equal(byte[]? a, byte[]? b)
        {
            int la = a?.Length ?? 0, lb = b?.Length ?? 0;
            if (la != lb) return false;
            for (int i = 0; i < la; i++)
                if (a![i] != b![i]) return false;
            return true;
        }

        public static byte[] Of(System.Action<BinaryWriter> write)
        {
            using var ms = new MemoryStream();
            using (var writer = new BinaryWriter(ms))
                write(writer);
            return ms.ToArray();
        }
    }
}
