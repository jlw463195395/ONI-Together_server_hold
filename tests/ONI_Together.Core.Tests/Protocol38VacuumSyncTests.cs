using System;
using System.Collections.Generic;
using System.IO;
using Shared.Sync;

static class Protocol38VacuumSyncTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("protocol 38: vacuum digest tracks count, position hash, void distinction, and 74-byte wire format", DigestVacuumPositionAndWire),
        ("protocol 38: vacuum compare catches 8.8g H2, 444g pO2, 6.3g CH4, and 0.00g SourGas ghost cells", CompareVacuumGhostGases),
        ("protocol 38: VacuumEchoQueue handles 1-stage, 2-stage fluid-neighbor, and deadline refresh dedupe", VacuumEchoQueueSingleAndTwoStage),
        ("protocol 38: VacuumEchoQueue cancellation, non-vacuum drop without quota loss, pause hold, and freeze flush", VacuumEchoQueueCancellationAndPause),
        ("protocol 38: VacuumEchoQueue enforces bounded FIFO eviction and per-tick drain cap", VacuumEchoQueueBoundedEvictionAndCap),
    };

    static void Equal<T>(T expected, T actual) => Check.Equal(expected, actual);
    static void True(bool value) => Check.True(value);
    static void False(bool value) => Check.False(value);

    static void DigestVacuumPositionAndWire()
    {
        Equal(74, CellResyncDigest.WireBytes);
        Equal("vacuum", CellResyncReasons.Format(CellResyncReason.Vacuum));
        Equal("liquid+vacuum", CellResyncReasons.Format(CellResyncReason.Liquid | CellResyncReason.Vacuum));

        CellResyncDigest Build(int vacCellA, int vacCellB, int vacElem = 0)
        {
            var b = new CellResyncDigestBuilder();
            b.Add(vacCellA, vacElem, CellPhase.Vacuum, 0f, 0f);
            b.Add(vacCellB, vacElem, CellPhase.Vacuum, 0f, 0f);
            b.Add(50, 20, CellPhase.Solid, 1000f, 295f);
            return b.Finish();
        }

        var d1 = Build(10, 11);
        var d2 = Build(11, 10);
        var shifted = Build(10, 12);
        var asVoid = Build(10, 11, vacElem: 1);

        Equal((ushort)2, d1.VacuumCells);
        Equal(d1, d2); // order-independent
        Equal(d1.VacuumCells, shifted.VacuumCells);
        True(d1.VacuumHash != shifted.VacuumHash); // same count, different cell position
        True(d1.VacuumHash != asVoid.VacuumHash);  // Vacuum vs Void distinguished by element index

        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true)) d1.Write(w);
        Equal(74L, ms.Length);
        ms.Position = 0;
        var back = CellResyncDigest.Read(new BinaryReader(ms));
        Equal(d1, back);
    }

    static void CompareVacuumGhostGases()
    {
        var tol = CellResyncTolerances.Default;
        tol.Gases = true;

        const int vacuumIdx = 0;
        const int oxygenIdx = 10;
        const int hydrogenIdx = 11;
        const int pO2Idx = 12;
        const int methaneIdx = 13;
        const int sourGasIdx = 14;

        // Helper: realistic chunk surrounded by 100 cells of 2kg Oxygen (200kg total gas)
        // where gas presence/mass tolerances completely hide <500g ghost gas pockets.
        static CellResyncDigest BuildChunk(Action<CellResyncDigestBuilder> custom)
        {
            var b = new CellResyncDigestBuilder();
            for (int i = 0; i < 100; i++)
                b.Add(i, oxygenIdx, CellPhase.Gas, 2.0f, 295f);
            custom(b);
            return b.Finish();
        }

        // Case 1: Food freezer (1094, 239): Host = Vacuum, Client = 8.79g Hydrogen.
        var hostFreezer = BuildChunk(b => b.Add(200, vacuumIdx, CellPhase.Vacuum, 0f, 0f));
        var clientFreezer = BuildChunk(b => b.Add(200, hydrogenIdx, CellPhase.Gas, 0.00879f, 226.5f));
        Equal(CellResyncReason.Vacuum, CellResyncCompare.Classify(hostFreezer, clientFreezer, tol, out _));

        // Case 2: GasPump (1167, 291): Host = Vacuum, Client = 444.07g PollutedOxygen.
        var hostPump = BuildChunk(b => b.Add(201, vacuumIdx, CellPhase.Vacuum, 0f, 0f));
        var clientPump = BuildChunk(b => b.Add(201, pO2Idx, CellPhase.Gas, 0.44407f, 300f));
        Equal(CellResyncReason.Vacuum, CellResyncCompare.Classify(hostPump, clientPump, tol, out _));

        // Case 3: 4 cells of 6.3g Methane vs Vacuum.
        var hostMethane = BuildChunk(b =>
        {
            for (int c = 210; c < 214; c++) b.Add(c, vacuumIdx, CellPhase.Vacuum, 0f, 0f);
        });
        var clientMethane = BuildChunk(b =>
        {
            for (int c = 210; c < 214; c++) b.Add(c, methaneIdx, CellPhase.Gas, 0.0063f, 300f);
        });
        Equal(CellResyncReason.Vacuum, CellResyncCompare.Classify(hostMethane, clientMethane, tol, out _));

        // Case 4: Trace 0.00g SourGas (zero / sub-mg mass but CellPhase.Gas) vs Vacuum.
        var hostSour = BuildChunk(b =>
        {
            b.Add(220, vacuumIdx, CellPhase.Vacuum, 0f, 0f);
            b.Add(221, vacuumIdx, CellPhase.Vacuum, 0f, 0f);
        });
        var clientSour = BuildChunk(b =>
        {
            b.Add(220, sourGasIdx, CellPhase.Gas, 0f, 300f);
            b.Add(221, sourGasIdx, CellPhase.Gas, 1e-6f, 300f);
        });
        Equal(CellResyncReason.Vacuum, CellResyncCompare.Classify(hostSour, clientSour, tol, out _));

        // Case 5: Respects Vacuum=false toggle.
        var vacOff = tol;
        vacOff.Vacuum = false;
        Equal(CellResyncReason.None, CellResyncCompare.Classify(hostFreezer, clientFreezer, vacOff, out _));
        Equal(CellResyncReason.None, CellResyncCompare.Classify(hostSour, clientSour, vacOff, out _));
    }

    static void VacuumEchoQueueSingleAndTwoStage()
    {
        var q = new VacuumEchoQueue();
        var outCells = new List<int>();

        // 1-stage echo on cell 100 at t=10.0 -> due at 10.6
        q.Schedule(100, now: 10.0, echoCount: 1);
        // 2-stage echo on cell 101 (bordered fluid) at t=10.0 -> due at 10.6, then 10.6 + 1.2 = 11.8
        q.Schedule(101, now: 10.0, echoCount: 2);
        Equal(2, q.Count);
        Equal(2L, q.Scheduled);

        // Before 10.6 -> nothing due
        Equal(0, q.DrainDue(10.59, 64, outCells, _ => true));
        Equal(0, outCells.Count);

        // Refreshing cell 100 at t=10.4 pushes its deadline to 11.0 without creating a duplicate entry
        q.Schedule(100, now: 10.4, echoCount: 1);
        Equal(2, q.Count);
        Equal(2L, q.Scheduled);

        // At t=10.6 -> only cell 101 fires (stage 1 of 2); cell 100 is delayed until 11.0
        Equal(1, q.DrainDue(10.6, 64, outCells, _ => true));
        Equal(101, outCells[0]);
        Equal(2, q.Count); // 101 still armed for stage 2; 100 waiting for 11.0

        // At t=11.0 -> cell 100 fires and completes
        outCells.Clear();
        Equal(1, q.DrainDue(11.0, 64, outCells, _ => true));
        Equal(100, outCells[0]);
        Equal(1, q.Count);

        // At t=11.79 -> cell 101 stage 2 not due yet
        outCells.Clear();
        Equal(0, q.DrainDue(11.79, 64, outCells, _ => true));

        // At t=11.8 -> cell 101 stage 2 fires and queue becomes empty
        Equal(1, q.DrainDue(11.8, 64, outCells, _ => true));
        Equal(101, outCells[0]);
        Equal(0, q.Count);
        Equal(3L, q.Emitted);
    }

    static void VacuumEchoQueueCancellationAndPause()
    {
        var q = new VacuumEchoQueue();
        var outCells = new List<int>();

        q.Schedule(10, 0.0, echoCount: 1);
        q.Schedule(20, 0.0, echoCount: 1);
        q.Schedule(30, 0.0, echoCount: 1);
        q.Schedule(40, 0.0, echoCount: 2);

        // Direct cancel
        True(q.Cancel(10));
        False(q.Cancel(10));
        Equal(3, q.Count);

        // Non-vacuum drop during DrainDue does NOT consume maxCells quota
        // Cell 20 is no longer vacuum; cell 30 is paused; cell 40 is vacuum & active
        Equal(1, q.DrainDue(1.0, maxCells: 1, outCells,
            isStillVacuum: c => c != 20,
            isPaused: c => c == 30));
        Equal(1, outCells.Count);
        Equal(40, outCells[0]);
        // Cell 20 was dropped, cell 30 stayed held, cell 40 remains for stage 2
        Equal(2, q.Count);

        // MarkDueWhere wakes cell 30 (and sets Remaining=1) for immediate OnWorldFrozen flush
        Equal(1, q.MarkDueWhere(c => c == 30, now: 1.5));
        outCells.Clear();
        Equal(1, q.DrainDue(1.5, maxCells: 64, outCells, isStillVacuum: _ => true, isPaused: null));
        Equal(30, outCells[0]);

        // CancelWhere clears remaining world cells (e.g. LiveWorldSwap / chunk repair)
        Equal(1, q.CancelWhere(c => c == 40));
        Equal(0, q.Count);
    }

    static void VacuumEchoQueueBoundedEvictionAndCap()
    {
        var q = new VacuumEchoQueue(maxEntries: 16);
        for (int i = 0; i < 40; i++)
            q.Schedule(i, now: 0.0, echoCount: 1);

        Equal(16, q.Count);
        Equal(24L, q.Evicted);

        var batch1 = new List<int>();
        Equal(5, q.DrainDue(1.0, maxCells: 5, batch1, _ => true));
        Equal(5, batch1.Count);
        Equal(11, q.Count);

        var batch2 = new List<int>();
        Equal(11, q.DrainDue(1.0, maxCells: 64, batch2, _ => true));
        Equal(11, batch2.Count);
        Equal(0, q.Count);
    }
}
