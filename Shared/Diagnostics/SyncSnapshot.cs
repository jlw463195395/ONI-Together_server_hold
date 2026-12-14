#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using Shared.Sync;

namespace Shared.Diagnostics
{
    /// <summary>Visible state of one live object (anim, meters, operational, owner, visibility ...), as "key=value" fields.</summary>
    public sealed class SnapshotState
    {
        public int NetId;
        public int Instance;
        public string Prefab = "";
        public readonly SortedDictionary<string, string> Fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>One storage component and a summary of its contents.</summary>
    public sealed class SnapshotStorage
    {
        public int Holder;
        public string HolderPrefab = "";
        public int Index;
        public int Cell = -1;
        public int World = -1;
        public int Count;
        public float Mass;

        /// <summary>"prefab#netId:kg" entries separated by ';'.</summary>
        public string Items = "";

        public string Key => Holder != 0
            ? "h" + Holder.ToString(CultureInfo.InvariantCulture) + ":" + Index.ToString(CultureInfo.InvariantCulture)
            : HolderPrefab + "@" + Cell.ToString(CultureInfo.InvariantCulture) + ":" + Index.ToString(CultureInfo.InvariantCulture);
    }

    /// <summary>One duplicant: equipment slots ("eq.Suit"), owned assignables ("own.Bed"), and a few more fields.</summary>
    public sealed class SnapshotMinion
    {
        public int NetId;
        public string Name = "";
        public int Cell = -1;
        public int World = -1;
        public readonly SortedDictionary<string, string> Fields = new SortedDictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>One SyncVar field of one OxySync behaviour.</summary>
    public sealed class SnapshotSyncVar
    {
        public int NetId;
        public string Type = "";
        public int BehaviourId;
        public int Group;
        public string Field = "";
        public string Value = "";

        public string Key => NetId.ToString(CultureInfo.InvariantCulture) + "|" + BehaviourId.ToString(CultureInfo.InvariantCulture) + "|" + Field;
    }

    /// <summary>Every cell of one world inside one 16x16 chunk: cell index to "element:kg:K".</summary>
    public sealed class SnapshotCellChunk
    {
        public int World, ChunkX, ChunkY;
        public readonly SortedDictionary<int, string> Cells = new SortedDictionary<int, string>();
    }

    /// <summary>A parsed sync snapshot dump of one peer (see <see cref="SyncSnapshotFormat"/>).</summary>
    public sealed class SyncSnapshotDump
    {
        public readonly SortedDictionary<string, string> Header = new SortedDictionary<string, string>(StringComparer.Ordinal);
        public readonly List<EntityRecord> Entities = new List<EntityRecord>();
        public readonly List<SnapshotState> States = new List<SnapshotState>();
        public readonly List<SnapshotStorage> Storages = new List<SnapshotStorage>();
        public readonly List<SnapshotMinion> Minions = new List<SnapshotMinion>();
        public readonly List<SnapshotSyncVar> SyncVars = new List<SnapshotSyncVar>();
        public readonly List<CellDigestEntry> Cells = new List<CellDigestEntry>();
        public readonly List<SnapshotCellChunk> CellDetail = new List<SnapshotCellChunk>();

        /// <summary>
        /// Host only: the chunk interest groups each client is subscribed to (G records, keyed by the client's player id).
        /// A client gets SyncVars, anims and positions of these chunks only; everything else it holds is as fresh as its
        /// last visit (the host sends a full state when it subscribes again).
        /// </summary>
        public readonly SortedDictionary<string, SortedSet<int>> Views = new SortedDictionary<string, SortedSet<int>>(StringComparer.Ordinal);
        public int BadLines;

        public string Get(string key, string fallback = "") => Header.TryGetValue(key, out var v) ? v : fallback;
    }

    /// <summary>
    /// Line-based text format of a sync snapshot (gzip-compressed on disk and on the wire). One record per line,
    /// tab-separated, the first column names the record: H header, E entity, T object state, S storage, M duplicant,
    /// V SyncVar, C cell digest row of one chunk, X every cell of one chunk, G the interest groups a client is subscribed
    /// to (host dump only). Unknown records are skipped, so the
    /// reader stays compatible when new records are added.
    /// </summary>
    public static class SyncSnapshotFormat
    {
        public const string Magic = "#oni-together-sync-snapshot v1";

