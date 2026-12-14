#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using Shared.Sync;

namespace Shared.Diagnostics
{
    /// <summary>Reassembles one peer's dump from numbered upload chunks; bounded in size, tolerant of duplicates.</summary>
    public sealed class SnapshotUploadAssembler
    {
        public const int MaxBytes = 48 * 1024 * 1024;

        private readonly byte[]?[] _chunks;
        public int TotalChunks { get; }
        public int TotalBytes { get; }
        public int Received { get; private set; }
        public int ReceivedBytes { get; private set; }
        public bool IsComplete => Received == TotalChunks;

        public SnapshotUploadAssembler(int totalChunks, int totalBytes, int maxBytes = MaxBytes)
        {
            if (totalChunks <= 0 || totalChunks > 65536) throw new ArgumentOutOfRangeException(nameof(totalChunks));
            if (totalBytes <= 0 || totalBytes > maxBytes || totalChunks > totalBytes) throw new ArgumentOutOfRangeException(nameof(totalBytes));
            TotalChunks = totalChunks;
            TotalBytes = totalBytes;
            _chunks = new byte[totalChunks][];
        }

        /// <summary>Stores one chunk. False (with a reason) when it does not belong to this upload; a repeated chunk is accepted and ignored.</summary>
        public bool Accept(int index, int totalChunks, int totalBytes, byte[]? data, out string error)
            => Accept(index, totalChunks, totalBytes, data, out _, out error);

        /// <summary>Stores one chunk and reports whether it was a new (non-duplicate) chunk.</summary>
        public bool Accept(int index, int totalChunks, int totalBytes, byte[]? data, out bool isNew, out string error)
        {
            isNew = false;
            error = "";
            if (totalChunks != TotalChunks || totalBytes != TotalBytes) { error = "totals changed"; return false; }
            if (index < 0 || index >= TotalChunks) { error = "index out of range"; return false; }
            if (data == null || data.Length == 0) { error = "empty chunk"; return false; }
            if (_chunks[index] != null) return true;
            if (data.Length > TotalBytes - ReceivedBytes) { error = "more bytes than announced"; return false; }
            _chunks[index] = data;
            Received++;
            ReceivedBytes += data.Length;
            isNew = true;
            return true;
        }

        public byte[] Assemble()
        {
            if (!IsComplete) throw new InvalidOperationException("upload incomplete");
            if (ReceivedBytes != TotalBytes) throw new InvalidDataException("upload size mismatch");
            var all = new byte[TotalBytes];
            int offset = 0;
            foreach (var chunk in _chunks)
            {
                Buffer.BlockCopy(chunk!, 0, all, offset, chunk!.Length);
                offset += chunk.Length;
            }
            return all;
        }
    }

    /// <summary>Token bucket for the upload: at most <c>rate</c> bytes per second, bursts up to one second's worth.</summary>
    public sealed class SnapshotUploadPacer
    {
        private readonly double _rate;
        private readonly double _burst;
        private double _tokens;
        private double _last = double.NaN;

        public SnapshotUploadPacer(int bytesPerSecond, int burstBytes)
        {
            _rate = Math.Max(1024, bytesPerSecond);
            _burst = Math.Max(_rate, burstBytes);
            _tokens = _burst;
        }

        public bool TryTake(double now, int bytes)
        {
            if (!double.IsNaN(_last) && now > _last) _tokens = Math.Min(_burst, _tokens + (now - _last) * _rate);
            _last = now;
            if (_tokens < bytes) return false;
            _tokens -= bytes;
            return true;
        }
    }

    public static class SnapshotChunking
    {
        public const int ChunkBytes = 16 * 1024;

        public static int ChunkCount(int totalBytes, int chunkBytes = ChunkBytes) => totalBytes <= 0 ? 0 : (totalBytes + chunkBytes - 1) / chunkBytes;

        public static byte[] Slice(byte[] all, int index, int chunkBytes = ChunkBytes)
        {
            int offset = index * chunkBytes;
            int length = Math.Min(chunkBytes, all.Length - offset);
            if (offset < 0 || length <= 0) throw new ArgumentOutOfRangeException(nameof(index));
            var chunk = new byte[length];
            Buffer.BlockCopy(all, offset, chunk, 0, length);
            return chunk;
        }
    }

