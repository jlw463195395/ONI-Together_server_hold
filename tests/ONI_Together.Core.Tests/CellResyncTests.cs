using System.IO;
using System.IO.Compression;
using Shared.Sync;

static class CellResyncTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("resync digest: phases, temperatures, presence masks with hysteresis", DigestPhases),
        ("resync digest: solid layout hash and wire round trip", DigestSolidAndWire),
        ("resync compare: tolerances absorb noise and flag drift", CompareTolerances),
        ("resync compare: cells, solid layout and element presence", CompareStructure),
        ("resync compare: thin liquid overpressure vent, bead lock, and 50t neighbor", CompareThinLiquids),
        ("resync tracker: confirmation, cooldown doubling, reset after a held repair", TrackerCooldown),
        ("resync tracker: direct queueing dedupes and survives drops", TrackerQueue),
        ("resync planner: rechecks, viewport oldest first, then the world rotation", CellResyncPlannerTests.Order),
        ("resync planner: other worlds, no world, refilled map", CellResyncPlannerTests.Worlds),
        ("resync escalation: consecutive rounds, minimum sample, cooldown", CellResyncPlannerTests.Escalation),
        ("resync payload: deflate round trip, size limits", CellResyncPlannerTests.Payload),
        ("ring log keeps the newest items first", CellResyncPlannerTests.RingLogOrder),
        ("cell digest compare: share of drifted chunks", CellResyncPlannerTests.DriftShare),
    };

    static void Equal<T>(T expected, T actual) => Check.Equal(expected, actual);
    static void True(bool value) => Check.True(value);
    static void False(bool value) => Check.False(value);

    static void Near(double expected, double actual, double tolerance)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected} +/- {tolerance}, got {actual}");
    }

    static CellResyncDigest Digest(float gas = 100f, float liquid = 1000f, float solid = 5000f, float t = 300f) => new CellResyncDigest
    {
        Cells = 256, SolidHash = 7, LiquidStrong = 1, LiquidWeak = 1, GasStrong = 2, GasWeak = 2,
        GasMass = gas, LiquidMass = liquid, SolidMass = solid, GasTemperature = t, LiquidTemperature = t, SolidTemperature = t,
    };

    static void DigestPhases()
    {
        var b = new CellResyncDigestBuilder();
        b.Add(0, 5, CellPhase.Liquid, 900f, 300f);
        b.Add(1, 6, CellPhase.Liquid, 15f, 320f);   // 1.6 % of the liquid: below the weak share
        b.Add(2, 7, CellPhase.Liquid, 85f, 280f);   // 8.5 %: weak, not strong
        for (int i = 0; i < 10; i++) b.Add(10 + i, 70, CellPhase.Gas, 1f, 310f);
        b.Add(30, 71, CellPhase.Gas, 0.04f, 500f);  // under the absolute gas floor
        b.Add(40, 20, CellPhase.Solid, 2000f, 290f);
        b.Add(41, 0, CellPhase.Vacuum, 0f, 0f);
        b.Add(42, 70, CellPhase.Gas, float.NaN, 300f);
        var d = b.Finish();
        Equal((ushort)17, d.Cells);
        Equal((ushort)1, d.VacuumCells);
        True(d.VacuumHash != 0u);
        Near(1000.0, d.LiquidMass, 1e-3);
        Near(10.04, d.GasMass, 1e-4);
        Near(2000.0, d.SolidMass, 1e-3);
        Near((900.0 * 300 + 15 * 320 + 85 * 280) / 1000.0, d.LiquidTemperature, 1e-3);
        Near((10 * 310 + 0.04 * 500) / 10.04, d.GasTemperature, 1e-3);
        Near(290.0, d.SolidTemperature, 1e-4);
        Equal((1UL << 5) | (1UL << 7), d.LiquidWeak);
        Equal(1UL << 5, d.LiquidStrong);
        Equal(1UL << 70 % 64, d.GasStrong);
        Equal(1UL << 70 % 64, d.GasWeak);
        b.Reset();
        var empty = b.Finish();
        Equal((ushort)0, empty.Cells);
        Equal(0UL, empty.LiquidWeak);
        Equal(0f, empty.GasTemperature);
    }

    static void DigestSolidAndWire()
    {
        CellResyncDigest Build(int cellA, int cellB)
        {
            var b = new CellResyncDigestBuilder();
            b.Add(cellA, 20, CellPhase.Solid, 1000f, 300f);
            b.Add(cellB, 21, CellPhase.Solid, 1000f, 300f);
            b.Add(99, 70, CellPhase.Gas, 1f, 300f);
            return b.Finish();
        }
        Equal(Build(3, 4).SolidHash, Build(3, 4).SolidHash);
        True(Build(3, 4).SolidHash != Build(4, 3).SolidHash);   // the same elements, swapped places
        True(Build(3, 4).SolidHash != Build(3, 5).SolidHash);
        var reversed = new CellResyncDigestBuilder();             // the order cells are added in does not matter
        reversed.Add(99, 70, CellPhase.Gas, 1f, 300f);
        reversed.Add(4, 21, CellPhase.Solid, 1000f, 300f);
        reversed.Add(3, 20, CellPhase.Solid, 1000f, 300f);
        Equal(Build(3, 4), reversed.Finish());

        var d = Build(3, 4);
        d.GasStrong = 0x8000000000000001UL;
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) d.Write(w);
        Equal((long)CellResyncDigest.WireBytes, ms.Length);
        ms.Position = 0;
        var back = CellResyncDigest.Read(new BinaryReader(ms));
        Equal(d, back);
    }

    static void CompareTolerances()
    {
        var t = CellResyncTolerances.Default;
        var h = Digest();
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, Digest(), t, out var e));
        Equal(0f, e.MassScore);
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, Digest(gas: 120f), t, out e));   // 20 kg < 25 % of 120
        Near(20.0 / 30.0, e.MassScore, 1e-5);
        Equal(CellPhase.Gas, e.MassPhase);
        Equal(CellResyncReason.Mass, CellResyncCompare.Classify(h, Digest(gas: 140f), t, out e));   // 40 kg > 35 kg
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, Digest(liquid: 1040f), t, out _)); // 4 %
        Equal(CellResyncReason.Mass, CellResyncCompare.Classify(h, Digest(liquid: 1100f), t, out e)); // 9 %
        Equal(CellPhase.Liquid, e.MassPhase);
        Equal(CellResyncReason.None, CellResyncCompare.Classify(Digest(liquid: 10f), Digest(liquid: 25f), t, out _)); // under the 20 kg floor
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, Digest(t: 302f), t, out e));
        Near(2.0 / 3.0, e.TemperatureScore, 1e-4);   // the gas phase scores 2/6, liquid and solid 2/3
        var hot = Digest(t: 300f); hot.SolidTemperature = 304f;
        Equal(CellResyncReason.Temperature, CellResyncCompare.Classify(h, hot, t, out e));
        Equal(CellPhase.Solid, e.TemperaturePhase);
        Near(4.0, e.TemperatureK, 1e-4);
        var warmGas = Digest(); warmGas.GasTemperature = 305f;   // gases get twice the tolerance
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, warmGas, t, out _));
        warmGas.GasTemperature = 307f;
        Equal(CellResyncReason.Temperature, CellResyncCompare.Classify(h, warmGas, t, out _));
        var thin = Digest(gas: 1f); thin.GasTemperature = 400f;  // below the gas thermal floor
        Equal(CellResyncReason.None, CellResyncCompare.Classify(Digest(gas: 1f), thin, t, out _));
        var off = t; off.TemperatureK = 0f;
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, hot, off, out e));
        Equal(0f, e.TemperatureScore);
    }

    static void CompareStructure()
    {
        var t = CellResyncTolerances.Default;
        var h = Digest();
        var c = Digest(); c.Cells = 200;
        Equal(CellResyncReason.Cells, CellResyncCompare.Classify(h, c, t, out _));
        c = Digest(); c.SolidHash = 8;
        Equal(CellResyncReason.Solid, CellResyncCompare.Classify(h, c, t, out _));
        c = Digest(); c.LiquidStrong = 0;                     // still weakly there: hysteresis
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, c, t, out _));
        c.LiquidWeak = 0;
        Equal(CellResyncReason.Liquid, CellResyncCompare.Classify(h, c, t, out _));
        var noLiquids = t; noLiquids.Liquids = false;
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, c, noLiquids, out _));
        c = Digest(); c.GasStrong = 4; c.GasWeak = 4;
        Equal(CellResyncReason.None, CellResyncCompare.Classify(h, c, t, out _));   // gases off by default
        var gases = t; gases.Gases = true;
        Equal(CellResyncReason.Gas, CellResyncCompare.Classify(h, c, gases, out _));
        True(CellResyncCompare.PresenceDiffers(0, 0, 1, 1));
        False(CellResyncCompare.PresenceDiffers(1, 1, 0, 1));
        c = Digest(liquid: 2000f); c.SolidHash = 1;
        Equal(CellResyncReason.Solid | CellResyncReason.Mass, CellResyncCompare.Classify(h, c, t, out _));
        Equal("solid+mass", CellResyncReasons.Format(CellResyncReason.Solid | CellResyncReason.Mass));
        Equal("none", CellResyncReasons.Format(CellResyncReason.None));
    }

    static void CompareThinLiquids()
    {
        var t = CellResyncTolerances.Default;

        // 1. Standalone 700g overpressure vent water on host vs gas-only on client -> must flag Liquid.
        var hostVent = new CellResyncDigestBuilder();
        hostVent.Add(10, 5, CellPhase.Liquid, 0.7f, 295f);
        hostVent.Add(11, 70, CellPhase.Gas, 2.0f, 295f);
        var clientVent = new CellResyncDigestBuilder();
        clientVent.Add(10, 70, CellPhase.Gas, 2.0f, 295f);
        clientVent.Add(11, 70, CellPhase.Gas, 2.0f, 295f);
        var hd = hostVent.Finish();
        var cd = clientVent.Finish();
        Equal((ushort)1, hd.LiquidCells);
        Equal((ushort)0, cd.LiquidCells);
        Equal(CellResyncReason.Liquid, CellResyncCompare.Classify(hd, cd, t, out _));

        // 2. 700g vent water sitting in the same 16x16 chunk as a 50-ton water reservoir -> LiquidCells & LiquidHash catch it!
        var hostPool = new CellResyncDigestBuilder();
        var clientPool = new CellResyncDigestBuilder();
        for (int i = 0; i < 50; i++)
        {
            hostPool.Add(100 + i, 5, CellPhase.Liquid, 1000f, 295f);
            clientPool.Add(100 + i, 5, CellPhase.Liquid, 1000f, 295f);
        }
        hostPool.Add(10, 5, CellPhase.Liquid, 0.7f, 295f);
        clientPool.Add(10, 70, CellPhase.Gas, 2.0f, 295f);
        Equal(CellResyncReason.Liquid, CellResyncCompare.Classify(hostPool.Finish(), clientPool.Finish(), t, out _));

        // 3. 30g micro bead liquid lock -> caught by LiquidCells/LiquidHash (and VacuumCells/VacuumHash) even when below 50g strong threshold.
        var hostBead = new CellResyncDigestBuilder();
        hostBead.Add(20, 6, CellPhase.Liquid, 0.03f, 295f);
        var clientBead = new CellResyncDigestBuilder();
        clientBead.Add(20, 0, CellPhase.Vacuum, 0f, 0f);
        Equal(CellResyncReason.Liquid | CellResyncReason.Vacuum, CellResyncCompare.Classify(hostBead.Finish(), clientBead.Finish(), t, out _));

        // 4. Same 700g water displaced by 1 cell -> LiquidHash catches the position drift.
        var moved = new CellResyncDigestBuilder();
        moved.Add(11, 5, CellPhase.Liquid, 0.7f, 295f);
        moved.Add(10, 70, CellPhase.Gas, 2.0f, 295f);
        Equal(CellResyncReason.Liquid, CellResyncCompare.Classify(hd, moved.Finish(), t, out _));

        // 5. Sub-4g trace evaporation dust stays below Liquid thresholds (no liquid false-positive churn against gas; Vacuum check still flags Vacuum vs non-Vacuum).
        var hostDust = new CellResyncDigestBuilder();
        hostDust.Add(10, 5, CellPhase.Liquid, 0.004f, 295f);
        var clientDustGas = new CellResyncDigestBuilder();
        clientDustGas.Add(10, 70, CellPhase.Gas, 0.1f, 295f);
        Equal(CellResyncReason.None, CellResyncCompare.Classify(hostDust.Finish(), clientDustGas.Finish(), t, out _));
        var clientDustVac = new CellResyncDigestBuilder();
        clientDustVac.Add(10, 0, CellPhase.Vacuum, 0f, 0f);
        Equal(CellResyncReason.Vacuum, CellResyncCompare.Classify(hostDust.Finish(), clientDustVac.Finish(), t, out _));
    }

    static void TrackerCooldown()
    {
        var t = new CellResyncTracker(8);
        Equal(CellResyncVerdict.Recheck, t.Observe(3, 0, CellResyncReason.Mass, 0, 2));
        Equal(1, t.Rechecks.Count);
        Equal(CellResyncVerdict.Match, t.Observe(3, 0, CellResyncReason.None, 1, 2));   // a transient: no repair
        Equal(0, t.Rechecks.Count);
        Equal(CellResyncVerdict.Recheck, t.Observe(3, 0, CellResyncReason.Mass, 2, 2));
        Equal(CellResyncVerdict.Repair, t.Observe(3, 0, CellResyncReason.Solid, 3, 2));
        Equal(0, t.Rechecks.Count);
        Equal(CellResyncVerdict.Queued, t.Observe(3, 0, CellResyncReason.Solid, 3.5, 2));
        True(t.TryDequeue(out var r));
        Equal(3, r.Chunk);
        Equal(CellResyncReason.Solid, r.Reasons);
        t.OnRepairSent(3, 4, 10);
        Near(14, t.CooldownUntil(3), 1e-9);
        Equal(CellResyncVerdict.Cooldown, t.Observe(3, 0, CellResyncReason.Mass, 5, 2));
        Equal(CellResyncVerdict.Match, t.Observe(3, 0, CellResyncReason.None, 6, 2));
        Equal(1, t.Repairs(3));                           // a match inside the cooldown proves nothing yet
        Equal(CellResyncVerdict.Recheck, t.Observe(3, 0, CellResyncReason.Mass, 15, 2));
        Equal(CellResyncVerdict.Repair, t.Observe(3, 0, CellResyncReason.Mass, 16, 2));
        t.TryDequeue(out _);
        t.OnRepairSent(3, 16, 10);
        Near(36, t.CooldownUntil(3), 1e-9);               // second repair in a row: twice the cooldown
        Equal(CellResyncVerdict.Match, t.Observe(3, 0, CellResyncReason.None, 40, 2));
        Equal(0, t.Repairs(3));                           // held past the cooldown: doubling reset
        double now = 100;
        double[] expected = { 10, 20, 40, 80, 80 };
        foreach (double gap in expected)
        {
            Equal(CellResyncVerdict.Repair, t.Observe(5, 0, CellResyncReason.Mass, now, 1));
            t.TryDequeue(out _);
            t.OnRepairSent(5, now, 10);
            Near(now + gap, t.CooldownUntil(5), 1e-9);
            now += gap;
        }
        Equal(CellResyncTracker.Mismatched, t.Result(5));
        Equal(CellResyncTracker.Unknown, t.Result(6));
    }

    static void TrackerQueue()
    {
        var t = new CellResyncTracker(8);
        True(t.Enqueue(5, 1, CellResyncReason.World, 0));
        False(t.Enqueue(5, 1, CellResyncReason.Manual, 0));
        False(t.Enqueue(8, 1, CellResyncReason.World, 0));
        Equal(1, t.QueueCount);
        Equal(CellResyncVerdict.Queued, t.Observe(5, 1, CellResyncReason.Mass, 1, 2));
        True(t.TryDequeue(out var r));
        Equal(CellResyncReason.World, r.Reasons);
        False(t.TryDequeue(out _));
        t.OnRepairDropped(5);
        True(t.Enqueue(5, 1, CellResyncReason.World, 2));
        Equal(CellResyncVerdict.Recheck, t.Observe(2, 0, CellResyncReason.Mass, 0, 3));
        t.ClearRechecks();
        Equal(0, t.Rechecks.Count);
        Equal(CellResyncVerdict.Recheck, t.Observe(2, 0, CellResyncReason.Mass, 1, 2));   // strikes were cleared too
        t.Observe(1, 0, CellResyncReason.None, 0, 2);
        t.Count(new[] { 1, 2, 3 }, out int observed, out int mismatched);
        Equal(2, observed);
        Equal(1, mismatched);
    }
}

