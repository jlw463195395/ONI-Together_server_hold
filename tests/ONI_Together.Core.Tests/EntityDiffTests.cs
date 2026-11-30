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
        ("entity diff counts single-sided stored items as internal, not divergent", UnmirroredStorageIsInternal),
        ("entity diff compares a rebuilt storage by mass, not by object", RebuiltStorageComparesByMass),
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

    private static void UnmirroredStorageIsInternal()
    {
        var crusherInput = R(60, "ZincOre", 80, "stored");
        crusherInput.Holder = 7;
        var fridgeFood = R(61, "SaltySticksFood", 90, "stored");
        fridgeFood.Holder = 8;
        fridgeFood.HolderMirrored = true;
        var report = EntityDiff.Compare(new[] { crusherInput, fridgeFood }, new EntityRecord[0]);
        // Every storage is reconciled now: single-sided stored items are "internal", mirrored or not, and not world divergence.
        Equal(2, report.Internal);
        Equal(0, report.Divergent);
    }

    private static void RebuiltStorageComparesByMass()
    {
        EntityRecord Food(int id, float mass) => new EntityRecord { NetId = id, Instance = id, Prefab = "SaltySticksFood", Cell = 90, Kind = "stored", Mass = mass, Holder = 8, HolderMirrored = true };
        var merged = EntityDiff.Compare(new[] { Food(1, 16f), Food(2, 2.7f) }, new[] { Food(9, 18.7f) });
        Equal(0, merged.Divergent);
        Equal(1, merged.Count(EntityDiffKind.IdMismatch));
        var short_ = EntityDiff.Compare(new[] { Food(1, 16f), Food(2, 2.7f) }, new[] { Food(9, 16f) });
        Equal(0, short_.Divergent);
        Equal(1, short_.Internal);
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

static class CellGatedQueueTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("gated queue keeps items until their cell opens", KeepsUntilOpen),
        ("gated queue releases expired items in arrival order", ReleasesExpiredInOrder),
        ("gated queue refuses items beyond its capacity", RefusesBeyondCapacity),
        ("gated queue rejects a bad capacity or wait", RejectsBadArguments),
    };

    private static void KeepsUntilOpen()
    {
        var queue = new Shared.Sync.CellGatedQueue<string>(8, 3);
        queue.Enqueue("a", 10, 0);
        queue.Enqueue("b", 11, 0);
        queue.Enqueue("c", 10, 0);
        var ready = new List<(string Item, int Cell, bool Expired)>();
        Check(queue.Drain(cell => cell == 10, 1, ready) == 2);
        Check(ready[0].Item == "a" && ready[1].Item == "c" && !ready[0].Expired);
        Check(queue.Count == 1);
    }

    private static void ReleasesExpiredInOrder()
    {
        var queue = new Shared.Sync.CellGatedQueue<string>(8, 3);
        queue.Enqueue("a", 10, 0);
        queue.Enqueue("b", 11, 1);
        var ready = new List<(string Item, int Cell, bool Expired)>();
        Check(queue.Drain(_ => false, 2.9, ready) == 0);
        Check(queue.Drain(_ => false, 3.5, ready) == 1 && ready[0].Item == "a" && ready[0].Expired);
        Check(queue.Drain(_ => false, 4.0, ready) == 1 && ready[1].Item == "b");
        Check(queue.Count == 0);
    }

    private static void RefusesBeyondCapacity()
    {
        var queue = new Shared.Sync.CellGatedQueue<int>(2, 3);
        Check(queue.Enqueue(1, 1, 0) && queue.Enqueue(2, 2, 0));
        Check(!queue.Enqueue(3, 3, 0));
        queue.Clear();
        Check(queue.Count == 0 && queue.Enqueue(3, 3, 0));
    }

    private static void RejectsBadArguments()
    {
        bool threw = false;
        try { _ = new Shared.Sync.CellGatedQueue<int>(0, 3); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw);
        threw = false;
        try { _ = new Shared.Sync.CellGatedQueue<int>(4, 0); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw);
    }

    private static void Check(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }
}