    public enum SnapshotPhase { Settling, Preparing, Capturing, Uploading, Reporting, Done, Cancelled }

    /// <summary>What the host knows about one client during a snapshot.</summary>
    public sealed class SnapshotPeer
    {
        public ulong Id;
        public string Name = "";
        public bool Ready, Captured, Uploaded;
        public string ReadyInfo = "", CapturedInfo = "";
        public string? Failed;
        public List<CellDigestEntry>? Digest;
        public List<int> DetailChunks = new List<int>();
        public SnapshotUploadAssembler? Upload;
        public string File = "";

        public bool Settled(SnapshotPhase phase) => Failed != null || phase switch
        {
            SnapshotPhase.Preparing => Ready,
            SnapshotPhase.Capturing => Captured,
            SnapshotPhase.Uploading => Uploaded,
            _ => true,
        };
    }

    /// <summary>The host's bookkeeping of one snapshot: phase, deadlines and the state of every client taking part.</summary>
    public sealed class SyncSnapshotSessionModel
    {
        public readonly string Tag;
        public readonly int Id;
        public SnapshotPhase Phase { get; private set; } = SnapshotPhase.Settling;
        public double PhaseSince { get; private set; }
        public readonly double Started;
        public readonly Dictionary<ulong, SnapshotPeer> Peers = new Dictionary<ulong, SnapshotPeer>();
        public readonly List<string> Events = new List<string>();

        public SyncSnapshotSessionModel(string tag, int id, double now)
        {
            Tag = tag;
            Id = id;
            Started = PhaseSince = now;
        }

        public SnapshotPeer Add(ulong id, string name) => Peers[id] = new SnapshotPeer { Id = id, Name = name ?? "" };

        public void Enter(SnapshotPhase phase, double now)
        {
            Phase = phase;
            PhaseSince = now;
            Events.Add(phase + "@" + (now - Started).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture));
        }

        public bool Expired(double now, double timeoutSeconds) => now - PhaseSince > timeoutSeconds;

        /// <summary>Every client has done what the phase waits for, or dropped out.</summary>
        public bool AllSettled => Peers.Values.All(p => p.Settled(Phase));

        /// <summary>Marks the clients the current phase is still waiting for as failed.</summary>
        public int FailPending(string reason)
        {
            int n = 0;
            foreach (var p in Peers.Values)
                if (!p.Settled(Phase)) { p.Failed = reason; n++; }
            return n;
        }

        public void Drop(ulong id, string reason)
        {
            if (Peers.TryGetValue(id, out var p) && p.Failed == null) p.Failed = reason;
        }