static class CellResyncPlannerTests
{
    static readonly int[] NoRechecks = new int[0];

    static ChunkWorldMap Map()
    {
        // 64x32 cells: 4x2 chunks; world 0 owns chunks 0-5, world 1 chunks 6-7.
        var map = new ChunkWorldMap(64, 32);
        for (int chunk = 0; chunk < map.Count; chunk++)
            map.AddCell((chunk / 4) * 16 * 64 + (chunk % 4) * 16, chunk < 6 ? 0 : 1);
        return map;
    }

    public static void Order()
    {
        var p = new CellResyncPlanner(Map());
        var batch = new List<int>();
        p.NextBatch(0, 0, 0, 1, 0, new[] { 5, 6 }, 0, 4, 5, batch, out bool round);
        Check.Sequence(new[] { 5, 0, 1, 2 }, batch);     // recheck (6 is another world's), viewport, rotation
        Check.False(round);
        p.NextBatch(0, 0, 0, 1, 0, NoRechecks, 1, 4, 5, batch, out round);
        Check.Sequence(new[] { 3, 4 }, batch);           // nothing else is due for 5 s
        Check.False(round);
        p.NextBatch(0, 0, 0, 1, 0, NoRechecks, 6, 4, 5, batch, out round);
        Check.Sequence(new[] { 0, 1, 3, 4 }, batch);     // viewport due again first
        p.NextBatch(0, 0, 0, 1, 0, NoRechecks, 7, 4, 5, batch, out round);
        Check.Sequence(new[] { 5, 2 }, batch);
        Check.True(round);
        Check.Equal(1, p.Rounds(0));
        Check.Equal(7.0, p.LastChecked(2));
        p.NextBatch(0, 0, 0, 1, 0, NoRechecks, 8, 4, 5, batch, out round);
        Check.Equal(0, batch.Count);
        Check.False(round);                              // wrapped again, but a round lasts at least 5 s

        var q = new CellResyncPlanner(Map());            // a viewport of four due chunks leaves a quarter to the rotation
        q.NextBatch(0, 0, 0, 3, 1, NoRechecks, 0, 4, 5, batch, out _);
        Check.Sequence(new[] { 0, 1, 2, 3 }, batch);
        q.NextBatch(0, 0, 0, 3, 1, NoRechecks, 0.1, 8, 0.05, batch, out _);
        Check.Sequence(new[] { 4, 5, 0, 1, 2, 3 }, batch);   // never-checked chunks first
    }

