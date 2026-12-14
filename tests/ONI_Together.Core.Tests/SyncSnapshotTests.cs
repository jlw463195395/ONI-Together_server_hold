using System.Text;
using Shared.Diagnostics;
using Shared.ServerMode;
using Shared.Sync;

static class SyncSnapshotTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("snapshot format round-trips every record type", FormatRoundTrips),
        ("snapshot format skips unknown records and counts broken ones", FormatSkipsUnknownRecords),
        ("snapshot format cleans tabs and line breaks out of values", FormatCleansValues),
        ("snapshot dump survives gzip and refuses an oversized one", CompressRoundTrip),
        ("snapshot diff finds missing, extra and NetId-mismatched objects", DiffObjects),
        ("snapshot diff compares object state by NetId with numeric tolerance", DiffStates),
        ("snapshot diff compares storages by holder and prefab totals", DiffStorages),
        ("snapshot diff compares duplicant equipment by NetId, then by name", DiffMinions),
        ("snapshot diff compares SyncVars and counts host-only ones", DiffSyncVars),
        ("snapshot diff compares cell digests and every cell of detail chunks", DiffCells),
        ("snapshot report lists the summary and the top categories", ReportFormats),
        ("snapshot upload assembles out-of-order chunks and ignores repeats", UploadAssembles),
        ("snapshot upload rejects chunks that do not belong", UploadRejects),
        ("snapshot pacer keeps to its byte budget", PacerBudget),
        ("snapshot session waits for every client or a timeout", SessionPhases),
        ("snapshot detail chunks: compact digest round-trip and worst-first choice", DetailChunks),
        ("snapshot tag sanitizing", TagSanitize),
        ("snapshot console command parses start, cancel, status and report", ParseSnapshotCommand),
        ("snapshot folder report covers every client dump", FolderReport),
        ("snapshot pause hold stays isolated from hot-join SnapshotCapture", PauseHoldIsolation),
    };

    private static SyncSnapshotDump Sample(string name)
    {
        var d = new SyncSnapshotDump();
        d.Header["name"] = name;
        d.Header["cycle"] = "309";
        d.Entities.Add(new EntityRecord { NetId = 10, Instance = 1, Prefab = "Ladder", Cell = 500, World = 0, Kind = "building", Mass = 100f, Temperature = 293.1f, State = "Neutral Copper" });
        d.Entities.Add(new EntityRecord { NetId = 11, Instance = 2, Prefab = "Algae", Cell = 501, World = 0, Kind = "stored", Mass = 5f, Holder = 20, HolderPrefab = "StorageLocker", StorageIndex = 0, HolderMirrored = true });
        var s = new SnapshotState { NetId = 10, Instance = 1, Prefab = "Ladder" };
        s.Fields["anim"] = "idle";
        s.Fields["meter"] = "0.5";
        d.States.Add(s);
        d.Storages.Add(new SnapshotStorage { Holder = 20, HolderPrefab = "StorageLocker", Index = 0, Cell = 502, World = 0, Count = 1, Mass = 5f, Items = "Algae#11:5" });
        var m = new SnapshotMinion { NetId = 30, Name = "Meep", Cell = 503, World = 0 };
        m.Fields["eq.Suit"] = "Atmo_Suit#40";
        d.Minions.Add(m);
        d.SyncVars.Add(new SnapshotSyncVar { NetId = 10, Type = "AnimStateSyncer", BehaviourId = 7, Group = -1, Field = "State", Value = "3" });
        d.Cells.Add(new CellDigestEntry { World = 0, ChunkX = 1, ChunkY = 2, Cells = 256, ElementHash = 0xABCDEF0123456789UL, SolidHash = 42, Mass = 1000, GasMass = 1, LiquidMass = 999, Temperature = 300 });
        var x = new SnapshotCellChunk { World = 0, ChunkX = 1, ChunkY = 2 };
        x.Cells[1234] = SyncSnapshotFormat.CellValue("Water", 999f, 300f);
        d.CellDetail.Add(x);
        return d;
    }

    private static string Text(SyncSnapshotDump d)
    {
        var sb = new StringBuilder();
        SyncSnapshotFormat.Write(sb, d);
        return sb.ToString();
    }

    private static void FormatRoundTrips()
    {
        var back = SyncSnapshotFormat.Parse(Text(Sample("host")));
        Check.Equal(0, back.BadLines);
        Check.Equal("host", back.Get("name"));
        Check.Equal(2, back.Entities.Count);
        Check.Equal("StorageLocker", back.Entities[1].HolderPrefab);
        Check.True(back.Entities[1].HolderMirrored);
        Check.Equal("Neutral Copper", back.Entities[0].State);
        Check.Equal("0.5", back.States[0].Fields["meter"]);
        Check.Equal("h20:0", back.Storages[0].Key);
        Check.Equal("Atmo_Suit#40", back.Minions[0].Fields["eq.Suit"]);
        Check.Equal("10|7|State", back.SyncVars[0].Key);
        Check.Equal(0xABCDEF0123456789UL, back.Cells[0].ElementHash);
        Check.Equal("Water:999:300", back.CellDetail[0].Cells[1234]);
    }

    private static void FormatSkipsUnknownRecords()
    {
        var d = SyncSnapshotFormat.Parse(SyncSnapshotFormat.Magic + "\nZ\tfuture\trecord\nE\tnot-a-number\nH\tname\tx\n");
        Check.Equal(1, d.BadLines);
        Check.Equal("x", d.Get("name"));
    }

    private static void FormatCleansValues()
    {
        Check.Equal("a b c", SyncSnapshotFormat.Clean("a\tb\nc"));
        Check.Equal(3, SyncSnapshotFormat.Clean("abcdef", 3).Length);
        var d = new SyncSnapshotDump();
        var s = new SnapshotState { NetId = 1, Prefab = "X" };
        s.Fields["owner"] = "Name\twith tab";
        d.States.Add(s);
        Check.Equal("Name with tab", SyncSnapshotFormat.Parse(Text(d)).States[0].Fields["owner"]);
    }

    private static void CompressRoundTrip()
    {
        string text = Text(Sample("c"));
        Check.Equal(text, SyncSnapshotFormat.Decompress(SyncSnapshotFormat.Compress(text)));
        Check.Throws<InvalidDataException>(() => SyncSnapshotFormat.Decompress(SyncSnapshotFormat.Compress(new string('x', 70000)), 65536));
    }

    private static void DiffObjects()
    {
        var host = Sample("host");
        var client = Sample("client");
        host.Entities.Add(new EntityRecord { NetId = 50, Instance = 9, Prefab = "Atmo_Suit", Cell = 600, Kind = "item", Mass = 10 });
        client.Entities.Add(new EntityRecord { NetId = 51, Instance = 8, Prefab = "Atmo_Suit", Cell = 600, Kind = "item", Mass = 10 });
        client.Entities.Add(new EntityRecord { NetId = 70, Instance = 7, Prefab = "Hatch", Cell = 700, Kind = "creature", Mass = 100 });
        host.Entities.Add(new EntityRecord { NetId = 80, Instance = 6, Prefab = "Squirrel", Cell = 800, Kind = "creature", Mass = 100 });
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(1, r.NetIdMismatch);
        Check.Equal(1, r.MissingOnClient);
        Check.Equal(1, r.ExtraOnClient);
        Check.Equal("client", r.ClientName);
    }

    private static void DiffStates()
    {
        var host = Sample("host");
        var client = Sample("client");
        client.States[0].Fields["meter"] = "0.504"; // within tolerance
        client.States[0].Fields["anim"] = "working_loop";
        client.States[0].Fields["hidden"] = "1";
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(1, r.StatesCompared);
        Check.Equal(2, r.States.Count);
        Check.True(r.States.Any(d => d.Field == "anim" && d.Host == "idle" && d.Client == "working_loop"));
        Check.True(r.States.Any(d => d.Field == "hidden" && d.Host == "(none)"));
    }

    private static void DiffStorages()
    {
        var host = Sample("host");
        var client = Sample("client");
        client.Storages[0].Items = "Algae#99:4.97";
        host.Storages.Add(new SnapshotStorage { Holder = 21, HolderPrefab = "Refrigerator", Count = 2, Items = "Meat#1:1;Meat#2:1" });
        client.Storages.Add(new SnapshotStorage { Holder = 22, HolderPrefab = "GasPump", Count = 1, Items = "Oxygen#5:0.2" });
        client.Storages.Add(new SnapshotStorage { Holder = 23, HolderPrefab = "LiquidPump", Count = 0, Items = "" });
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(1, r.StoragesCompared);
        Check.Equal(2, r.Storages.Count); // the 1 % rebuilt locker is the same; the fridge is missing, the pump extra, the empty pump ignored
        Check.True(r.Storages.Any(d => d.Kind == "missing" && d.Host == "Meat=2"));
        Check.True(r.Storages.Any(d => d.Kind == "extra" && d.HolderPrefab == "GasPump"));
        client.Storages[0].Items = "Algae#99:2";
        Check.Equal("content", SyncSnapshotDiff.Compare(host, client).Storages.First(d => d.Key == "h20:0").Kind);
        Check.Equal(3.0, SyncSnapshotDiff.ItemTotals("Dirt#1:1;Dirt#2:2;Sand:4")["Dirt"]);
    }

    private static void DiffMinions()
    {
        var host = Sample("host");
        var client = Sample("client");
        client.Minions[0].NetId = 31;
        client.Minions[0].Fields["eq.Suit"] = "(none)";
        client.Minions[0].Fields["own.Bed"] = "Bed@1000";
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(1, r.MinionsCompared);
        Check.True(r.Minions.Any(d => d.Field == "netId"));
        Check.True(r.Minions.Any(d => d.Field == "eq.Suit" && d.Host == "Atmo_Suit#40"));
        Check.True(r.Minions.Any(d => d.Field == "own.Bed" && d.Host == "(none)"));
    }

    private static void DiffSyncVars()
    {
        var host = Sample("host");
        var client = Sample("client");
        client.SyncVars[0].Value = "4";
        host.SyncVars.Add(new SnapshotSyncVar { NetId = 12, Type = "StatusItemsSyncer", BehaviourId = 1, Group = 5, Field = "Blob", Value = "x" });
        host.SyncVars.Add(new SnapshotSyncVar { NetId = 13, Type = "PlantSyncer", BehaviourId = 2, Field = "Growth", Value = "0.500" });
        client.SyncVars.Add(new SnapshotSyncVar { NetId = 13, Type = "PlantSyncer", BehaviourId = 2, Field = "Growth", Value = "0.5" });
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(2, r.SyncVarsCompared);
        Check.Equal(1, r.SyncVars.Count);
        Check.Equal(1, r.SyncVarsHostOnly);
        Check.Equal(1, r.SyncVarsHostOnlyByType["StatusItemsSyncer"]);
        Check.True(SyncSnapshotDiff.SameValue("1.000", "1.005"));
        Check.False(SyncSnapshotDiff.SameValue("idle", "Idle"));
    }

    private static void DiffCells()
    {
        var host = Sample("host");
        var client = Sample("client");
        client.Cells[0].ElementHash = 1;
        client.CellDetail[0].Cells[1234] = SyncSnapshotFormat.CellValue("Ice", 999f, 300f);
        client.CellDetail[0].Cells[1235] = SyncSnapshotFormat.CellValue("Oxygen", 0.1f, 300f);
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(1, r.Cells.ElementMismatch);
        Check.Equal(1, r.CellChunksDrifted);
        Check.Equal(1, r.DetailChunksCompared);
        Check.Equal(2, r.DetailCellMismatches);
        Check.True(SyncSnapshotDiff.SameCell("Water:100:300", "Water:100.5:300.9"));
        Check.False(SyncSnapshotDiff.SameCell("Water:100:300", "Water:100:302"));
    }

    private static void ReportFormats()
    {
        var host = Sample("host");
        var client = Sample("client");
        client.States[0].Fields["anim"] = "off";
        client.Entities.RemoveAt(0);
        var r = SyncSnapshotDiff.Compare(host, client);
        var lines = SyncSnapshotReport.Format(r, host, client, 10);
        Check.True(lines[1].StartsWith("SUMMARY client=client missingOnClient=1", System.StringComparison.Ordinal));
        Check.True(lines.Any(l => l.Contains("missing-on-client Ladder")));
        Check.True(lines.Any(l => l.StartsWith("[CELLS]", System.StringComparison.Ordinal)));
        Check.Equal("object missing-on-client Ladder", SyncSnapshotReport.TopCategories(r, 1)[0].Key);
    }

    private static void UploadAssembles()
    {
        var data = Enumerable.Range(0, 40000).Select(i => (byte)(i * 7)).ToArray();
        int chunks = SnapshotChunking.ChunkCount(data.Length);
        Check.Equal(3, chunks);
        var a = new SnapshotUploadAssembler(chunks, data.Length);
        Check.True(a.Accept(2, chunks, data.Length, SnapshotChunking.Slice(data, 2), out bool n2, out _));
        Check.True(n2);
        Check.True(a.Accept(0, chunks, data.Length, SnapshotChunking.Slice(data, 0), out bool n0, out _));
        Check.True(n0);
        Check.True(a.Accept(0, chunks, data.Length, SnapshotChunking.Slice(data, 0), out bool dup0, out _));
        Check.False(dup0);
        Check.True(a.Accept(1, chunks, data.Length, SnapshotChunking.Slice(data, 1), out bool n1, out _));
        Check.True(n1);
        Check.True(a.IsComplete);
        Check.Sequence(data, a.Assemble());
    }

    private static void UploadRejects()
    {
        var a = new SnapshotUploadAssembler(2, 100);
        Check.False(a.Accept(2, 2, 100, new byte[10], out var e1));
        Check.Equal("index out of range", e1);
        Check.False(a.Accept(0, 3, 100, new byte[10], out _));
        Check.False(a.Accept(0, 2, 100, new byte[200], out _));
        Check.Throws<InvalidOperationException>(() => a.Assemble());
        Check.Throws<ArgumentOutOfRangeException>(() => new SnapshotUploadAssembler(1, SnapshotUploadAssembler.MaxBytes + 1));
        Check.Throws<ArgumentOutOfRangeException>(() => new SnapshotUploadAssembler(10, 5));
    }

    private static void PacerBudget()
    {
        var p = new SnapshotUploadPacer(16384, 16384);
        Check.True(p.TryTake(0, 16384));
        Check.False(p.TryTake(0.5, 16384));
        Check.True(p.TryTake(1.0, 16384));
        Check.False(p.TryTake(1.0, 1));
    }

    private static void SessionPhases()
    {
        var s = new SyncSnapshotSessionModel("t", 7, 100);
        s.Add(1, "a");
        s.Add(2, "b");
        s.Enter(SnapshotPhase.Preparing, 101);
        s.Peers[1].Ready = true;
        Check.False(s.AllSettled);
        Check.False(s.Expired(110, 20));
        Check.True(s.Expired(122, 20));
        Check.Equal(1, s.FailPending("not ready"));
        Check.True(s.AllSettled);
        s.Enter(SnapshotPhase.Capturing, 122);
        Check.False(s.AllSettled);
        s.Drop(1, "left");
        Check.True(s.AllSettled);
        Check.Equal("not ready", s.Peers[2].Failed);
        s.Enter(SnapshotPhase.Done, 130);
        Check.True(s.IsTerminal);
    }

    private static void DetailChunks()
    {
        int key = SnapshotDetailChunks.Pack(3, 106, 18);
        SnapshotDetailChunks.Unpack(key, out int w, out int cx, out int cy);
        Check.Equal((3, 106, 18), (w, cx, cy));
        CellDigestEntry Row(int x, ulong element, double mass, double temp) =>
            new CellDigestEntry { World = 1, ChunkX = x, ChunkY = 0, Cells = 256, ElementHash = element, SolidHash = 5, Mass = mass, Temperature = temp };
        var host = new[] { Row(0, 1, 100, 300), Row(1, 2, 100, 300), Row(2, 3, 100, 300), Row(3, 4, 100, 300), Row(4, 5, 100, 300) };
        var client = new[] { Row(0, 1, 100, 300), Row(1, 9, 90, 300), Row(2, 3, 150, 300), Row(3, 4, 100, 310), Row(4, 7, 50, 300) };
        var decoded = SnapshotDetailChunks.Decode(SnapshotDetailChunks.Encode(client));
        Check.Equal(5, decoded.Count);
        var chosen = SnapshotDetailChunks.Select(host, decoded, 10);
        Check.Sequence(new[] { SnapshotDetailChunks.Pack(1, 4, 0), SnapshotDetailChunks.Pack(1, 1, 0), SnapshotDetailChunks.Pack(1, 2, 0), SnapshotDetailChunks.Pack(1, 3, 0) }, chosen);
        Check.Equal(2, SnapshotDetailChunks.Select(host, decoded, 2).Count);
    }

    private static void TagSanitize()
    {
        Check.Equal("live-1_a", SnapshotTag.Sanitize(" live-1 a "));
        Check.Equal("", SnapshotTag.Sanitize("../../"));
        Check.Equal("", SnapshotTag.Sanitize("CON"));
        Check.Equal("", SnapshotTag.Sanitize("..nul.."));
        Check.Equal("", SnapshotTag.Sanitize("com1"));
        Check.Equal("", SnapshotTag.Sanitize("LPT9"));
        Check.Equal("CON_txt", SnapshotTag.Sanitize("CON.txt"));
        Check.Equal(40, SnapshotTag.Sanitize(new string('a', 60)).Length);
    }

    private static void ParseSnapshotCommand()
    {
        var start = DedicatedCommandParser.Parse("/snapshot start live1 rate=32 hold");
        Check.Equal(DedicatedCommandKind.Snapshot, start.Kind);
        Check.True(start.RequiresAdmin);
        Check.Equal("start", start.Args[0]);
        var bare = DedicatedCommandParser.Parse("snapshot", allowMissingLeadingSlash: true);
        Check.Equal(DedicatedCommandKind.Snapshot, bare.Kind);
        Check.Equal(0, bare.Args.Length);
        Check.True(DedicatedCommandParser.BuildHelpText(true).Contains("/snapshot"));
    }

    private static void FolderReport()
    {
        string dir = Path.Combine(Path.GetTempPath(), "oni-snap-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllBytes(Path.Combine(dir, SyncSnapshotFolder.HostFile), SyncSnapshotFormat.Compress(Text(Sample("host"))));
            var client = Sample("alice");
            client.Entities.RemoveAt(0);
            File.WriteAllBytes(Path.Combine(dir, "alice-1" + SyncSnapshotFolder.Extension), SyncSnapshotFormat.Compress(Text(client)));
            File.WriteAllBytes(Path.Combine(dir, "bob-2" + SyncSnapshotFolder.Extension), new byte[] { 1, 2, 3 });
            var summary = SyncSnapshotFolder.BuildReport(dir, 10);
            Check.Equal(2, summary.Count);
            Check.True(summary[0].Contains("client=alice missingOnClient=1"));
            Check.True(summary[1].StartsWith("bob-2", StringComparison.Ordinal));
            string report = File.ReadAllText(Path.Combine(dir, SyncSnapshotFolder.ReportFile));
            Check.True(report.Contains("==== host vs alice ===="));
            Check.True(File.Exists(Path.Combine(dir, SyncSnapshotFolder.SummaryFile)));
        }
        finally { Directory.Delete(dir, true); }
    }

    private static void PauseHoldIsolation()
    {
        Check.True(DedicatedTimelinePolicy.HasTransientOperationalHold(PauseHoldReason.SyncSnapshot));
        var hold = new PauseHold();
        Check.Equal(PauseHoldAction.Pause, hold.Acquire(PauseHoldReason.SyncSnapshot));
        Check.Equal(PauseHoldAction.None, hold.Acquire(PauseHoldReason.SnapshotCapture));
        // Concurrent hot-join finishing its SnapshotCapture must not release SyncSnapshot.
        Check.Equal(PauseHoldAction.None, hold.Release(PauseHoldReason.SnapshotCapture, true));
        Check.True((hold.Reasons & PauseHoldReason.SyncSnapshot) != 0);
        // Clearing non-SyncSnapshot operational holds (as OnAllClientsReady does) must leave SyncSnapshot intact.
        Check.Equal(PauseHoldAction.None, hold.Release(PauseHoldReason.All & ~PauseHoldReason.SyncSnapshot, true));
        Check.True((hold.Reasons & PauseHoldReason.SyncSnapshot) != 0);
        // Releasing SyncSnapshot resumes cleanly.
        Check.Equal(PauseHoldAction.Resume, hold.Release(PauseHoldReason.SyncSnapshot, true));
        Check.Equal(PauseHoldReason.None, hold.Reasons);
    }
}
