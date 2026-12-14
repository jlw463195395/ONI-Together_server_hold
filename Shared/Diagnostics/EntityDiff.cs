using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Shared.Diagnostics
{
    public enum EntityDiffKind
    {
        /// <summary>Only the host has the object, nothing alike is on the client.</summary>
        HostOnly,
        ClientOnly,
        /// <summary>Same prefab in the same place (cell or holder) under different NetIds.</summary>
        IdMismatch,
        /// <summary>Different prefabs: one NetId, or one cell holding a building or construction site.</summary>
        PrefabMismatch,
        /// <summary>Same NetId, other kind (lying vs stored, ...).</summary>
        StateMismatch,
        /// <summary>Same NetId, mass differs by more than 1 % and 1 g.</summary>
        MassMismatch,
        /// <summary>Same NetId, other cell (informational: falling items).</summary>
        Moved,
        /// <summary>Live object whose NetId the registry does not resolve to it (the census misses it).</summary>
        HostUnregistered,
        ClientUnregistered,
    }

    public sealed class EntityDiffEntry
    {
        public EntityDiffKind Kind;
        public EntityRecord? Host;
        public EntityRecord? Client;
        public string Origin = "";

        /// <summary>The difference is expected to settle by itself (an item a dupe is carrying).</summary>
        public bool InFlight;

        /// <summary>An item in a storage (any storage: the storage reconciliation covers them all) that one side lacks.</summary>
        public bool Internal;

        /// <summary>An invisible chore helper (SleepLocator and the like): clients run the chore monitors that create them.</summary>
        public bool Helper;

        /// <summary>A stored chunk without mass (kept for reuse, PrimaryElement.KeepZeroMassObject): not reconciled.</summary>
        public bool Empty;

        public string Prefab => Host?.Prefab ?? Client?.Prefab ?? "";

        /// <summary>The stored record of the entry (host first), or null when neither side has it in a storage.</summary>
        public EntityRecord? Stored => Host != null && Host.Kind == "stored" ? Host : Client != null && Client.Kind == "stored" ? Client : null;
    }

    public sealed class EntityDiffReport
    {
        public int HostLive, ClientLive, HostRegistered, ClientRegistered, Matched;
        public readonly List<EntityDiffEntry> Entries = new List<EntityDiffEntry>();

        public int Count(EntityDiffKind kind) => Entries.Count(e => e.Kind == kind);

        /// <summary>Entries where the worlds disagree about which objects exist, minus in-flight, stored, helper and empty ones.</summary>
        public int Divergent => Entries.Count(e => IsDivergence(e.Kind) && !e.InFlight && !e.Internal && !e.Helper && !e.Empty);

        public int InFlight => Entries.Count(e => IsDivergence(e.Kind) && e.InFlight);

        /// <summary>Stored items one side lacks: what the storage reconciliation must bring to 0.</summary>
        public int Internal => Entries.Count(e => IsDivergence(e.Kind) && e.Internal && !e.InFlight && !e.Helper && !e.Empty);

        public int Helpers => Entries.Count(e => IsDivergence(e.Kind) && e.Helper);

        public int EmptyStored => Entries.Count(e => IsDivergence(e.Kind) && e.Empty);

        /// <summary>Stored items both sides have under different NetIds.</summary>
        public int StoredIdMismatch => Entries.Count(e => e.Kind == EntityDiffKind.IdMismatch && e.Stored != null);

        /// <summary>Stored items whose masses differ by more than the reconciliation's mass step (about 19 %).</summary>
        public int StoredMassMismatch => Entries.Count(IsStoredMassBeyondStep);

        public static bool IsStoredMassBeyondStep(EntityDiffEntry e) =>
            e.Kind == EntityDiffKind.MassMismatch && e.Host != null && e.Client != null && e.Host.Kind == "stored"
            && !Shared.Sync.StorageDigest.SameStep(e.Host.Mass, e.Client.Mass);

        public static bool IsDivergence(EntityDiffKind kind) =>
            kind is EntityDiffKind.HostOnly or EntityDiffKind.ClientOnly or EntityDiffKind.PrefabMismatch
                or EntityDiffKind.StateMismatch or EntityDiffKind.HostUnregistered or EntityDiffKind.ClientUnregistered;
    }

    /// <summary>
    /// Pairs a host dump with a client dump: by NetId first, then by prefab and place (different
    /// NetIds), then structures by cell (a site the host finished). What is left exists on one side
    /// only. With the journals each difference gets a likely origin (sent but never dispatched,
    /// removed by a packet, spawned without a packet, ...).
    /// </summary>
    public static class EntityDiff
    {
        public static EntityDiffReport Compare(IReadOnlyList<EntityRecord> host, IReadOnlyList<EntityRecord> client,
            IReadOnlyList<JournalEvent>? hostJournal = null, IReadOnlyList<JournalEvent>? clientJournal = null)
        {
            var report = new EntityDiffReport
            {
                HostLive = host.Count,
                ClientLive = client.Count,
                HostRegistered = host.Count(r => r.Registered == 1),
                ClientRegistered = client.Count(r => r.Registered == 1),
            };

            var hostLeft = new List<EntityRecord>();
            var clientLeft = new List<EntityRecord>();
            var hostById = GroupById(host, hostLeft);
            var clientById = GroupById(client, clientLeft);
            foreach (var pair in hostById)
            {
                if (!clientById.TryGetValue(pair.Key, out var candidates))
                {
                    hostLeft.AddRange(pair.Value);
                    continue;
                }
                foreach (var h in pair.Value)
                {
                    if (candidates.Count == 0) { hostLeft.Add(h); continue; }
                    int best = BestMatch(h, candidates);
                    var c = candidates[best];
                    candidates.RemoveAt(best);
                    report.Matched++;
                    CompareMatched(report, h, c);
                }
            }
            foreach (var rest in clientById.Values)
                clientLeft.AddRange(rest);

            PairReplicatedStorage(report, hostLeft, clientLeft);
            PairLeftovers(report, hostLeft, clientLeft, r => r.Prefab + "|" + Place(r), EntityDiffKind.IdMismatch);
            PairLeftovers(report, hostLeft, clientLeft, r => IsStructure(r) ? "cell|" + r.Cell : null, EntityDiffKind.PrefabMismatch);
            foreach (var h in hostLeft)
                report.Entries.Add(new EntityDiffEntry { Kind = EntityDiffKind.HostOnly, Host = h, InFlight = h.Kind == "carried", Internal = IsInternal(h), Helper = IsHelper(h), Empty = IsEmptyStored(h) });
            foreach (var c in clientLeft)
                report.Entries.Add(new EntityDiffEntry { Kind = EntityDiffKind.ClientOnly, Client = c, Internal = IsInternal(c), Helper = IsHelper(c), Empty = IsEmptyStored(c) });
            foreach (var h in host.Where(r => r.Registered != 1))
                report.Entries.Add(new EntityDiffEntry { Kind = EntityDiffKind.HostUnregistered, Host = h });
            foreach (var c in client.Where(r => r.Registered != 1))
                report.Entries.Add(new EntityDiffEntry { Kind = EntityDiffKind.ClientUnregistered, Client = c });

            EntityOrigin.Explain(report, new JournalIndex(hostJournal), new JournalIndex(clientJournal));
            return report;
        }

        internal static bool IsStructure(EntityRecord r) => r.Kind is "building" or "construction";

        /// <summary>In a storage. Since the storage reconciliation every storage is replicated; these are counted apart from the world.</summary>
        internal static bool IsInternal(EntityRecord r) => r.Kind == "stored";

        /// <summary>
        /// An invisible chore helper: SleepLocator and the like (created by the chore monitors that also run on clients),
        /// and the RepairableStorageProxy a repair chore holds its materials in (host only: clients run no chores).
        /// </summary>
        internal static bool IsHelper(EntityRecord r) => r.Kind == "other"
            && (r.Prefab.EndsWith("Locator", System.StringComparison.Ordinal) || r.Prefab == "RepairableStorageProxy");

        /// <summary>A stored chunk with no mass left (the dump rounds to grams).</summary>
        internal static bool IsEmptyStored(EntityRecord r) => r.Kind == "stored" && r.Mass <= 0f;

        /// <summary>Where an object sits: its holder and storage index for stored items, else its cell.</summary>
        internal static string Place(EntityRecord r) => r.Holder != 0
            ? "h" + r.Holder.ToString(CultureInfo.InvariantCulture) + ":" + r.StorageIndex.ToString(CultureInfo.InvariantCulture)
            : "c" + r.Cell.ToString(CultureInfo.InvariantCulture);

        /// <summary>A storage as the report names it: holder prefab, holder NetId and storage index.</summary>
        public static string StorageName(EntityRecord r) =>
            r.HolderPrefab + "#" + r.Holder.ToString(CultureInfo.InvariantCulture) + ":" + r.StorageIndex.ToString(CultureInfo.InvariantCulture);

        /// <summary>The stored-item differences grouped by storage, the storage with most differences first.</summary>
        public static List<IGrouping<string, EntityDiffEntry>> ByStorage(EntityDiffReport report) =>
            report.Entries
                .Where(e => e.Stored != null && !e.Empty && !e.InFlight
                    && (e.Kind is EntityDiffKind.HostOnly or EntityDiffKind.ClientOnly or EntityDiffKind.IdMismatch or EntityDiffKind.StateMismatch
                        || EntityDiffReport.IsStoredMassBeyondStep(e)))
                .GroupBy(e => StorageName(e.Stored!))
                .OrderByDescending(g => g.Count()).ThenBy(g => g.Key, System.StringComparer.Ordinal)
                .ToList();

        private static Dictionary<int, List<EntityRecord>> GroupById(IReadOnlyList<EntityRecord> records, List<EntityRecord> unidentified)
        {
            var byId = new Dictionary<int, List<EntityRecord>>();
            foreach (var r in records)
            {
                if (r.NetId == 0) { unidentified.Add(r); continue; }
                if (!byId.TryGetValue(r.NetId, out var list)) byId[r.NetId] = list = new List<EntityRecord>(1);
                list.Add(r);
            }
            return byId;
        }

        private static int BestMatch(EntityRecord h, List<EntityRecord> candidates)
        {
            int samePrefab = -1;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Prefab != h.Prefab) continue;
                if (candidates[i].Cell == h.Cell) return i;
                if (samePrefab < 0) samePrefab = i;
            }
            return samePrefab >= 0 ? samePrefab : 0;
        }

        private static void CompareMatched(EntityDiffReport report, EntityRecord h, EntityRecord c)
        {
            EntityDiffKind? kind = null;
            if (h.Prefab != c.Prefab) kind = EntityDiffKind.PrefabMismatch;
            else if (h.Kind != c.Kind) kind = EntityDiffKind.StateMismatch;
            else if (MassDiffers(h.Mass, c.Mass)) kind = EntityDiffKind.MassMismatch;
            else if (h.Cell != c.Cell) kind = EntityDiffKind.Moved;
            if (kind == null) return;
            bool carried = h.Kind == "carried" || c.Kind == "carried";
            report.Entries.Add(new EntityDiffEntry { Kind = kind.Value, Host = h, Client = c, InFlight = carried && kind == EntityDiffKind.StateMismatch });
        }

        internal static bool MassDiffers(float a, float b)
        {
            float delta = System.Math.Abs(a - b);
            return delta > 0.001f && delta > 0.01f * System.Math.Max(System.Math.Abs(a), System.Math.Abs(b));
        }

        /// <summary>
        /// A replicated storage is rebuilt on the client from the host's contents with new objects (new
        /// NetIds) that may merge into one stack, so it is compared per holder and prefab by total mass.
        /// </summary>
        private static void PairReplicatedStorage(EntityDiffReport report, List<EntityRecord> hostLeft, List<EntityRecord> clientLeft)
        {
            static bool Replicated(EntityRecord r) => r.Kind == "stored" && r.HolderMirrored && r.Holder != 0;
            static string Key(EntityRecord r) => Place(r) + "|" + r.Prefab;
            var clientGroups = clientLeft.Where(Replicated).GroupBy(Key).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var group in hostLeft.Where(Replicated).GroupBy(Key).ToList())
            {
                if (!clientGroups.TryGetValue(group.Key, out var clients)) continue;
                var hosts = group.ToList();
                if (MassDiffers(hosts.Sum(r => r.Mass), clients.Sum(r => r.Mass))) continue;
                hostLeft.RemoveAll(hosts.Contains);
                clientLeft.RemoveAll(clients.Contains);
                report.Entries.Add(new EntityDiffEntry
                {
                    Kind = EntityDiffKind.IdMismatch, Host = hosts[0], Client = clients[0],
                    Origin = "stored in " + hosts[0].HolderPrefab + ", rebuilt (" + hosts.Count + " vs " + clients.Count + " objects, same mass)",
                });
            }
        }

        private static void PairLeftovers(EntityDiffReport report, List<EntityRecord> hostLeft, List<EntityRecord> clientLeft,
            System.Func<EntityRecord, string?> key, EntityDiffKind kind)
        {
            var byKey = new Dictionary<string, Queue<EntityRecord>>();
            foreach (var c in clientLeft)
            {
                string? k = key(c);
                if (k == null) continue;
                if (!byKey.TryGetValue(k, out var queue)) byKey[k] = queue = new Queue<EntityRecord>();
                queue.Enqueue(c);
            }
            var paired = new HashSet<EntityRecord>();
            for (int i = hostLeft.Count - 1; i >= 0; i--)
            {
                var h = hostLeft[i];
                string? k = key(h);
                if (k == null || !byKey.TryGetValue(k, out var queue) || queue.Count == 0) continue;
                var c = queue.Dequeue();
                paired.Add(c);
                hostLeft.RemoveAt(i);
                report.Entries.Add(new EntityDiffEntry { Kind = kind, Host = h, Client = c });
            }
            clientLeft.RemoveAll(paired.Contains);
        }
    }
}
