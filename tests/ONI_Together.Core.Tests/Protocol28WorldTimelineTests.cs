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
        var r = MakeEntity("MinionAssignablesProxy", -50f, -50f, proxyId);
        r.Components.Add(new SaveComponentBlob { TypeName = "MinionAssignablesProxy", RawBytes = BitConverter.GetBytes(targetDupeId) });
        return r;
    }

    private static SaveLoadRootRecord MakeRocketDoor(string tag, float x, float y, int id)
    {
        var r = MakeEntity(tag, x, y, id);
        r.Components.Add(new SaveComponentBlob { TypeName = "ClustercraftExteriorDoor", RawBytes = new byte[4] });
        return r;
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
