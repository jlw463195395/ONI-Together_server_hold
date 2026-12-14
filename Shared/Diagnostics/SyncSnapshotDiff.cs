#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Shared.Sync;

namespace Shared.Diagnostics
{
    /// <summary>One value both sides have but disagree on (object state, duplicant equipment, SyncVar).</summary>
    public sealed class SnapshotFieldDiff
    {
        public int NetId;
        public string Prefab = "";
        public string Field = "";
        public string Host = "";
        public string Client = "";
    }

    public sealed class SnapshotStorageDiff
    {
        public string Key = "";
        public string HolderPrefab = "";
        public int Cell = -1, World = -1;

        /// <summary>missing (host only), extra (client only) or content.</summary>
        public string Kind = "";
        public string Host = "";
        public string Client = "";
    }

    public sealed class SnapshotCellDiff
    {
        public int World, ChunkX, ChunkY, Cell;
        public string Host = "";
        public string Client = "";
    }

    public sealed class SyncSnapshotDiffReport
    {
        public string HostName = "host", ClientName = "client";
        public EntityDiffReport Entities = new EntityDiffReport();
        public readonly List<SnapshotFieldDiff> States = new List<SnapshotFieldDiff>();
        public readonly List<SnapshotFieldDiff> Minions = new List<SnapshotFieldDiff>();
        public readonly List<SnapshotFieldDiff> SyncVars = new List<SnapshotFieldDiff>();
        public readonly List<SnapshotStorageDiff> Storages = new List<SnapshotStorageDiff>();
        public readonly List<SnapshotCellDiff> CellDetail = new List<SnapshotCellDiff>();
        public CellDigestReport Cells = new CellDigestReport();
        public int StatesCompared, MinionsCompared, SyncVarsCompared, StoragesCompared, DetailChunksCompared, DetailCellMismatches;
        public int SyncVarsHostOnly, SyncVarsClientOnly, MinionsHostOnly, MinionsClientOnly;
        public readonly Dictionary<string, int> SyncVarsHostOnlyByType = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>What the client was subscribed to; differences outside it are counted apart (stale by design).</summary>
        public SyncSnapshotView View = new SyncSnapshotView(null, -1, 0);

        /// <summary>Client GameClock minus host GameClock in seconds (null when a header lacks the time).</summary>
        public double? ClockLeadSeconds;

        /// <summary>Visual state (anim, mode, meters) of objects in chunks the client is not subscribed to.</summary>
        public int StatesOutOfView;
        public readonly Dictionary<string, int> StatesOutOfViewByField = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>SyncVars of chunk groups the client is not subscribed to.</summary>
        public int SyncVarsOutOfView;
        public readonly Dictionary<string, int> SyncVarsOutOfViewByType = new Dictionary<string, int>(StringComparer.Ordinal);

        /// <summary>Storages that differ only inside the reconciliation's mass step (about 19 %), which it leaves alone.</summary>
        public readonly List<SnapshotStorageDiff> StorageDrift = new List<SnapshotStorageDiff>();

        /// <summary>Matched objects whose masses differ inside one mass step (a pile that grew by a little).</summary>
        public int MassWithinStep => Entities.Entries.Count(SyncSnapshotDiff.IsMassWithinStep);

        private bool Counts(EntityDiffEntry e) => !e.InFlight && !e.Internal && !e.Helper && !e.Empty;
        public int MissingOnClient => Entities.Entries.Count(e => e.Kind == EntityDiffKind.HostOnly && Counts(e));
        public int ExtraOnClient => Entities.Entries.Count(e => e.Kind == EntityDiffKind.ClientOnly && Counts(e));
        public int NetIdMismatch => Entities.Count(EntityDiffKind.IdMismatch);
        public int PrefabMismatch => Entities.Count(EntityDiffKind.PrefabMismatch);
        public int KindMismatch => Entities.Entries.Count(e => e.Kind == EntityDiffKind.StateMismatch && !e.InFlight);
        public int StoredDiff => Entities.Internal;
        public int CellChunksDrifted => Cells.DriftChunks;
    }

    /// <summary>
    /// Compares a host dump with one client dump of the same snapshot: objects (via <see cref="EntityDiff"/>), object
    /// states by NetId, storages by holder, duplicant equipment, SyncVar values, cell digests per world and chunk,
    /// and every cell of the chunks both sides dumped in full.
    /// </summary>
    public static class SyncSnapshotDiff
    {
        public static SyncSnapshotDiffReport Compare(SyncSnapshotDump host, SyncSnapshotDump client, int worst = 20)
        {
            var r = new SyncSnapshotDiffReport
            {
                HostName = host.Get("name", "host"),
                ClientName = client.Get("name", "client"),
                Entities = EntityDiff.Compare(host.Entities, client.Entities),
                Cells = CellDigestCompare.Compare(host.Cells, client.Cells, worst),
                View = SyncSnapshotView.For(host, client),
                ClockLeadSeconds = ClockLead(host, client),
            };
            CompareStates(r, host, client);
            CompareMinions(r, host, client);
            CompareStorages(r, host, client);
            CompareSyncVars(r, host, client);
            CompareCellDetail(r, host, client);
            return r;
        }

