using System.Linq;
using Shared.Perf;

/// <summary>perf/net: pure logic behind the bandwidth / jitter work (Shared/Perf).</summary>
static partial class PerfNetTests
{
    public static (string Name, System.Action Run)[] All => M1.Concat(M2).Concat(M3).Concat(M4).ToArray();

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
}