        /// <summary>Upper bound for a decompressed dump (characters), so a corrupt upload cannot exhaust memory.</summary>
        public const int MaxTextChars = 192 * 1024 * 1024;

        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>A value safe for one column: no tabs or line breaks, at most <paramref name="max"/> characters.</summary>
        public static string Clean(string? text, int max = 160)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new StringBuilder(Math.Min(text!.Length, max));
            for (int i = 0; i < text.Length && sb.Length < max; i++)
            {
                char c = text[i];
                sb.Append(c == '\t' || c == '\r' || c == '\n' ? ' ' : c);
            }
            return sb.ToString();
        }

        public static string F(float v, string format = "0.###") => float.IsNaN(v) || float.IsInfinity(v) ? "nan" : v.ToString(format, Inv);

        public static void Header(StringBuilder sb, string key, object? value) =>
            sb.Append("H\t").Append(Clean(key, 64)).Append('\t').Append(Clean(Convert.ToString(value, Inv), 400)).Append('\n');

        public static void Entity(StringBuilder sb, EntityRecord r)
        {
            sb.Append("E\t").Append(r.NetId.ToString(Inv)).Append('\t').Append(r.Instance.ToString(Inv)).Append('\t').Append(Clean(r.Prefab))
                .Append('\t').Append(r.Cell.ToString(Inv)).Append('\t').Append(r.World.ToString(Inv)).Append('\t').Append(Clean(r.Kind))
                .Append('\t').Append(r.Registered.ToString(Inv)).Append('\t').Append(F(r.Mass)).Append('\t').Append(F(r.Temperature, "0.#"))
                .Append('\t').Append(r.Holder.ToString(Inv)).Append('\t').Append(Clean(r.HolderPrefab)).Append('\t').Append(r.StorageIndex.ToString(Inv))
                .Append('\t').Append(r.HolderMirrored ? '1' : '0').Append('\t').Append(Clean(r.State)).Append('\n');
        }

        public static void State(StringBuilder sb, SnapshotState s)
        {
            sb.Append("T\t").Append(s.NetId.ToString(Inv)).Append('\t').Append(s.Instance.ToString(Inv)).Append('\t').Append(Clean(s.Prefab));
            AppendFields(sb, s.Fields);
        }

        public static void Storage(StringBuilder sb, SnapshotStorage s)
        {
            sb.Append("S\t").Append(s.Holder.ToString(Inv)).Append('\t').Append(Clean(s.HolderPrefab)).Append('\t').Append(s.Index.ToString(Inv))
                .Append('\t').Append(s.Cell.ToString(Inv)).Append('\t').Append(s.World.ToString(Inv)).Append('\t').Append(s.Count.ToString(Inv))
                .Append('\t').Append(F(s.Mass)).Append('\t').Append(Clean(s.Items, 4000)).Append('\n');
        }

        public static void Minion(StringBuilder sb, SnapshotMinion m)
        {
            sb.Append("M\t").Append(m.NetId.ToString(Inv)).Append('\t').Append(Clean(m.Name, 64)).Append('\t').Append(m.Cell.ToString(Inv))
                .Append('\t').Append(m.World.ToString(Inv));
            AppendFields(sb, m.Fields);
        }

        public static void SyncVar(StringBuilder sb, SnapshotSyncVar v)
        {
            sb.Append("V\t").Append(v.NetId.ToString(Inv)).Append('\t').Append(Clean(v.Type, 80)).Append('\t').Append(v.BehaviourId.ToString(Inv))
                .Append('\t').Append(v.Group.ToString(Inv)).Append('\t').Append(Clean(v.Field, 80)).Append('\t').Append(Clean(v.Value, 120)).Append('\n');
        }

        public static void Cell(StringBuilder sb, CellDigestEntry e) => sb.Append("C\t").Append(e.Format()).Append('\n');

