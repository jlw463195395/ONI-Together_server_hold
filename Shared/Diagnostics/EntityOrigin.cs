using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Shared.Diagnostics
{
    /// <summary>The journal of one instance, looked up by NetId, by cell and by frame.</summary>
    public sealed class JournalIndex
    {
        private static readonly List<JournalEvent> None = new List<JournalEvent>();
        private readonly Dictionary<int, List<JournalEvent>> _byId = new Dictionary<int, List<JournalEvent>>();
        private readonly Dictionary<int, List<JournalEvent>> _byCell = new Dictionary<int, List<JournalEvent>>();
        private readonly Dictionary<int, List<JournalEvent>> _dispatchedByFrame = new Dictionary<int, List<JournalEvent>>();
        private readonly Dictionary<int, JournalEvent> _destroyRequestByInstance = new Dictionary<int, JournalEvent>();

        /// <summary>No journal was given (a sync snapshot carries none): origins cannot be traced.</summary>
        public bool IsEmpty { get; }

        public JournalIndex(IReadOnlyList<JournalEvent>? events)
        {
            IsEmpty = events == null || events.Count == 0;
            if (events == null) return;
            foreach (var e in events)
            {
                if (e.NetId != 0) Add(_byId, e.NetId, e);
                if (e.Kind == JournalEvent.Overridden && e.Other != 0) Add(_byId, e.Other, e);
                if (e.Cell >= 0 && (e.Kind == JournalEvent.Sent || e.Kind == JournalEvent.Dispatched || e.Kind == JournalEvent.Dropped))
                    Add(_byCell, e.Cell, e);
                if (e.Kind == JournalEvent.Dispatched) Add(_dispatchedByFrame, e.Frame, e);
                if (e.Kind == JournalEvent.DestroyRequested && e.Instance != 0 && !_destroyRequestByInstance.ContainsKey(e.Instance))
                    _destroyRequestByInstance[e.Instance] = e;
            }
        }

        public List<JournalEvent> Id(int netId) => netId != 0 && _byId.TryGetValue(netId, out var list) ? list : None;

        public List<JournalEvent> Cell(int cell) => _byCell.TryGetValue(cell, out var list) ? list : None;

        /// <summary>
        /// What removed an object: the packet being dispatched, else the packets dispatched in the same or
        /// the previous frame (Unity destroys at the end of the frame, after the packet returned).
        /// </summary>
        public string CauseOf(JournalEvent cleanup)
        {
            if (cleanup.Packet.Length > 0) return "in " + cleanup.Packet;
            if (cleanup.Instance != 0 && _destroyRequestByInstance.TryGetValue(cleanup.Instance, out var request))
                return request.Packet.Length > 0 ? "in " + request.Packet : "by " + Frames(request.Stack, 4);
            var near = new List<string>();
            for (int frame = cleanup.Frame; frame >= cleanup.Frame - 1; frame--)
                if (_dispatchedByFrame.TryGetValue(frame, out var list))
                    near.AddRange(list.Select(e => e.Packet));
            return near.Count == 0 ? "no packet (local)" : "after " + string.Join("+", near.Distinct().Take(3));
        }

        /// <summary>The first <paramref name="count"/> frames of a journal stack ("A.b&lt;C.d&lt;...").</summary>
        public static string Frames(string stack, int count) =>
            stack.Length == 0 ? "(no stack)" : string.Join("<", stack.Split('<').Take(count));

        private static void Add(Dictionary<int, List<JournalEvent>> map, int key, JournalEvent e)
        {
            if (!map.TryGetValue(key, out var list)) map[key] = list = new List<JournalEvent>(2);
            list.Add(e);
        }
    }

    /// <summary>Gives each difference of an <see cref="EntityDiffReport"/> its likely origin.</summary>
    public static class EntityOrigin
    {
        private static readonly HashSet<string> RemovalPackets = new HashSet<string>
        {
            "GroundItemPickedUpPacket", "PickupItemPacket", "StorageItemPacket", "DeconstructCompletePacket", "BuildCompletePacket", "DigCompletePacket",
        };

        public static void Explain(EntityDiffReport report, JournalIndex host, JournalIndex client)
        {
            bool traced = !host.IsEmpty || !client.IsEmpty;
            foreach (var e in report.Entries)
            {
                if (e.Origin.Length > 0) continue;
                if (e.Helper && (e.Kind == EntityDiffKind.HostOnly || e.Kind == EntityDiffKind.ClientOnly))
                {
                    e.Origin = "invisible chore helper on the " + (e.Kind == EntityDiffKind.ClientOnly ? "client" : "host") + " only (chore monitors make them locally)";
                    continue;
                }
                if (e.Empty && (e.Kind == EntityDiffKind.HostOnly || e.Kind == EntityDiffKind.ClientOnly))
                {
                    e.Origin = "empty stored chunk (kept for reuse, not reconciled)";
                    continue;
                }
                if (!traced && (e.Kind == EntityDiffKind.HostOnly || e.Kind == EntityDiffKind.ClientOnly) && !e.InFlight)
                {
                    e.Origin = "no journal to trace (snapshot)";
                    continue;
                }
                switch (e.Kind)
                {
                    case EntityDiffKind.HostOnly: e.Origin = MissingOnClient(e.Host!, host, client); break;
                    case EntityDiffKind.ClientOnly: e.Origin = ExtraOnClient(e.Client!, host, client); break;
                    case EntityDiffKind.PrefabMismatch: e.Origin = "host " + e.Host!.Prefab + ", client " + e.Client!.Prefab + ": " + MissingOnClient(e.Host, host, client); break;
                    case EntityDiffKind.StateMismatch: e.Origin = "host " + e.Host!.Kind + ", client " + e.Client!.Kind + (e.InFlight ? " (in flight)" : ""); break;
                    case EntityDiffKind.IdMismatch: e.Origin = e.Host!.Holder != 0 ? "stored in " + e.Host.HolderPrefab + ", ids differ" : "same place, ids differ"; break;
                    case EntityDiffKind.HostUnregistered: e.Origin = Unregistered(e.Host!, host); break;
                    case EntityDiffKind.ClientUnregistered: e.Origin = Unregistered(e.Client!, client); break;
                }
            }
        }

        private static IEnumerable<JournalEvent> Trace(EntityRecord r, JournalIndex j)
        {
            var events = j.Id(r.NetId).AsEnumerable();
            return EntityDiff.IsStructure(r) ? events.Concat(j.Cell(r.Cell)) : events;
        }

        private static string MissingOnClient(EntityRecord h, JournalIndex host, JournalIndex client)
        {
            if (h.Kind == "carried") return "carried by a dupe (in flight)";
            var hostEvents = Trace(h, host).ToList();
            var clientEvents = Trace(h, client).ToList();
            var dropped = clientEvents.Where(e => e.Kind == JournalEvent.Dropped).ToList();
            if (dropped.Count > 0) return "dropped on client before dispatch: " + Packets(dropped);
            var gone = clientEvents.LastOrDefault(e => e.Kind == JournalEvent.CleanedUp && e.NetId == h.NetId);
            var tileWrite = clientEvents.LastOrDefault(e => e.Kind == JournalEvent.TileCellWrite && e.NetId == h.NetId);
            if (gone != null && tileWrite != null)
                return "tile cell overwritten on client (" + tileWrite.Prefab + " " + (tileWrite.Packet.Length > 0 ? "in " + tileWrite.Packet : "by " + JournalIndex.Frames(tileWrite.Stack, 3)) + "), then removed: " + client.CauseOf(gone);
            if (gone != null) return "removed on client: " + client.CauseOf(gone);
            var sent = hostEvents.Where(e => e.Kind == JournalEvent.Sent).ToList();
            var appeared = hostEvents.FirstOrDefault(e => (e.Kind == JournalEvent.Registered || e.Kind == JournalEvent.Overridden) && e.NetId == h.NetId);
            if (sent.Count == 0)
                return appeared == null ? "loaded from the save, no trace on the client" : "spawned on host, nothing sent: " + Short(appeared.Stack);
            var got = clientEvents.Where(e => e.Kind == JournalEvent.Dispatched).ToList();
            if (got.Count == 0) return "host sent " + Packets(sent) + ", never dispatched on client";
            return "dispatched on client (" + Packets(got) + "), no object kept";
        }

        private static string ExtraOnClient(EntityRecord c, JournalIndex host, JournalIndex client)
        {
            var hostEvents = Trace(c, host).ToList();
            var clientEvents = Trace(c, client).ToList();
            var hostGone = hostEvents.LastOrDefault(e => e.Kind == JournalEvent.CleanedUp && e.NetId == c.NetId);
            var removal = hostEvents.Where(e => e.Kind == JournalEvent.Sent && RemovalPackets.Contains(e.Packet)).ToList();
            if (hostGone != null || removal.Count > 0)
            {
                if (removal.Count == 0) return "removed on host (" + host.CauseOf(hostGone!) + "), no removal sent";
                var got = clientEvents.Where(e => e.Kind == JournalEvent.Dispatched && RemovalPackets.Contains(e.Packet)).ToList();
                return got.Count == 0
                    ? "host sent " + Packets(removal) + ", never dispatched on client"
                    : "removal dispatched on client (" + Packets(got) + "), object kept";
            }
            var appeared = clientEvents.FirstOrDefault(e => (e.Kind == JournalEvent.Registered || e.Kind == JournalEvent.Overridden) && e.NetId == c.NetId);
            if (appeared == null) return "loaded from the save, no trace on the host";
            return appeared.Packet.Length > 0
                ? "spawned on client by " + appeared.Packet + ", unknown on host"
                : "client-local spawn: " + Short(appeared.Stack);
        }

        private static string Unregistered(EntityRecord r, JournalIndex j)
        {
            var events = j.Id(r.NetId);
            if (events.Any(e => e.Kind == JournalEvent.Collision && e.Instance == r.Instance))
                return "id already taken when it registered";
            var other = events.LastOrDefault(e => e.Instance != r.Instance && (e.Kind == JournalEvent.CleanedUp || e.Kind == JournalEvent.Overridden));
            if (other != null)
                return "id released by " + (other.Kind == JournalEvent.CleanedUp ? "the cleanup" : "an override") + " of another " + other.Prefab;
            return r.Registered == 2 ? "id resolves to another object" : "never registered";
        }

        private static string Packets(IEnumerable<JournalEvent> events) =>
            string.Join("+", events.Select(e => e.Packet).Where(p => p.Length > 0).Distinct().Take(4));

        private static string Short(string stack) => JournalIndex.Frames(stack, 6);

        /// <summary>
        /// One line per storage with stored-item differences: "STORAGE holder#netId:index hostOnly= clientOnly= idDiff= mass= state=
        /// :: items", where +X#id is on the host only, -X#id on the client only, =X#host/client under two NetIds,
        /// ~X#id host/client kg beyond the mass step, !X#id stored on one side only.
        /// </summary>
        public static List<string> FormatStorages(EntityDiffReport report, int maxStorages)
        {
            var lines = new List<string>();
            foreach (var group in EntityDiff.ByStorage(report).Take(maxStorages))
            {
                int Count(EntityDiffKind kind) => group.Count(e => e.Kind == kind);
                var items = group.Take(8).Select(e =>
                {
                    var r = e.Stored!;
                    switch (e.Kind)
                    {
                        case EntityDiffKind.HostOnly: return string.Format(CultureInfo.InvariantCulture, "+{0}#{1} {2:0.###}kg", r.Prefab, r.NetId, r.Mass);
                        case EntityDiffKind.ClientOnly: return string.Format(CultureInfo.InvariantCulture, "-{0}#{1} {2:0.###}kg", r.Prefab, r.NetId, r.Mass);
                        case EntityDiffKind.IdMismatch: return string.Format(CultureInfo.InvariantCulture, "={0}#{1}/{2}", r.Prefab, e.Host?.NetId, e.Client?.NetId);
                        case EntityDiffKind.MassMismatch: return string.Format(CultureInfo.InvariantCulture, "~{0}#{1} {2:0.###}/{3:0.###}kg", r.Prefab, r.NetId, e.Host?.Mass, e.Client?.Mass);
                        default: return string.Format(CultureInfo.InvariantCulture, "!{0}#{1} host {2} client {3}", r.Prefab, r.NetId, e.Host?.Kind, e.Client?.Kind);
                    }
                });
                lines.Add(string.Format(CultureInfo.InvariantCulture, "  STORAGE {0} hostOnly={1} clientOnly={2} idDiff={3} mass={4} state={5} :: {6}",
                    group.Key, Count(EntityDiffKind.HostOnly), Count(EntityDiffKind.ClientOnly), Count(EntityDiffKind.IdMismatch),
                    Count(EntityDiffKind.MassMismatch), Count(EntityDiffKind.StateMismatch), string.Join("; ", items)));
            }
            return lines;
        }

        /// <summary>Text report: summary line, one line per storage with differences, one line per prefab, then the first entries in detail.</summary>
        public static List<string> Format(EntityDiffReport report, int maxDetail)
        {
            var lines = new List<string>
            {
                string.Format(CultureInfo.InvariantCulture,
                    "ENTDIFF divergent={0} inFlight={1} internal={2} host live={3} reg={4} client live={5} reg={6} matched={7} idDiff={8} mass={9} moved={10} storedId={11} storedMass={12} helpers={13} emptyStored={14}",
                    report.Divergent, report.InFlight, report.Internal, report.HostLive, report.HostRegistered, report.ClientLive, report.ClientRegistered,
                    report.Matched, report.Count(EntityDiffKind.IdMismatch), report.Count(EntityDiffKind.MassMismatch), report.Count(EntityDiffKind.Moved),
                    report.StoredIdMismatch, report.StoredMassMismatch, report.Helpers, report.EmptyStored),
            };
            lines.AddRange(FormatStorages(report, 25));
            var relevant = report.Entries.Where(e => e.Kind != EntityDiffKind.Moved && e.Kind != EntityDiffKind.MassMismatch).ToList();
            // Real divergences first; chore helpers, empty chunks, carried and stored items after them.
            static int Noise(EntityDiffEntry e) => e.Helper || e.Empty ? 2 : e.InFlight || e.Internal ? 1 : 0;
            foreach (var group in relevant.GroupBy(e => e.Prefab)
                .OrderBy(g => g.Min(Noise)).ThenByDescending(g => g.Count()).ThenBy(g => g.Key, System.StringComparer.Ordinal))
            {
                string kinds = string.Join(" ", group.GroupBy(e => e.Kind).Select(k => k.Key + "=" + k.Count()));
                string origins = string.Join("; ", group.GroupBy(e => e.Origin).OrderByDescending(o => o.Count()).Take(3).Select(o => o.Count() + "x " + o.Key));
                lines.Add("  PREFAB " + group.Key + " " + kinds + " :: " + origins);
            }
            foreach (var e in relevant.Where(e => EntityDiffReport.IsDivergence(e.Kind)).OrderBy(Noise).Take(maxDetail))
            {
                var r = e.Host ?? e.Client!;
                lines.Add(string.Format(CultureInfo.InvariantCulture, "  DETAIL {0} {1} id={2} cell={3} kind={4} m={5:0.###} holder={6} :: {7}",
                    e.Kind, r.Prefab, r.NetId, r.Cell, r.Kind, r.Mass, r.HolderPrefab, e.Origin));
            }
            return lines;
        }
    }
}
