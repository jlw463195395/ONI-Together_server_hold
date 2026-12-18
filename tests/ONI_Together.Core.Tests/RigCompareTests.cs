using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Sync;

/// <summary>
/// Slice 4c (test tooling, no sync behaviour): RigCompareRules, the host-against-client comparison of the extreme-engineering
/// rigs (TestHarness "rig compare") and the reviewer's limits per rig kind.
/// </summary>
static class RigCompareTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("rig compare: the thin liquid rule is max(1 g, 2 %) per cell", LiquidMassRule),
        ("rig compare: vacuum and element mismatches by cell, door cells apart, share over the non-wall cells", CellMismatches),
        ("rig compare: cells within 3 K of a phase point compare their temperatures within 0.3 K", NearPhase),
        ("rig compare: region fluid mass (1 kg floor, solids on request) and foreign gas behind a liquid lock", Regions),
        ("rig compare: plate temperatures and the Slice 4b stream detection (absent skips, present and unknown check)", PlatesAndStream),
        ("rig compare: rottables by NetId; an item the host warmed while the client's stayed awaits the stream only while it is absent", Rottables),
        ("rig compare: door counts and latches are checked at the end only, an idle host door fails in both modes", Doors),
        ("rig compare: pipe elements (empty pipes equal) and filled fine pipe cells within 0.1 K (pump rig: class 8)", Pipes),
        ("rig compare: droplets by mass (5 %) and events (max(1, 10 %)) at the end", Drops),
        ("rig compare: mirror-only and both-mode checks per rig kind on identical sides", CheckGates),
    };

    static void Check(bool condition, string what)
    {
        if (!condition) throw new Exception(what);
    }

    /// <summary>A 5 x 4 box: Unobtanium border, 3 x 2 vacuum interior (cells y * 100 + x).</summary>
    static RigSnapshot Box(string rig)
    {
        var s = new RigSnapshot { X1 = 4, Y1 = 3, Meta = rig.Length > 0 ? new RigMeta { Rig = rig, Name = rig } : null };
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 5; x++)
            {
                bool wall = x == 0 || y == 0 || x == 4 || y == 3;
                s.Cells.Add(new RigCellSample
                {
                    Cell = y * 100 + x, X = x, Y = y, El = wall ? "Unobtanium" : "Vacuum",
                    State = wall ? RigCellState.Solid : RigCellState.Vacuum, Mass = wall ? 1000 : 0, Temp = wall ? 300 : 0,
                });
            }
        return s;
    }

    static RigCellSample At(RigSnapshot s, int x, int y) => s.Cells.First(c => c.X == x && c.Y == y);

    static void Set(RigSnapshot s, int x, int y, string el, byte state, double kg, double temp = 300)
    {
        var c = At(s, x, y);
        c.El = el;
        c.State = state;
        c.Mass = kg;
        c.Temp = temp;
    }

    static RigCheck Find(List<RigCheck> checks, string prefix) => checks.First(c => c.Name.StartsWith(prefix, StringComparison.Ordinal));

    static void LiquidMassRule()
    {
        var l = new RigLimits();
        Check(RigCompareRules.LiquidMassOk(0.030, 0.0309, l), "30 g vs 30.9 g: within 1 g");
        Check(!RigCompareRules.LiquidMassOk(0.030, 0.0315, l), "30 g vs 31.5 g: over max(1 g, 0.6 g)");
        Check(RigCompareRules.LiquidMassOk(0.700, 0.713, l), "700 g vs 713 g: within 2 % (14 g)");
        Check(!RigCompareRules.LiquidMassOk(0.700, 0.716, l), "700 g vs 716 g: over 2 %");
        Check(RigCompareRules.LiquidMassOk(0.0, 0.0009, l), "an empty host cell allows 1 g");
    }

    static void CellMismatches()
    {
        var l = new RigLimits();
        var r = RigCompareRules.Compare(Box("vacuumfood"), Box("vacuumfood"), l);
        Check(r.Cells == 20 && r.NonWallCells == 6 && r.ElementMismatches == 0 && r.VacuumMismatches == 0 && r.MissingCells == 0, "identical boxes");

        var client = Box("vacuumfood");
        Set(client, 2, 1, "Oxygen", RigCellState.Gas, 0.1);
        r = RigCompareRules.Compare(Box("vacuumfood"), client, l);
        Check(r.VacuumMismatches == 1 && r.ElementMismatches == 1, "a gas cell where the host has vacuum");
        Check(Math.Abs(r.ElementMismatchShare - 1.0 / 6) < 1e-9, "share over the 6 interior cells");
        Check(!Find(RigCompareRules.Checks(r, l, "end"), "vacuum stays vacuum").Ok, "the vacuum check fails");

        var host = Box("vacuumfood");
        client = Box("vacuumfood");
        At(host, 1, 1).Door = true;
        At(client, 1, 1).Door = true;
        Set(client, 1, 1, "Steel", RigCellState.Solid, 50);
        r = RigCompareRules.Compare(host, client, l);
        Check(r.DoorCellMismatches == 1 && r.ElementMismatches == 0 && r.VacuumMismatches == 0, "a door cell mid-move is counted apart");

        client.Cells.RemoveAll(c => c.X == 3 && c.Y == 2);
        r = RigCompareRules.Compare(host, client, l);
        Check(r.MissingCells == 1 && !Find(RigCompareRules.Checks(r, l, "t0"), "rig replicated").Ok, "a missing cell fails the replication check");
    }

    static void NearPhase()
    {
        var l = new RigLimits();
        var host = Box("boiler");
        var client = Box("boiler");
        foreach (var s in new[] { host, client })
        {
            Set(s, 1, 1, "Water", RigCellState.Liquid, 5, 372.0);
            Set(s, 2, 1, "Steam", RigCellState.Gas, 1, 450);
        }
        At(host, 1, 1).Phase = 0.5;
        At(host, 2, 1).Phase = 77;
        At(client, 1, 1).Temp = 372.2;
        At(client, 2, 1).Temp = 460;
        var r = RigCompareRules.Compare(host, client, l);
        Check(r.NearPhaseCells == 1 && r.NearPhaseBad == 0, "0.2 K at a near-phase cell passes, a far cell is not compared");
        At(client, 1, 1).Temp = 372.5;
        r = RigCompareRules.Compare(host, client, l);
        Check(r.NearPhaseBad == 1 && Math.Abs(r.NearPhaseMaxDeltaK - 0.5) < 1e-9, "0.5 K fails");
        Check(!Find(RigCompareRules.Checks(r, l, "end"), "cells within 3 K").Ok, "the boiler's near-phase check fails");
        Check(Math.Abs(RigCompareRules.PhaseDistance(371.0, true, 372.0, true, 380.0) - 1.0) < 1e-9, "nearest of low and high");
        Check(RigCompareRules.PhaseDistance(300, false, 0, false, 0) < 0, "no phase point");
    }

    static void Regions()
    {
        var l = new RigLimits();
        var host = Box("liquidlock");
        host.Meta!.Regions.Add(new RigRegion { Name = "left", X0 = 1, Y0 = 1, X1 = 1, Y1 = 2, Gas = "Oxygen" });
        host.Meta.Regions.Add(new RigRegion { Name = "right", X0 = 3, Y0 = 1, X1 = 3, Y1 = 2, Gas = "Hydrogen" });
        var client = Box("");
        foreach (var s in new[] { host, client })
        {
            Set(s, 1, 1, "Oxygen", RigCellState.Gas, 1.0);
            Set(s, 1, 2, "Oxygen", RigCellState.Gas, 1.0);
            Set(s, 3, 1, "Hydrogen", RigCellState.Gas, 0.5);
            Set(s, 3, 2, "Hydrogen", RigCellState.Gas, 0.5);
            Set(s, 2, 1, "Water", RigCellState.Liquid, 0.030);
        }
        Set(client, 3, 2, "Oxygen", RigCellState.Gas, 0.5);
        var r = RigCompareRules.Compare(host, client, l);
        var right = RigCompareRules.Region(r, "right")!;
        Check(right.HostForeign == 0 && right.ClientForeign == 1 && right.RelErr == 0, "oxygen leaked into the right side on the client only");
        var checks = RigCompareRules.Checks(r, l, "end");
        Check(Find(checks, "lock holds on the host: no foreign gas in right").Ok && Find(checks, "lock holds on the host: no foreign gas in right").Both, "the host's lock is a both-mode check and holds");
        Check(!Find(checks, "lock holds on the client: no foreign gas in right").Ok, "the client's lock is broken");

        var a = Box("");
        var b = Box("");
        Set(a, 1, 1, "Oxygen", RigCellState.Gas, 0.20);
        Set(b, 1, 1, "Oxygen", RigCellState.Gas, 0.21);
        Set(a, 2, 1, "IgneousRock", RigCellState.Solid, 100);
        Set(b, 2, 1, "IgneousRock", RigCellState.Solid, 100);
        At(a, 3, 1).Occ = true;
        Set(a, 3, 1, "Steel", RigCellState.Solid, 400);
        var region = new RigRegion { X0 = 0, Y0 = 0, X1 = 4, Y1 = 3 };
        Check(Math.Abs(RigCompareRules.RegionMass(a.Cells, region) - 0.20) < 1e-9, "fluids only by default");
        region.Solids = true;
        Check(Math.Abs(RigCompareRules.RegionMass(a.Cells, region) - 100.20) < 1e-9, "solids on request, never the walls or a building's cell");
        Check(Math.Abs(RigCompareRules.RelativeError(0.20, 0.21, l.RegionFloorKg) - 0.01) < 1e-9, "the 1 kg floor");
        var vacuum = new RigRegion { X0 = 1, Y0 = 1, X1 = 3, Y1 = 2, Gas = "Vacuum" };
        Check(RigCompareRules.RegionForeignGas(a.Cells, vacuum) == 1 && RigCompareRules.RegionForeignGas(a.Cells, new RigRegion()) == -1, "every gas is foreign in a vacuum region");
    }

    static RigSnapshot Plated(double plateTemp)
    {
        var s = Box("magmadrip");
        s.Meta!.Plates.Add(101);
        s.Buildings.Add(new RigBuildingSample { Cell = 101, Prefab = "ThermalBlock", El = "Steel", Temp = plateTemp });
        s.Buildings.Add(new RigBuildingSample { Cell = 102, Prefab = "LogicTimerSensor", El = "Steel", Temp = 300 });
        return s;
    }

    static void PlatesAndStream()
    {
        var l = new RigLimits();
        var r = RigCompareRules.Compare(Plated(350), Plated(300), l, Plated(300), Plated(300));
        Check(r.Plates == 1 && r.ThermalStream == "absent", "host plate moved 50 K, the client's not at all");
        var plate = Find(RigCompareRules.Checks(r, l, "end"), "plate / tile temperature");
        Check(plate.Skip && plate.Ok, "an absent stream skips the plate check");

        r = RigCompareRules.Compare(Plated(350), Plated(349.8), l, Plated(300), Plated(300));
        plate = Find(RigCompareRules.Checks(r, l, "end"), "plate / tile temperature");
        Check(r.ThermalStream == "present" && plate.Ok && !plate.Skip, "the client follows: 0.2 K passes");
        r = RigCompareRules.Compare(Plated(350), Plated(349.0), l, Plated(300), Plated(300));
        Check(!Find(RigCompareRules.Checks(r, l, "end"), "plate / tile temperature").Ok, "1 K fails");
        r = RigCompareRules.Compare(Plated(350), Plated(300), l);
        Check(r.ThermalStream == "unknown" && !Find(RigCompareRules.Checks(r, l, "end"), "plate / tile temperature").Ok, "no base dumps: checked");
        var noPlate = Plated(300);
        noPlate.Buildings.RemoveAll(b => b.Prefab == "ThermalBlock");
        r = RigCompareRules.Compare(Plated(300), noPlate, l);
        Check(r.PlatesMissing == 1 && !Find(RigCompareRules.Checks(r, l, "end"), "plate / tile temperature").Ok, "a missing plate fails");
    }

    static RigSnapshot Food(double temp, string refrigeration, string atmosphere)
    {
        var s = Box("vacuumfood");
        s.Items.Add(new RigItemSample { NetId = 11, Prefab = "MushBar", Cell = 101, El = "Creature", Mass = 1, Temp = temp, Refrigeration = refrigeration, Atmosphere = atmosphere });
        return s;
    }

    static void Rottables()
    {
        var l = new RigLimits();
        var r = RigCompareRules.Compare(Food(240, "Frozen", "Sterilizing"), Food(240, "Frozen", "Sterilizing"), l);
        Check(r.Items == 1 && r.RefrigerationMismatches == 0 && r.AtmosphereMismatches == 0, "equal items");
        var host = Food(256, "Refrigerated", "Sterilizing");
        var client = Food(240, "Frozen", "Sterilizing");
        r = RigCompareRules.Compare(host, client, l);
        Check(r.RefrigerationMismatches == 1, "without base dumps a level difference is a mismatch");
        r = RigCompareRules.Compare(host, client, l, Food(240, "Frozen", "Sterilizing"), Food(240, "Frozen", "Sterilizing"));
        var checks = RigCompareRules.Checks(r, l, "end");
        Check(r.ItemsAwaitingStream == 1 && r.RefrigerationMismatches == 0, "the host warmed it, the client's stayed: awaiting the stream");
        Check(Find(checks, "item temperatures follow the host").Skip && Find(checks, "rottable refrigeration").Ok, "reported as a skip, not a failure");
        r = RigCompareRules.Compare(Food(240, "Frozen", "Sterilizing"), Food(240, "Frozen", "Normal"), l);
        Check(r.AtmosphereMismatches == 1 && !Find(RigCompareRules.Checks(r, l, "end"), "rottable atmosphere").Ok, "an atmosphere difference fails");
        var moved = Food(240, "Frozen", "Sterilizing");
        moved.Items[0].Cell = 102;
        r = RigCompareRules.Compare(Food(240, "Frozen", "Sterilizing"), moved, l);
        Check(r.ItemsMissing == 0, "an item in another cell matches by its NetId");
        moved.Items[0].NetId = 0;
        r = RigCompareRules.Compare(Food(240, "Frozen", "Sterilizing"), moved, l);
        Check(r.ItemsMissing == 1, "without a NetId only prefab and cell match: missing");
        // Slice 4b present (item 11 followed the host): item 12, which the host moved 1.1 K across 255.15 K while the
        // client's stayed under the stream's 1 K threshold, is a real refrigeration mismatch, not an excused one
        r = RigCompareRules.Compare(Foods(250, "Frozen", 256, "Refrigerated"), Foods(249.9, "Frozen", 254.9, "Frozen"), l,
            Foods(240, "Frozen", 254.9, "Frozen"), Foods(240, "Frozen", 254.9, "Frozen"));
        Check(r.ItemStream == "present" && r.ItemsAwaitingStream == 0 && r.RefrigerationMismatches == 1, "stream present: nothing excused");
        Check(!Find(RigCompareRules.Checks(r, l, "end"), "rottable refrigeration").Ok, "the mismatch fails the level check");
        Check(!RigCompareRules.Checks(r, l, "end").Any(c => c.Name.StartsWith("item temperatures follow", StringComparison.Ordinal)), "no 'needs Slice 4b' skip");
    }

    static RigSnapshot Foods(double tempA, string levelA, double tempB, string levelB)
    {
        var s = Box("vacuumfood");
        s.Items.Add(new RigItemSample { NetId = 11, Prefab = "MushBar", Cell = 101, El = "Creature", Mass = 1, Temp = tempA, Refrigeration = levelA, Atmosphere = "Sterilizing" });
        s.Items.Add(new RigItemSample { NetId = 12, Prefab = "Meat", Cell = 102, El = "Creature", Mass = 1, Temp = tempB, Refrigeration = levelB, Atmosphere = "Sterilizing" });
        return s;
    }

    static RigSnapshot Doored(long opens, long closes, long latches = 0)
    {
        var s = Box("doorcompress");
        s.Doors.Add(new RigDoorSample { Cell = 105, Prefab = "PressureDoor", Opens = opens, Closes = closes, ControlChanges = latches, OpenRequests = latches / 2, Watched = true });
        s.Meta!.Regions.Add(new RigRegion { Name = "cavity", X0 = 1, Y0 = 1, X1 = 3, Y1 = 2 });
        return s;
    }

    static void Doors()
    {
        var l = new RigLimits();
        var r = RigCompareRules.Compare(Doored(3, 3), Doored(3, 2), l);
        Check(r.DoorCountDiff == 1 && r.HostDoorTransitions == 6 && r.ClientDoorTransitions == 5, "one close missing on the client");
        var mid = Find(RigCompareRules.Checks(r, l, "mid"), "door open/close counts equal");
        Check(mid.Skip, "mid-run: printed, not checked");
        Check(!Find(RigCompareRules.Checks(r, l, "end"), "door open/close counts equal").Ok, "end: checked");
        Check(Find(RigCompareRules.Checks(r, l, "end"), "closed cavity fluid mass").Ok, "an empty cavity on both sides");
        r = RigCompareRules.Compare(Doored(0, 0), Doored(0, 0), l);
        var idle = Find(RigCompareRules.Checks(r, l, "end"), "doors cycle on the host");
        Check(!idle.Ok && idle.Both, "an idle host door fails in both modes");
        Check(!RigCompareRules.Checks(r, l, "t0").Any(c => c.Name.StartsWith("door", StringComparison.Ordinal)), "no door checks at t0");
        // 188 boiler: every latch applied, the door's own state machine opened on more pulses on one side
        r = RigCompareRules.Compare(Doored(38, 38, 140), Doored(57, 57, 140), l);
        var counts = Find(RigCompareRules.Checks(r, l, "end"), "door open/close counts equal");
        var latches = Find(RigCompareRules.Checks(r, l, "end"), "door latches equal");
        Check(r.DoorCountDiff == 38 && r.DoorLatchDiff == 0 && r.HostOpenRequests == 70 && r.ClientOpenRequests == 70, "counts apart, latches equal");
        Check(!counts.Ok && latches.Ok && !latches.Both && !latches.Skip, "the count limit fails, the latch diagnostic passes (mirror-only)");
        r = RigCompareRules.Compare(Doored(3, 3, 6), Doored(3, 3, 5), l);
        Check(r.DoorLatchDiff == 1 && !Find(RigCompareRules.Checks(r, l, "end"), "door latches equal").Ok, "a lost latch fails");
        Check(!RigCompareRules.Checks(r, l, "mid").Any(c => c.Name.StartsWith("door latches", StringComparison.Ordinal)), "latches: end only");
        Check(RigCompareRules.Summary(r).Contains("latchDiff=1"), "the summary line has the latch difference");
    }

    static RigSnapshot Piped(string el, double kg, double temp, bool fine)
    {
        var s = Box("pump");
        s.Pipes.Add(new RigPipeSample { Cell = 107, Liquid = true, El = el, Mass = kg, Temp = temp, Fine = fine });
        s.Pipes.Add(new RigPipeSample { Cell = 108, Liquid = true, El = "Vacuum", Mass = 0 });
        return s;
    }

    static void Pipes()
    {
        var l = new RigLimits();
        var client = Piped("Water", 5, 300.05, true);
        client.Pipes[1].El = "Water";
        var r = RigCompareRules.Compare(Piped("Water", 5, 300, true), client, l);
        Check(r.Pipes == 2 && r.PipeElementMismatches == 0 && r.FinePipes == 1 && r.FinePipeBad == 0, "0.05 K at a fine cell, both empty pipes equal");
        r = RigCompareRules.Compare(Piped("Water", 5, 300, true), Piped("Water", 5, 300.2, true), l);
        Check(r.FinePipeBad == 1 && Find(RigCompareRules.Checks(r, l, "end"), "outlet pipe contents").Ok, "0.2 K is a bad fine cell (the element check still passes)");
        r = RigCompareRules.Compare(Piped("Water", 5, 300, false), Piped("Petroleum", 5, 300, false), l);
        Check(r.PipeElementMismatches == 1 && !Find(RigCompareRules.Checks(r, l, "end"), "outlet pipe contents").Ok, "another element fails");
        var missing = Piped("Water", 5, 300, false);
        missing.Pipes.RemoveAt(0);
        r = RigCompareRules.Compare(Piped("Water", 5, 300, false), missing, l);
        Check(r.PipesMissing == 1 && !Find(RigCompareRules.Checks(r, l, "end"), "outlet pipe contents").Ok, "a missing pipe fails");
        var plain = Box("");
        plain.Pipes.Add(new RigPipeSample { Cell = 107, Liquid = false, El = "Oxygen", Mass = 1, Temp = 290, Fine = true });
        var plainClient = Box("");
        plainClient.Pipes.Add(new RigPipeSample { Cell = 107, Liquid = false, El = "Oxygen", Mass = 1, Temp = 290.3, Fine = true });
        Check(!Find(RigCompareRules.Checks(RigCompareRules.Compare(plain, plainClient, l), l, "end"), "fine pipe cells").Ok, "the generic fine pipe check (conduit freeze step)");
        // class 8 on the pump rig: the pipe thermo sensor's filled fine cells within 0.1 K; empty fine cells skip
        r = RigCompareRules.Compare(Piped("Water", 5, 300, true), Piped("Water", 5, 300.2, true), l);
        var pumpFine = Find(RigCompareRules.Checks(r, l, "end"), "fine pipe cells");
        Check(r.FinePipeFilled == 1 && !pumpFine.Ok && !pumpFine.Skip && !pumpFine.Both, "pump: a filled fine cell 0.2 K off fails (mirror-only)");
        r = RigCompareRules.Compare(Piped("Water", 5, 300, true), Piped("Water", 5, 300.08, true), l);
        Check(Find(RigCompareRules.Checks(r, l, "end"), "fine pipe cells").Ok, "pump: 0.08 K passes");
        r = RigCompareRules.Compare(Piped("Vacuum", 0, 0, true), Piped("Vacuum", 0, 0, true), l);
        Check(r.FinePipes == 1 && r.FinePipeFilled == 0 && Find(RigCompareRules.Checks(r, l, "end"), "fine pipe cells").Skip, "pump: an empty fine cell is a skip");
    }

    static RigSnapshot Dropped(long events, long particles, double kg)
    {
        var s = Box("magmadrip");
        s.Drops = new RigDropSample { Watching = true, Events = events, Particles = particles, MassKg = kg };
        return s;
    }

    static void Drops()
    {
        var l = new RigLimits();
        var r = RigCompareRules.Compare(Dropped(20, 50, 100), Dropped(19, 52, 98), l);
        Check(Find(RigCompareRules.Checks(r, l, "end"), "droplets: the client shows").Ok, "1 event and 2 % apart passes");
        r = RigCompareRules.Compare(Dropped(20, 50, 100), Dropped(20, 50, 90), l);
        Check(!Find(RigCompareRules.Checks(r, l, "end"), "droplets: the client shows").Ok, "10 % of the mass missing fails");
        r = RigCompareRules.Compare(Dropped(20, 50, 100), Dropped(17, 50, 100), l);
        Check(!Find(RigCompareRules.Checks(r, l, "end"), "droplets: the client shows").Ok, "3 events apart fails (tolerance 2)");
        Check(Find(RigCompareRules.Checks(r, l, "mid"), "droplets: the client shows").Skip, "mid-run: printed");
        r = RigCompareRules.Compare(Dropped(0, 0, 0), Dropped(0, 0, 0), l);
        var drips = Find(RigCompareRules.Checks(r, l, "end"), "magma drips on the host");
        Check(!drips.Ok && drips.Both, "no drop on the host fails in both modes");
    }

    static void CheckGates()
    {
        var l = new RigLimits();
        foreach (var rig in new[] { "vacuumfood", "liquidlock", "doorcompress", "magmadrip", "pump", "boiler", "" })
        {
            var checks = RigCompareRules.Checks(RigCompareRules.Compare(Box(rig), Box(rig), l), l, "end");
            var replicated = Find(checks, "rig replicated");
            Check(replicated.Ok && replicated.Both, $"{rig}: replication is a both-mode check");
            Check(checks.All(c => !c.Both || c.Name.StartsWith("rig replicated", StringComparison.Ordinal) || c.Name.Contains("host")), $"{rig}: only host-side physics and replication apply to both modes");
        }
        var summary = RigCompareRules.Summary(RigCompareRules.Compare(Doored(2, 2), Doored(2, 2), l));
        Check(summary.Contains("rig=doorcompress") && summary.Contains("doorDiff=0") && summary.Contains("regions=[cavity:"), "the summary line names the metrics");
    }
}