        /// <summary>G record: one client's subscribed interest groups, comma-separated.</summary>
        public static void View(StringBuilder sb, string playerId, IEnumerable<int> groups)
        {
            sb.Append("G\t").Append(Clean(playerId, 64)).Append('\t');
            bool first = true;
            foreach (int g in groups)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(g.ToString(Inv));
            }
            sb.Append('\n');
        }

        public static void CellChunk(StringBuilder sb, SnapshotCellChunk c)
        {
            sb.Append("X\t").Append(c.World.ToString(Inv)).Append('\t').Append(c.ChunkX.ToString(Inv)).Append('\t').Append(c.ChunkY.ToString(Inv)).Append('\t');
            bool first = true;
            foreach (var kv in c.Cells)
            {
                if (!first) sb.Append(' ');
                first = false;
                sb.Append(kv.Key.ToString(Inv)).Append('=').Append(kv.Value);
            }
            sb.Append('\n');
        }

        /// <summary>"element:kg:K" of one cell, the value an X record stores.</summary>
        public static string CellValue(string element, float mass, float temperature) =>
            Clean(element, 40).Replace(' ', '_').Replace('=', '_') + ":" + F(mass, "0.####") + ":" + F(temperature, "0.#");

        private static void AppendFields(StringBuilder sb, IDictionary<string, string> fields)
        {
            foreach (var kv in fields)
                sb.Append('\t').Append(Clean(kv.Key, 48).Replace('=', '_')).Append('=').Append(Clean(kv.Value, 240));
            sb.Append('\n');
        }

        public static void Write(StringBuilder sb, SyncSnapshotDump d)
        {
            sb.Append(Magic).Append('\n');
            foreach (var kv in d.Header) Header(sb, kv.Key, kv.Value);
            foreach (var e in d.Entities) Entity(sb, e);
            foreach (var s in d.States) State(sb, s);
            foreach (var s in d.Storages) Storage(sb, s);
            foreach (var m in d.Minions) Minion(sb, m);
            foreach (var v in d.SyncVars) SyncVar(sb, v);
            foreach (var c in d.Cells) Cell(sb, c);
            foreach (var x in d.CellDetail) CellChunk(sb, x);
            foreach (var v in d.Views) View(sb, v.Key, v.Value);
        }

        public static SyncSnapshotDump Read(TextReader reader)
        {
            var d = new SyncSnapshotDump();
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                if (line.Length < 2 || line[0] == '#') continue;
                if (!TryParseLine(line, d)) d.BadLines++;
            }
            return d;
        }

        public static SyncSnapshotDump Parse(string text)
        {
            using var reader = new StringReader(text ?? "");
            return Read(reader);
        }

        /// <summary>Merges the records of <paramref name="extra"/> into <paramref name="target"/> (a host dump and its cell-detail file).</summary>
        public static void Merge(SyncSnapshotDump target, SyncSnapshotDump extra)
        {
            foreach (var kv in extra.Header) if (!target.Header.ContainsKey(kv.Key)) target.Header[kv.Key] = kv.Value;
            target.Entities.AddRange(extra.Entities);
            target.States.AddRange(extra.States);
            target.Storages.AddRange(extra.Storages);
            target.Minions.AddRange(extra.Minions);
            target.SyncVars.AddRange(extra.SyncVars);
            target.Cells.AddRange(extra.Cells);
            target.CellDetail.AddRange(extra.CellDetail);
            foreach (var v in extra.Views) if (!target.Views.ContainsKey(v.Key)) target.Views[v.Key] = v.Value;
            target.BadLines += extra.BadLines;
        }

