using Shared.Diagnostics;

static class EntityDiffTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("entity diff matches by NetId and keeps host-only objects", MatchesByIdAndFindsHostOnly),
        ("entity diff pairs one prefab in one place under two ids", PairsSamePlaceDifferentIds),
        ("entity diff pairs a finished building with a stale site", PairsFinishedBuildingWithStaleSite),
        ("entity diff counts carried items as in flight", CarriedItemsAreInFlight),
        ("entity diff reports live objects the registry misses", ReportsUnregistered),
        ("entity origin: sent but never dispatched", OriginSentNotDispatched),
        ("entity origin: removed at the end of a packet's frame", OriginRemovedAfterPacket),
        ("entity origin: host spawn without a packet", OriginHostSpawnUnsent),
        ("entity origin: client-local spawn", OriginClientLocalSpawn),
        ("entity origin: id released by another object", OriginIdReleasedByOther),
    };

    private static EntityRecord R(int id, string prefab, int cell, string kind = "item", float mass = 1f) =>
        new EntityRecord { NetId = id, Instance = id * 10 + cell, Prefab = prefab, Cell = cell, Kind = kind, Mass = mass };

    private static void MatchesByIdAndFindsHostOnly()
    {
        var host = new[] { R(1, "Sand", 10), R(2, "ZincOre", 11), R(3, "Water", 12, mass: 5f) };
        var client = new[] { R(1, "Sand", 14), R(3, "Water", 12, mass: 4f) };
        var report = EntityDiff.Compare(host, client);
        Equal(2, report.Matched);
        Equal(1, report.Count(EntityDiffKind.HostOnly));
        Equal("ZincOre", report.Entries.Single(e => e.Kind == EntityDiffKind.HostOnly).Prefab);
        Equal(1, report.Count(EntityDiffKind.Moved));
        Equal(1, report.Count(EntityDiffKind.MassMismatch));
        Equal(1, report.Divergent);
    }

    private static void PairsSamePlaceDifferentIds()
    {
        var host = new[] { R(5, "Algae", 20, "stored"), R(6, "Dirt", 30) };
        var client = new[] { R(7, "Algae", 20, "stored"), R(8, "Dirt", 30) };
        host[0].Holder = client[0].Holder = 99;
        var report = EntityDiff.Compare(host, client);
        Equal(2, report.Count(EntityDiffKind.IdMismatch));
        Equal(0, report.Divergent);
    }

    private static void PairsFinishedBuildingWithStaleSite()
    {
        var host = new[] { R(40, "Ladder", 500, "building") };
        var client = new[] { R(41, "LadderUnderConstruction", 500, "construction") };
        var report = EntityDiff.Compare(host, client);
        var entry = report.Entries.Single();
        Equal(EntityDiffKind.PrefabMismatch, entry.Kind);
        Equal(1, report.Divergent);
        True(entry.Origin.StartsWith("host Ladder, client LadderUnderConstruction"));
    }

    private static void CarriedItemsAreInFlight()
    {
        var carried = R(50, "Sand", 60, "carried");
        var lying = R(50, "Sand", 60, "item");
        var report = EntityDiff.Compare(new[] { carried, R(51, "Dirt", 61, "carried") }, new[] { lying });
        Equal(0, report.Divergent);
        Equal(2, report.InFlight);
    }

    private static void ReportsUnregistered()
    {
        var host = new[] { R(9, "InsulationTile", 70, "building") };
        var client = new[] { R(9, "InsulationTile", 70, "building") };
        client[0].Registered = 0;
        var report = EntityDiff.Compare(host, client);
        Equal(1, report.Count(EntityDiffKind.ClientUnregistered));
        Equal(1, report.Divergent);
    }

    private static JournalEvent E(string kind, int id, string packet = "", int frame = 1, int cell = -1, int instance = 0, string prefab = "") =>
        new JournalEvent { Kind = kind, NetId = id, Packet = packet, Frame = frame, Cell = cell, Instance = instance, Prefab = prefab };

    private static void OriginSentNotDispatched()
    {
        var hostJournal = new[] { E(JournalEvent.Registered, 2), E(JournalEvent.Sent, 2, "SpawnPrefabPacket") };
        var report = EntityDiff.Compare(new[] { R(2, "ZincOre", 11) }, new EntityRecord[0], hostJournal, new JournalEvent[0]);
        Equal("host sent SpawnPrefabPacket, never dispatched on client", report.Entries.Single().Origin);
    }

    private static void OriginRemovedAfterPacket()
    {
        var clientJournal = new[] { E(JournalEvent.Dispatched, 0, "DeconstructCompletePacket", frame: 7, cell: 70), E(JournalEvent.CleanedUp, 9, frame: 7) };
        var report = EntityDiff.Compare(new[] { R(9, "InsulationTile", 70, "building") }, new EntityRecord[0], new JournalEvent[0], clientJournal);
        Equal("removed on client: after DeconstructCompletePacket", report.Entries.Single().Origin);
    }

    private static void OriginHostSpawnUnsent()
    {
        var hostJournal = new[] { new JournalEvent { Kind = JournalEvent.Registered, NetId = 3, Stack = "ComplexFabricator.SpawnOrderProduct" } };
        var report = EntityDiff.Compare(new[] { R(3, "SaltySticksFood", 12) }, new EntityRecord[0], hostJournal, new JournalEvent[0]);
        Equal("spawned on host, nothing sent: ComplexFabricator.SpawnOrderProduct", report.Entries.Single().Origin);
    }

    private static void OriginClientLocalSpawn()
    {
        var clientJournal = new[] { new JournalEvent { Kind = JournalEvent.Registered, NetId = 4, Stack = "Pickupable.Take" } };
        var report = EntityDiff.Compare(new EntityRecord[0], new[] { R(4, "Sand", 12) }, new JournalEvent[0], clientJournal);
        Equal("client-local spawn: Pickupable.Take", report.Entries.Single().Origin);
    }

    private static void OriginIdReleasedByOther()
    {
        var tile = R(9, "InsulationTile", 70, "building");
        tile.Registered = 0;
        var clientJournal = new[] { E(JournalEvent.CleanedUp, 9, instance: 12345, prefab: "InsulationTile") };
        var report = EntityDiff.Compare(new[] { R(9, "InsulationTile", 70, "building") }, new[] { tile }, new JournalEvent[0], clientJournal);
        Equal("id released by the cleanup of another InsulationTile", report.Entries.Single(e => e.Kind == EntityDiffKind.ClientUnregistered).Origin);
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    private static void True(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }
}
