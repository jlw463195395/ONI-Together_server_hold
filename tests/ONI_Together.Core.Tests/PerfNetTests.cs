using System.Linq;
using Shared.Perf;

/// <summary>perf/net: pure logic behind the bandwidth / jitter work (Shared/Perf).</summary>
static partial class PerfNetTests
{
    public static (string Name, System.Action Run)[] All => M1.Concat(M2).Concat(M3).Concat(M4).Concat(M5).Concat(M7).Concat(M8).ToArray();

    static readonly System.Collections.Generic.List<(string Name, System.Action Run)> M1 = new()
    {
        ("perf m1: keyed rates add, label once and rank by bytes", KeyedRatesRank),
        ("perf m1: keyed rates fold extra keys into one overflow row", KeyedRatesOverflow),
        ("perf m1: window is due after its interval and restarts on a clock rollback", WindowDue),
        ("perf m1: rate formatting is culture-invariant and scaled", FormatRates),
    };

    static void KeyedRatesRank()
    {
        var k = new KeyedRates<(int, int)>();
        var a = k.Add((1, 1), 2, 100, out bool newA);
        if (newA) a.Label = "a";
        var a2 = k.Add((1, 1), 1, 50, out bool newA2);
        var b = k.Add((2, 1), 10, 20, out bool newB);
        if (newB) b.Label = "b";
        Check.Equal(true, newA);
        Check.Equal(false, newA2);
        Check.Equal(true, ReferenceEquals(a, a2));
        Check.Equal(3L, a.Msgs);
        Check.Equal(150L, a.Bytes);
        Check.Equal(13L, k.TotalMsgs);
        Check.Equal(170L, k.TotalBytes);
        var byBytes = k.Top(5);
        Check.Equal("a", byBytes[0].Label);
        var byMsgs = k.Top(5, byBytes: false);
        Check.Equal("b", byMsgs[0].Label);
        Check.Equal(1, k.Top(1).Count);
        k.Clear();
        Check.Equal(0, k.Count);
        Check.Equal(0L, k.TotalBytes);
    }

    static void KeyedRatesOverflow()
    {
        var k = new KeyedRates<int>();
        for (int i = 0; i < KeyedRates<int>.MaxRows + 10; i++)
            k.Add(i, 1, 1, out _);
        Check.Equal(KeyedRates<int>.MaxRows, k.Count);
        long total = 0;
        foreach (var row in k.Top(KeyedRates<int>.MaxRows + 5)) total += row.Msgs;
        Check.Equal((long)KeyedRates<int>.MaxRows + 10, total);
    }

    static void WindowDue()
    {
        var w = new PerfWindow(30);
        Check.Equal(false, w.IsDue(100));
        Check.Equal(false, w.IsDue(129.9));
        Check.Equal(true, w.IsDue(130));
        Check.Equal(30.0, w.Elapsed(130));
        w.Restart(130);
        Check.Equal(false, w.IsDue(131));
        Check.Equal(false, w.IsDue(50)); // clock went backwards: restart, not due
        Check.Equal(false, w.IsDue(79));
        Check.Equal(true, w.IsDue(80));
    }

