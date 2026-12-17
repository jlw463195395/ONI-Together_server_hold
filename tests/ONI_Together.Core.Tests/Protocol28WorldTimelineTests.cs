using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Shared.ServerMode;
using Shared.SharedUniverse;

internal static class Protocol28WorldTimelineTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("P28: per-planet pause advances only unpaused worlds", PerPlanetPauseAdvancesOnlyUnpausedWorlds),
        ("P28: resume computes exact paused duration for timestamp shift", ResumeComputesExactPausedDuration),
        ("P28: offline auto-freeze pauses all owned worlds and converts to player pause on reconnect", OfflineAutoFreezeAndReconnect),
        ("P28: ShouldPauseGlobalSim triggers only when every discovered world is paused", ShouldPauseGlobalSimGuard),
        ("P28: secondary asteroid claims isolate non-home worlds and enforce permissions", SecondaryAsteroidClaims),
        ("P28: WorldTimelineSnapshot wire round-trip and client resume shift computation", WorldTimelineSnapshotWireRoundTrip),
        ("P28: CheckpointTimelineMeta sidecar round-trip and world cycle formatting", CheckpointTimelineMetaRoundTrip),
        ("P28: SingleWorldSaveSplicer round-trip + SIMSAVE v15 rect copy preserves other worlds byte-for-byte", SimSaveRectSplicePreservesOtherWorlds),
        ("P28: SingleWorldSaveSplicer replaces target world entities & pairs MinionAssignablesProxy", KsavSpliceReplacesTargetEntitiesAndPairsProxy),
        ("P28: SingleWorldSaveSplicer blocks cross-world duplicant migration (clone & loss)", CrossWorldDuplicantMigrationBlocked),
        ("P28: SingleWorldSaveSplicer blocks cross-world rocket docking change", CrossWorldRocketChangeBlocked),
        ("P28: SingleWorldSaveSplicer deduplicates colliding KPrefabID InstanceIDs & remaps proxy", InstanceIdCollisionDeduplication),
        ("P28: SingleWorldSaveSplicer splices SolidConduitSerializer conveyor items by world cell", SolidConduitSerializerCellSplice),
        ("P28: Zlib compress/decompress + Adler32 round-trip", ZlibRoundTrip),
        ("P28: Save-While-Paused flush prevents 2x shift overshoot and syncs to client", SaveWhilePausedFlushAndClientSync),
        ("P28: Snapshot preserves PendingTimeShiftSeconds, AutoGlobalPause, and diff-gates secondary claims", SnapshotPreservesPendingShiftAndDiffGates),
        ("P28: Worn Equippable at (0,0) pairs by assignee_identityRef across w0/w1 rollback + remaps ID", WornEquippableAtOriginPairedAndRemapped),
        ("P28: StoredMinionIdentity at (0,0) pairs via MinionStorage & blocks cross-world move", StoredMinionIdentityPairedByMinionStorage),
        ("P28: Starmap ClusterGridEntity & (0,0,0) singletons survive w0 rollback intact", StarmapEntitiesSurviveW0Rollback),
        ("P28: Docked rocket symmetric in T0 & T1 allows rollback; RoboPilotModule change blocks rollback", DockedRocketSymmetricAllowedAndRetrofitBlocked),
        ("P28: Two-pass SimCellOccupier & StickerBomb/UnderConstruction KSAV group ordering", TwoPassSimCellOccupierGroupOrdering),
        ("P28: Inline Storage InstanceID deduplication, OutputMaxInstanceId & PodMail conflict guard", InlineStorageDedupAndPodMailConflict),
        ("P28: Strict MergeDirectories rejects mismatched schema bytes", StrictMergeDirectoriesRejectsSchemaDrift),
        ("P28: Chunked Adler-32 (>16KB) matches & ZlibDecompress rejects corrupted checksum", ChunkedAdler32AndCorruptChecksumRejected),
        ("P28: WorldTimelineBucketDispatch matches derived generic StateMachine buckets (invariance regression guard)", GenericStateMachineBucketDispatchMatchesDerivedTypes),
        ("P28: DedicatedCommandParser /rollback requires admin and blocks path traversal", DedicatedRollbackCommandParsingAndSecurity),
        ("P28: Rollback post-load shift never double-shifts GameScheduler while live resume includes flushed debt", RollbackNeverDoubleShiftsGameScheduler),
        ("P28: Live resume shifts suspended GameScheduler entries ONCE (fixes Door.closedelay stuck open)", SuspendedSchedulerEntriesNeverDoubleShifted),
        ("P28: Timers scheduled while already paused preserve exact relative delay across long pause debt", SchedulerEntriesCreatedWhilePausedUseRelativeDelay),
    };

    private static void PerPlanetPauseAdvancesOnlyUnpausedWorlds()
    {
        var model = new WorldTimelineModel();
        model.EnsureWorlds(new[] { 0, 1, 2 }, 1200.0); // Cycle 3, 00%

        AssertTrue(model.PauseWorld(1, WorldPauseReason.Player, globalTime: 1200.0));
        AssertTrue(model.IsWorldPaused(1));
        AssertFalse(model.IsWorldPaused(0));
        AssertFalse(model.IsWorldPaused(2));

        // Advance 600s (1 full cycle) while world 1 is paused
        model.TickActiveWorlds(600.0, new[] { 0, 1, 2 });

        AssertTrue(model.TryGetEntry(0, out var e0) && Math.Abs(e0!.ActiveSeconds - 1800.0) < 1e-6);
        AssertTrue(model.TryGetEntry(1, out var e1) && Math.Abs(e1!.ActiveSeconds - 1200.0) < 1e-6);
        AssertTrue(model.TryGetEntry(2, out var e2) && Math.Abs(e2!.ActiveSeconds - 1800.0) < 1e-6);
        AssertEqual(4, e0!.ActiveCycle);
        AssertEqual(3, e1!.ActiveCycle);
    }

    private static void ResumeComputesExactPausedDuration()
    {
        var model = new WorldTimelineModel();
        model.PauseWorld(5, WorldPauseReason.Player, globalTime: 1000.0, seedActiveSeconds: 1000.0);
        // Second pause flag while already paused must not overwrite PausedSinceGlobalTime
        AssertFalse(model.PauseWorld(5, WorldPauseReason.Host, globalTime: 2500.0));

        // Clearing only Player still leaves Host pause active
        AssertFalse(model.ResumeWorld(5, WorldPauseReason.Player, globalTime: 4000.0, out double shift1));
        AssertEqual(0.0, shift1);
        AssertTrue(model.IsWorldPaused(5));

        // Clearing Host completes resume and returns full 6000s (10 cycles) shift!
        AssertTrue(model.ResumeWorld(5, WorldPauseReason.Host, globalTime: 7000.0, out double shift2));
        AssertTrue(Math.Abs(shift2 - 6000.0) < 1e-6);
        AssertFalse(model.IsWorldPaused(5));
        AssertTrue(model.TryGetEntry(5, out var e) && Math.Abs(e!.TotalPausedSeconds - 6000.0) < 1e-6);
    }

    private static void OfflineAutoFreezeAndReconnect()
    {
        var model = new WorldTimelineModel();
        model.EnsureWorlds(new[] { 0, 2, 7 }, 300.0);

        var newly = model.FreezePlayerOffline(new[] { 2, 7 }, globalTime: 300.0);
        AssertEqual(2, newly.Count);
        AssertTrue(model.IsWorldPaused(2));
        AssertTrue(model.IsWorldPaused(7));
        AssertFalse(model.IsWorldPaused(0));

        // Reconnect converts Offline -> Player so player is never ambushed while loading
        var stillFrozen = model.MarkPlayerReconnected(new[] { 2, 7 });
        AssertEqual(2, stillFrozen.Count);
        AssertTrue(model.TryGetEntry(2, out var e2) && e2!.PauseReason == WorldPauseReason.Player);

        // Pressing Space clears Player and yields exact shift
        AssertTrue(model.ResumeWorld(2, WorldPauseReason.Player, globalTime: 900.0, out double shift));
        AssertTrue(Math.Abs(shift - 600.0) < 1e-6);
    }

    private static void ShouldPauseGlobalSimGuard()
    {
        var model = new WorldTimelineModel();
        var discovered = new[] { 0, 1 };
        AssertFalse(model.ShouldPauseGlobalSim(discovered));
        model.PauseWorld(0, WorldPauseReason.Player, 100.0);
        AssertFalse(model.ShouldPauseGlobalSim(discovered));
        model.PauseWorld(1, WorldPauseReason.Offline, 120.0);
        AssertTrue(model.ShouldPauseGlobalSim(discovered));
        model.ResumeWorld(0, WorldPauseReason.Player, 150.0, out _);
        AssertFalse(model.ShouldPauseGlobalSim(discovered));
    }

    private static void SecondaryAsteroidClaims()
    {
        var sec = new SecondaryWorldClaims();
        string p1 = "steam:76561198000000001";
        string p2 = "steam:76561198000000002";

        AssertFalse(sec.TryClaim(p1, 0, isClaimableHome: true, isModuleInterior: false, out _));
        AssertFalse(sec.TryClaim(p1, 9, isClaimableHome: false, isModuleInterior: true, out _));
        AssertTrue(sec.TryClaim(p1, 10, isClaimableHome: false, isModuleInterior: false, out _));
        AssertFalse(sec.TryClaim(p2, 10, isClaimableHome: false, isModuleInterior: false, out _));
        AssertFalse(sec.Release(p2, 10, isHost: false, out _));
        AssertTrue(sec.Release(p1, 10, isHost: false, out string? prev));
        AssertEqual(p1, prev);
    }

    private static void WorldTimelineSnapshotWireRoundTrip()
    {
        var host = new WorldTimelineModel();
        host.EnsureWorlds(new[] { 0, 1 }, 600.0);
        host.PauseWorld(1, WorldPauseReason.Player, 600.0);
        host.SecondaryClaims.TryClaim("steam:76561198000000001", 8, false, false, out _);

        var snap1 = host.BuildSnapshot(true, 600.0);
        byte[] wire;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            snap1.Write(w);
            wire = ms.ToArray();
        }
        WorldTimelineSnapshot read1;
        using (var ms = new MemoryStream(wire))
        using (var r = new BinaryReader(ms))
            read1 = WorldTimelineSnapshot.Read(r);

        var client = new WorldTimelineModel();
        var resumed1 = client.ApplySnapshot(read1);
        AssertEqual(0, resumed1.Count);
        AssertTrue(client.IsWorldPaused(1));
        AssertTrue(client.SecondaryClaims.TryGetOwner(8, out string? owner) && owner == "steam:76561198000000001");

        // Host resumes world 1 after 1200s -> client receives updated snapshot and computes exact 1200s shift
        host.ResumeWorld(1, WorldPauseReason.Player, 1800.0, out _);
        var snap2 = host.BuildSnapshot(true, 1800.0);
        var resumed2 = client.ApplySnapshot(snap2);
        AssertEqual(1, resumed2.Count);
        AssertEqual(1, resumed2[0].WorldId);
        AssertTrue(Math.Abs(resumed2[0].ShiftSeconds - 1200.0) < 1e-6);
    }

    private static void CheckpointTimelineMetaRoundTrip()
    {
        var meta = new CheckpointTimelineMeta
        {
            FileName = "cp_auto_20261212_030000_c0100_p25.sav",
            Kind = QuickCheckpointKind.Auto,
            FileSizeBytes = 3_500_000,
            TimestampLocalTicks = new System.DateTime(2026, 12, 12, 3, 0, 0, DateTimeKind.Local).Ticks,
            GlobalTimeSeconds = 59550.0,
            GlobalCycle = 100,
            GlobalCyclePercent = 25,
            Worlds = new List<CheckpointWorldEntry>
            {
                new CheckpointWorldEntry { WorldId = 0, WorldName = "Terra", OwnerKey = "steam:1", OwnerName = "Host", ActiveSeconds = 59550.0, ActiveCycle = 100, ActiveCyclePercent = 25, IsPaused = false },
                new CheckpointWorldEntry { WorldId = 1, WorldName = "Swamp", OwnerKey = "steam:2", OwnerName = "Friend", ActiveSeconds = 29700.0, ActiveCycle = 50, ActiveCyclePercent = 50, IsPaused = true },
            },
        };

        byte[] raw;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            meta.Write(w);
            raw = ms.ToArray();
        }
        CheckpointTimelineMeta loaded;
        using (var ms = new MemoryStream(raw))
        using (var r = new BinaryReader(ms))
            loaded = CheckpointTimelineMeta.Read(r);

        AssertEqual(2, loaded.Worlds.Count);
        string labelW1 = loaded.FormatForWorld(1, "自动");
        AssertTrue(labelW1.Contains("本星 C50 50%"));
        AssertTrue(labelW1.Contains("全局 C100 25%"));
        AssertTrue(labelW1.Contains("[当时已暂停]"));
    }

    private static void SimSaveRectSplicePreservesOtherWorlds()
    {
        // Synthetic 2-world grid: 16x8. World 0 = [0..8, 0..8), World 1 = [8..16, 0..8).
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        var w1 = new WorldRect(1, 8, 0, 8, 8);

        byte[] histBytes = BuildSyntheticSave(16, 8, fillW0Elem: 100, fillW1Elem: 200,
            entities: new[] { MakeEntity("Tile", 2f, 2f, 1001), MakeEntity("Tile", 10f, 2f, 2001) });
        byte[] liveBytes = BuildSyntheticSave(16, 8, fillW0Elem: 111, fillW1Elem: 222,
            entities: new[] { MakeEntity("Tile", 2f, 2f, 1001), MakeEntity("Tile", 10f, 2f, 2001), MakeEntity("Tile", 11f, 3f, 2002) });

        // Rollback ONLY World 0 to Historical while keeping World 1 at Live!
        var res = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertTrue(res.Success, res.Error);
        AssertEqual(64, res.SplicedSimCells);

        var outDoc = SingleWorldSaveSplicer.Parse(res.OutputSaveBytes);
        // Cell (2, 2) in World 0 -> reverted to 100; Cell (10, 2) in World 1 -> stayed 222!
        AssertEqual(100, ReadSimCellElem(outDoc.SimSave, 2, 2));
        AssertEqual(222, ReadSimCellElem(outDoc.SimSave, 10, 2));
        // World 1 kept both live tiles (2001 + 2002), World 0 kept 1001!
        int tileCount = outDoc.Ksav.Groups.Find(g => g.PrefabTag == "Tile")!.Records.Count;
        AssertEqual(3, tileCount);
        AssertFalse(w1.ContainsTile(2, 2));
    }

    private static void KsavSpliceReplacesTargetEntitiesAndPairsProxy()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);

        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeDupe("Minion", 2f, 2f, dupeId: 5001),
            MakeProxy(proxyId: 6001, targetDupeId: 5001),
            MakeDupe("Minion", 10f, 2f, dupeId: 5002),
            MakeProxy(proxyId: 6002, targetDupeId: 5002),
        });
        // On Live, World 0's dupe 5001 died (gone!), while World 1's dupe 5002 survived + new tile on World 1!
        byte[] liveBytes = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeDupe("Minion", 10f, 2f, dupeId: 5002),
            MakeProxy(proxyId: 6002, targetDupeId: 5002),
            MakeEntity("Tile", 12f, 4f, 7001),
        });

        // Rollback ONLY World 0 -> dupe 5001 AND its MinionAssignablesProxy 6001 come back alive, World 1 keeps tile 7001 & dupe 5002!
        var res = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertTrue(res.Success, res.Error);

        var outDoc = SingleWorldSaveSplicer.Parse(res.OutputSaveBytes);
        var minions = outDoc.Ksav.Groups.Find(g => g.PrefabTag == "Minion")!.Records;
        var proxies = outDoc.Ksav.Groups.Find(g => g.PrefabTag == "MinionAssignablesProxy")!.Records;
        AssertEqual(2, minions.Count);
        AssertEqual(2, proxies.Count);
        AssertEqual(1, outDoc.Ksav.Groups.Find(g => g.PrefabTag == "Tile")!.Records.Count);
    }

    private static void CrossWorldDuplicantMigrationBlocked()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);

        // Dupe 5001 was on World 0 at T0, then migrated to World 1 by T1 -> MUST block rollback of World 0!
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeDupe("Minion", 2f, 2f, dupeId: 5001),
            MakeProxy(6001, 5001),
        });
        byte[] liveBytes = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeDupe("Minion", 10f, 2f, dupeId: 5001),
            MakeProxy(6001, 5001),
        });

        var res1 = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertFalse(res1.Success);
        AssertTrue(res1.ConflictReport.HasConflict);

        // Reverse: Dupe 5001 migrated FROM World 1 INTO World 0 -> MUST block rollback of World 0 too!
        var res2 = SingleWorldSaveSplicer.Splice(histBytes, liveBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertFalse(res2.Success);
        AssertTrue(res2.ConflictReport.HasConflict);
    }

    private static void CrossWorldRocketChangeBlocked()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeRocketDoor("HabitatModuleMedium", 3f, 3f, 8001),
        });
        byte[] liveBytes = BuildSyntheticSave(16, 8, 11, 22, entities: Array.Empty<SaveLoadRootRecord>());

        var res = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertFalse(res.Success);
        AssertTrue(res.ConflictReport.HasConflict);
    }

    private static void InstanceIdCollisionDeduplication()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        // Simulate an edge-case colliding ID 9001 existing on World 0 in Hist and on World 1 in Live.
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeEntity("Tile", 2f, 2f, 9001),
        });
        byte[] liveBytes = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeEntity("Tile", 10f, 2f, 9001),
        });

        var res = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertTrue(res.Success, res.Error);
        AssertEqual(1, res.DeduplicatedInstanceIds);

        var outDoc = SingleWorldSaveSplicer.Parse(res.OutputSaveBytes);
        var tiles = outDoc.Ksav.Groups.Find(g => g.PrefabTag == "Tile")!.Records;
        AssertEqual(2, tiles.Count);
        tiles[0].TryReadKPrefabInstanceId(out int id0);
        tiles[1].TryReadKPrefabInstanceId(out int id1);
        AssertTrue(id0 != id1, "InstanceIDs must be unique after deduplication");
    }

    private static void SolidConduitSerializerCellSplice()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        int gridWidth = 16;

        byte[] BuildConduitBlob(params (int cell, int id)[] items)
        {
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.UTF8);
            w.Write(items.Length);
            foreach (var (cell, id) in items)
            {
                w.Write(cell);
                SingleWorldSaveSplicer.WriteKleiString(w, "SandStone");
                // Minimal SaveLoadRoot (45B + 1 KPrefabID comp)
                w.Write(0f); w.Write(0f); w.Write(0f);
                w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
                w.Write(1f); w.Write(1f); w.Write(1f);
                w.Write((byte)0);
                w.Write(1);
                SingleWorldSaveSplicer.WriteKleiString(w, "KPrefabID");
                w.Write(4);
                w.Write(id);
            }
            return ms.ToArray();
        }

        // Cell (2, 1) = 18 is in World 0; Cell (10, 1) = 26 is in World 1.
        byte[] hist = BuildConduitBlob((18, 101), (26, 201));
        byte[] live = BuildConduitBlob((18, 102), (26, 202));
        byte[] spliced = SingleWorldSaveSplicer.SpliceSolidConduitSerializerBlob(live, hist, w0, gridWidth);

        using var ms = new MemoryStream(spliced);
        using var r = new BinaryReader(ms, Encoding.UTF8);
        int count = r.ReadInt32();
        AssertEqual(2, count);
        // Live non-target item (cell 26, id 202) kept; Historical target item (cell 18, id 101) restored!
        int c0 = r.ReadInt32();
        SingleWorldSaveSplicer.ReadKleiString(r);
        r.ReadBytes(45);
        SingleWorldSaveSplicer.ReadKleiString(r);
        r.ReadInt32();
        int id0 = r.ReadInt32();

        int c1 = r.ReadInt32();
        SingleWorldSaveSplicer.ReadKleiString(r);
        r.ReadBytes(45);
        SingleWorldSaveSplicer.ReadKleiString(r);
        r.ReadInt32();
        int id1 = r.ReadInt32();

        AssertEqual(26, c0);
        AssertEqual(202, id0);
        AssertEqual(18, c1);
        AssertEqual(101, id1);
    }

    private static void ZlibRoundTrip()
    {
        byte[] input = Encoding.UTF8.GetBytes(new string('A', 4096) + "ONI_Together_P28_Test_1234567890");
        byte[] compressed = SingleWorldSaveSplicer.ZlibCompress(input);
        byte[] roundtrip = SingleWorldSaveSplicer.ZlibDecompress(compressed, 0, compressed.Length);
        AssertEqual(input.Length, roundtrip.Length);
        for (int i = 0; i < input.Length; i++)
            AssertEqual(input[i], roundtrip[i]);
    }

    private static void SaveWhilePausedFlushAndClientSync()
    {
        var host = new WorldTimelineModel();
        var client = new WorldTimelineModel();
        host.EnsureWorlds(new[] { 0, 1 }, 100.0);
        host.PauseWorld(1, WorldPauseReason.Player, globalTime: 100.0);
        client.ApplySnapshot(host.BuildSnapshot(true, 100.0, false));

        // Save while paused at T=200 -> flushes 100s accrued pause debt and advances PausedSinceGlobalTime to 200
        var flushed = host.FlushPausedWorldsAtSave(200.0);
        AssertEqual(1, flushed.Count);
        AssertEqual(1, flushed[0].WorldId);
        AssertTrue(Math.Abs(flushed[0].AccruedSeconds - 100.0) < 1e-6);

        // Client receives post-save snapshot while still paused -> sees exact 100s flushedWhilePaused!
        var resumedMid = client.ApplySnapshot(host.BuildSnapshot(true, 200.0, false), out var clientFlushed, out _, out _);
        AssertEqual(0, resumedMid.Count);
        AssertEqual(1, clientFlushed.Count);
        AssertTrue(Math.Abs(clientFlushed[0].AccruedSeconds - 100.0) < 1e-6);

        // Resume at T=210 -> both Host and Client shift ONLY the remaining 10s (total 110s, zero 2x overshoot!)
        AssertTrue(host.ResumeWorld(1, WorldPauseReason.Player, 210.0, out double hostRem));
        AssertTrue(Math.Abs(hostRem - 10.0) < 1e-6);
        var resumedEnd = client.ApplySnapshot(host.BuildSnapshot(true, 210.0, false), out var clientFlushed2, out _, out _);
        AssertEqual(0, clientFlushed2.Count);
        AssertEqual(1, resumedEnd.Count);
        AssertTrue(Math.Abs(resumedEnd[0].ShiftSeconds - 10.0) < 1e-6);
    }

    private static void SnapshotPreservesPendingShiftAndDiffGates()
    {
        var host = new WorldTimelineModel();
        host.EnsureWorlds(new[] { 0, 1 }, 500.0);
        host.PauseWorld(0, WorldPauseReason.Player, 500.0);
        host.PauseWorld(1, WorldPauseReason.Player, 500.0);

        var snap = host.BuildSnapshot(true, 500.0, autoGlobalPauseFromAllWorlds: true);
        byte[] wire;
        using (var ms = new MemoryStream())
        using (var w = new BinaryWriter(ms))
        {
            snap.Write(w);
            wire = ms.ToArray();
        }
        WorldTimelineSnapshot decoded;
        using (var ms = new MemoryStream(wire))
        using (var r = new BinaryReader(ms))
            decoded = WorldTimelineSnapshot.Read(r);
        AssertTrue(decoded.AutoGlobalPauseFromAllWorlds);

        var client = new WorldTimelineModel();
        client.GetOrCreate(1, 300.0).PendingTimeShiftSeconds = 42.5;
        client.ApplySnapshot(decoded, out _, out bool secChanged1, out bool stateChanged1);
        AssertFalse(secChanged1);
        AssertTrue(stateChanged1);
        AssertTrue(client.TryGetEntry(1, out var c1) && Math.Abs(c1!.PendingTimeShiftSeconds - 42.5) < 1e-6, "PendingTimeShiftSeconds must survive host snapshot");

        // Identical heartbeat snapshot -> zero secondaryClaimsChanged & zero pauseOrCycleChanged (prevents 2s rescan storm!)
        client.ApplySnapshot(decoded, out _, out bool secChanged2, out bool stateChanged2);
        AssertFalse(secChanged2);
        AssertFalse(stateChanged2);

        // Secondary claim added -> secondaryClaimsChanged flips true
        host.SecondaryClaims.TryClaim("steam:76561198000000099", 4, false, false, out _);
        client.ApplySnapshot(host.BuildSnapshot(true, 500.0, true), out _, out bool secChanged3, out _);
        AssertTrue(secChanged3);
    }

    private static void WornEquippableAtOriginPairedAndRemapped()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        var w1 = new WorldRect(1, 8, 0, 8, 8);

        // Both worn suits sit at (0,0) under their MinionAssignablesProxy (just like real ONI!)
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeDupe("Minion", 2f, 2f, dupeId: 5001),
            MakeProxy(proxyId: 6001, targetDupeId: 5001),
            MakeWornEquippable("Atmo_Suit", suitId: 7001, proxyId: 6001),
            MakeDupe("Minion", 10f, 2f, dupeId: 5002),
            MakeProxy(proxyId: 6002, targetDupeId: 5002),
            MakeWornEquippable("Atmo_Suit", suitId: 7002, proxyId: 6002),
        });
        // On Live, World 1 got a brand-new worn suit 7003 (on dupe 5002), while World 0 lost suit 7001.
        byte[] liveBytes = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeDupe("Minion", 2f, 2f, dupeId: 5001),
            MakeProxy(proxyId: 6001, targetDupeId: 5001),
            MakeDupe("Minion", 10f, 2f, dupeId: 5002),
            MakeProxy(proxyId: 6002, targetDupeId: 5002),
            MakeWornEquippable("Atmo_Suit", suitId: 7003, proxyId: 6002),
        });

        // Rollback ONLY World 0 -> World 0 regains suit 7001, AND World 1 KEEPS its live suit 7003 (not deleted by w0 rect!)
        var resW0 = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertTrue(resW0.Success, resW0.Error);
        var outW0 = SingleWorldSaveSplicer.Parse(resW0.OutputSaveBytes);
        var suitsW0 = outW0.Ksav.Groups.Find(g => g.PrefabTag == "Atmo_Suit")!.Records;
        AssertEqual(2, suitsW0.Count);

        // Rollback ONLY World 1 -> World 1 reverts from suit 7003 back to historical suit 7002!
        var resW1 = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w1 });
        AssertTrue(resW1.Success, resW1.Error);
        var outW1 = SingleWorldSaveSplicer.Parse(resW1.OutputSaveBytes);
        var suitsW1 = outW1.Ksav.Groups.Find(g => g.PrefabTag == "Atmo_Suit")!.Records;
        AssertEqual(1, suitsW1.Count);
        suitsW1[0].TryReadKPrefabInstanceId(out int keptSuitId);
        AssertEqual(7002, keptSuitId);
    }

    private static void StoredMinionIdentityPairedByMinionStorage()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);

        // StoredMinionIdentity 8100 lives at (0,0), owned by MinionStorage on World 1 (x=10,y=2)!
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeMinionStorage("CryoTank", 10f, 2f, id: 8000, storedId: 8100),
            MakeStoredMinion(8100),
            MakeProxy(8101, 8100),
        });
        byte[] liveBytes = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeMinionStorage("CryoTank", 10f, 2f, id: 8000, storedId: 8100),
            MakeStoredMinion(8100),
            MakeProxy(8101, 8100),
        });

        List<int> FakeReader(byte[] dir, byte[] raw) => raw.Length >= 4 ? new List<int> { BitConverter.ToInt32(raw, 0) } : new List<int>();

        // Rolling back World 0 MUST keep World 1's StoredMinionIdentity 8100 & proxy 8101 untouched!
        var res = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions
        {
            TargetWorld = w0,
            ReadMinionStorageTargetIds = FakeReader,
        });
        AssertTrue(res.Success, res.Error);
        var outDoc = SingleWorldSaveSplicer.Parse(res.OutputSaveBytes);
        AssertEqual(1, outDoc.Ksav.Groups.Find(g => g.PrefabTag == "StoredMinion")!.Records.Count);
        AssertEqual(1, outDoc.Ksav.Groups.Find(g => g.PrefabTag == "MinionAssignablesProxy")!.Records.Count);

        // If StoredMinion 8100 moved from World 1 (T0) into World 0's MinionStorage (T1) -> MUST block rollback!
        byte[] movedLive = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeMinionStorage("CryoTank", 2f, 2f, id: 8000, storedId: 8100),
            MakeStoredMinion(8100),
            MakeProxy(8101, 8100),
        });
        var blocked = SingleWorldSaveSplicer.Splice(movedLive, histBytes, new SingleWorldSpliceOptions
        {
            TargetWorld = w0,
            ReadMinionStorageTargetIds = FakeReader,
        });
        AssertFalse(blocked.Success);
    }

    private static void StarmapEntitiesSurviveW0Rollback()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: Array.Empty<SaveLoadRootRecord>());
        var modMgr = new SaveLoadRootRecord
        {
            PrefabTag = "ThirdPartyModManager",
            PosX = 0f, PosY = 0f, PosZ = 0f,
            RotW = 1f, ScaleX = 1f, ScaleY = 1f, ScaleZ = 1f,
            Components = new List<SaveComponentBlob>
            {
                new SaveComponentBlob { TypeName = "KPrefabID", RawBytes = BitConverter.GetBytes(9104) },
            },
        };
        byte[] liveBytes = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeEntity("HarvestableSpacePOI_OrganicMassField", 0f, 0f, 9101),
            MakeEntity("ClusterMapMeteorShower_Standard", 0f, 0f, 9102),
            MakeEntity("RailGunPayload", 0f, 0f, 9103),
            modMgr,
        });

        var res = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertTrue(res.Success, res.Error);
        var outDoc = SingleWorldSaveSplicer.Parse(res.OutputSaveBytes);
        AssertTrue(outDoc.Ksav.Groups.Find(g => g.PrefabTag == "HarvestableSpacePOI_OrganicMassField") != null);
        AssertTrue(outDoc.Ksav.Groups.Find(g => g.PrefabTag == "ClusterMapMeteorShower_Standard") != null);
        AssertTrue(outDoc.Ksav.Groups.Find(g => g.PrefabTag == "RailGunPayload") != null);
        AssertTrue(outDoc.Ksav.Groups.Find(g => g.PrefabTag == "ThirdPartyModManager") != null);
    }

    private static void DockedRocketSymmetricAllowedAndRetrofitBlocked()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeRocketDoor("HabitatModuleMedium", 3f, 3f, id: 8001, targetWorldId: 7),
        });
        byte[] liveSame = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeRocketDoor("HabitatModuleMedium", 3f, 3f, id: 8001, targetWorldId: 7),
        });

        // Same rocket docked at T0 and T1 -> MUST succeed (no false positive!)
        var ok = SingleWorldSaveSplicer.Splice(liveSame, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertTrue(ok.Success, ok.Error);

        // Adding a RoboPilotModule to the rocket between T0 and T1 -> MUST block!
        var robo = MakeEntity("RoboPilotModule", 3f, 5f, 8002);
        robo.Components.Add(new SaveComponentBlob { TypeName = "RoboPilotModule", RawBytes = new byte[4] });
        byte[] liveRetrofit = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeRocketDoor("HabitatModuleMedium", 3f, 3f, id: 8001, targetWorldId: 7),
            robo,
        });
        var blocked = SingleWorldSaveSplicer.Splice(liveRetrofit, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertFalse(blocked.Success);
    }

    private static void TwoPassSimCellOccupierGroupOrdering()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        byte[] save = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeEntity("TileUnderConstruction", 10f, 2f, 101),
            MakeEntity("StickerBomb", 10f, 3f, 102),
            MakeEntity("StorageLocker", 10f, 4f, 103),
            MakeEntity("Tile", 2f, 2f, 104),
        });

        var res = SingleWorldSaveSplicer.Splice(save, save, new SingleWorldSpliceOptions
        {
            TargetWorld = w0,
            IsSimCellOccupierPrefab = tag => tag == "Tile",
        });
        AssertTrue(res.Success, res.Error);
        var outDoc = SingleWorldSaveSplicer.Parse(res.OutputSaveBytes);
        AssertEqual("SaveGame", outDoc.Ksav.Groups[0].PrefabTag);
        AssertEqual("Tile", outDoc.Ksav.Groups[1].PrefabTag);
        int idxLocker = outDoc.Ksav.Groups.FindIndex(g => g.PrefabTag == "StorageLocker");
        int idxSticker = outDoc.Ksav.Groups.FindIndex(g => g.PrefabTag == "StickerBomb");
        int idxUnder = outDoc.Ksav.Groups.FindIndex(g => g.PrefabTag == "TileUnderConstruction");
        AssertTrue(idxLocker < idxSticker && idxSticker < idxUnder, $"Expected Locker < StickerBomb < UnderConstruction, got {idxLocker},{idxSticker},{idxUnder}");
    }

    private static void InlineStorageDedupAndPodMailConflict()
    {
        var w0 = new WorldRect(0, 0, 0, 8, 8);
        // Live World 1 has a locker containing inline item ID=9500; Hist World 0 ALSO has a locker containing inline item ID=9500!
        byte[] liveBytes = BuildSyntheticSave(16, 8, 11, 22, entities: new[]
        {
            MakeEntityWithInlineStorage("StorageLocker", 10f, 2f, lockerId: 3001, storedItemId: 9500),
        });
        byte[] histBytes = BuildSyntheticSave(16, 8, 10, 20, entities: new[]
        {
            MakeEntityWithInlineStorage("StorageLocker", 2f, 2f, lockerId: 3002, storedItemId: 9500),
        });

        // 1. PodMail conflict validator blocks when conflict returned
        var mailBlocked = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions
        {
            TargetWorld = w0,
            ValidatePodMailConflict = (_, __, ___, ____, wid) => $"mail in flight for w{wid}",
        });
        AssertFalse(mailBlocked.Success);

        // 2. Without mail conflict, inline stored item ID=9500 is deduplicated and OutputMaxInstanceId >= 100001!
        var res = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, new SingleWorldSpliceOptions { TargetWorld = w0 });
        AssertTrue(res.Success, res.Error);
        AssertEqual(1, res.DeduplicatedInstanceIds);
        AssertTrue(res.OutputMaxInstanceId >= 100001);
    }

    private static void StrictMergeDirectoriesRejectsSchemaDrift()
    {
        var t1 = MakeMinimalTemplate("MyComp");
        var t2 = new KSerializationTemplateEntry { TypeName = "MyComp", RawBytes = new byte[] { 1, 2, 3, 4 } };
        bool threw = false;
        try
        {
            SingleWorldSaveSplicer.MergeDirectories(new[] { t1 }, new[] { t2 }, strictSchemaCheck: true);
        }
        catch (InvalidDataException)
        {
            threw = true;
        }
        AssertTrue(threw, "Strict MergeDirectories must reject mismatched template bytes");
    }

    private static void ChunkedAdler32AndCorruptChecksumRejected()
    {
        // >16 KB payload crosses RFC 1950 NMAX=5552 multiple times
        byte[] big = new byte[20000];
        for (int i = 0; i < big.Length; i++)
            big[i] = (byte)((i * 31 + 17) & 0xFF);
        byte[] compressed = SingleWorldSaveSplicer.ZlibCompress(big);
        byte[] roundtrip = SingleWorldSaveSplicer.ZlibDecompress(compressed, 0, compressed.Length);
        AssertEqual(big.Length, roundtrip.Length);

        // Flip trailing Adler-32 byte -> MUST throw InvalidDataException!
        compressed[compressed.Length - 1] ^= 0xFF;
        bool threw = false;
        try
        {
            SingleWorldSaveSplicer.ZlibDecompress(compressed, 0, compressed.Length);
        }
        catch (InvalidDataException)
        {
            threw = true;
        }
        AssertTrue(threw, "ZlibDecompress must reject corrupted Adler-32 trailer");
    }

    // ---- Synthetic .sav test builders ----

    private static byte[] BuildSyntheticSave(int gridW, int gridH, int fillW0Elem, int fillW1Elem, SaveLoadRootRecord[] entities)
    {
        int sw = gridW + 2;
        int sh = gridH + 2;
        int simCells = sw * sh;
        byte[] simRaw = new byte[SimSaveSection.HeaderSize + simCells * 36];
        Buffer.BlockCopy(Encoding.ASCII.GetBytes("SIMSAVE\0"), 0, simRaw, 0, 8);
        Buffer.BlockCopy(BitConverter.GetBytes(15), 0, simRaw, 8, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(sw), 0, simRaw, 12, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(sh), 0, simRaw, 16, 4);

        for (int y = 0; y < gridH; y++)
        {
            for (int x = 0; x < gridW; x++)
            {
                int simCell = (y + 1) * sw + (x + 1);
                int elem = x < gridW / 2 ? fillW0Elem : fillW1Elem;
                int off = SimSaveSection.HeaderSize + simCell * 16;
                Buffer.BlockCopy(BitConverter.GetBytes(elem), 0, simRaw, off, 4);
            }
        }

        var groups = new Dictionary<string, KsavPrefabGroup>(StringComparer.Ordinal);
        groups["SaveGame"] = new KsavPrefabGroup
        {
            PrefabTag = "SaveGame",
            Records = new List<SaveLoadRootRecord> { MakeEntity("SaveGame", 0f, 0f, 1) },
        };
        foreach (var e in entities)
        {
            if (!groups.TryGetValue(e.PrefabTag, out var grp))
            {
                grp = new KsavPrefabGroup { PrefabTag = e.PrefabTag };
                groups[e.PrefabTag] = grp;
            }
            grp.Records.Add(e);
        }

        var doc = new SaveFileDocument
        {
            BuildVersion = 766861,
            HeaderVersion = 1,
            IsCompressed = 1,
            HeaderJsonBytes = Encoding.UTF8.GetBytes("{\"numberOfCycles\":5}"),
            DirectoryTemplates = new List<KSerializationTemplateEntry> { MakeMinimalTemplate("KPrefabID") },
            PrefixSection = Encoding.UTF8.GetBytes("PREFIX_STUB"),
            SimSave = new SimSaveSection
            {
                Version = 15,
                SimWidth = sw,
                SimHeight = sh,
                RawBytes = simRaw,
            },
            Ksav = new KsavSection
            {
                MajorVersion = 7,
                MinorVersion = 39,
                Groups = new List<KsavPrefabGroup>(groups.Values),
            },
            GameSaveDataSection = Encoding.UTF8.GetBytes("GSD_STUB"),
        };

        return SingleWorldSaveSplicer.Write(doc);
    }

    private static KSerializationTemplateEntry MakeMinimalTemplate(string name)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        SingleWorldSaveSplicer.WriteKleiString(w, name);
        w.Write(1); // 1 field
        w.Write(0); // 0 props
        SingleWorldSaveSplicer.WriteKleiString(w, "InstanceID");
        w.Write((byte)6); // Int32
        return new KSerializationTemplateEntry { TypeName = name, RawBytes = ms.ToArray() };
    }

    private static int ReadSimCellElem(SimSaveSection sim, int x, int y)
    {
        int simCell = (y + 1) * sim.SimWidth + (x + 1);
        return BitConverter.ToInt32(sim.RawBytes, SimSaveSection.HeaderSize + simCell * 16);
    }

    private static SaveLoadRootRecord MakeEntity(string tag, float x, float y, int id) => new SaveLoadRootRecord
    {
        PrefabTag = tag,
        PosX = x,
        PosY = y,
        RotW = 1f,
        ScaleX = 1f,
        ScaleY = 1f,
        ScaleZ = 1f,
        Components = new List<SaveComponentBlob>
        {
            new SaveComponentBlob { TypeName = "KPrefabID", RawBytes = BitConverter.GetBytes(id) },
            new SaveComponentBlob { TypeName = "PrimaryElement", RawBytes = new byte[4] },
        },
    };

    private static SaveLoadRootRecord MakeDupe(string tag, float x, float y, int dupeId)
    {
        var r = MakeEntity(tag, x, y, dupeId);
        r.Components.Add(new SaveComponentBlob { TypeName = "MinionIdentity", RawBytes = new byte[4] });
        return r;
    }

    private static SaveLoadRootRecord MakeProxy(int proxyId, int targetDupeId)
    {
        // Real ONI places ALL MinionAssignablesProxy records at (0.0, 0.0)!
        var r = MakeEntity("MinionAssignablesProxy", 0f, 0f, proxyId);
        r.Components.Add(new SaveComponentBlob { TypeName = "MinionAssignablesProxy", RawBytes = BitConverter.GetBytes(targetDupeId) });
        return r;
    }

    private static SaveLoadRootRecord MakeWornEquippable(string tag, int suitId, int proxyId)
    {
        // Real ONI places worn Equippable gear at (0.0, 0.0) with Equippable blob = [3 bools][int32 refLen=4][int32 proxyId]
        var r = MakeEntity(tag, 0f, 0f, suitId);
        byte[] eq = new byte[11];
        eq[0] = 1; // isEquipped
        Buffer.BlockCopy(BitConverter.GetBytes(4), 0, eq, 3, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(proxyId), 0, eq, 7, 4);
        r.Components.Add(new SaveComponentBlob { TypeName = "Equippable", RawBytes = eq });
        return r;
    }

    private static SaveLoadRootRecord MakeMinionStorage(string tag, float x, float y, int id, int storedId)
    {
        var r = MakeEntity(tag, x, y, id);
        r.Components.Add(new SaveComponentBlob { TypeName = "MinionStorage", RawBytes = BitConverter.GetBytes(storedId) });
        return r;
    }

    private static SaveLoadRootRecord MakeStoredMinion(int storedId)
    {
        var r = MakeEntity("StoredMinion", 0f, 0f, storedId);
        r.Components.Add(new SaveComponentBlob { TypeName = "StoredMinionIdentity", RawBytes = new byte[4] });
        return r;
    }

    private static SaveLoadRootRecord MakeEntityWithInlineStorage(string tag, float x, float y, int lockerId, int storedItemId)
    {
        var r = MakeEntity(tag, x, y, lockerId);
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8);
        w.Write(new byte[10]); // 10-byte Storage+Workable KSerialization header
        w.Write(1);            // 1 inline item
        SingleWorldSaveSplicer.WriteKleiString(w, "SandStone");
        w.Write(0f); w.Write(0f); w.Write(0f);
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
        w.Write(1f); w.Write(1f); w.Write(1f);
        w.Write((byte)0);
        w.Write(1);
        SingleWorldSaveSplicer.WriteKleiString(w, "KPrefabID");
        w.Write(4);
        w.Write(storedItemId);
        w.Flush();
        r.Components.Add(new SaveComponentBlob { TypeName = "Storage", RawBytes = ms.ToArray() });
        return r;
    }

    private static SaveLoadRootRecord MakeRocketDoor(string tag, float x, float y, int id, int targetWorldId = 7)
    {
        var r = MakeEntity(tag, x, y, id);
        r.Components.Add(new SaveComponentBlob { TypeName = "ClustercraftExteriorDoor", RawBytes = BitConverter.GetBytes(targetWorldId) });
        return r;
    }

    private abstract class FakeBaseBucket { }

    private sealed class FakeTypedBucket<T> : FakeBaseBucket
    {
        public readonly List<T> Items = new List<T>();
        public readonly List<T> Updated = new List<T>();
    }

    private sealed class FakeNonGenericBucket : FakeBaseBucket { }

    private class FakeSmiBase
    {
        public bool Paused;
    }

    private sealed class FakeScaldingSmi : FakeSmiBase { }

    private sealed class FakePrivateRadSmi : FakeSmiBase { }

    private sealed class FakeNonSmiUpdater { }

    private static void FakeHandleTypedSmiBucket<T>(FakeBaseBucket raw, float dt) where T : FakeSmiBase
    {
        var b = (FakeTypedBucket<T>)raw;
        for (int i = 0; i < b.Items.Count; i++)
        {
            if (!b.Items[i].Paused)
                b.Updated.Add(b.Items[i]);
        }
    }

    private static void GenericStateMachineBucketDispatchMatchesDerivedTypes()
    {
        var openHandler = typeof(Protocol28WorldTimelineTests).GetMethod(
            nameof(FakeHandleTypedSmiBucket),
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        AssertTrue(openHandler != null, "open handler must exist");

        // Prove the exact C# invariance trap we fixed: FakeTypedBucket<FakeScaldingSmi> is NOT FakeTypedBucket<FakeSmiBase>.
        FakeBaseBucket scaldingBucketRaw = new FakeTypedBucket<FakeScaldingSmi>();
        AssertFalse(scaldingBucketRaw is FakeTypedBucket<FakeSmiBase>, "C# generic class must be invariant");

        var scaldingDispatch = WorldTimelineBucketDispatch.ResolveGenericSubtypeDispatcher<FakeBaseBucket>(
            scaldingBucketRaw.GetType(), typeof(FakeTypedBucket<>), typeof(FakeSmiBase), openHandler);
        AssertTrue(scaldingDispatch != null, "derived public/nested SM bucket must match");

        var scaldingBucket = (FakeTypedBucket<FakeScaldingSmi>)scaldingBucketRaw;
        var pausedDupe = new FakeScaldingSmi { Paused = true };
        var activeDupe = new FakeScaldingSmi { Paused = false };
        scaldingBucket.Items.Add(pausedDupe);
        scaldingBucket.Items.Add(activeDupe);
        scaldingDispatch!(scaldingBucketRaw, 0.2f);
        AssertEqual(1, scaldingBucket.Updated.Count);
        AssertTrue(ReferenceEquals(activeDupe, scaldingBucket.Updated[0]), "only active world SM should update");

        // Private nested derived SM type must also resolve cleanly.
        var radBucket = new FakeTypedBucket<FakePrivateRadSmi>();
        var radDispatch = WorldTimelineBucketDispatch.ResolveGenericSubtypeDispatcher<FakeBaseBucket>(
            radBucket.GetType(), typeof(FakeTypedBucket<>), typeof(FakeSmiBase), openHandler);
        AssertTrue(radDispatch != null, "derived private nested SM bucket must match");

        // Base SM type itself must also resolve.
        var baseBucket = new FakeTypedBucket<FakeSmiBase>();
        var baseDispatch = WorldTimelineBucketDispatch.ResolveGenericSubtypeDispatcher<FakeBaseBucket>(
            baseBucket.GetType(), typeof(FakeTypedBucket<>), typeof(FakeSmiBase), openHandler);
        AssertTrue(baseDispatch != null, "base SM bucket must match");

        // Non-SM generic bucket (e.g. ISim200ms) and non-generic bucket must return null so they fall through.
        var simBucket = new FakeTypedBucket<FakeNonSmiUpdater>();
        AssertTrue(WorldTimelineBucketDispatch.ResolveGenericSubtypeDispatcher<FakeBaseBucket>(
            simBucket.GetType(), typeof(FakeTypedBucket<>), typeof(FakeSmiBase), openHandler) == null,
            "non-SM generic bucket must not match SM dispatcher");
        AssertTrue(WorldTimelineBucketDispatch.ResolveGenericSubtypeDispatcher<FakeBaseBucket>(
            typeof(FakeNonGenericBucket), typeof(FakeTypedBucket<>), typeof(FakeSmiBase), openHandler) == null,
            "non-generic bucket must not match SM dispatcher");
    }

    private static void DedicatedRollbackCommandParsingAndSecurity()
    {
        var ok = DedicatedCommandParser.Parse("/rollback w0 cp_manual_20261214_163545_c0362_p36.sav");
        AssertEqual(DedicatedCommandKind.Rollback, ok.Kind);
        AssertTrue(ok.RequiresAdmin && ok.IsSensitive, "/rollback must require admin");
        AssertTrue(string.IsNullOrEmpty(ok.ParseError), ok.ParseError);
        AssertEqual(0, ok.WorldId ?? -1);
        AssertEqual("cp_manual_20261214_163545_c0362_p36.sav", ok.TargetQuery);
        AssertFalse(DedicatedCommandParser.IsAuthorized(ok, CommandAuthority.Player), "player must not be authorized for /rollback");
        AssertTrue(DedicatedCommandParser.IsAuthorized(ok, CommandAuthority.Admin), "admin must be authorized");
        AssertTrue(DedicatedCommandParser.IsAuthorized(ok, CommandAuthority.Console), "console must be authorized");

        var list = DedicatedCommandParser.Parse("/rollback list");
        AssertEqual(DedicatedCommandKind.Rollback, list.Kind);
        AssertEqual("list", list.OpAction);
        AssertTrue(string.IsNullOrEmpty(list.ParseError), list.ParseError);

        var traversal = DedicatedCommandParser.Parse("/rollback 0 ../evil.sav");
        AssertEqual(DedicatedCommandKind.Rollback, traversal.Kind);
        AssertTrue(!string.IsNullOrEmpty(traversal.ParseError), "path traversal must be rejected");
    }

    private static void RollbackNeverDoubleShiftsGameScheduler()
    {
        // Regression guard for single-world rollback double-shifting GameScheduler (missed volcano eruptions):
        // GameScheduler is never serialized in .sav; load-time ScheduleGoTo callbacks (including pre-shifted
        // Geyser.OnSpawn timers) are already anchored to the live post-reload GameClock.
        double rbDelta = WorldTimelineShiftRules.ComputeSchedulerShiftDelta(
            deltaSeconds: 3497.4,
            flushedSchedulerDebtSeconds: 600.0,
            shiftScheduler: true,
            isRollback: true);
        AssertEqual(0.0, rbDelta);
        AssertFalse(
            WorldTimelineShiftRules.ShouldShiftScheduler(
                shiftScheduler: true,
                isRollback: true,
                effectiveSchedulerDelta: 3497.4,
                hasSuspendedEntries: true),
            "rollback must never shift load-time GameScheduler entries");

        // Pre-save flush (shiftScheduler: false) must also leave GameScheduler untouched.
        double flushDelta = WorldTimelineShiftRules.ComputeSchedulerShiftDelta(
            deltaSeconds: 600.0,
            flushedSchedulerDebtSeconds: 0.0,
            shiftScheduler: false,
            isRollback: false);
        AssertEqual(0.0, flushDelta);
        AssertFalse(
            WorldTimelineShiftRules.ShouldShiftScheduler(
                shiftScheduler: false,
                isRollback: false,
                effectiveSchedulerDelta: 600.0,
                hasSuspendedEntries: true),
            "pre-save flush must not touch GameScheduler");

        // Live unpause (isRollback: false, shiftScheduler: true) combines accrued pause time + flushed scheduler debt.
        double resumeDelta = WorldTimelineShiftRules.ComputeSchedulerShiftDelta(
            deltaSeconds: 158.4,
            flushedSchedulerDebtSeconds: 600.0,
            shiftScheduler: true,
            isRollback: false);
        AssertTrue(Math.Abs(resumeDelta - 758.4) < 1e-6, $"expected 758.4, got {resumeDelta}");
        AssertTrue(
            WorldTimelineShiftRules.ShouldShiftScheduler(
                shiftScheduler: true,
                isRollback: false,
                effectiveSchedulerDelta: resumeDelta,
                hasSuspendedEntries: false),
            "live unpause with positive shift must update GameScheduler");
        AssertTrue(
            WorldTimelineShiftRules.ShouldShiftScheduler(
                shiftScheduler: true,
                isRollback: false,
                effectiveSchedulerDelta: 0.0,
                hasSuspendedEntries: true),
            "live unpause with suspended entries must re-enqueue them even when delta == 0");
    }

    private static void SuspendedSchedulerEntriesNeverDoubleShifted()
    {
        // Reproduces the 2026-12-17 production volcano PressureDoor stuck-open bug:
        // w4 paused at T=100.0 while Door.Controller.closedelay had a 0.3s remaining ScheduleGoTo(closing)
        // due at 100.3; w4 stayed paused for 9959.9s (16.6 cycles) and resumed at T=10059.9.
        // Previously ApplyTimeShiftToWorld re-enqueued suspended entries BEFORE shifting scheduler.entries,
        // double-shifting them to 100.3 + 2 * 9959.9 = 20020.1 (+16.6 cycles in the future).
        var live = new (double DueTime, bool TargetWorld, bool IsCarePackage)[]
        {
            (15000.0, true, false),  // w4 long timer (e.g. geyser) still in scheduler.entries
            (10070.0, false, false), // w0 running timer (must remain untouched)
            (10065.0, true, true),   // CarePackage on w4 (never shifted)
        };
        var suspended = new (double OriginalTime, double RemainingSeconds, bool IsRelativeDelay, bool IsCarePackage)[]
        {
            (100.3, 0.0, false, false), // PressureDoor closedelay ScheduleGoTo(0.5f, closing)
            (105.0, 0.0, false, true),  // CarePackage suspended while paused
        };

        var (liveOut, suspOut) = WorldTimelineShiftRules.PlanSchedulerResume(
            live,
            suspended,
            resumeGlobalTime: 10059.9,
            effectiveSchedulerDelta: 9959.9);

        AssertEqual(3, liveOut.Count);
        AssertTrue(Math.Abs(liveOut[0] - 24959.9) < 1e-6, $"w4 live timer expected 24959.9, got {liveOut[0]}");
        AssertTrue(Math.Abs(liveOut[1] - 10070.0) < 1e-6, $"w0 timer must be untouched, got {liveOut[1]}");
        AssertTrue(Math.Abs(liveOut[2] - 10065.0) < 1e-6, $"CarePackage live timer must not shift, got {liveOut[2]}");

        AssertEqual(2, suspOut.Count);
        // Must fire 0.3s after resume (10060.2), NEVER 20020.1!
        AssertTrue(Math.Abs(suspOut[0] - 10060.2) < 1e-6, $"Door closedelay expected 10060.2 (0.3s after resume), got {suspOut[0]}");
        AssertTrue(Math.Abs(suspOut[1] - 105.0) < 1e-6, $"Suspended CarePackage expected original 105.0 so it fires immediately, got {suspOut[1]}");
    }

    private static void SchedulerEntriesCreatedWhilePausedUseRelativeDelay()
    {
        // w4 paused at T=100.0; at T=6100.0 (after 6000s of flushed pause debt), a 0.5s timer is
        // scheduled while w4 is still paused (e.g. LiveWorldSwap respawn of Door in closedelay or
        // player action while paused). When w4 resumes at T=10100.0 (schedDelta=10000.0), it MUST
        // fire at 10100.5 (0.5s after resume), NOT 16100.5!
        double resumed = WorldTimelineShiftRules.ComputeSuspendedResumeTime(
            originalTime: 6100.5,
            remainingSeconds: 0.5,
            isRelativeDelay: true,
            resumeGlobalTime: 10100.0,
            effectiveSchedulerDelta: 10000.0,
            isCarePackage: false);
        AssertTrue(Math.Abs(resumed - 10100.5) < 1e-6, $"Relative-delay timer expected 10100.5, got {resumed}");

        // Zero-delta pause/resume still preserves relative delay cleanly.
        double zeroDelta = WorldTimelineShiftRules.ComputeSuspendedResumeTime(
            originalTime: 500.5,
            remainingSeconds: 0.5,
            isRelativeDelay: true,
            resumeGlobalTime: 500.0,
            effectiveSchedulerDelta: 0.0,
            isCarePackage: false);
        AssertTrue(Math.Abs(zeroDelta - 500.5) < 1e-6, $"Zero-delta relative timer expected 500.5, got {zeroDelta}");

        // CarePackage relative delay fires immediately upon resume.
        double carePkg = WorldTimelineShiftRules.ComputeSuspendedResumeTime(
            originalTime: 500.5,
            remainingSeconds: 0.5,
            isRelativeDelay: true,
            resumeGlobalTime: 10100.0,
            effectiveSchedulerDelta: 10000.0,
            isCarePackage: true);
        AssertTrue(Math.Abs(carePkg - 10100.0) < 1e-6, $"Relative CarePackage expected resumeNow 10100.0, got {carePkg}");
    }

    private static void AssertTrue(bool cond, string? msg = null)
    {
        if (!cond) throw new InvalidOperationException(msg ?? "Expected true");
    }

    private static void AssertFalse(bool cond, string? msg = null)
    {
        if (cond) throw new InvalidOperationException(msg ?? "Expected false");
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"Expected {expected}, got {actual}");
    }
}
