#nullable enable
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Shared.Diagnostics
{
    /// <summary>Human-readable text of a <see cref="SyncSnapshotDiffReport"/>: summary, top categories, then one section per kind of data.</summary>
    public static class SyncSnapshotReport
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        /// <summary>
        /// One line per client. The first fifteen keys keep their names; stateDiff / storageDiff / syncVarDiff now count
        /// only what the client should agree on (in view, beyond the reconciliation step); what is left out is counted by
        /// the keys after detailCells.
        /// </summary>
        public static string Summary(SyncSnapshotDiffReport r) => string.Format(Inv,
            "client={0} missingOnClient={1} extraOnClient={2} netIdMismatch={3} prefabMismatch={4} kindMismatch={5} storedItemDiff={6} stateDiff={7} storageDiff={8} dupeDiff={9} syncVarDiff={10} syncVarHostOnly={11} cellChunksDrifted={12}/{13} detailCells={14} clockLead={15} helpers={16} stateOutOfView={17} syncVarOutOfView={18} storageWithinStep={19} massWithinStep={20} view={21}",
            r.ClientName, r.MissingOnClient, r.ExtraOnClient, r.NetIdMismatch, r.PrefabMismatch, r.KindMismatch, r.StoredDiff, r.States.Count,
            r.Storages.Count, r.Minions.Count, r.SyncVars.Count, r.SyncVarsHostOnly, r.CellChunksDrifted, r.Cells.Matched, r.DetailCellMismatches,
            r.ClockLeadSeconds.HasValue ? r.ClockLeadSeconds.Value.ToString("+0.00;-0.00;0", Inv) + "s" : "?", r.Entities.Helpers,
            r.StatesOutOfView, r.SyncVarsOutOfView, r.StorageDrift.Count, r.MassWithinStep, r.View.Exact ? "exact" : "approx");

        /// <summary>A clock lead of at least this many seconds is a top category (rounded seconds as its count).</summary>
        public const double ClockCategorySeconds = 1.0;

        /// <summary>Counts per (section, field or kind, prefab), largest first.</summary>
        public static List<KeyValuePair<string, int>> TopCategories(SyncSnapshotDiffReport r, int max)
        {
            var counts = new Dictionary<string, int>();
            void Add(string key) { counts.TryGetValue(key, out int n); counts[key] = n + 1; }
            if (r.ClockLeadSeconds.HasValue && System.Math.Abs(r.ClockLeadSeconds.Value) >= ClockCategorySeconds)
                counts[r.ClockLeadSeconds.Value > 0 ? "clock client ahead (s)" : "clock client behind (s)"] = (int)System.Math.Round(System.Math.Abs(r.ClockLeadSeconds.Value));
            foreach (var e in r.Entities.Entries)
            {
                if (e.Kind == EntityDiffKind.Moved || e.InFlight || e.Helper || e.Empty || SyncSnapshotDiff.IsMassWithinStep(e)) continue;
                string kind = e.Kind switch
                {
                    EntityDiffKind.HostOnly => e.Internal ? "stored-missing-on-client" : "missing-on-client",
                    EntityDiffKind.ClientOnly => e.Internal ? "stored-extra-on-client" : "extra-on-client",
                    EntityDiffKind.IdMismatch => "netid-mismatch",
                    _ => e.Kind.ToString(),
                };
                Add("object " + kind + " " + e.Prefab);
            }
            foreach (var d in r.States) Add("state " + d.Field + " " + d.Prefab);
            foreach (var d in r.Storages) Add("storage " + d.Kind + " " + d.HolderPrefab);
            foreach (var d in r.Minions) Add("dupe " + (d.Field.StartsWith("eq.", System.StringComparison.Ordinal) ? "equipment" : d.Field.StartsWith("own.", System.StringComparison.Ordinal) ? "assignment" : d.Field));
            foreach (var d in r.SyncVars) Add("syncvar " + d.Prefab + "." + d.Field);
            foreach (var w in r.Cells.Worlds)
                if (w.ElementMismatch > 0 || w.SolidMismatch > 0) counts["cells w" + w.World.ToString(Inv) + " element/solid chunks"] = w.ElementMismatch + w.SolidMismatch;
            return counts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, System.StringComparer.Ordinal).Take(max).ToList();
        }

        public static List<string> Format(SyncSnapshotDiffReport r, SyncSnapshotDump host, SyncSnapshotDump client, int maxDetail)
        {
            var lines = new List<string>
            {
                "==== " + r.HostName + " vs " + r.ClientName + " ====",
                "SUMMARY " + Summary(r),
                string.Format(Inv, "  host: cycle={0} time={1} paused={2} ready={3} objects={4} | client: cycle={5} time={6} paused={7} ready={8} objects={9} settleMs={10} pendingDrops={11}",
                    host.Get("cycle"), host.Get("time"), host.Get("paused"), host.Get("ready", "1"), host.Entities.Count,
                    client.Get("cycle"), client.Get("time"), client.Get("paused"), client.Get("ready"), client.Entities.Count, client.Get("settleMs"), client.Get("deferredDrops")),
                "  clock: client " + (r.ClockLeadSeconds.HasValue ? r.ClockLeadSeconds.Value.ToString("+0.00;-0.00;0", Inv) + " s against the host" : "time unknown")
                    + (client.Get("clockSync").Length > 0 ? " (" + client.Get("clockSync") + ")" : ""),
                "  view: " + r.View.Describe() + "; out of view (stale by design, not in the counts above): states=" + r.StatesOutOfView.ToString(Inv)
                    + " syncvars=" + r.SyncVarsOutOfView.ToString(Inv),
                "TOP CATEGORIES",
            };
            foreach (var kv in TopCategories(r, 20)) lines.Add(string.Format(Inv, "  {0,6}  {1}", kv.Value, kv.Key));

            lines.Add("[OBJECTS] (missing = host only, extra = client only; carried items and storage-internal items are counted apart)");
            lines.AddRange(EntityOrigin.Format(r.Entities, maxDetail).Select(l => "  " + l.TrimStart()));

            lines.Add(string.Format(Inv, "[OBJECT STATE] compared={0} differences={1} outOfView={2} (anim/mode/meters of objects in chunks the client is not subscribed to)",
                r.StatesCompared, r.States.Count, r.StatesOutOfView));
            if (r.StatesOutOfViewByField.Count > 0)
                lines.Add("  OUTOFVIEW " + string.Join(" ", r.StatesOutOfViewByField.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, System.StringComparer.Ordinal).Select(kv => kv.Key + "=" + kv.Value)));
            foreach (var g in r.States.GroupBy(d => d.Field).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, System.StringComparer.Ordinal))
                lines.Add(string.Format(Inv, "  FIELD {0} x{1} :: {2}", g.Key, g.Count(), string.Join(" ", g.GroupBy(d => d.Prefab).OrderByDescending(p => p.Count()).Take(6).Select(p => p.Key + "=" + p.Count()))));
            foreach (var d in r.States.Take(maxDetail))
                lines.Add(string.Format(Inv, "  DETAIL {0}#{1} {2}: host={3} client={4}", d.Prefab, d.NetId, d.Field, d.Host, d.Client));

            lines.Add(string.Format(Inv, "[STORAGES] compared={0} differences={1} withinStep={2} (within-step drift is left to the next reconciliation, listed apart)",
                r.StoragesCompared, r.Storages.Count, r.StorageDrift.Count));
            foreach (var g in r.Storages.GroupBy(d => d.Kind + " " + d.HolderPrefab).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, System.StringComparer.Ordinal).Take(20))
                lines.Add(string.Format(Inv, "  {0} x{1}", g.Key, g.Count()));
            foreach (var d in r.Storages.Take(maxDetail))
                lines.Add(string.Format(Inv, "  DETAIL {0} {1} {2} w{3} cell={4}: host={5} | client={6}", d.Kind, d.HolderPrefab, d.Key, d.World, d.Cell, d.Host, d.Client));
            if (r.StorageDrift.Count > 0)
                lines.Add("  DRIFT " + string.Join(" ", r.StorageDrift.GroupBy(d => d.HolderPrefab).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, System.StringComparer.Ordinal).Take(12).Select(g => g.Key + "=" + g.Count())));

            lines.Add(string.Format(Inv, "[DUPLICANTS] compared={0} hostOnly={1} clientOnly={2} differences={3}", r.MinionsCompared, r.MinionsHostOnly, r.MinionsClientOnly, r.Minions.Count));
            foreach (var d in r.Minions.Take(maxDetail))
                lines.Add(string.Format(Inv, "  DETAIL {0}#{1} {2}: host={3} client={4}", d.Prefab, d.NetId, d.Field, d.Host, d.Client));

            lines.Add(string.Format(Inv, "[SYNCVARS] compared={0} differences={1} hostOnly={2} clientOnly={3} outOfView={4} (a client only gets SyncVars of the interest groups it subscribes to)",
                r.SyncVarsCompared, r.SyncVars.Count, r.SyncVarsHostOnly, r.SyncVarsClientOnly, r.SyncVarsOutOfView));
            if (r.SyncVarsOutOfViewByType.Count > 0)
                lines.Add("  OUTOFVIEW " + string.Join(" ", r.SyncVarsOutOfViewByType.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, System.StringComparer.Ordinal).Take(12).Select(kv => kv.Key + "=" + kv.Value)));
            foreach (var g in r.SyncVars.GroupBy(d => d.Prefab + "." + d.Field).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, System.StringComparer.Ordinal).Take(20))
                lines.Add(string.Format(Inv, "  FIELD {0} x{1}", g.Key, g.Count()));
            if (r.SyncVarsHostOnlyByType.Count > 0)
                lines.Add("  HOSTONLY " + string.Join(" ", r.SyncVarsHostOnlyByType.OrderByDescending(kv => kv.Value).Take(12).Select(kv => kv.Key + "=" + kv.Value)));
            foreach (var d in r.SyncVars.Take(maxDetail))
                lines.Add(string.Format(Inv, "  DETAIL {0}#{1} {2}: host={3} client={4}", d.Prefab, d.NetId, d.Field, d.Host, d.Client));

            var c = r.Cells;
            lines.Add("[CELLS] " + c.Summary());
            foreach (var w in c.Worlds)
                lines.Add(string.Format(Inv, "  WORLD w{0} chunks={1} elementMismatch={2} solidMismatch={3} massError={4:0.####}% tempErrorMean={5:0.###}K",
                    w.World, w.Chunks, w.ElementMismatch, w.SolidMismatch, w.MassErrorPercent, w.TemperatureErrorMeanK));
            foreach (var d in c.ElementMismatches.Take(maxDetail))
                lines.Add(string.Format(Inv, "  CHUNK w{0} ({1},{2}) cells {3},{4}..{5},{6} element={7} solid={8} mass {9:0.#}/{10:0.#}kg",
                    d.World, d.ChunkX, d.ChunkY, d.ChunkX * EntityDigestChunk, d.ChunkY * EntityDigestChunk, d.ChunkX * EntityDigestChunk + EntityDigestChunk - 1,
                    d.ChunkY * EntityDigestChunk + EntityDigestChunk - 1, d.ElementMatch ? "same" : "DIFF", d.SolidMatch ? "same" : "DIFF", d.HostMass, d.ClientMass));
            foreach (var d in c.WorstMass.Take(10))
                lines.Add(string.Format(Inv, "  MASS w{0} ({1},{2}) host={3:0.#}kg client={4:0.#}kg error={5:0.###}%", d.World, d.ChunkX, d.ChunkY, d.HostMass, d.ClientMass, d.MassErrorPercent));
            foreach (var d in c.WorstTemperature.Take(10))
                lines.Add(string.Format(Inv, "  TEMP w{0} ({1},{2}) host={3:0.#}K client={4:0.#}K", d.World, d.ChunkX, d.ChunkY, d.HostTemperature, d.ClientTemperature));
            lines.Add(string.Format(Inv, "  DETAIL CELLS chunks={0} mismatched cells={1} (element:kg:K, cell = y*width+x)", r.DetailChunksCompared, r.DetailCellMismatches));
            foreach (var g in r.CellDetail.GroupBy(d => (d.World, d.ChunkX, d.ChunkY)).Take(maxDetail))
                lines.Add(string.Format(Inv, "  CELLS w{0} ({1},{2}) x{3}: {4}", g.Key.World, g.Key.ChunkX, g.Key.ChunkY, g.Count(),
                    string.Join("; ", g.Take(6).Select(d => d.Cell.ToString(Inv) + " host=" + d.Host + " client=" + d.Client))));
            return lines;
        }

        private const int EntityDigestChunk = Shared.Sync.EntityDigest.ChunkSize;
    }
}