    static void FormatRates()
    {
        var saved = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Check.Equal("1.5KB/s", NetPerfFormat.ByteRate(3000, 2));
            Check.Equal("2.00MB/s", NetPerfFormat.ByteRate(4_000_000, 2));
            Check.Equal("500B/s", NetPerfFormat.ByteRate(1000, 2));
            Check.Equal("2.5/s", NetPerfFormat.MsgRate(5, 2));
            Check.Equal("551/s", NetPerfFormat.MsgRate(1102, 2));
            Check.Equal(0.0, NetPerfFormat.PerSecond(10, 0));
            Check.Equal(50, NetPerfFormat.Percent(1, 2));
            Check.Equal(0, NetPerfFormat.Percent(1, 0));
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = saved;
        }
    }

    static readonly System.Collections.Generic.List<(string Name, System.Action Run)> M2 = new()
    {
        ("perf m2: subscribe viewport first, then margin, never twice", PlannerSubscribesOnce),
        ("perf m2: a chunk that left the view is kept for the retention period", PlannerRetention),
        ("perf m2: retained chunks beyond the cap are dropped oldest first", PlannerCap),
        ("perf m2: bulk packer splits at the wire limit and keeps order", PackerSplits),
        ("perf m2: bulk packer refuses an item larger than any message", PackerOversized),
    };

    static System.Collections.Generic.List<int> L(params int[] v) => new System.Collections.Generic.List<int>(v);

    static void PlannerSubscribesOnce()
    {
        var p = new ChunkSubscriptionPlanner();
        var sc = new System.Collections.Generic.List<int>(); var sm = new System.Collections.Generic.List<int>(); var un = new System.Collections.Generic.List<int>();
        p.Plan(L(1, 2), L(1, 2, 3, 4), 0, sc, sm, un);
        Check.Sequence(L(1, 2), sc);
        Check.Sequence(L(3, 4), sm);
        Check.Equal(0, un.Count);
        // the camera moves one chunk: 3 becomes core (already subscribed through the margin), 5 is new margin
        p.Plan(L(2, 3), L(1, 2, 3, 4, 5), 0.1, sc, sm, un);
        Check.Equal(0, sc.Count);
        Check.Sequence(L(5), sm);
        Check.Equal(0, un.Count);
        Check.Equal(5, p.Count);
    }

    static void PlannerRetention()
    {
        var p = new ChunkSubscriptionPlanner { RetentionSeconds = 15 };
        var sc = new System.Collections.Generic.List<int>(); var sm = new System.Collections.Generic.List<int>(); var un = new System.Collections.Generic.List<int>();
        p.Plan(L(1), L(1), 0, sc, sm, un);
        p.Plan(L(9), L(9), 1, sc, sm, un);       // panned away: 1 retained
        Check.Equal(0, un.Count);
        Check.Equal(true, p.IsSubscribed(1));
        p.Plan(L(1), L(1), 10, sc, sm, un);      // back within 15 s: no full state again
        Check.Equal(0, sc.Count);
        p.Plan(L(9), L(9), 24.9, sc, sm, un);    // 1 last wanted at 10
        Check.Equal(0, un.Count);
        p.Plan(L(9), L(9), 25, sc, sm, un);
        Check.Sequence(L(1), un);
        Check.Equal(false, p.IsSubscribed(1));
        p.Plan(L(1), L(1), 26, sc, sm, un);      // expired: subscribed again with full state
        Check.Sequence(L(1), sc);
        p.Plan(L(2), L(2), 5, sc, sm, un);       // clock went back: keep, do not drop
        Check.Equal(true, p.IsSubscribed(1));
    }

    static void PlannerCap()
    {
        var p = new ChunkSubscriptionPlanner { RetentionSeconds = 100, MaxRetained = 2 };
        var sc = new System.Collections.Generic.List<int>(); var sm = new System.Collections.Generic.List<int>(); var un = new System.Collections.Generic.List<int>();
        for (int i = 1; i <= 4; i++)
            p.Plan(L(i), L(i), i, sc, sm, un);
        // wanted 4; retained 1 (t1), 2 (t2), 3 (t3): cap 2 drops 1 (dropped on the 4th plan)
        Check.Equal(false, p.IsSubscribed(1));
        Check.Equal(true, p.IsSubscribed(2));
        Check.Equal(true, p.IsSubscribed(3));
        Check.Equal(true, p.IsSubscribed(4));
        Check.Sequence(L(1), un);
    }

    static void PackerSplits()
    {
        var k = new BulkPacker(100);
        var sent = new System.Collections.Generic.List<System.Collections.Generic.List<byte[]>>();
        for (int i = 0; i < 10; i++)
        {
            var item = new byte[20 + i];
            item[0] = (byte)i;
            Check.Equal(true, k.Add(item, out var flushed));
            if (flushed != null) sent.Add(flushed);
        }
        sent.Add(k.TakeCurrent());
        int order = 0;
        foreach (var msg in sent)
        {
            Check.True(BulkPacker.WireSize(msg.Select(b => b.Length)) <= 100);
            foreach (var item in msg) Check.Equal((byte)order++, item[0]);
        }
        Check.Equal(10, order);
        Check.True(sent.Count >= 3);
        Check.Equal(true, k.IsEmpty);
    }

    static void PackerOversized()
    {
        var k = new BulkPacker(100);
        Check.Equal(true, k.Add(new byte[10], out _));
        Check.Equal(false, k.Add(new byte[100 - BulkPacker.OuterOverhead - BulkPacker.ItemOverhead + 1], out var flushed));
        Check.Equal(true, flushed == null);
        Check.Equal(1, k.Current.Count);
        Check.Equal(true, k.Add(new byte[100 - BulkPacker.OuterOverhead - BulkPacker.ItemOverhead], out flushed));
        Check.Equal(1, flushed.Count);
    }

    static readonly System.Collections.Generic.List<(string Name, System.Action Run)> M3 = new()
    {
        ("perf m3: PlayAnim mode + clear-queue flag round-trips through the int on the wire", AnimModeRoundTrip),
        ("perf m3: repeated loop Play is redundant, queue / once / other anims are not", AnimLoopDedupe),
        ("perf m3: effective speed multiplies the transition multiplier, rewind threshold scales with game speed", AnimSpeedAndRewind),
        ("perf m3: building override waits for the host's confirmation only while the local anim is young", AnimBuildingHysteresis),
        ("perf m3: AnimSync sends on change, to new viewers, one confirmation, never periodically", AnimSyncDecisions),
    };

    static void AnimModeRoundTrip()
    {
        for (int mode = 0; mode <= 2; mode++)
            foreach (bool clear in new[] { false, true })
            {
                int raw = AnimSendRules.EncodeMode(mode, clear);
                // the int goes through a BinaryWriter / BinaryReader like PlayAnimPacket
                var ms = new System.IO.MemoryStream();
                new System.IO.BinaryWriter(ms).Write(raw);
                ms.Position = 0;
                int back = AnimSendRules.DecodeMode(new System.IO.BinaryReader(ms).ReadInt32(), out bool clearBack);
                Check.Equal(mode, back);
                Check.Equal(clear, clearBack);
            }
        Check.Equal(2, AnimSendRules.EncodeMode(2, false)); // unchanged when the flag is off (old packets)
    }

    static void AnimLoopDedupe()
    {
        const int Loop = 0, Once = 1;
        Check.Equal(true, AnimSendRules.IsRedundantLoopPlay(true, 7, Loop, 100, true, 7, Loop, 100, false, Loop));
        Check.Equal(false, AnimSendRules.IsRedundantLoopPlay(false, 7, Loop, 100, true, 7, Loop, 100, false, Loop));
        Check.Equal(false, AnimSendRules.IsRedundantLoopPlay(true, 7, Loop, 100, true, 7, Loop, 100, true, Loop));   // queue
        Check.Equal(false, AnimSendRules.IsRedundantLoopPlay(true, 7, Loop, 100, false, 7, Loop, 100, false, Loop));  // prev was a queue
        Check.Equal(false, AnimSendRules.IsRedundantLoopPlay(true, 7, Once, 100, true, 7, Once, 100, false, Loop));   // once restarts
        Check.Equal(false, AnimSendRules.IsRedundantLoopPlay(true, 7, Loop, 100, true, 8, Loop, 100, false, Loop));   // other anim
        Check.Equal(false, AnimSendRules.IsRedundantLoopPlay(true, 7, Loop, 100, true, 7, Loop, 150, false, Loop));   // other speed
    }

    static void AnimSpeedAndRewind()
    {
        Check.Equal(1.5f, AnimSendRules.EffectiveSpeed(1f, 1.5f));
        Check.Equal(2f, AnimSendRules.EffectiveSpeed(2f, 0f)); // unset multiplier
        Check.Equal(150, AnimSendRules.SpeedKey(1.5f));
        Check.Equal(0.6f, AnimSendRules.RewindThreshold(0.6f, 1f));
        Check.Equal(0.6f, AnimSendRules.RewindThreshold(0.6f, 0f));   // paused
        Check.True(System.Math.Abs(AnimSendRules.RewindThreshold(0.6f, 3f) - 1.8f) < 1e-5);
        Check.True(System.Math.Abs(AnimSendRules.RewindThreshold(0.6f, 10f) - 2.4f) < 1e-5); // capped
    }

    static void AnimBuildingHysteresis()
    {
        Check.Equal(true, AnimSendRules.DeferBuildingOverride(0.1f, 0.5f, false));
        Check.Equal(false, AnimSendRules.DeferBuildingOverride(0.1f, 0.5f, true));
        Check.Equal(false, AnimSendRules.DeferBuildingOverride(0.8f, 0.5f, false));
    }

    static void AnimSyncDecisions()
    {
        Check.Equal(AnimSyncSendRules.Action.SendAll, AnimSyncSendRules.Decide(true, true, true, false));
        Check.Equal(AnimSyncSendRules.Action.SendNewViewers, AnimSyncSendRules.Decide(false, true, true, false));
        Check.Equal(AnimSyncSendRules.Action.Confirm, AnimSyncSendRules.Decide(false, false, true, false));
        Check.Equal(AnimSyncSendRules.Action.None, AnimSyncSendRules.Decide(false, false, false, false)); // no periodic resend
        Check.Equal(AnimSyncSendRules.Action.None, AnimSyncSendRules.Decide(true, true, true, true));     // PlayAnim-driven critter
    }

    static readonly System.Collections.Generic.List<(string Name, System.Action Run)> M4 = new()
    {
        ("perf m4: status blob v2 round-trips ids, data descriptors and optional text", StatusBlobRoundTrip),
        ("perf m4: status blob v1 (formatted text) still decodes", StatusBlobLegacy),
        ("perf m4: truncated status blob decodes to nothing", StatusBlobTruncated),
        ("perf m4: v2 blob of a wire is a fraction of its v1 text blob and does not change with the load", StatusBlobSize),
        ("perf m4: wilt reasons and other client-unsimulated states carry host text from the start", StatusHostTextPreset),
        ("perf m4: host text wins over the client's own formatting; a self component with text round-trips", StatusHostTextWins),
    };

    static System.Collections.Generic.List<StatusBlobEntry> SampleEntries() => new()
    {
        new StatusBlobEntry { ItemId = "WireCircuitStatus", CategoryId = "", Kind = StatusDataKind.SelfComponent, TypeHash = -123456 },
        new StatusBlobEntry { ItemId = "OreTemp", CategoryId = "Main", Kind = StatusDataKind.SelfObject },
        new StatusBlobEntry { ItemId = "Static", CategoryId = "", Kind = StatusDataKind.Null },
        new StatusBlobEntry { ItemId = "Chore", CategoryId = "Main", Kind = StatusDataKind.Opaque, Name = "Digging é", Tooltip = "tip" },
    };

    static void StatusBlobRoundTrip()
    {
        var entries = SampleEntries();
        var blob = StatusBlobCodec.Encode(entries);
        Check.Equal(true, StatusBlobCodec.IsV2(blob));
        var back = StatusBlobCodec.Decode(blob);
        Check.Equal(entries.Count, back.Count);
        for (int i = 0; i < entries.Count; i++)
        {
            Check.Equal(entries[i].ItemId, back[i].ItemId);
            Check.Equal(entries[i].CategoryId, back[i].CategoryId);
            Check.Equal(entries[i].Kind, back[i].Kind);
            Check.Equal(entries[i].Kind == StatusDataKind.SelfComponent ? entries[i].TypeHash : 0, back[i].TypeHash);
            Check.Equal(entries[i].Name, back[i].Name);
            Check.Equal(entries[i].Tooltip, back[i].Tooltip);
            Check.Equal(entries[i].HasText, back[i].HasText);
        }
        Check.Equal(true, StatusBlobCodec.NeedsText(StatusDataKind.Opaque, false));
        Check.Equal(false, StatusBlobCodec.NeedsText(StatusDataKind.SelfComponent, false));
        Check.Equal(true, StatusBlobCodec.NeedsText(StatusDataKind.SelfObject, true));
    }

    static void StatusBlobLegacy()
    {
        var ms = new System.IO.MemoryStream();
        var w = new System.IO.BinaryWriter(ms, System.Text.Encoding.UTF8);
        w.Write((byte)2);
        foreach (var s in new[] { "A", "cat", "Name A", "Tip A", "B", "", "Name B", "" }) w.Write(s);
        w.Flush();
        var back = StatusBlobCodec.Decode(ms.ToArray());
        Check.Equal(2, back.Count);
        Check.Equal("A", back[0].ItemId);
        Check.Equal(StatusDataKind.Opaque, back[0].Kind);
        Check.Equal("Name A", back[0].Name);
        Check.Equal("Tip A", back[0].Tooltip);
        Check.Equal("Name B", back[1].Name);
        Check.Equal(0, StatusBlobCodec.Decode(new byte[] { 0 }).Count); // the empty blob
    }

    static void StatusBlobTruncated()
    {
        var blob = StatusBlobCodec.Encode(SampleEntries());
        var cut = new byte[blob.Length - 3];
        System.Array.Copy(blob, cut, cut.Length);
        Check.Equal(0, StatusBlobCodec.Decode(cut).Count);
    }

    static void StatusBlobSize()
    {
        string Text(int watts) => $"Circuit load: <color=#FFFFFF>{watts} W</color> / 1000 W  This wire is part of a circuit with {watts / 10} consumers and 3 batteries; current draw {watts} W, potential {watts + 120} W";
        var v2 = StatusBlobCodec.Encode(new[] { new StatusBlobEntry { ItemId = "WireCircuitStatus", CategoryId = "", Kind = StatusDataKind.SelfComponent, TypeHash = 42 },
                                               new StatusBlobEntry { ItemId = "WireMaxWattageStatus", CategoryId = "", Kind = StatusDataKind.SelfComponent, TypeHash = 42 } });
        var v1a = StatusBlobCodec.Encode(new[] { new StatusBlobEntry { ItemId = "WireCircuitStatus", CategoryId = "", Kind = StatusDataKind.Opaque, Name = Text(480), Tooltip = Text(480) } });
        var v1b = StatusBlobCodec.Encode(new[] { new StatusBlobEntry { ItemId = "WireCircuitStatus", CategoryId = "", Kind = StatusDataKind.Opaque, Name = Text(520), Tooltip = Text(520) } });
        Check.True(v2.Length * 5 < v1a.Length);
        Check.Equal(false, System.Linq.Enumerable.SequenceEqual(v1a, v1b)); // text blobs change with the load, the v2 blob does not carry it
    }

    static void StatusHostTextPreset()
    {
        var set = StatusTextPolicy.NewTextRequiredSet();
        foreach (var id in new[] { "Wilting", "WiltingDomestic", "WiltingNonGrowing", "CoolingStalledHotEnv", "TURBINE_ACTIVE_WATTAGE" })
            Check.True(StatusBlobCodec.NeedsText(StatusDataKind.SelfComponent, set.Contains(id)));
        // Items the client formats right from its own state stay text-free.
        Check.Equal(false, StatusBlobCodec.NeedsText(StatusDataKind.SelfComponent, set.Contains("WireCircuitStatus")));
        Check.Equal(false, set.Contains("AtmosphericPressureTooHigh")); // reads only the plant's fixed thresholds
        Check.Equal(false, set.Contains("wilting")); // ids are case-sensitive, as in ONI
        Check.True(set.Count < 512); // RequireText's cap leaves room for client requests
    }

    static void StatusHostTextWins()
    {
        // Resolved item and data, no host text: live.
        Check.True(StatusTextPolicy.ShowLive(true, StatusDataKind.SelfComponent, true, false));
        Check.True(StatusTextPolicy.ShowLive(true, StatusDataKind.SelfObject, true, false));
        // Host text present: the host's text, even though the client could format it.
        Check.Equal(false, StatusTextPolicy.ShowLive(true, StatusDataKind.SelfComponent, true, true));
        // Unresolved or opaque: never live.
        Check.Equal(false, StatusTextPolicy.ShowLive(false, StatusDataKind.SelfComponent, true, false));
        Check.Equal(false, StatusTextPolicy.ShowLive(true, StatusDataKind.SelfComponent, false, false));
        Check.Equal(false, StatusTextPolicy.ShowLive(true, StatusDataKind.Opaque, true, false));

        var blob = StatusBlobCodec.Encode(new[] { new StatusBlobEntry { ItemId = "WiltingDomestic", CategoryId = "", Kind = StatusDataKind.SelfComponent, TypeHash = 77,
                                                                        Name = "Growth stopped due to: Pressure too high", Tooltip = "tip" } });
        var back = StatusBlobCodec.Decode(blob);
        Check.Equal(1, back.Count);
        Check.Equal(StatusDataKind.SelfComponent, back[0].Kind);
        Check.Equal(77, back[0].TypeHash);
        Check.True(back[0].HasText);
        Check.Equal("Growth stopped due to: Pressure too high", back[0].Name);
    }

    static readonly System.Collections.Generic.List<(string Name, System.Action Run)> M5 = new()
    {
        ("perf m5: compact cell entries round-trip within the quantization bounds", CellCodecRoundTrip),
        ("perf m5: compact cell entries escape out-of-range values exactly", CellCodecEscapes),
        ("perf m5: compact cell entries are well under half the old 19 bytes", CellCodecSize),
        ("perf m5: bytes-per-update estimator learns the real cost within its clamps", CellCostEstimator),
    };

    static void CellCodecRoundTrip()
    {
        var rng = new System.Random(1214);
        int n = 500;
        var cells = new int[n]; var elems = new ushort[n]; var mass = new float[n]; var temp = new float[n]; var didx = new byte[n]; var dcnt = new int[n];
        int cell = rng.Next(0, 50);
        for (int i = 0; i < n; i++)
        {
            cell += 1 + rng.Next(0, i % 7 == 0 ? 5000 : 40);
            cells[i] = cell;
            elems[i] = (ushort)rng.Next(0, 400);
            mass[i] = i % 11 == 0 ? 0f : (float)System.Math.Pow(10, rng.NextDouble() * 9 - 4); // 1e-4 .. 1e5 kg
            temp[i] = (float)(rng.NextDouble() * 3000);
            didx[i] = i % 3 == 0 ? CellUpdateCodec.NoDisease : (byte)rng.Next(0, 10);
            dcnt[i] = didx[i] == CellUpdateCodec.NoDisease ? 0 : rng.Next(0, 2_000_000);
        }
        var ms = new System.IO.MemoryStream();
        var w = new System.IO.BinaryWriter(ms);
        CellUpdateCodec.WriteVarUInt(w, (uint)n);
        int prev = -1;
        for (int i = 0; i < n; i++)
            CellUpdateCodec.WriteEntry(w, ref prev, cells[i], elems[i], mass[i], temp[i], didx[i], dcnt[i]);
        w.Flush();
        ms.Position = 0;
        var r = new System.IO.BinaryReader(ms);
        Check.Equal((uint)n, CellUpdateCodec.ReadVarUInt(r));
        prev = -1;
        for (int i = 0; i < n; i++)
        {
            CellUpdateCodec.ReadEntry(r, ref prev, out int c, out ushort e, out float m, out float t, out byte di, out int dc);
            Check.Equal(cells[i], c);
            Check.Equal(elems[i], e);
            if (mass[i] == 0f) Check.Equal(0f, m);
            else Check.True(System.Math.Abs(m - mass[i]) <= mass[i] * 0.00025f);
            Check.True(System.Math.Abs(t - temp[i]) <= CellUpdateCodec.TemperatureStep / 2 + 1e-3f);
            Check.Equal(didx[i], di);
            Check.Equal(dcnt[i], dc);
        }
        Check.Equal(ms.Length, ms.Position);
    }

    static void CellCodecEscapes()
    {
        var values = new[] { (m: 5e-9f, t: 7000f), (m: 3e5f, t: -1f), (m: float.NaN, t: float.NaN), (m: 1e-7f, t: 0f) };
        var ms = new System.IO.MemoryStream();
        var w = new System.IO.BinaryWriter(ms);
        int prev = -1;
        for (int i = 0; i < values.Length; i++)
            CellUpdateCodec.WriteEntry(w, ref prev, i * 3, 1, values[i].m, values[i].t, CellUpdateCodec.NoDisease, 0);
        w.Flush();
        ms.Position = 0;
        var r = new System.IO.BinaryReader(ms);
        prev = -1;
        for (int i = 0; i < values.Length; i++)
        {
            CellUpdateCodec.ReadEntry(r, ref prev, out int c, out _, out float m, out float t, out _, out _);
            Check.Equal(i * 3, c);
            if (float.IsNaN(values[i].m)) Check.True(float.IsNaN(m)); else if (i < 3) Check.Equal(values[i].m, m);
            if (float.IsNaN(values[i].t)) Check.True(float.IsNaN(t)); else if (i < 3) Check.Equal(values[i].t, t);
        }
        Check.Equal(CellUpdateCodec.Escape, CellUpdateCodec.MassCode(2.5e5f));
        Check.Equal(CellUpdateCodec.Escape, CellUpdateCodec.TemperatureCode(4000f));
        bool threw = false;
        try { int p2 = 10; CellUpdateCodec.WriteEntry(new System.IO.BinaryWriter(new System.IO.MemoryStream()), ref p2, 10, 0, 0, 0, 255, 0); }
        catch (System.ArgumentException) { threw = true; }
        Check.True(threw); // cells must be ascending
    }

    static void CellCodecSize()
    {
        var ms = new System.IO.MemoryStream();
        var w = new System.IO.BinaryWriter(ms);
        int prev = -1;
        for (int i = 0; i < 96; i++)
            CellUpdateCodec.WriteEntry(w, ref prev, 100_000 + i * 3, 12, 1.25f + i * 0.01f, 293.15f, CellUpdateCodec.NoDisease, 0);
        w.Flush();
        Check.True(ms.Length <= 96 * 8 + 4); // vs 96 * 19 = 1824 raw bytes before
    }

    static void CellCostEstimator()
    {
        var e = new BytesPerItemEstimator(6, 2, 24, 0.5);
        Check.Equal(60, e.Estimate(10));
        e.Observe(400, 100); // 4 B per item
        Check.Equal(5.0, e.Value);
        for (int i = 0; i < 20; i++) e.Observe(100, 100);
        Check.Equal(2.0, e.Value); // clamped low
        e.Observe(0, 10);
        Check.Equal(2.0, e.Value); // ignored
        for (int i = 0; i < 20; i++) e.Observe(10_000, 10);
        Check.Equal(24.0, e.Value); // clamped high
        Check.Equal(0, e.Estimate(0));
    }

    static readonly System.Collections.Generic.List<(string Name, System.Action Run)> M7 = new()
    {
        ("perf m7: an auto checkpoint within 5 min of any save is skipped", SavePolicySkip),
        ("perf m7: a checkpoint due right after a colony save copies it; after a checkpoint it is skipped", SavePolicyAdopt),
        ("perf m7: 3x speed: an autosave every 200 s no longer starves the automatic checkpoints", SavePolicyNoStarvation),
        ("perf m7: only the Klei autosave and the active save are copied, never checkpoints or temp saves", SavePolicyReusablePaths),
    };

    static void SavePolicySkip()
    {
        Check.Equal(true, HostSavePolicy.ShouldSkipAutoCheckpoint(1000, 900));
        Check.Equal(false, HostSavePolicy.ShouldSkipAutoCheckpoint(1300, 1000));
        Check.Equal(true, HostSavePolicy.ShouldSkipAutoCheckpoint(1299.9, 1000));
        Check.Equal(false, HostSavePolicy.ShouldSkipAutoCheckpoint(10, -1e9)); // never saved
        Check.Equal(false, HostSavePolicy.ShouldSkipAutoCheckpoint(10, 50));   // clock went backwards
    }

    static void SavePolicyAdopt()
    {
        // No save in the gap: a new checkpoint.
        Check.Equal(AutoCheckpointAction.SaveNew, HostSavePolicy.DecideAutoCheckpoint(1000, 600, true, 600));
        Check.Equal(AutoCheckpointAction.SaveNew, HostSavePolicy.DecideAutoCheckpoint(10, -1e9, false, 0));
        // A colony save 100 s ago: copy it.
        Check.Equal(AutoCheckpointAction.AdoptRecent, HostSavePolicy.DecideAutoCheckpoint(1000, 900, true, 900));
        // It ended 2 s ago: a background save may still be writing it.
        Check.Equal(AutoCheckpointAction.WaitForRecent, HostSavePolicy.DecideAutoCheckpoint(1000, 998, true, 998));
        // The latest save was a checkpoint (no reusable save left) or a join snapshot after an older autosave.
        Check.Equal(AutoCheckpointAction.Skip, HostSavePolicy.DecideAutoCheckpoint(1000, 900, false, 0));
        Check.Equal(AutoCheckpointAction.AdoptRecent, HostSavePolicy.DecideAutoCheckpoint(1000, 990, true, 800));
        // The reusable save is older than the gap although another save is recent: nothing to copy.
        Check.Equal(AutoCheckpointAction.Skip, HostSavePolicy.DecideAutoCheckpoint(1000, 990, true, 600));
        // A clock that went backwards never blocks.
        Check.Equal(AutoCheckpointAction.SaveNew, HostSavePolicy.DecideAutoCheckpoint(10, 50, true, 50));
    }

    static void SavePolicyNoStarvation()
    {
        // The live case: 3x speed, a Klei autosave at every cycle start (~200 s), a checkpoint due every cycle a
        // little after it. Before: every one was skipped. Now: every one copies that cycle's autosave.
        int checkpoints = 0, fullSaves = 0;
        double lastSaveEnd = -1e9, reusableEnd = 0;
        bool hasReusable = false;
        for (int cycle = 0; cycle < 20; cycle++)
        {
            double autosave = cycle * 202.0;
            lastSaveEnd = autosave;
            hasReusable = true;
            reusableEnd = autosave;
            double due = autosave + 30;
            var action = HostSavePolicy.DecideAutoCheckpoint(due, lastSaveEnd, hasReusable, reusableEnd);
            if (action == AutoCheckpointAction.AdoptRecent) { checkpoints++; hasReusable = false; }
            else if (action == AutoCheckpointAction.SaveNew) { checkpoints++; fullSaves++; lastSaveEnd = due; hasReusable = false; }
        }
        Check.Equal(20, checkpoints);
        Check.Equal(0, fullSaves); // no second save stall per cycle
    }

    static void SavePolicyReusablePaths()
    {
        const string active = @"C:\Users\u\Documents\Klei\OxygenNotIncluded\cloud_save_files\76\Zhidong\Zhidong.sav";
        Check.True(HostSavePolicy.IsReusableSave(@"C:\Users\u\Documents\Klei\OxygenNotIncluded\cloud_save_files\76\Zhidong\auto_save\Zhidong Cycle 557.sav", true, active));
        Check.True(HostSavePolicy.IsReusableSave("C:/Users/u/Documents/Klei/OxygenNotIncluded/cloud_save_files/76/Zhidong/auto_save/Zhidong Cycle 557.sav", true, active));
        Check.True(HostSavePolicy.IsReusableSave(active, false, active));
        Check.True(HostSavePolicy.IsReusableSave("/srv/oni/save_files/Zhidong/Zhidong.sav", false, "/srv/oni/save_files/Zhidong/Zhidong.sav"));
        // Our own checkpoints, the join snapshot in the temp folder, another colony's autosave, a non-autosave there.
        Check.Equal(false, HostSavePolicy.IsReusableSave(@"C:\Users\u\Documents\Klei\OxygenNotIncluded\cloud_save_files\76\Zhidong\oni_together_checkpoints\cp_auto_20261215_160000_c0557_p10.sav", false, active));
        Check.Equal(false, HostSavePolicy.IsReusableSave(@"C:\Users\u\AppData\Local\Temp\oni_join_snap_0123abcd.sav", false, active));
        Check.Equal(false, HostSavePolicy.IsReusableSave(@"C:\Users\u\Documents\Klei\OxygenNotIncluded\cloud_save_files\76\Other\auto_save\Other Cycle 3.sav", true, active));
        Check.Equal(false, HostSavePolicy.IsReusableSave(@"C:\Users\u\Documents\Klei\OxygenNotIncluded\cloud_save_files\76\Zhidong\auto_save\Zhidong Cycle 557.sav", false, active));
        Check.Equal(false, HostSavePolicy.IsReusableSave(@"C:\Users\u\Documents\Klei\OxygenNotIncluded\cloud_save_files\76\Zhidong\Zhidong (copy).sav", false, active));
        Check.Equal(false, HostSavePolicy.IsReusableSave(null, true, active));
        Check.Equal(false, HostSavePolicy.IsReusableSave(active, false, ""));
    }

    static readonly System.Collections.Generic.List<(string Name, System.Action Run)> M8 = new()
    {
        ("perf m8: a storage alternating spawn / remove three times within 60 s backs off", FlipBackoff),
    };

    static void FlipBackoff()
    {
        var f = new FlipTracker<int>();
        Check.Equal(false, f.Observe(7, 1, 0));
        Check.Equal(false, f.Observe(7, 1, 1));   // same direction: no flip
        Check.Equal(false, f.Observe(7, -1, 2));
        Check.Equal(true, f.Observe(7, 1, 3));    // spawn, remove, spawn
        Check.Equal(0, f.Count);                  // starts over
        Check.Equal(false, f.Observe(8, 1, 0));
        Check.Equal(false, f.Observe(8, -1, 30));
        Check.Equal(false, f.Observe(8, 1, 61));  // window expired: counting restarts
        Check.Equal(false, f.Observe(8, -1, 62));
        Check.Equal(true, f.Observe(8, 1, 63));
        Check.Equal(false, f.Observe(9, 0, 0));   // no change: ignored
    }
}