    public static void Worlds()
    {
        var map = Map();
        var p = new CellResyncPlanner(map);
        var batch = new List<int>();
        Check.Equal(0, p.NextBatch(-1, 0, 0, 3, 1, NoRechecks, 0, 4, 5, batch, out _));
        Check.Equal(0, p.NextBatch(2, 0, 0, 3, 1, NoRechecks, 0, 4, 5, batch, out _));
        p.NextBatch(1, 0, 0, 3, 1, NoRechecks, 0, 8, 5, batch, out _);
        Check.Sequence(new[] { 6, 7 }, batch);           // the viewport covers both worlds; only world 1's chunks
        Check.Sequence(new[] { 0, 1, 2, 3, 4, 5 }, p.WorldChunks(0).ToArray());
        map.Clear();
        map.AddCell(0, 1);
        p.InvalidateMap();
        Check.Sequence(new[] { 0 }, p.WorldChunks(1).ToArray());
        Check.Equal(0, p.WorldChunks(0).Count);
    }

    public static void Escalation()
    {
        var e = new CellResyncEscalation { MinObserved = 4, WorldCooldownSeconds = 100 };
        Check.False(e.EndRound(0, 10, 3, 25, 3, 0));
        Check.False(e.EndRound(0, 10, 3, 25, 3, 1));
        Check.False(e.EndRound(0, 10, 1, 25, 3, 2));     // 10 %: the streak breaks
        Check.Equal(0, e.Consecutive(0));
        Check.False(e.EndRound(0, 10, 5, 25, 3, 3));
        Check.False(e.EndRound(0, 10, 5, 25, 3, 4));
        Check.True(e.EndRound(0, 10, 5, 25, 3, 5));
        Check.Equal(1L, e.Fired);
        for (int i = 0; i < 5; i++) Check.False(e.EndRound(0, 10, 5, 25, 3, 10 + i));   // resting
        Check.True(e.EndRound(0, 10, 5, 25, 3, 105));     // still bad after the cooldown
        Check.False(e.EndRound(1, 3, 3, 25, 1, 0));       // too few chunks with a result
        Check.True(e.EndRound(1, 4, 1, 25, 1, 0));
        Check.Equal(50.0, e.LastPercent(0));
        Check.Equal(2, e.Worlds().Count());
    }