        /// <summary>Client GameClock time minus the host's (both from the "time" header).</summary>
        public static double? ClockLead(SyncSnapshotDump host, SyncSnapshotDump client)
        {
            if (!double.TryParse(host.Get("time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var h)
                || !double.TryParse(client.Get("time"), NumberStyles.Float, CultureInfo.InvariantCulture, out var c))
                return null;
            return c - h;
        }

        /// <summary>A matched object whose mass differs, but inside the coarse step the reconciliation compares.</summary>
        public static bool IsMassWithinStep(EntityDiffEntry e) =>
            e.Kind == EntityDiffKind.MassMismatch && e.Host != null && e.Client != null && StorageDigest.SameStep(e.Host.Mass, e.Client.Mass);

        /// <summary>
        /// State fields a client only keeps fresh for chunks it is subscribed to (anim resync requests, OxySync meters);
        /// assignment, priority, enable buttons, doors and suits arrive by packets wherever the object is.
        /// </summary>
        public static bool IsViewportField(string field) =>
            field == "anim" || field == "mode" || field.StartsWith("m.", StringComparison.Ordinal);

        /// <summary>
        /// A sub-animation ("m." field, "anim@position") playing the same anim at another point. Only meters ("meter*")
        /// and transfer arms ("arm") encode a level or an angle in the position; for every other anim it is playback time,
        /// which differs between machines (a dedicated server does not advance it at all: doors "closed@0" on the host,
        /// "closed@2.97" on the client). These were about 90 % of the meter differences in snapshot c366.
        /// </summary>
        public static bool SamePlayback(string field, string? a, string? b)
        {
            if (a == null || b == null || !field.StartsWith("m.", StringComparison.Ordinal)) return false;
            int ia = a.LastIndexOf('@'), ib = b.LastIndexOf('@');
            if (ia <= 0 || ib <= 0 || ia != ib || string.CompareOrdinal(a, 0, b, 0, ia) != 0) return false;
            string anim = a.Substring(0, ia);
            return !anim.StartsWith("meter", StringComparison.Ordinal) && anim != "arm";
        }

        /// <summary>Equal, or both numbers within 0.01 absolute or 1 % relative.</summary>
        public static bool SameValue(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.Ordinal)) return true;
            if (double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                && double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out var y))
            {
                double d = Math.Abs(x - y);
                return d <= 0.01 || d <= 0.01 * Math.Max(Math.Abs(x), Math.Abs(y));
            }
            return false;
        }

        private static Dictionary<int, T> Unique<T>(IEnumerable<T> items, Func<T, int> id)
        {
            var map = new Dictionary<int, T>();
            var dup = new HashSet<int>();
            foreach (var item in items)
            {
                int key = id(item);
                if (key == 0 || dup.Contains(key)) continue;
                if (map.ContainsKey(key)) { map.Remove(key); dup.Add(key); continue; }
                map[key] = item;
            }
            return map;
        }

        private static void CompareFields(List<SnapshotFieldDiff> into, int netId, string prefab, IDictionary<string, string> h, IDictionary<string, string> c, string prefix = "")
        {
            foreach (var key in h.Keys.Union(c.Keys).OrderBy(k => k, StringComparer.Ordinal))
            {
                h.TryGetValue(key, out var hv);
                c.TryGetValue(key, out var cv);
                if (SameValue(hv ?? "", cv ?? "") || SamePlayback(key, hv, cv)) continue;
                into.Add(new SnapshotFieldDiff { NetId = netId, Prefab = prefab, Field = prefix + key, Host = hv ?? "(none)", Client = cv ?? "(none)" });
            }
        }