        public bool IsTerminal => Phase == SnapshotPhase.Done || Phase == SnapshotPhase.Cancelled;
    }

    /// <summary>Choice of the chunks whose every cell goes into the dumps, from a compact copy of each side's cell digests.</summary>
    public static class SnapshotDetailChunks
    {
        public const int MaxPerPeer = 48;
        public const int MaxTotal = 192;

        public static int Pack(int world, int chunkX, int chunkY) => ((world & 0xFF) << 22) | ((chunkX & 0x7FF) << 11) | (chunkY & 0x7FF);

        public static void Unpack(int key, out int world, out int chunkX, out int chunkY)
        {
            world = (key >> 22) & 0xFF;
            chunkX = (key >> 11) & 0x7FF;
            chunkY = key & 0x7FF;
        }

        private static uint Fold(ulong h) => (uint)(h ^ (h >> 32));

        /// <summary>Digest rows in 24 bytes each (hashes folded to 32 bits), gzip-compressed: what a client reports with "ready".</summary>
        public static byte[] Encode(IEnumerable<CellDigestEntry> rows)
        {
            using var ms = new MemoryStream();
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            using (var w = new BinaryWriter(gz, Encoding.UTF8, leaveOpen: true))
            {
                var list = rows.ToList();
                w.Write(list.Count);
                foreach (var r in list)
                {
                    w.Write((short)r.World);
                    w.Write((ushort)r.ChunkX);
                    w.Write((ushort)r.ChunkY);
                    w.Write((ushort)Math.Min(ushort.MaxValue, r.Cells));
                    w.Write(Fold(r.ElementHash));
                    w.Write(Fold(r.SolidHash));
                    w.Write((float)r.Mass);
                    w.Write((float)r.Temperature);
                }
            }
            return ms.ToArray();
        }

        public static List<CellDigestEntry> Decode(byte[] data, int maxRows = 65536)
        {
            var list = new List<CellDigestEntry>();
            if (data == null || data.Length == 0) return list;
            using var ms = new MemoryStream(data, false);
            using var gz = new GZipStream(ms, CompressionMode.Decompress);
            using var r = new BinaryReader(gz);
            int count = r.ReadInt32();
            if (count < 0 || count > maxRows) throw new InvalidDataException("bad digest row count");
            for (int i = 0; i < count; i++)
            {
                list.Add(new CellDigestEntry
                {
                    World = r.ReadInt16(), ChunkX = r.ReadUInt16(), ChunkY = r.ReadUInt16(), Cells = r.ReadUInt16(),
                    ElementHash = r.ReadUInt32(), SolidHash = r.ReadUInt32(), Mass = r.ReadSingle(), Temperature = r.ReadSingle(),
                });
            }
            return list;
        }

        /// <summary>
        /// The chunks that differ, worst first: elements or solid layout first (by mass error), then mass beyond
        /// <see cref="CellDigestCompare.DriftMassPercent"/>, then temperature beyond <see cref="CellDigestCompare.DriftTemperatureK"/>.
        /// Hashes are compared folded, so full rows and <see cref="Decode"/>d rows mix.
        /// </summary>
        public static List<int> Select(IEnumerable<CellDigestEntry> host, IEnumerable<CellDigestEntry> client, int max = MaxPerPeer)
        {
            var clientByKey = new Dictionary<int, CellDigestEntry>();
            foreach (var c in client) clientByKey[Pack(c.World, c.ChunkX, c.ChunkY)] = c;
            var scored = new List<(int Key, int Rank, double Score)>();
            foreach (var h in host)
            {
                int key = Pack(h.World, h.ChunkX, h.ChunkY);
                if (!clientByKey.TryGetValue(key, out var c)) continue;
                double massError = Math.Abs(h.Mass - c.Mass);
                double massPercent = 100.0 * massError / Math.Max(CellDigestCompare.MassFloorKg, h.Mass);
                bool hasTemp = h.Mass >= CellDigestCompare.MinThermalMassKg && c.Mass >= CellDigestCompare.MinThermalMassKg && h.Temperature > 0 && c.Temperature > 0;
                double tempError = hasTemp ? Math.Abs(h.Temperature - c.Temperature) : 0;
                if (Fold(h.ElementHash) != Fold(c.ElementHash) || Fold(h.SolidHash) != Fold(c.SolidHash) || h.Cells != c.Cells)
                    scored.Add((key, 0, massError));
                else if (massPercent > CellDigestCompare.DriftMassPercent)
                    scored.Add((key, 1, massPercent));
                else if (tempError > CellDigestCompare.DriftTemperatureK)
                    scored.Add((key, 2, tempError));
            }
            return scored.OrderBy(s => s.Rank).ThenByDescending(s => s.Score).ThenBy(s => s.Key).Take(Math.Max(0, max)).Select(s => s.Key).ToList();
        }
    }

    public static class SnapshotTag
    {
        private static readonly HashSet<string> WindowsReservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        /// <summary>Letters, digits, '-' and '_' only, at most 40 characters; empty input or Windows reserved device names give "".</summary>
        public static string Sanitize(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder();
            foreach (char ch in raw!.Trim())
            {
                if (sb.Length >= 40) break;
                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_') sb.Append(ch);
                else if (ch == ' ' || ch == '.') sb.Append('_');
            }
            string clean = sb.ToString().Trim('_', '-');
            return WindowsReservedNames.Contains(clean) ? "" : clean;
        }
    }
}
