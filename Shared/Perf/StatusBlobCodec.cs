#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.Perf
{
    /// <summary>What the host's status item data object is, so the client can find the same object locally.</summary>
    public enum StatusDataKind : byte
    {
        /// <summary>No data object (static text, or a callback that accepts null).</summary>
        Null = 0,
        /// <summary>The entity's own GameObject (e.g. ElementChunk's OreMass / OreTemp).</summary>
        SelfObject = 1,
        /// <summary>A component on the entity itself, identified by the hash of its type's full name (Wire's circuit status).</summary>
        SelfComponent = 2,
        /// <summary>Anything else (chores, other entities, structs): the host sends the formatted text.</summary>
        Opaque = 3,
    }

    public struct StatusBlobEntry
    {
        public string ItemId;
        public string CategoryId;
        public StatusDataKind Kind;
        public int TypeHash;
        /// <summary>Formatted text, sent only when the client cannot format the item itself (null otherwise).</summary>
        public string? Name;
        public string? Tooltip;

        public bool HasText => Name != null || Tooltip != null;
    }

    /// <summary>
    /// perf/net M4 (G2, P0-5): the StatusItemsSyncer blob carries status item ids plus a data descriptor instead of
    /// the formatted display text. The client resolves the same StatusItem (Db sets, or the instance its own entity
    /// registered locally, e.g. Wire.WireCircuitStatus) and the same data object (its GameObject or a component on
    /// it) and lets ONI format the text live, like single player: the text updates every UI refresh from the
    /// client's own state, and the blob only changes when the set of status items changes. The audit measured
    /// 75-85 KB/s per client of reliable text resends (wire load, chunk temperature, pipe contents) for this.
    /// Text is still sent for items whose data the client cannot resolve, or that the client asked for.
    /// <para>Layout v2: magic 0xB2, count, then per entry: item id, category id, kind byte, [type hash int if
    /// SelfComponent], flags byte (bit 0: text follows), [name, tooltip]. Strings are BinaryWriter strings (UTF-8).
    /// v1 (count, then id / category / name / tooltip) is still read. Wire change: needs the protocol bump.</para>
    /// </summary>
    public static class StatusBlobCodec
    {
        public const byte Magic = 0xB2;
        public const int MaxEntries = 64;
        private const byte FlagText = 1;

        public static void WriteHeader(BinaryWriter w, int count)
        {
            w.Write(Magic);
            w.Write((byte)Math.Min(count, MaxEntries));
        }

        public static void WriteEntry(BinaryWriter w, string itemId, string categoryId, StatusDataKind kind, int typeHash, string? name, string? tooltip)
        {
            w.Write(itemId ?? string.Empty);
            w.Write(categoryId ?? string.Empty);
            w.Write((byte)kind);
            if (kind == StatusDataKind.SelfComponent)
                w.Write(typeHash);
            bool text = name != null || tooltip != null;
            w.Write(text ? FlagText : (byte)0);
            if (text)
            {
                w.Write(name ?? string.Empty);
                w.Write(tooltip ?? string.Empty);
            }
        }

        public static byte[] Encode(IReadOnlyList<StatusBlobEntry> entries)
        {
            using var ms = new MemoryStream(64);
            using var w = new BinaryWriter(ms, new UTF8Encoding(false), true);
            int n = Math.Min(entries.Count, MaxEntries);
            WriteHeader(w, n);
            for (int i = 0; i < n; i++)
            {
                var e = entries[i];
                WriteEntry(w, e.ItemId, e.CategoryId, e.Kind, e.TypeHash, e.Name, e.Tooltip);
            }
            w.Flush();
            return ms.ToArray();
        }

        public static bool IsV2(byte[]? blob) => blob != null && blob.Length >= 2 && blob[0] == Magic;

        /// <summary>Decodes v2 or v1; a truncated blob yields an empty list.</summary>
        public static List<StatusBlobEntry> Decode(byte[]? blob)
        {
            var result = new List<StatusBlobEntry>();
            if (blob == null || blob.Length == 0)
                return result;
            try
            {
                using var ms = new MemoryStream(blob, false);
                using var r = new BinaryReader(ms, Encoding.UTF8, true);
                if (blob[0] == Magic)
                {
                    r.ReadByte();
                    int count = Math.Min((int)r.ReadByte(), MaxEntries);
                    for (int i = 0; i < count; i++)
                    {
                        var e = new StatusBlobEntry
                        {
                            ItemId = r.ReadString(),
                            CategoryId = r.ReadString(),
                            Kind = (StatusDataKind)r.ReadByte(),
                        };
                        if (e.Kind == StatusDataKind.SelfComponent)
                            e.TypeHash = r.ReadInt32();
                        byte flags = r.ReadByte();
                        if ((flags & FlagText) != 0)
                        {
                            e.Name = r.ReadString();
                            e.Tooltip = r.ReadString();
                        }
                        result.Add(e);
                    }
                }
                else
                {
                    int count = Math.Min((int)r.ReadByte(), MaxEntries);
                    for (int i = 0; i < count; i++)
                    {
                        result.Add(new StatusBlobEntry
                        {
                            ItemId = r.ReadString(),
                            CategoryId = r.ReadString(),
                            Kind = StatusDataKind.Opaque,
                            Name = r.ReadString(),
                            Tooltip = r.ReadString(),
                        });
                    }
                }
            }
            catch (EndOfStreamException)
            {
                result.Clear();
            }
            return result;
        }

        /// <summary>The host sends text for an entry the client cannot format itself.</summary>
        public static bool NeedsText(StatusDataKind kind, bool clientAskedForText) => kind == StatusDataKind.Opaque || clientAskedForText;
    }
}