        private static void CompareStates(SyncSnapshotDiffReport r, SyncSnapshotDump host, SyncSnapshotDump client)
        {
            // A side writes a state record only when it has something to say (default values are left out), so an
            // object both sides have (one NetId, one prefab) is compared with an empty record standing in for a missing one.
            var he = Unique(host.Entities, e => e.NetId);
            var ce = Unique(client.Entities, e => e.NetId);
            var hs = Unique(host.States, s => s.NetId);
            var cs = Unique(client.States, s => s.NetId);
            var empty = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var found = new List<SnapshotFieldDiff>();
            foreach (int id in hs.Keys.Union(cs.Keys).OrderBy(k => k))
            {
                if (!he.TryGetValue(id, out var h) || !ce.TryGetValue(id, out var c) || h.Prefab != c.Prefab) continue;
                hs.TryGetValue(id, out var hState);
                cs.TryGetValue(id, out var cState);
                r.StatesCompared++;
                found.Clear();
                CompareFields(found, id, h.Prefab, hState?.Fields ?? empty, cState?.Fields ?? empty);
                bool inView = r.View.CoversCell(h.World, h.Cell);
                foreach (var d in found)
                {
                    if (inView || !IsViewportField(d.Field)) { r.States.Add(d); continue; }
                    r.StatesOutOfView++;
                    string key = d.Field.StartsWith("m.", StringComparison.Ordinal) ? "meters" : d.Field;
                    r.StatesOutOfViewByField.TryGetValue(key, out int n);
                    r.StatesOutOfViewByField[key] = n + 1;
                }
            }
        }

        private static void CompareMinions(SyncSnapshotDiffReport r, SyncSnapshotDump host, SyncSnapshotDump client)
        {
            var byId = Unique(client.Minions, m => m.NetId);
            var byName = client.Minions.GroupBy(m => m.Name).Where(g => g.Count() == 1).ToDictionary(g => g.Key, g => g.First());
            var matched = new HashSet<SnapshotMinion>();
            foreach (var h in host.Minions)
            {
                if (!byId.TryGetValue(h.NetId, out var c) && !byName.TryGetValue(h.Name, out c)) { r.MinionsHostOnly++; continue; }
                if (!matched.Add(c)) continue;
                r.MinionsCompared++;
                if (c.NetId != h.NetId) r.Minions.Add(new SnapshotFieldDiff { NetId = h.NetId, Prefab = h.Name, Field = "netId", Host = h.NetId.ToString(CultureInfo.InvariantCulture), Client = c.NetId.ToString(CultureInfo.InvariantCulture) });
                if (c.World != h.World) r.Minions.Add(new SnapshotFieldDiff { NetId = h.NetId, Prefab = h.Name, Field = "world", Host = h.World.ToString(CultureInfo.InvariantCulture), Client = c.World.ToString(CultureInfo.InvariantCulture) });
                CompareFields(r.Minions, h.NetId, h.Name, h.Fields, c.Fields);
            }
            r.MinionsClientOnly = client.Minions.Count(m => !matched.Contains(m));
        }

        /// <summary>Per-prefab totals of a storage's "prefab#netId:kg;..." item list.</summary>
        public static SortedDictionary<string, double> ItemTotals(string items)
        {
            var totals = new SortedDictionary<string, double>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(items)) return totals;
            foreach (var part in items.Split(';'))
            {
                if (part.Length == 0) continue;
                int hash = part.IndexOf('#');
                int colon = part.LastIndexOf(':');
                string prefab = hash > 0 ? part.Substring(0, hash) : colon > 0 ? part.Substring(0, colon) : part;
                double kg = colon > 0 && double.TryParse(part.Substring(colon + 1), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;
                totals.TryGetValue(prefab, out var sum);
                totals[prefab] = sum + kg;
            }
            return totals;
        }

        /// <summary>The totals without prefabs that hold no mass (the dump rounds to grams).</summary>
        public static SortedDictionary<string, double> WithoutEmpty(SortedDictionary<string, double> totals)
        {
            foreach (var key in totals.Where(t => t.Value <= 0).Select(t => t.Key).ToList())
                totals.Remove(key);
            return totals;
        }

        private static string Describe(SortedDictionary<string, double> totals) =>
            totals.Count == 0 ? "(empty)" : string.Join(" ", totals.Select(t => t.Key + "=" + t.Value.ToString("0.###", CultureInfo.InvariantCulture)));

