using Shared.Sync;

static class HighTickSyncTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("traffic counters keep type, channel, direction and peer apart", TrafficRowsAreSeparate),
        ("traffic counters count fragments apart and reset", TrafficFragmentsAndReset),
        ("latency histogram percentiles and clamping", LatencyPercentiles),
        ("cell digest: element histogram ignores position, solid hash does not", DigestHistogramVsSolid),
        ("cell digest: masses and mass-weighted temperature", DigestMassAndTemperature),
        ("cell digest row round-trips and rejects junk", DigestRowRoundTrip),
        ("cell digest compare: mismatches, mass and temperature errors", DigestCompare),
        ("cell delta: legacy thresholds are the old scan", DeltaLegacy),
        ("cell delta: relative mass and temperature thresholds", DeltaThresholds),
        ("chunk world map: chunks, two worlds, clipped rects", ChunkMap),
        ("scheduler: tiers from viewport and active world", SchedulerTiers),
        ("scheduler: viewport first, budget stops it, lower tiers still move", SchedulerPriorityAndBudget),
        ("scheduler: intervals, promotion and cursor resume", SchedulerIntervals),
        ("scheduler: lower tiers back off when starved and recover", SchedulerBackoff),
        ("scheduler: lower tiers overdraw at most one chunk a second each", SchedulerBoundedOverdraft),
        ("scheduler: a refilled chunk map rebuilds the tiers of the same view", SchedulerMapRefill),
        ("byte budget refills to capacity and carries debt", BudgetRefill),
        ("off-world schedule: phase, slots, skipped slots", OffWorldSlots),
        ("off-world schedule: a slot sends only after a change", OffWorldOnlyChanges),
        ("viewer tier: full rate on the same or an unknown world", ViewerTierRule),
        ("sync cadence: a 30 Hz behaviour sends at ~30 Hz whether ticks come at 31, 60 or 128 per second", SyncCadenceRates),
        ("resync backoff: unanswered position requests slow to one per 30 s", ResyncBackoffSchedule),
    };

    static void ResyncBackoffSchedule()
    {
        Equal(0.5, ResyncBackoff.DelayAfter(0));
        Equal(0.5, ResyncBackoff.DelayAfter(1));
        Equal(1.0, ResyncBackoff.DelayAfter(2));
        Equal(16.0, ResyncBackoff.DelayAfter(6));
        Equal(30.0, ResyncBackoff.DelayAfter(7));
        Equal(30.0, ResyncBackoff.DelayAfter(1000));
        // Requests in 10 minutes from one entity nobody answers: was 1200 (every 0.5 s), now 7 + (600 - 31.5) / 30.
        double t = 0; int requests = 0, unanswered = 0;
        while (t < 600) { requests++; unanswered++; t += ResyncBackoff.DelayAfter(unanswered); }
        True(requests <= 30);
        // The table keeps the first 64 targets and counts repeats.
        EntitySyncCounters.Reset();
        for (int i = 0; i < 100; i++) EntitySyncCounters.RecordTarget(EntitySyncCounters.ResyncTargets, i, "e" + i);
        EntitySyncCounters.RecordTarget(EntitySyncCounters.ResyncTargets, 5, "other");
        Equal(64, EntitySyncCounters.ResyncTargets.Count);
        Equal(2L, EntitySyncCounters.ResyncTargets[5].Count);
        Equal("e5", EntitySyncCounters.ResyncTargets[5].Name);
        EntitySyncCounters.Reset();
        Equal(0, EntitySyncCounters.ResyncTargets.Count);
    }

    // Sends of a behaviour with send interval `interval` over 10 s when the sync tick runs every `tick` seconds
    // (OxySyncManager.ProcessBehaviourTick with float unscaled time, as in the game).
    static int Sends(double tick, double interval, double tickSetting, bool oldRule)
    {
        int sends = 0;
        float last = 0f;
        for (int i = 1; i * tick <= 10.0 + 1e-9; i++)
        {
            float now = (float)(i * tick);
            bool due = oldRule ? !(now - last < (float)interval) : SyncCadence.IsDue(now - last, (float)interval, (float)tickSetting);
            if (!due) continue;
            last = now;
            sends++;
        }
        return sends;
    }

    static void SyncCadenceRates()
    {
        const double sixty = 1.0 / 60.0;
        // Play test 1 / 188: 32 ms frames, one sync tick per frame. The old rule sent the 33 ms duplicant interval every
        // other frame.
        Equal(156, Sends(0.032, 0.033, sixty, oldRule: true));
        Equal(312, Sends(0.032, 0.033, sixty, oldRule: false));
        // 60 fps: 30 Hz, not 60.
        int at60 = Sends(sixty, 0.033, sixty, oldRule: false);
        True(at60 >= 295 && at60 <= 305);
        // 128 TPS on a fast machine: close to 30 Hz.
        int at128 = Sends(1.0 / 128, 0.033, 1.0 / 128, oldRule: false);
        True(at128 >= 290 && at128 <= 330);
        // Slow behaviours keep their rate (200 ms at 60 fps: 5 Hz).
        int slow = Sends(sixty, 0.2, sixty, oldRule: false);
        True(slow >= 49 && slow <= 51);
        // Never faster than the tick, never sends twice in one tick.
        True(Sends(0.05, 0.033, sixty, oldRule: false) == 200);
        // A zero interval is due on every tick.
        Equal(600, Sends(sixty, 0.0, sixty, oldRule: false));
    }

    static void TrafficRowsAreSeparate()
    {
        var c = new TrafficCounters(10);
        c.Record(7, 0, TrafficDirection.Sent, TrafficChannel.Reliable, 2, 100);
        c.Record(7, 0, TrafficDirection.Sent, TrafficChannel.Reliable, 2, 50);
        c.Record(7, 0, TrafficDirection.Sent, TrafficChannel.Unreliable, 2, 20);
        c.Record(7, 9, TrafficDirection.Sent, TrafficChannel.Reliable, 3, 40);
        c.Record(7, 0, TrafficDirection.Received, TrafficChannel.Reliable, 2, 30);
        Equal(4, c.TypeRows);
        var row = c.Types.Single(r => r.Key == (7, 0, TrafficDirection.Sent, TrafficChannel.Reliable)).Value;
        Equal(2L, row.Messages);
        Equal(150L, row.Bytes);
        Equal(210L, c.Total(TrafficDirection.Sent).Bytes);
        Equal(4L, c.Total(TrafficDirection.Sent).Messages);
        Equal(30L, c.Total(TrafficDirection.Received).Bytes);
        var peer2 = c.Peers.Where(p => p.Key.Peer == 2 && p.Key.Dir == TrafficDirection.Sent).Sum(p => p.Value.Bytes);
        Equal(170L, peer2);
        Near(21.0, TrafficCounters.Rate(c.Total(TrafficDirection.Sent).Bytes, c.Elapsed(20)), 1e-9);
        Equal(0.0, TrafficCounters.Rate(5, 0));
    }

    static void TrafficFragmentsAndReset()
    {
        var c = new TrafficCounters(0);
        c.RecordFragment(TrafficDirection.Received, 1000);
        c.RecordFragment(TrafficDirection.Received, 500);
        c.Record(1, 0, TrafficDirection.Received, TrafficChannel.Unknown, 0, 1480);
        Equal(2L, c.Fragments(TrafficDirection.Received).Messages);
        Equal(1500L, c.Fragments(TrafficDirection.Received).Bytes);
        Equal(1L, c.Total(TrafficDirection.Received).Messages);
        c.Reset(42);
        Equal(0, c.TypeRows);
        Equal(0L, c.Fragments(TrafficDirection.Received).Bytes);
        Equal(0L, c.Total(TrafficDirection.Received).Messages);
        Equal(42.0, c.StartedAt);
        Equal(0.0, c.Elapsed(41));
    }

    static void LatencyPercentiles()
    {
        var h = new LatencyHistogram(2.0, 10);
        Equal(0.0, h.Percentile(0.5));
        for (int i = 1; i <= 9; i++) h.Record(i);   // 1..9 ms
        h.Record(100);                              // past the last bucket (20 ms)
        h.Record(-3);                               // clock skew
        Equal(11L, h.Count);
        Equal(1L, h.Negative);
        Equal(100.0, h.Max);
        Near((45 + 100) / 11.0, h.Mean, 1e-9);
        Equal(6.0, h.Percentile(0.5));   // 6th of 11 sorted (0,1,..,9,100) is 5 -> bucket [4,6)
        Equal(100.0, h.Percentile(1.0)); // the overflow bucket reports the exact max
        h.Record(double.NaN);
        Equal(11L, h.Count);
        h.Reset();
        Equal(0L, h.Count);
        Equal(0.0, h.Max);
    }

    static void DigestHistogramVsSolid()
    {
        var a = new CellChunkDigest();
        a.Add(10, 3, CellPhase.Gas, 1f, 300f);
        a.Add(11, 5, CellPhase.Liquid, 900f, 290f);
        a.Add(12, 8, CellPhase.Solid, 1500f, 280f);
        var b = new CellChunkDigest(); // same cells, gas and liquid swapped places
        b.Add(10, 5, CellPhase.Liquid, 900f, 290f);
        b.Add(11, 3, CellPhase.Gas, 1f, 300f);
        b.Add(12, 8, CellPhase.Solid, 1500f, 280f);
        Equal(a.ElementHash, b.ElementHash);
        Equal(a.SolidHash, b.SolidHash);
        var c = new CellChunkDigest(); // the solid moved one cell
        c.Add(10, 3, CellPhase.Gas, 1f, 300f);
        c.Add(12, 5, CellPhase.Liquid, 900f, 290f);
        c.Add(11, 8, CellPhase.Solid, 1500f, 280f);
        Equal(a.ElementHash, c.ElementHash);
        True(a.SolidHash != c.SolidHash);
        var d = new CellChunkDigest(); // one element differs
        d.Add(10, 4, CellPhase.Gas, 1f, 300f);
        d.Add(11, 5, CellPhase.Liquid, 900f, 290f);
        d.Add(12, 8, CellPhase.Solid, 1500f, 280f);
        True(a.ElementHash != d.ElementHash);
    }

    static void DigestMassAndTemperature()
    {
        var d = new CellChunkDigest();
        d.Add(0, 1, CellPhase.Gas, 2f, 300f);
        d.Add(1, 2, CellPhase.Liquid, 8f, 350f);
        d.Add(2, 0, CellPhase.Vacuum, 0f, 0f);
        d.Add(3, 9, CellPhase.Solid, 10f, float.NaN); // mass counts, no temperature
        Equal(4, d.Cells);
        Near(20.0, d.Mass, 1e-9);
        Near(2.0, d.GasMass, 1e-9);
        Near(8.0, d.LiquidMass, 1e-9);
        Near((2 * 300.0 + 8 * 350.0) / 10.0, d.MeanTemperature, 1e-9);
        Equal(0.0, new CellChunkDigest().MeanTemperature);
    }

    static void DigestRowRoundTrip()
    {
        var d = new CellChunkDigest();
        d.Add(5, 7, CellPhase.Solid, 1234.5678f, 301.25f);
        d.Add(6, 2, CellPhase.Gas, 0.0125f, 290.5f);
        var e = CellDigestEntry.From(3, 40, 12, d);
        string row = e.Format();
        True(CellDigestEntry.TryParse(row, out var back));
        Equal(3, back.World);
        Equal(40, back.ChunkX);
        Equal(12, back.ChunkY);
        Equal(2, back.Cells);
        Equal(e.ElementHash, back.ElementHash);
        Equal(e.SolidHash, back.SolidHash);
        Near(e.Mass, back.Mass, 1e-3);
        Near(e.GasMass, back.GasMass, 1e-9);
        Near(e.Temperature, back.Temperature, 1e-3);
        False(CellDigestEntry.TryParse("", out _));
        False(CellDigestEntry.TryParse("1,2,3", out _));
        False(CellDigestEntry.TryParse("x,2,3,4,0,0,1,1,1,1", out _));
    }

    static CellDigestEntry E(int world, int cx, int cy, ulong elements, double mass, double temperature, ulong solid = 0) =>
        new CellDigestEntry { World = world, ChunkX = cx, ChunkY = cy, Cells = 256, ElementHash = elements, SolidHash = solid, Mass = mass, Temperature = temperature };

    static void DigestCompare()
    {
        var host = new[]
        {
            E(0, 0, 0, 1, 1000, 300),
            E(0, 1, 0, 2, 500, 310),
            E(0, 2, 0, 3, 100, 290, solid: 5),
            E(1, 9, 9, 4, 50, 280),
            E(1, 9, 8, 6, 0.5, 200), // too light for a temperature
        };
        var client = new[]
        {
            E(0, 0, 0, 1, 1000, 300),
            E(0, 1, 0, 9, 450, 312),          // element mismatch, 50 kg off, 2 K off
            E(0, 2, 0, 3, 100, 290, solid: 6),// solid layout differs
            E(1, 9, 8, 6, 0.5, 260),
            E(2, 0, 0, 7, 10, 300),            // client only
        };
        var r = CellDigestCompare.Compare(host, client, worst: 2);
        Equal(5, r.HostChunks);
        Equal(5, r.ClientChunks);
        Equal(4, r.Matched);
        Equal(1, r.HostOnly);
        Equal(1, r.ClientOnly);
        Equal(1, r.ElementMismatch);
        Equal(1, r.SolidMismatch);
        Near(25.0, r.ElementMismatchPercent, 1e-9);
        Near(50.0, r.MassError, 1e-9);
        Near(100.0 * 50 / 1600.5, r.MassErrorPercent, 1e-9);
        Equal(3, r.TemperatureChunks);                // the 0.5 kg chunk has none
        Near(2.0 * 500 / 1600.0, r.TemperatureErrorMeanK, 1e-9);
        Equal(2.0, r.TemperatureErrorMaxK);
        Equal(1, r.WorstMass.Count);
        Equal(1, r.WorstMass[0].ChunkX);
        Near(10.0, r.WorstMass[0].MassErrorPercent, 1e-9);
        Equal(2, r.ElementMismatches.Count);
        Equal(2, r.Worlds.Count);
        var w0 = r.Worlds.Single(w => w.World == 0);
        Equal(3, w0.Chunks);
        Equal(1, w0.ElementMismatch);
        Near(100.0 * 50 / 1600, w0.MassErrorPercent, 1e-9);
        True(r.Summary().Contains("elementMismatch=1"));
        Equal(0.0, CellDigestCompare.Quantile(new List<double>(), 0.95));
        Equal(3.0, CellDigestCompare.Quantile(new List<double> { 3, 1, 2 }, 1.0));
        Equal(1.0, CellDigestCompare.Quantile(new List<double> { 3, 1, 2 }, 0.1));
    }

    static void DeltaLegacy()
    {
        var t = CellDeltaThresholds.Legacy;
        Equal(CellDelta.Reliable, CellDeltaRules.Classify(1, 5f, 300f, 2, 5f, 300f, t));
        Equal(CellDelta.None, CellDeltaRules.Classify(1, 5f, 300f, 1, 5.009f, 300f, t));
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(1, 5f, 300f, 1, 5.02f, 300f, t));
        Equal(CellDelta.None, CellDeltaRules.Classify(1, 5f, 300f, 1, 5f, 400f, t)); // temperature alone: never (legacy)
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(1, 1000f, 300f, 1, 1000.02f, 300f, t));
    }

    static void DeltaThresholds()
    {
        var t = new CellDeltaThresholds { MassKg = 0.01f, MassRelative = 0.002f, TemperatureK = 1f };
        Equal(CellDelta.None, CellDeltaRules.Classify(1, 1000f, 300f, 1, 1001.5f, 300f, t));      // < 0.2 % of 1 t
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(1, 1000f, 300f, 1, 1002.5f, 300f, t));
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(1, 1f, 300f, 1, 1.02f, 300f, t));      // gas: 10 g floor
        Equal(CellDelta.None, CellDeltaRules.Classify(1, 1f, 300f, 1, 1f, 300.9f, t));
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(1, 1f, 300f, 1, 1f, 301.5f, t));
        Equal(CellDelta.Unreliable, CellDeltaRules.Classify(1, 1f, 301.5f, 1, 1f, 300f, t));
        Equal(CellDelta.None, CellDeltaRules.Classify(0, 0f, 0f, 0, 0f, 500f, t));                // vacuum
        Equal(CellDelta.Reliable, CellDeltaRules.Classify(1, 1f, 300f, 2, 1f, 300f, t));
    }

    static void ChunkMap()
    {
        var map = new ChunkWorldMap(40, 20); // 3 x 2 chunks, the last column and row clipped
        Equal(3, map.ChunksPerRow);
        Equal(2, map.ChunkRows);
        Equal(6, map.Count);
        Equal(0, map.ChunkOfCell(0));
        Equal(2, map.ChunkOfCell(39));
        Equal(3, map.ChunkOfCell(16 * 40));
        map.AddCell(0, 0);
        map.AddCell(1, 1);
        map.AddCell(2, 2); // a third world in chunk 0 is dropped
        map.AddCell(3, 255);
        True(map.Contains(0, 0));
        True(map.Contains(0, 1));
        False(map.Contains(0, 2));
        False(map.Contains(0, -1));
        Equal(0, map.PrimaryWorld(0));
        Equal(ChunkWorldMap.NoWorld, map.PrimaryWorld(1));
        map.CellRect(5, out int x0, out int y0, out int x1, out int y1);
        Equal(32, x0); Equal(16, y0); Equal(40, x1); Equal(20, y1);
    }

    /// <summary>A 4 x 2 chunk grid: world 0 owns the left half, world 1 the right half.</summary>
    static ChunkWorldMap TwoWorlds()
    {
        var map = new ChunkWorldMap(64, 32);
        for (int cell = 0; cell < 64 * 32; cell++)
            map.AddCell(cell, cell % 64 < 32 ? 0 : 1);
        return map;
    }

    static void SchedulerTiers()
    {
        var s = new CellChunkScheduler(TwoWorlds(), 0);
        True(s.SetView(0, 0, 0, 0, 0, 0));
        False(s.SetView(0, 0, 0, 0, 0, 0));
        Equal(1, s.CountInTier(CellTier.Viewport));
        Equal(3, s.CountInTier(CellTier.ViewedWorld));
        Equal(4, s.CountInTier(CellTier.OtherWorld));
        Equal(CellTier.OtherWorld, s.TierOf(2));
        // A viewport over world 1 while the player reports world 0 is not tier 0 there.
        s.SetView(1, 0, 2, 0, 0, 0);
        Equal(1, s.CountInTier(CellTier.Viewport));
        Equal(CellTier.ViewedWorld, s.TierOf(0));
        // Unknown world: the viewport alone is tier 0.
        s.SetView(1, 0, 2, 0, -1, 0);
        Equal(2, s.CountInTier(CellTier.Viewport));
        Equal(0, s.CountInTier(CellTier.ViewedWorld));
        Equal(6, s.CountInTier(CellTier.OtherWorld));
    }

    static readonly double[] Intervals = { 0.25, 0.5, 5.0 };

    static void SchedulerPriorityAndBudget()
    {
        var s = new CellChunkScheduler(TwoWorlds(), 0);
        s.SetView(0, 0, 1, 1, 0, 0); // tier 0 = all four world-0 chunks
        var order = new List<int>();
        var budget = new ByteBudget(1000, 0.25, 0); // 250 bytes available
        var r = s.Run(0, Intervals, budget, 64, chunk => { order.Add(chunk); return 100; });
        // tier 0 takes three chunks (250 -> -50), then stops; tiers 1 (empty) and 2 still take one each
        Equal(3, r.Tier0);
        Equal(0, r.Tier1);
        Equal(1, r.Tier2);
        True(r.Starved0);
        True(r.Starved2);
        True(order.Take(3).All(c => s.TierOf(c) == CellTier.Viewport));
        Equal(CellTier.OtherWorld, s.TierOf(order[3]));
        // The chunk cap stops a tier too.
        var s2 = new CellChunkScheduler(TwoWorlds(), 0);
        s2.SetView(0, 0, 1, 1, 0, 0);
        var r2 = s2.Run(0, Intervals, new ByteBudget(1e9, 1, 0), 2, _ => 10);
        Equal(2, r2.Chunks);
        True(r2.Starved0);
    }

    static void SchedulerIntervals()
    {
        var s = new CellChunkScheduler(TwoWorlds(), 0);
        s.SetView(0, 0, 0, 0, 0, 0);
        var big = new ByteBudget(1e9, 1, 0);
        var r = s.Run(0, Intervals, big, 64, _ => 1);
        Equal(8, r.Chunks); // everything is due at the start
        Equal(0, s.Run(0.1, Intervals, big, 64, _ => 1).Chunks);
        var r1 = s.Run(0.26, Intervals, big, 64, _ => 1);
        Equal(1, r1.Tier0);
        Equal(0, r1.Tier1);
        var r2 = s.Run(0.52, Intervals, big, 64, _ => 1);
        Equal(1, r2.Tier0);
        Equal(3, r2.Tier1);
        Equal(0, r2.Tier2);
        // Moving the viewport onto a chunk makes it due at once.
        True(s.NextDue(1) > 0.6);
        s.SetView(1, 0, 1, 0, 0, 0.6);
        Equal(0.6, s.NextDue(1));
        // Cursor resume: with budget for one tier-2 chunk per tick, the walk goes on across a SetView.
        var walk = new CellChunkScheduler(TwoWorlds(), 0);
        walk.SetView(0, 0, -1, -1, 5, 0); // no viewport, a world without chunks: all eight are tier 2
        var seen = new List<int>();
        var empty = new ByteBudget(1, 0.05, 0);
        empty.Spend(1000);
        walk.Run(0, Intervals, empty, 64, c => { seen.Add(c); return 0; });
        walk.Run(1, Intervals, empty, 64, c => { seen.Add(c); return 0; });
        walk.SetView(0, 0, -1, -1, 6, 1);
        walk.Run(2, Intervals, empty, 64, c => { seen.Add(c); return 0; });
        Equal("0,1,2", string.Join(",", seen));
    }

    static void SchedulerMapRefill()
    {
        var map = TwoWorlds();
        var s = new CellChunkScheduler(map, 0);
        s.SetView(0, 0, -1, -1, 2, 0); // a rocket interior (world 2) that has no cells yet
        Equal(0, s.CountInTier(CellTier.ViewedWorld));
        False(s.SetView(0, 0, -1, -1, 2, 0));
        map.Clear();
        for (int cell = 0; cell < 64 * 32; cell++) map.AddCell(cell, cell % 64 < 16 ? 2 : 0); // world 2 takes chunk column 0
        False(s.SetView(0, 0, -1, -1, 2, 1)); // same view: nothing rebuilt until invalidated
        s.InvalidateView();
        True(s.SetView(0, 0, -1, -1, 2, 1));
        Equal(2, s.CountInTier(CellTier.ViewedWorld));
        Equal(CellTier.ViewedWorld, s.TierOf(4));
        Equal(CellTier.OtherWorld, s.TierOf(1));
    }

    static void SchedulerBoundedOverdraft()
    {
        var s = new CellChunkScheduler(TwoWorlds(), 0);
        s.SetView(0, 0, 0, 0, 0, 0);
        var broke = new ByteBudget(1, 0.05, 0);
        broke.Spend(1_000_000);
        int lower = 0;
        for (int i = 0; i < 20; i++) // 20 ticks of 50 ms: one second
        {
            var r = s.Run(i * 0.05, Intervals, broke, 64, _ => 3000);
            Equal(0, r.Tier0);
            lower += r.Tier1 + r.Tier2;
        }
        Equal(2, lower); // one chunk of each lower tier in that second, not one per tick
        var r2 = s.Run(1.0, Intervals, broke, 64, _ => 3000);
        Equal(1, r2.Tier1);
        Equal(1, r2.Tier2);
    }

    static void SchedulerBackoff()
    {
        var s = new CellChunkScheduler(TwoWorlds(), 0);
        s.SetView(0, 0, 0, 0, 0, 0);
        var broke = new ByteBudget(1, 0.05, 0);
        broke.Spend(1_000_000);
        double t = 0;
        for (int i = 0; i < 8; i++) { t += 0.5; s.Run(t, Intervals, broke, 64, _ => 0); }
        True(s.LowerTierMultiplier > 1.0);
        True(s.LowerTierMultiplier <= s.MaxMultiplier);
        double stretched = s.LowerTierMultiplier;
        var rich = new ByteBudget(1e9, 1, t);
        for (int i = 0; i < 400 && s.LowerTierMultiplier > 1.0; i++) { t += 0.5; s.Run(t, Intervals, rich, 64, _ => 0); }
        Equal(1.0, s.LowerTierMultiplier);
        True(stretched > 1.0);
    }

    static void BudgetRefill()
    {
        var b = new ByteBudget(1000, 0.5, 0);
        Equal(500.0, b.Available);
        b.Spend(700);
        False(b.CanSpend);
        Equal(-200.0, b.Available);
        b.Refill(0.1);
        Near(-100.0, b.Available, 1e-9);
        b.Refill(10);
        Equal(500.0, b.Available);
        b.Refill(5); // clock going back changes nothing
        Equal(500.0, b.Available);
        Equal(700L, b.Spent);
        b.SetRate(100, 1);
        Equal(100.0, b.Available);
    }

    static void OffWorldSlots()
    {
        var s = new OffWorldSchedule();
        double phase = OffWorldSchedule.Phase(42, 0.25);
        True(phase >= 0 && phase < 0.25);
        False(s.IsDue(42, 10, 0.25));           // first sight: scheduled at its phase
        False(s.IsDue(42, 10 + phase - 0.001, 0.25));
        True(s.IsDue(42, 10 + phase, 0.25));
        False(s.IsDue(42, 10 + phase + 0.1, 0.25));
        True(s.IsDue(42, 10 + phase + 0.25, 0.25));
        True(s.IsDue(42, 20, 0.25));             // long gap: missed slots are skipped
        False(s.IsDue(42, 20.1, 0.25));
        True(s.IsDue(42, 20.25, 0.25));
        Equal(1, s.Count);
        s.Forget(42);
        Equal(0, s.Count);
        True(s.IsDue(7, 0, 0));                 // no interval: always due
        True(OffWorldSchedule.Phase(1, 1) != OffWorldSchedule.Phase(2, 1) || OffWorldSchedule.Phase(1, 1) != OffWorldSchedule.Phase(3, 1));
    }

    static void OffWorldOnlyChanges()
    {
        var s = new OffWorldSchedule();
        double phase = OffWorldSchedule.Phase(42, 0.25);
        False(s.TakeDue(42, 10, 0.25, out bool changed));        // first sight
        False(changed);
        True(s.TakeDue(42, 10 + phase, 0.25, out changed));      // due, but nothing changed: no snapshot
        False(changed);
        s.MarkChanged(42);
        s.MarkChanged(42);                                      // a burst is one change
        False(s.TakeDue(42, 10 + phase + 0.1, 0.25, out changed)); // not due yet: the mark waits
        False(changed);
        True(s.TakeDue(42, 10 + phase + 0.25, 0.25, out changed));
        True(changed);
        True(s.TakeDue(42, 10 + phase + 0.5, 0.25, out changed)); // consumed by the last slot
        False(changed);
        s.MarkChanged(42);
        s.Forget(42);                                           // forgetting drops the mark too
        False(s.TakeDue(42, 20, 0.25, out changed));
        True(s.TakeDue(42, 20 + phase, 0.25, out changed));
        False(changed);
    }

    static void ViewerTierRule()
    {
        True(ViewerTier.FullRate(2, 2));
        False(ViewerTier.FullRate(2, 3));
        True(ViewerTier.FullRate(-1, 3));
        True(ViewerTier.FullRate(2, -1));
    }

    static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    static void Near(double expected, double actual, double tolerance)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected} +/- {tolerance}, got {actual}");
    }

    static void True(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }

    static void False(bool value)
    {
        if (value) throw new InvalidOperationException("expected false");
    }
}