static class EntityDigestTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("chunk digest does not depend on order", DigestIsOrderIndependent),
        ("chunk digest changes when an item moves or its mass step changes", DigestSeesMovesAndMass),
        ("cells map to 16x16 chunks", CellsMapToChunks),
        ("reconciliation chunks are the interest-group chunks of every world", ChunksMatchInterestGroups),
        ("digest schedule puts settled changes first and walks the rest", ScheduleOrder),
        ("resync planner caps requests and waits out the cooldown", PlannerCapsAndCoolsDown),
        ("a matching digest cancels a pending resync", MatchCancelsRequest),
    };

    private static void DigestIsOrderIndependent()
    {
        var a = new Shared.Sync.ChunkDigest();
        var b = new Shared.Sync.ChunkDigest();
        ulong x = Shared.Sync.EntityDigest.Building(500, 12345, 0, 1), y = Shared.Sync.EntityDigest.Item(7, 999, 501, 200f);
        a.Add(x); a.Add(y);
        b.Add(y); b.Add(x);
        Check(a.Equals(b) && a.Count == 2);
    }

    private static void DigestSeesMovesAndMass()
    {
        Check(Shared.Sync.EntityDigest.Item(7, 999, 501, 200f) != Shared.Sync.EntityDigest.Item(7, 999, 502, 200f));
        Check(Shared.Sync.EntityDigest.Item(7, 999, 501, 100f) == Shared.Sync.EntityDigest.Item(7, 999, 501, 101f));
        Check(Shared.Sync.EntityDigest.Item(7, 999, 501, 100f) != Shared.Sync.EntityDigest.Item(7, 999, 501, 150f));
        Check(Shared.Sync.EntityDigest.Building(500, 1, 0, 1) != Shared.Sync.EntityDigest.Building(500, 1, 1, 1));
    }

    private static void CellsMapToChunks()
    {
        Check(Shared.Sync.EntityDigest.ChunksPerRow(736) == 46);
        Check(Shared.Sync.EntityDigest.ChunkCount(736, 304) == 46 * 19);
        Check(Shared.Sync.EntityDigest.ChunkOf(134 * 736 + 53, 736) == 8 * 46 + 3);
        Check(Shared.Sync.EntityDigest.ChunkOf(-1, 736) == -1);
    }

    private static void ChunksMatchInterestGroups()
    {
        // Same 16x16 squares of the global grid on both sides: the cell's digest chunk decodes to the chunk
        // coordinates of its interest group, whatever world the cell belongs to (warehouse save, planned universe).
        foreach (var (width, height) in new[] { (736, 304), (1850, 306), (1851, 307) })
        {
            int count = Shared.Sync.EntityDigest.ChunkCount(width, height);
            var used = new bool[count];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int chunk = Shared.Sync.EntityDigest.ChunkOf(y * width + x, width);
                    Check(chunk >= 0 && chunk < count);
                    used[chunk] = true;
                    Shared.Sync.EntityDigest.ChunkXY(chunk, width, out int cx, out int cy);
                    Check(Shared.Sync.EntityDigest.ChunkIndex(cx, cy, width) == chunk);
                    foreach (int world in new[] { 0, 5, 15 })
                    {
                        int group = Shared.OxySync.InterestGroupIds.ForCell(world, x, y, Shared.Sync.EntityDigest.ChunkSize);
                        Check(Shared.OxySync.InterestGroupIds.TryUnpack(group, out int w, out int gx, out int gy) && w == world && gx == cx && gy == cy);
                    }
                }
            Check(Array.TrueForAll(used, u => u));
        }
    }

    private static void ScheduleOrder()
    {
        var schedule = new Shared.Sync.DigestSchedule(10, 2);
        var batch = new List<int>();
        schedule.MarkChanged(7, 0);
        schedule.Next(4, 1, batch);
        Check(string.Join(",", batch) == "0,1,2,3");
        schedule.Next(4, 2.5, batch);
        Check(string.Join(",", batch) == "7,4,5,6");
        Check(schedule.Pending == 0);
    }

    private static void PlannerCapsAndCoolsDown()
    {
        var planner = new Shared.Sync.ResyncPlanner(10, 2);
        planner.Observe(1, false); planner.Observe(2, false); planner.Observe(3, false);
        Check(string.Join(",", planner.Take(0)) == "1,2");
        Check(string.Join(",", planner.Take(1)) == "3");
        planner.Observe(1, false);
        Check(planner.Take(5).Count == 0);
        Check(string.Join(",", planner.Take(11)) == "1");
    }

    private static void MatchCancelsRequest()
    {
        var planner = new Shared.Sync.ResyncPlanner(10, 4);
        planner.Observe(4, false);
        planner.Observe(4, true);
        Check(planner.Take(0).Count == 0);
    }

    private static void Check(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }
}