    public static void Payload()
    {
        var cells = new List<CellResyncCell>();
        for (int i = 0; i < CellResyncPayload.MaxCells; i++)
            cells.Add(new CellResyncCell { Index = (byte)i, Element = (ushort)(i % 7), Mass = i * 1.5f, Temperature = 290f + i, DiseaseIdx = (byte)(i % 3 == 0 ? 255 : 1), DiseaseCount = i * 100 });
        var data = CellResyncPayload.Encode(cells);
        Check.True(data.Length < cells.Count * 16);
        Check.Sequence(cells.ToArray(), CellResyncPayload.Decode(data));
        Check.Equal(0, CellResyncPayload.Decode(CellResyncPayload.Encode(new List<CellResyncCell>())).Count);
        cells.Add(default);
        Check.Throws<ArgumentException>(() => CellResyncPayload.Encode(cells));
        using var ms = new MemoryStream();
        using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, true))
        using (var w = new BinaryWriter(deflate)) w.Write((ushort)300);
        Check.Throws<InvalidDataException>(() => CellResyncPayload.Decode(ms.ToArray()));
    }

    public static void DriftShare()
    {
        CellDigestEntry Row(int cx, ulong element = 1, double mass = 1000, double t = 300) => new CellDigestEntry
        {
            World = 0, ChunkX = cx, ChunkY = 0, Cells = 256, ElementHash = element, SolidHash = 2, Mass = mass, Temperature = t,
        };
        var host = new[] { Row(0), Row(1), Row(2), Row(3, mass: 100), Row(4) };
        var client = new[] { Row(0, mass: 1005), Row(1, element: 9), Row(2, mass: 1020), Row(3, mass: 100, t: 302), Row(4, t: 300.5) };
        var r = CellDigestCompare.Compare(host, client);
        Check.Equal(3, r.DriftChunks);
        Check.Equal(1, r.MassDriftChunks);
        Check.Equal(1, r.TemperatureDriftChunks);
        Check.Equal(60.0, r.DriftPercent);
        Check.True(r.Summary().EndsWith("drifted=60.00%"));
    }

    public static void RingLogOrder()
    {
        var log = new RingLog<int>(3);
        Check.Equal(0, log.Latest(5).Count);
        for (int i = 1; i <= 5; i++) log.Add(i);
        Check.Equal(3, log.Count);
        Check.Sequence(new[] { 5, 4, 3 }, log.Latest(10));
        Check.Sequence(new[] { 5 }, log.Latest(1));
        log.Clear();
        Check.Equal(0, log.Count);
    }
}

static class Check
{
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    public static void Sequence<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual)
    {
        if (expected.Count != actual.Count || !expected.SequenceEqual(actual))
            throw new InvalidOperationException($"expected [{string.Join(",", expected)}], got [{string.Join(",", actual)}]");
    }

    public static void True(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }

    public static void False(bool value)
    {
        if (value) throw new InvalidOperationException("expected false");
    }

    public static void Throws<TException>(System.Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"expected {typeof(TException).Name}");
    }
}
