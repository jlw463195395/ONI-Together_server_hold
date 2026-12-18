using System;
using Shared.Sync;

/// <summary>Slice 3a: the four hot-cell threshold classes, the state-based Fine test and the hot lane's 25 % budget cap.</summary>
static class HotThresholdTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("hot thresholds: Normal / Hot / Fine / Critical mass limits (10 g-2 %, 1 g-1 %, 1 g-0.5 %, any change)", MassTiers),
        ("hot thresholds: temperature 2 K / 0.5 K / 0.2 K / 0.2 K; a class is never looser than the normal setting", TemperatureTiers),
        ("hot thresholds: Fine state for thin liquids and gases and within 3 K of a phase change", NearPhaseChange),
        ("hot lane: at most 25 % of the cell budget over time, following the governed rate", LaneBudgetCap),
    };

    static CellDeltaThresholds Normal() => new CellDeltaThresholds
    {
        MassKg = 0.01f,
        MassRelative = 0.02f,
        TemperatureK = 2f,
        FineMassKg = CellDeltaThresholds.DefaultFineMassKg,
        FineLiquidBelowKg = CellDeltaThresholds.DefaultFineLiquidBelowKg,
        FineGasBelowKg = CellDeltaThresholds.DefaultFineGasBelowKg,
    };

    static CellDelta Judge(HotClass cls, float oldMass, float mass, float oldTemp, float temp, CellPhase phase = CellPhase.Liquid)
    {
        var t = HotCellThresholds.For(cls, Normal());
        return CellDeltaRules.Classify(3, oldMass, oldTemp, 3, mass, temp, phase, t);
    }

    static void MassTiers()
    {
        // 10 kg of water: normal limit max(10 g, 200 g); Hot max(1 g, 100 g); Fine max(1 g, 50 g); Critical any.
        Check.Equal(CellDelta.None, Judge(HotClass.Normal, 10f, 10.15f, 300f, 300f));
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Normal, 10f, 10.25f, 300f, 300f));
        Check.Equal(CellDelta.None, Judge(HotClass.Hot, 10f, 10.09f, 300f, 300f));
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Hot, 10f, 10.12f, 300f, 300f));
        Check.Equal(CellDelta.None, Judge(HotClass.Fine, 10f, 10.04f, 300f, 300f));
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Fine, 10f, 10.06f, 300f, 300f));
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Critical, 10f, 10.0001f, 300f, 300f));
        Check.Equal(CellDelta.None, Judge(HotClass.Critical, 10f, 10f, 300f, 300f));
        // 50 g of gas: the 1 g floor everywhere but Normal's 10 g (thin gas keeps the Phase 1.6 floor in Normal too)
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Hot, 0.05f, 0.0515f, 300f, 300f, CellPhase.Gas));
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Normal, 0.05f, 0.0515f, 300f, 300f, CellPhase.Gas));
        Check.Equal(CellDelta.None, Judge(HotClass.Fine, 0.05f, 0.0505f, 300f, 300f, CellPhase.Gas));
        // an element change is reliable in every class
        var t = HotCellThresholds.For(HotClass.Hot, Normal());
        Check.Equal(CellDelta.Reliable, CellDeltaRules.Classify(3, 1f, 300f, 4, 1f, 300f, CellPhase.Liquid, t));
        var all = new CellDeltaThresholds[4];
        HotCellThresholds.FillAll(Normal(), all);
        Check.Equal(0.01f, all[0].MassKg);
        Check.Equal(0.001f, all[1].MassKg);
        Check.Equal(0.005f, all[2].MassRelative);
        Check.Equal(0f, all[3].MassRelative);
    }

    static void TemperatureTiers()
    {
        Check.Equal(CellDelta.None, Judge(HotClass.Normal, 10f, 10f, 300f, 301.5f));
        Check.Equal(CellDelta.None, Judge(HotClass.Hot, 10f, 10f, 300f, 300.4f));
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Hot, 10f, 10f, 300f, 300.6f));
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Fine, 10f, 10f, 300f, 300.3f));
        Check.Equal(CellDelta.None, Judge(HotClass.Fine, 10f, 10f, 300f, 300.15f));
        Check.Equal(CellDelta.Unreliable, Judge(HotClass.Critical, 10f, 10f, 300f, 300.3f));
        // a stricter normal setting (synccfg tempk=0.1) stays in force; temperature-only off (0) still lets classes send
        var strict = Normal(); strict.TemperatureK = 0.1f;
        Check.Equal(0.1f, HotCellThresholds.For(HotClass.Hot, strict).TemperatureK);
        var off = Normal(); off.TemperatureK = 0f;
        Check.Equal(0.5f, HotCellThresholds.For(HotClass.Hot, off).TemperatureK);
        Check.Equal(0.2f, HotCellThresholds.For(HotClass.Fine, off).TemperatureK);
        var tight = Normal(); tight.MassKg = 0.0005f; tight.MassRelative = 0.001f;
        Check.Equal(0.0005f, HotCellThresholds.For(HotClass.Hot, tight).MassKg);
        Check.Equal(0.001f, HotCellThresholds.For(HotClass.Fine, tight).MassRelative);
        Check.Equal(off.DiseaseMinCount, HotCellThresholds.For(HotClass.Critical, off).DiseaseMinCount);
    }

    static void NearPhaseChange()
    {
        const float freeze = 273.15f, boil = 373.15f;
        Check.Equal(HotClass.Fine, HotCellThresholds.StateClass(CellPhase.Liquid, 500f, 500f, 275f, freeze, boil));
        Check.Equal(HotClass.Normal, HotCellThresholds.StateClass(CellPhase.Liquid, 500f, 500f, 280f, freeze, boil));
        Check.Equal(HotClass.Fine, HotCellThresholds.StateClass(CellPhase.Liquid, 500f, 500f, 371f, freeze, boil));
        Check.Equal(HotClass.Normal, HotCellThresholds.StateClass(CellPhase.Liquid, 500f, 500f, 369f, freeze, boil));
        Check.Equal(HotClass.Fine, HotCellThresholds.StateClass(CellPhase.Solid, 800f, 800f, 271.5f, float.NegativeInfinity, freeze));
        Check.Equal(HotClass.Normal, HotCellThresholds.StateClass(CellPhase.Solid, 800f, 800f, 300f, float.NegativeInfinity, float.PositiveInfinity));
        // thin fluids: the larger of new and last-sent mass decides
        Check.Equal(HotClass.Fine, HotCellThresholds.StateClass(CellPhase.Liquid, 0.5f, 0.4f, 300f, freeze, boil));
        Check.Equal(HotClass.Normal, HotCellThresholds.StateClass(CellPhase.Liquid, 0.5f, 2f, 300f, freeze, boil));
        Check.Equal(HotClass.Fine, HotCellThresholds.StateClass(CellPhase.Gas, 0.05f, 0.02f, 300f, 90f, float.PositiveInfinity));
        Check.Equal(HotClass.Normal, HotCellThresholds.StateClass(CellPhase.Gas, 1.5f, 1.5f, 300f, 90f, float.PositiveInfinity));
        Check.Equal(HotClass.Normal, HotCellThresholds.StateClass(CellPhase.Vacuum, 0f, 0f, 0f, float.NegativeInfinity, float.PositiveInfinity));
        Check.Equal(HotClass.Normal, HotCellThresholds.StateClass(CellPhase.Gas, 0f, 0f, 300f, 90f, float.PositiveInfinity));
        Check.Equal(HotClass.Critical, HotCellThresholds.Max(HotClass.Fine, HotClass.Critical));
        Check.Equal(HotClass.Fine, HotCellThresholds.Max(HotClass.Fine, HotClass.Hot));
    }

    static void LaneBudgetCap()
    {
        const double cellRate = 48 * 1024;
        var lane = new HotLaneBudget(cellRate, 0.5, 0.0);
        Check.Equal(cellRate * 0.25, lane.RatePerSecond);
        long spent = 0;
        for (int tick = 1; tick <= 200; tick++) // 10 s at 20 Hz, a hot lane that always has 600 B more to send
        {
            double now = tick * 0.05;
            lane.Sync(cellRate, now);
            while (lane.CanSpend) { lane.Spend(600); spent += 600; }
        }
        double cap = cellRate * 0.25 * 10.0 + cellRate * 0.25 * 0.5 + 600; // rate x time + the initial burst + one overdraft
        Check.True(spent <= cap);
        Check.True(spent >= cellRate * 0.25 * 10.0 * 0.95);
        // the governor halves the cell budget: the lane follows
        lane.Sync(cellRate / 2, 10.05);
        Check.Equal(cellRate / 2 * 0.25, lane.RatePerSecond);
        long before = spent;
        for (int tick = 202; tick <= 401; tick++)
        {
            lane.Sync(cellRate / 2, tick * 0.05);
            while (lane.CanSpend) { lane.Spend(600); spent += 600; }
        }
        Check.True(spent - before <= cellRate / 2 * 0.25 * 10.0 + cellRate * 0.25 * 0.5 + 1200);
    }
}