        private static bool TryParseLine(string line, SyncSnapshotDump d)
        {
            var c = line.Split('\t');
            try
            {
                switch (c[0])
                {
                    case "H":
                        if (c.Length < 3) return false;
                        d.Header[c[1]] = c[2];
                        return true;
                    case "E":
                        if (c.Length < 15) return false;
                        d.Entities.Add(new EntityRecord
                        {
                            NetId = I(c[1]), Instance = I(c[2]), Prefab = c[3], Cell = I(c[4]), World = I(c[5]), Kind = c[6], Registered = I(c[7]),
                            Mass = Fl(c[8]), Temperature = Fl(c[9]), Holder = I(c[10]), HolderPrefab = c[11], StorageIndex = I(c[12]),
                            HolderMirrored = c[13] == "1", State = c[14],
                        });
                        return true;
                    case "T":
                    {
                        if (c.Length < 4) return false;
                        var s = new SnapshotState { NetId = I(c[1]), Instance = I(c[2]), Prefab = c[3] };
                        ReadFields(c, 4, s.Fields);
                        d.States.Add(s);
                        return true;
                    }
                    case "S":
                        if (c.Length < 9) return false;
                        d.Storages.Add(new SnapshotStorage
                        {
                            Holder = I(c[1]), HolderPrefab = c[2], Index = I(c[3]), Cell = I(c[4]), World = I(c[5]), Count = I(c[6]), Mass = Fl(c[7]), Items = c[8],
                        });
                        return true;
                    case "M":
                    {
                        if (c.Length < 5) return false;
                        var m = new SnapshotMinion { NetId = I(c[1]), Name = c[2], Cell = I(c[3]), World = I(c[4]) };
                        ReadFields(c, 5, m.Fields);
                        d.Minions.Add(m);
                        return true;
                    }
                    case "V":
                        if (c.Length < 7) return false;
                        d.SyncVars.Add(new SnapshotSyncVar { NetId = I(c[1]), Type = c[2], BehaviourId = I(c[3]), Group = I(c[4]), Field = c[5], Value = c[6] });
                        return true;
                    case "C":
                        if (c.Length < 2 || !CellDigestEntry.TryParse(c[1], out var entry)) return false;
                        d.Cells.Add(entry);
                        return true;
                    case "X":
                    {
                        if (c.Length < 4) return false;
                        var x = new SnapshotCellChunk { World = I(c[1]), ChunkX = I(c[2]), ChunkY = I(c[3]) };
                        if (c.Length > 4)
                        {
                            foreach (var part in c[4].Split(' '))
                            {
                                int eq = part.IndexOf('=');
                                if (eq > 0) x.Cells[I(part.Substring(0, eq))] = part.Substring(eq + 1);
                            }
                        }
                        d.CellDetail.Add(x);
                        return true;
                    }
                    case "G":
                    {
                        if (c.Length < 2) return false;
                        var groups = new SortedSet<int>();
                        if (c.Length > 2)
                            foreach (var part in c[2].Split(','))
                                if (part.Length > 0) groups.Add(I(part));
                        d.Views[c[1]] = groups;
                        return true;
                    }
                    default:
                        return true; // a newer record type: skipped, not an error
                }
            }
            catch (FormatException) { return false; }
            catch (OverflowException) { return false; }
        }

        private static void ReadFields(string[] c, int start, IDictionary<string, string> fields)
        {
            for (int i = start; i < c.Length; i++)
            {
                int eq = c[i].IndexOf('=');
                if (eq > 0) fields[c[i].Substring(0, eq)] = c[i].Substring(eq + 1);
            }
        }

        private static int I(string s) => int.Parse(s, NumberStyles.Integer, Inv);

        private static float Fl(string s) => s == "nan" ? float.NaN : float.Parse(s, NumberStyles.Float, Inv);

        public static byte[] Compress(string text)
        {
            var bytes = new UTF8Encoding(false).GetBytes(text ?? "");
            using var ms = new MemoryStream(bytes.Length / 4 + 64);
            using (var gz = new GZipStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                gz.Write(bytes, 0, bytes.Length);
            return ms.ToArray();
        }

        /// <summary>Decompresses a dump; throws <see cref="InvalidDataException"/> past <paramref name="maxChars"/>.</summary>
        public static string Decompress(byte[] data, int maxChars = MaxTextChars)
        {
            using var input = new MemoryStream(data ?? Array.Empty<byte>(), false);
            using var gz = new GZipStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(gz, new UTF8Encoding(false));
            var sb = new StringBuilder();
            var buffer = new char[16384];
            int read;
            while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (sb.Length + read > maxChars) throw new InvalidDataException("snapshot dump too large");
                sb.Append(buffer, 0, read);
            }
            return sb.ToString();
        }
    }
}
