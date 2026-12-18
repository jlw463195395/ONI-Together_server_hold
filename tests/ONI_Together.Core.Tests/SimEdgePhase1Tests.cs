using System;
using System.Collections.Generic;
using System.IO;
using Shared.Perf;
using Shared.Sync;

/// <summary>Phase 1 Sim-Edge (2026-12-18): source-clock rules, low-mass floor, timers, flush state, probes.</summary>
static class SimEdgePhase1Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("sim-edge: MarkTierDueNow makes every viewport chunk due on the step and leaves tiers 1/2 on their timers", SchedulerEdgeMarksViewportOnly),
        ("sim-edge: viewport timer relaxes to the fallback only while edges arrive", ViewportIntervalFallback),
        ("sim-edge: speed-scaled cell budget is 48/72/96 KiB/s and stays under the fair share and the backoff", SpeedScaledCellBudget),
        ("sim-edge: low-mass floor sends thin liquid/gas changes and keeps thick cells and solids at 10 g", LowMassFloor),
        ("sim-edge: conduit tick edge predicts exactly the ticking Sim200ms calls (gas 0.25, liquid 0.75)", ConduitTickEdge),
        ("sim-edge: remainder timer reports 30 Hz at 31 fps where clearing gave 15.5 Hz", RemainderTimerKeepsRate),
        ("sim-edge: OxySync wheel advances by elapsed intervals, capped per frame", TickAccumulatorSteps),
        ("sim-edge: client flush state flushes once per pending apply and counts skips", ClientFlushStateFlow),
        ("sim-edge: logic digest is order-sensitive and stable", LogicDigestStable),
        ("sim-edge: unreliable packets shrink below the chunking line", PacketSplitterShrinks),
        ("sim-edge: latency ring samples ~1/16, overwrites oldest, and round-trips its text dump", LatencyRingDump),
        ("sim-edge: latency matcher pairs host and client samples and reports percentiles", LatencyMatcherPercentiles),
    };

    static void Equal<T>(T expected, T actual) => Check.Equal(expected, actual);
    static void True(bool value) => Check.True(value);
    static void False(bool value) => Check.False(value);
    static void Near(double expected, double actual, double tolerance)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new Exception($"expected {expected} +- {tolerance}, got {actual}");
    }

    static void SchedulerEdgeMarksViewportOnly()
    {
        var map = new ChunkWorldMap(64, 64); // 4x4 chunks, one world everywhere
        for (int cell = 0; cell < 64 * 64; cell++) map.AddCell(cell, 0);
        var s = new CellChunkScheduler(map, 0.0);
        s.SetView(0, 0, 1, 1, 0, 0.0); // 2x2 viewport chunks, 12 chunks in the viewed world
        var intervals = new[] { 0.25, 0.35, 5.0 };
        var budget = new ByteBudget(1e9, 1.0, 0.0);
        var scanned = new List<int>();
        var first = s.Run(0.0, intervals, budget, 1000, c => { scanned.Add(c); return 0; });
        Equal(16, first.Chunks);
        scanned.Clear();
        // 0.1 s later (a 3x step): nothing is due on the timers
        Equal(0, s.Run(0.1, intervals, budget, 1000, c => { scanned.Add(c); return 0; }).Chunks);
        Equal(4, s.MarkTierDueNow(CellTier.Viewport, 0.1));
        var edge = s.Run(0.1, intervals, budget, 1000, c => { scanned.Add(c); return 0; });
        Equal(4, edge.Tier0);
        Equal(0, edge.Tier1);
        Equal(0, edge.Tier2);
        foreach (int c in scanned) Equal(CellTier.Viewport, s.TierOf(c));
        // The tier-1 chunks still come due on their own interval.
        Equal(12, s.Run(0.36, intervals, budget, 1000, c => 0).Tier1);
    }

    static void ViewportIntervalFallback()
    {
        True(SimEdgeRules.EdgeActive(10.0, 9.5, 1.0));
        False(SimEdgeRules.EdgeActive(10.0, 8.0, 1.0));
        False(SimEdgeRules.EdgeActive(10.0, double.NegativeInfinity, 1.0));
        False(SimEdgeRules.EdgeActive(10.0, 11.0, 1.0)); // clock went back: not trusted
        Equal(0.25, SimEdgeRules.ViewportInterval(0.1, true, 0.25));
        Equal(0.1, SimEdgeRules.ViewportInterval(0.1, false, 0.25));
        Equal(0.5, SimEdgeRules.ViewportInterval(0.5, true, 0.25)); // a slower configured interval is kept
    }

    static void SpeedScaledCellBudget()
    {
        const int b = 48 * 1024;
        Equal(48 * 1024, SimEdgeRules.SpeedScaledCellBudget(b, 0));
        Equal(72 * 1024, SimEdgeRules.SpeedScaledCellBudget(b, 1));
        Equal(96 * 1024, SimEdgeRules.SpeedScaledCellBudget(b, 2));
        Equal(48 * 1024, SimEdgeRules.SpeedScaledCellBudget(b, -1)); // speed index clamped to 1x..3x
        Equal(96 * 1024, SimEdgeRules.SpeedScaledCellBudget(b, 7));
        Equal(int.MaxValue, SimEdgeRules.SpeedScaledCellBudget(int.MaxValue, 2)); // no overflow
        // It is only the governor's base: one client gets the full 96 KiB/s, six share the 500 KiB/s total cap ...
        int at3x = SimEdgeRules.SpeedScaledCellBudget(b, 2);
        var one = new AdaptiveBandwidthGovernor();
        Equal(96 * 1024, one.ComputeBudget(at3x, 1, AdaptiveBandwidthGovernor.DefaultServerUploadCapBytesPerSecond, 20, 0, 0.0));
        Equal(500 * 1024 / 6, AdaptiveBandwidthGovernor.ComputeFairShareCap(at3x, 6, AdaptiveBandwidthGovernor.DefaultServerUploadCapBytesPerSecond));
        // ... and congestion still backs off from it (a severe reliable queue: x0.65).
        var congested = new AdaptiveBandwidthGovernor();
        congested.ComputeBudget(at3x, 1, AdaptiveBandwidthGovernor.DefaultServerUploadCapBytesPerSecond, 20, 0, 0.0);
        Equal((int)Math.Round(at3x * 0.65), congested.ComputeBudget(at3x, 1, AdaptiveBandwidthGovernor.DefaultServerUploadCapBytesPerSecond, 20, 40, 1.0));
    }

    static void LowMassFloor()
    {
        var t = new CellDeltaThresholds
        {
            MassKg = 0.01f, MassRelative = 0.02f, TemperatureK = 2f,
            FineMassKg = CellDeltaThresholds.DefaultFineMassKg,
            FineLiquidBelowKg = CellDeltaThresholds.DefaultFineLiquidBelowKg,
            FineGasBelowKg = CellDeltaThresholds.DefaultFineGasBelowKg,
        };
        var coarse = t;
        coarse.FineMassKg = 0f;
        // 50 g of water gaining 6 g (a liquid lock filling): hidden under the 10 g floor before.
        Equal(CellDelta.None, CellDeltaRules.Classify(5, 0.050f, 300f, 5, 0.056f, 300f, CellPhase.Liquid, coarse));
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(5, 0.050f, 300f, 5, 0.056f, 300f, CellPhase.Liquid, t));
        // 50 g of gas losing 3 g.
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(7, 0.050f, 300f, 7, 0.047f, 300f, CellPhase.Gas, t));
        // Above the thin limits the 10 g floor (and the 2 % share) still apply.
        Equal(CellDelta.None, CellDeltaRules.Classify(7, 0.50f, 300f, 7, 0.505f, 300f, CellPhase.Gas, t));
        Equal(CellDelta.None, CellDeltaRules.Classify(5, 2.0f, 300f, 5, 2.005f, 300f, CellPhase.Liquid, t));
        Equal(CellDelta.None, CellDeltaRules.Classify(9, 0.05f, 300f, 9, 0.056f, 300f, CellPhase.Solid, t));
        // The relative share still wins over the fine floor: 0.5 kg liquid needs more than 10 g.
        Equal(CellDelta.None, CellDeltaRules.Classify(5, 0.50f, 300f, 5, 0.509f, 300f, CellPhase.Liquid, t));
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(5, 0.50f, 300f, 5, 0.511f, 300f, CellPhase.Liquid, t));
        // Element changes stay reliable; the phase-less overload keeps the old floor.
        Equal(CellDelta.Reliable, CellDeltaRules.Classify(5, 0.05f, 300f, 6, 0.05f, 300f, CellPhase.Liquid, t));
        Equal(CellDelta.None, CellDeltaRules.Classify(5, 0.050f, 300f, 5, 0.056f, 300f, t));
        Equal(0.001f, CellDeltaRules.MassFloor(t, CellPhase.Liquid, 0.2f, 0.9f));
        Equal(0.01f, CellDeltaRules.MassFloor(t, CellPhase.Liquid, 0.2f, 1.1f)); // the larger of new and sent decides
        // The germ-aware overload uses the same floor.
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(5, 0.050f, 300f, 255, 0, 5, 0.056f, 300f, 255, 0, CellPhase.Liquid, t));
    }

    static void ConduitTickEdge()
    {
        foreach (float initial in new[] { 0.25f, 0.75f })
        {
            float elapsed = initial;
            int ticks = 0, predicted = 0;
            for (int step = 0; step < 100; step++)
            {
                float dt = step % 7 == 3 ? 0f : 0.2f; // some 0 s calls (paused / short frames)
                bool willTick = SimEdgeRules.ConduitWillTick(elapsed, dt);
                // vanilla ConduitFlow.Sim200ms
                bool ticked = false;
                if (dt > 0f)
                {
                    elapsed += dt;
                    if (elapsed >= 1f) { elapsed -= 1f; ticked = true; }
                }
                Equal(ticked, willTick);
                if (ticked) ticks++;
                if (willTick) predicted++;
            }
            Equal(ticks, predicted);
            True(ticks >= 16 && ticks <= 18); // 86 steps of 0.2 s
        }
        False(SimEdgeRules.ConduitWillTick(0.99f, 0f));
    }

    static void RemainderTimerKeepsRate()
    {
        float interval = 1f / 30f, frame = 1f / 31f;
        var timer = new RemainderTimer();
        float cleared = 0f;
        int kept = 0, reset = 0;
        for (int i = 0; i < 310; i++) // 10 s
        {
            if (timer.Tick(frame, interval)) kept++;
            cleared += frame;
            if (cleared >= interval) { reset++; cleared = 0f; }
        }
        True(kept >= 295 && kept <= 301);
        True(reset >= 150 && reset <= 160);
        // A long hitch fires once and carries at most one interval.
        var hitch = new RemainderTimer();
        True(hitch.Tick(1.0f, interval));
        True(hitch.Elapsed <= interval + 1e-6f);
    }

    static void TickAccumulatorSteps()
    {
        double acc = 0.0, interval = 1.0 / 64.0;
        int total = 0;
        for (int i = 0; i < 310; i++) total += TickAccumulator.Consume(ref acc, 1.0 / 31.0, interval, 3);
        Near(640, total, 3);
        acc = 0.0;
        Equal(3, TickAccumulator.Consume(ref acc, 0.5, interval, 3)); // a 0.5 s hitch: capped, no backlog
        True(acc < interval);
        Equal(0, TickAccumulator.Consume(ref acc, 0.0, interval, 3));
        Equal(0, TickAccumulator.Consume(ref acc, 0.01, 0.0, 3));
    }

    static void ClientFlushStateFlow()
    {
        var s = new ClientFlushState();
        False(s.ShouldFlush(true, true));
        s.MarkApplied(0);
        False(s.Pending);
        s.MarkApplied(12);
        True(s.Pending);
        Equal(12, s.PendingCells);
        Equal(ClientFlushState.NativeCallsToGrid, s.CallsNeeded);
        False(s.ShouldFlush(false, true)); // switched off: counted as skipped, still pending
        Equal(1L, s.Skipped);
        True(s.Pending);
        True(s.ShouldFlush(true, true));
        s.OnNativeCall(); // double-buffered native frames (gate G1): the first call only starts the frame that applies them
        True(s.Pending);
        Equal(1, s.CallsNeeded);
        Equal(0L, s.Consumed);
        s.OnNativeCall();
        False(s.Pending);
        Equal(1L, s.Flushes);
        Equal(1L, s.Consumed);
        s.OnNativeCall(); // a native call with nothing pending consumes nothing
        Equal(1L, s.Consumed);
        s.MarkApplied(3);
        s.OnNativeCall();
        s.MarkApplied(2); // new cells after one call need two calls again
        Equal(2, s.CallsNeeded);
        Equal(5, s.PendingCells);
        False(s.ShouldFlush(true, false)); // sim not ready (loading, swap)
        s.Reset();
        False(s.Pending);
        Equal(0L, s.Skipped);
    }

    static void LogicDigestStable()
    {
        ulong a = LogicDigest.Mix(LogicDigest.Mix(LogicDigest.Seed, 1), 2);
        ulong b = LogicDigest.Mix(LogicDigest.Mix(LogicDigest.Seed, 1), 2);
        ulong c = LogicDigest.Mix(LogicDigest.Mix(LogicDigest.Seed, 2), 1);
        ulong d = LogicDigest.Mix(LogicDigest.Mix(LogicDigest.Seed, 1), 3);
        Equal(a, b);
        True(a != c);
        True(a != d);
        True(LogicDigest.Mix(LogicDigest.Seed, 0) != LogicDigest.Seed);
        Equal(LogicDigest.Mix(LogicDigest.Seed, 1), LogicDigest.Mix(LogicDigest.Seed, true));
        // A switch flipping and flipping back returns to the same digest (no send when nothing changed overall).
        ulong on = LogicDigest.Mix(LogicDigest.Mix(LogicDigest.Seed, true), 7);
        ulong off = LogicDigest.Mix(LogicDigest.Mix(LogicDigest.Seed, false), 7);
        True(on != off);
        Equal(on, LogicDigest.Mix(LogicDigest.Mix(LogicDigest.Seed, true), 7));
    }

    static void LatencyRingDump()
    {
        int sampled = 0;
        for (int cell = 0; cell < 160000; cell++) if (LatencyRing.Sampled(cell, 4)) sampled++;
        Near(10000, sampled, 800);
        True(LatencyRing.Sampled(12345, 0));
        False(LatencyRing.Sampled(12345, 31));

        var ring = new LatencyRing(16);
        for (int i = 0; i < 20; i++)
            ring.Add(new LatencySample { Cell = i, Element = 3, MassCode = (ushort)(100 + i), T0 = 1000 + i, T1 = 2000 + i, Step = (uint)i, Tier = (byte)(i % 3) });
        Equal(16, ring.Count);
        Equal(4L, ring.Overwritten);
        Equal(4, ring.Get(0).Cell); // oldest kept
        Equal(19, ring.Get(15).Cell);

        var sw = new StringWriter();
        ring.Write(sw, "host", 10000000, "qpc");
        var back = LatencyRing.Read(new StringReader(sw.ToString()), out string role, out long freq, out string clock);
        Equal("host", role);
        Equal(10000000L, freq);
        Equal("qpc", clock);
        Equal(16, back.Count);
        Equal(ring.Get(7).Key, back[7].Key);
        Equal(ring.Get(7).T1, back[7].T1);
        Equal(ring.Get(7).Step, back[7].Step);
        Equal(ring.Get(7).Tier, back[7].Tier);
        // The 6-column dump of the first probe build still reads (tier unknown).
        var old = LatencyRing.Read(new StringReader("# latprobe role=client freq=10000000\n5,3,100,1,2,0\n"), out _, out _);
        Equal(1, old.Count);
        Equal(LatencySample.UnknownTier, old[0].Tier);
    }

    static void LatencyMatcherPercentiles()
    {
        const long f = 10000000; // 100 ns ticks
        var host = new List<LatencySample>();
        var client = new List<LatencySample>();
        for (int i = 0; i < 100; i++)
        {
            long step = 1_000_000L * (i + 1); // T1 = 0 means "no step yet", so the first step is not at 0
            // queued 1 ms after the step, applied 10 + i/10 ms later, in the Grid 5 ms after that
            host.Add(new LatencySample { Cell = i, Element = 2, MassCode = 500, T0 = step + 10_000, T1 = step, Step = (uint)i });
            client.Add(new LatencySample { Cell = i, Element = 2, MassCode = 500, T0 = step + 10_000 + 100_000 + 1_000L * i, T1 = step + 10_000 + 150_000 + 1_000L * i });
        }
        client.Add(new LatencySample { Cell = 5000, Element = 2, MassCode = 1, T0 = 5, T1 = 6 }); // unmatched (vacuum echo, other cells)
        host.Add(new LatencySample { Cell = 7000, Element = 2, MassCode = 1, T0 = 50, T1 = 40 });  // never arrived
        var r = LatencyMatcher.Match(host, client, f);
        Equal(100, r.Matched);
        Equal(101, r.Detect.Count);
        Near(1.0, r.Detect.P50, 1e-9);
        Near(10.0 + 4.9, r.Transit.P50, 0.11);  // 10 + i/10 ms, median i = 49
        Near(10.0 + 9.4, r.Transit.P95, 0.11);
        Near(5.0, r.Visible.P95, 1e-9);
        Near(16.0 + 4.9, r.Total.P50, 0.11);
        True(r.Total.Max <= 16.0 + 9.9 + 1e-9);
        // Tier filter: only the host samples of that tier are matched (all the synthetic ones are tier 0).
        Equal(100, LatencyMatcher.Match(host, client, f, hostTier: 0).Matched);
        Equal(0, LatencyMatcher.Match(host, client, f, hostTier: 1).Matched);
        // A client entry before the host queued it never matches (no negative latency).
        var early = new List<LatencySample> { new LatencySample { Cell = 1, Element = 2, MassCode = 9, T0 = 100, T1 = 200 } };
        var late = new List<LatencySample> { new LatencySample { Cell = 1, Element = 2, MassCode = 9, T0 = 90, T1 = 95 } };
        Equal(0, LatencyMatcher.Match(early, late, f).Matched);
        True(LatencyMatcher.Format(r).Contains("matched=100"));
    }

    static void PacketSplitterShrinks()
    {
        Equal(0, PacketSizeSplitter.Shrink(80, 900, 960));
        int next = PacketSizeSplitter.Shrink(96, 1200, 960);
        True(next > 0 && next < 96 && next <= 96 * 0.9 * 960 / 1200 + 1);
        Equal(0, PacketSizeSplitter.Shrink(PacketSizeSplitter.MinCount, 5000, 960));
        Equal(PacketSizeSplitter.MinCount, PacketSizeSplitter.Shrink(6, 100000, 960));
        True(PacketSizeSplitter.Shrink(80, 980, 960) <= 60); // a small overshoot still shrinks by a quarter
    }
}