        private static void CompareStorages(SyncSnapshotDiffReport r, SyncSnapshotDump host, SyncSnapshotDump client)
        {
            var cs = new Dictionary<string, SnapshotStorage>(StringComparer.Ordinal);
            foreach (var c in client.Storages) cs[c.Key] = c;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in host.Storages)
            {
                string key = h.Key;
                if (!seen.Add(key)) continue;
                if (!cs.TryGetValue(key, out var c))
                {
                    if (h.Count > 0) r.Storages.Add(new SnapshotStorageDiff { Key = key, HolderPrefab = h.HolderPrefab, Cell = h.Cell, World = h.World, Kind = "missing", Host = Describe(ItemTotals(h.Items)), Client = "(no storage)" });
                    continue;
                }
                r.StoragesCompared++;
                // Empty chunks a building keeps for reuse (KeepZeroMassObject) are not reconciled: a host "DirtyWater=0"
                // the client never had is no difference (WashSink, pumps, vents, toilets in snapshot c366).
                var ht = WithoutEmpty(ItemTotals(h.Items));
                var ct = WithoutEmpty(ItemTotals(c.Items));
                bool sameKeys = ht.Keys.SequenceEqual(ct.Keys);
                bool differs = !sameKeys || ht.Any(t => EntityDiff.MassDiffers((float)t.Value, (float)ct[t.Key]));
                if (!differs) continue;
                var diff = new SnapshotStorageDiff { Key = key, HolderPrefab = h.HolderPrefab, Cell = h.Cell, World = h.World, Kind = "content", Host = Describe(ht), Client = Describe(ct) };
                if (sameKeys && ht.All(t => StorageDigest.SameStep((float)t.Value, (float)ct[t.Key])))
                {
                    diff.Kind = "drift";
                    r.StorageDrift.Add(diff);
                }
                else r.Storages.Add(diff);
            }
            foreach (var c in client.Storages)
                if (!seen.Contains(c.Key) && c.Count > 0)
                {
                    seen.Add(c.Key);
                    r.Storages.Add(new SnapshotStorageDiff { Key = c.Key, HolderPrefab = c.HolderPrefab, Cell = c.Cell, World = c.World, Kind = "extra", Host = "(no storage)", Client = Describe(ItemTotals(c.Items)) });
                }
        }

        private static void CompareSyncVars(SyncSnapshotDiffReport r, SyncSnapshotDump host, SyncSnapshotDump client)
        {
            var cs = new Dictionary<string, SnapshotSyncVar>(StringComparer.Ordinal);
            foreach (var c in client.SyncVars) cs[c.Key] = c;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var h in host.SyncVars)
            {
                if (!seen.Add(h.Key)) continue;
                if (!cs.TryGetValue(h.Key, out var c))
                {
                    r.SyncVarsHostOnly++;
                    r.SyncVarsHostOnlyByType.TryGetValue(h.Type, out int n);
                    r.SyncVarsHostOnlyByType[h.Type] = n + 1;
                    continue;
                }
                r.SyncVarsCompared++;
                if (SameValue(h.Value, c.Value)) continue;
                if (!r.View.Covers(h.Group))
                {
                    r.SyncVarsOutOfView++;
                    string type = h.Type + "." + h.Field;
                    r.SyncVarsOutOfViewByType.TryGetValue(type, out int n);
                    r.SyncVarsOutOfViewByType[type] = n + 1;
                    continue;
                }
                r.SyncVars.Add(new SnapshotFieldDiff { NetId = h.NetId, Prefab = h.Type, Field = h.Field + (h.Group != -1 ? " g" + h.Group.ToString(CultureInfo.InvariantCulture) : ""), Host = h.Value, Client = c.Value });
            }
            r.SyncVarsClientOnly = client.SyncVars.Count(c => !seen.Contains(c.Key));
        }

        private static void CompareCellDetail(SyncSnapshotDiffReport r, SyncSnapshotDump host, SyncSnapshotDump client)
        {
            var hostChunks = new Dictionary<int, SnapshotCellChunk>();
            foreach (var x in host.CellDetail) hostChunks[SnapshotDetailChunks.Pack(x.World, x.ChunkX, x.ChunkY)] = x;
            foreach (var c in client.CellDetail)
            {
                if (!hostChunks.TryGetValue(SnapshotDetailChunks.Pack(c.World, c.ChunkX, c.ChunkY), out var h)) continue;
                r.DetailChunksCompared++;
                foreach (int cell in h.Cells.Keys.Union(c.Cells.Keys).OrderBy(k => k))
                {
                    h.Cells.TryGetValue(cell, out var hv);
                    c.Cells.TryGetValue(cell, out var cv);
                    if (SameCell(hv, cv)) continue;
                    r.DetailCellMismatches++;
                    r.CellDetail.Add(new SnapshotCellDiff { World = c.World, ChunkX = c.ChunkX, ChunkY = c.ChunkY, Cell = cell, Host = hv ?? "(none)", Client = cv ?? "(none)" });
                }
            }
        }

        /// <summary>Same element, mass within 1 % (or 1 g) and temperature within 1 K.</summary>
        public static bool SameCell(string? a, string? b)
        {
            if (a == null || b == null) return a == b;
            if (a == b) return true;
            var x = a.Split(':');
            var y = b.Split(':');
            if (x.Length != 3 || y.Length != 3 || x[0] != y[0]) return false;
            if (!float.TryParse(x[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var mx) || !float.TryParse(y[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var my)) return false;
            if (!float.TryParse(x[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var tx) || !float.TryParse(y[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var ty)) return false;
            return !EntityDiff.MassDiffers(mx, my) && Math.Abs(tx - ty) <= 1.0f;
        }
    }
}
