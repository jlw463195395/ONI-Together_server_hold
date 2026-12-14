using System.Text;
using Shared.Sync;

/// <summary>perf/motion (perf audit 2026-12-14, report A): motion stats and the pure smoothing / clock rules.</summary>
static class PerfMotionTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("motion stats: histogram buckets and percentile edges", StatsBuckets),
        ("motion stats: stops keep the largest and the mean overshoot", StatsStops),
        ("motion stats: a closed window resets the window and keeps the session totals", StatsWindow),
        ("motion stats: clock lead keeps min and max", StatsClockLead),
        ("fall monitor guard: only a client's host-synced entities are blocked", FallMonitorGuard),
        ("smoothing: extrapolation is capped at 1.5 measured intervals and 100 ms", ExtrapolationCap),
        ("smoothing: irregular or stale segments are not extrapolated", ExtrapolationGate),
        ("smoothing: extrapolated travel fades to half the cap (bounded overshoot)", ExtrapolationTravel),
        ("smoothing: discontinuity error decays with an 80 ms time constant", ErrorDecayRule),
        ("smoothing: playback delay slews at 5% and never jumps", DelaySlew),
        ("smoothing: measured interval follows moving-sample gaps", IntervalEma),
        ("smoothing: one stop sample per stop, not for a single still frame", StopSamples),
        ("smoothing: jitter P90 over a 2 s window ignores a short burst", JitterP90),
        ("viewport: full-rate margin is max(6 cells, 20% of the rect) per axis", ViewportMargin),
        ("clock slew: a 2 s host stall at 3x never rewinds and the lead stays near 1 s", ClockSlewStall),
        ("clock slew: a listen host's 1 s sample spacing does not stall the clock", ClockSlewListen),
        ("clock slew: only far errors step, the factor stays within 0.5-1.5", ClockSlewSteps),
    };

    private static void StatsBuckets()
    {
        Check.Equal(0, MotionStats.Bucket(20, MotionStats.GapEdgesMs));
        Check.Equal(1, MotionStats.Bucket(21, MotionStats.GapEdgesMs));
        Check.Equal(5, MotionStats.Bucket(1000, MotionStats.GapEdgesMs));
        var buckets = new long[] { 90, 5, 4, 1, 0, 0 };
        Check.Equal(5, MotionStats.PercentileEdge(buckets, 0, 6, MotionStats.SkewEdgesMs, 0.5));
        Check.Equal(25, MotionStats.PercentileEdge(buckets, 0, 6, MotionStats.SkewEdgesMs, 0.99));
        Check.Equal(0, MotionStats.PercentileEdge(new long[6], 0, 6, MotionStats.SkewEdgesMs, 0.95));
        Check.Equal(-1, MotionStats.PercentileEdge(new long[] { 0, 0, 0, 0, 0, 3 }, 0, 6, MotionStats.SkewEdgesMs, 0.95));
    }

    private static void StatsStops()
    {
        MotionStats.ResetSession();
        MotionStats.RecordStop(0, 0.0);
        MotionStats.RecordStop(0, 0.6);
        MotionStats.RecordStop(0, 0.2);
        Check.Equal(3L, MotionStats.Stops[0]);
        Check.True(System.Math.Abs(MotionStats.OvershootMax[0] - 0.6) < 1e-9);
        Check.True(System.Math.Abs(MotionStats.OvershootSum[0] - 0.8) < 1e-9);
        MotionStats.RecordGap(1, 31, 31.25);
        MotionStats.RecordGap(1, 100, 31.25);
        Check.Equal(1L, MotionStats.GapsOver2x[1]);
        Check.Equal(1L, MotionStats.Gaps[1 * MotionStats.GapBucketCount + 1]);
        Check.Equal(1L, MotionStats.Gaps[1 * MotionStats.GapBucketCount + 3]);
    }

    private static void StatsWindow()
    {
        MotionStats.ResetSession();
        MotionStats.Entities[0] = 3;
        MotionStats.LocalWrites[0] = 2;
        MotionStats.FallMonitorWrites[0] = 5;
        MotionStats.Snaps[1] = 1;
        MotionStats.ClockRewinds = 1;
        var sb = new StringBuilder();
        string line = MotionStats.CloseWindow(sb, 30.0, host: false);
        Check.True(line.Contains("dup n=3"));
        Check.True(line.Contains("lw=2 fm=5"));
        Check.True(line.Contains("total lw=2 fm=5 snap=1 resync=0 rew=1"));
        Check.Equal(0L, MotionStats.LocalWrites[0]);
        Check.Equal(0L, MotionStats.ClockRewinds);
        Check.Equal(3, MotionStats.Entities[0]); // live entity counts survive the window
        MotionStats.LocalWrites[0] = 1;
        line = MotionStats.CloseWindow(sb, 30.0, host: false);
        Check.True(line.Contains("total lw=3 "));
        Check.Equal(line, MotionStats.LastLine);
        string hostLine = MotionStats.CloseWindow(sb, 30.0, host: true);
        Check.True(hostLine.Contains("host stopSamples=0"));
        MotionStats.Entities[0] = 0;
        MotionStats.ResetSession();
    }

    private static void FallMonitorGuard()
    {
        Check.True(ClientMotionGuards.BlockLocalMotion(inActiveSession: true, isHost: false, hostSyncedPosition: true, guardEnabled: true));
        Check.False(ClientMotionGuards.BlockLocalMotion(true, isHost: true, true, true));
        Check.False(ClientMotionGuards.BlockLocalMotion(inActiveSession: false, false, true, true));
        Check.False(ClientMotionGuards.BlockLocalMotion(true, false, hostSyncedPosition: false, true));
        Check.False(ClientMotionGuards.BlockLocalMotion(true, false, true, guardEnabled: false));
        Check.True(ClientMotionGuards.CountLocalMotion(true, false, true, guardEnabled: false));
        Check.False(ClientMotionGuards.CountLocalMotion(true, false, true, guardEnabled: true));
        Check.False(ClientMotionGuards.CountLocalMotion(true, isHost: true, true, false));
    }

    private static bool Near(double a, double b, double eps = 1e-6) => System.Math.Abs(a - b) <= eps;

    private static void ExtrapolationCap()
    {
        Check.True(Near(MotionSmoothing.ExtrapolationCapMs(15.625), 23.4375));   // duplicant, 64 Hz
        Check.True(Near(MotionSmoothing.ExtrapolationCapMs(31.25), 46.875));     // critter, 32 Hz
        Check.True(Near(MotionSmoothing.ExtrapolationCapMs(100), 100));          // 10 Hz: the old limit
        Check.True(Near(MotionSmoothing.ExtrapolationCapMs(333), 100));
        Check.True(Near(MotionSmoothing.ExtrapolationCapMs(0), 0));              // unknown: none
    }

    private static void ExtrapolationGate()
    {
        Check.True(MotionSmoothing.CanExtrapolate(16, 15.6));
        Check.True(MotionSmoothing.CanExtrapolate(31, 15.6));
        Check.False(MotionSmoothing.CanExtrapolate(40, 15.6));   // more than twice the interval
        Check.False(MotionSmoothing.CanExtrapolate(4, 15.6));
        Check.False(MotionSmoothing.CanExtrapolate(300, 0));
        Check.True(MotionSmoothing.CanExtrapolate(100, 0));      // no measurement yet: the old 5-250 ms rule
    }

    private static void ExtrapolationTravel()
    {
        double cap = MotionSmoothing.ExtrapolationCapMs(15.625);
        Check.True(Near(MotionSmoothing.ExtrapolationTravelMs(0, cap), 0));
        Check.True(Near(MotionSmoothing.ExtrapolationTravelMs(-5, cap), 0));
        Check.True(MotionSmoothing.ExtrapolationTravelMs(5, cap) < 5 && MotionSmoothing.ExtrapolationTravelMs(5, cap) > 4);
        Check.True(Near(MotionSmoothing.ExtrapolationTravelMs(cap, cap), cap / 2));
        Check.True(Near(MotionSmoothing.ExtrapolationTravelMs(1000, cap), cap / 2));
        // 3x speed duplicant, ~10 cells/s = 0.01 cells/ms: the worst overshoot of a lost stop sample is ~0.12 cells
        // (was ~1 cell with 100 ms of full-speed extrapolation and the bounce back).
        Check.True(0.01 * MotionSmoothing.ExtrapolationTravelMs(1000, cap) < 0.12);
        double prev = 0;
        for (int e = 1; e <= 30; e++)
        {
            double t = MotionSmoothing.ExtrapolationTravelMs(e, cap);
            Check.True(t >= prev - 1e-12);
            prev = t;
        }
    }

    private static void ErrorDecayRule()
    {
        Check.True(Near(MotionSmoothing.ErrorDecay(0.08), System.Math.Exp(-1)));
        Check.True(Near(MotionSmoothing.ErrorDecay(0), 1));
        double left = 1;
        for (int i = 0; i < 15; i++) left *= MotionSmoothing.ErrorDecay(1.0 / 60);
        Check.True(left < 0.05); // 250 ms at 60 fps: under 5% left
    }

    private static void DelaySlew()
    {
        Check.True(Near(MotionSmoothing.SlewDelay(-1, 61, 16), 61));    // first frame takes the target
        Check.True(Near(MotionSmoothing.SlewDelay(61, 116, 16), 61.8)); // +55 ms target: +0.8 ms per 16 ms frame
        Check.True(Near(MotionSmoothing.SlewDelay(61, 61.5, 16), 61.5));
        Check.True(Near(MotionSmoothing.SlewDelay(116, 61, 16), 115.2));
        Check.True(Near(MotionSmoothing.SlewDelay(61, 116, 500), 66));  // a long frame counts as 100 ms
        double d = 61;
        int frames = 0;
        while (d < 116 && frames < 1000) { d = MotionSmoothing.SlewDelay(d, 116, 1000.0 / 60); frames++; }
        Check.True(frames > 60 && frames < 70); // ~1.1 s to absorb a 55 ms step
    }

    private static void IntervalEma()
    {
        double ema = MotionSmoothing.UpdateIntervalEma(0, 15.6);
        Check.True(Near(ema, 15.6));
        for (int i = 0; i < 100; i++) ema = MotionSmoothing.UpdateIntervalEma(ema, 100);
        Check.True(ema > 99 && ema <= 100);
        Check.True(Near(MotionSmoothing.UpdateIntervalEma(ema, 5000), ema)); // a pause is not an interval
        Check.True(Near(MotionSmoothing.UpdateIntervalEma(ema, 0), ema));
    }

    private static void StopSamples()
    {
        var d = new StopSampleDetector();
        Check.False(d.Update(false)); // never moved
        Check.False(d.Update(false));
        Check.False(d.Update(true));
        Check.False(d.Update(false)); // one frame without a sim sub-tick
        Check.False(d.Update(true));
        Check.False(d.Update(false));
        Check.True(d.Update(false));  // two still frames: the stop
        Check.False(d.Update(false)); // once per stop
        Check.False(d.Update(false));
        Check.False(d.Update(true));
        Check.False(d.Update(false));
        Check.True(d.Update(false));
    }

    private static void JitterP90()
    {
        var w = new JitterWindow();
        long t = 0;
        for (int i = 0; i < 60; i++) { w.Add(2, t); t += 16; }
        Check.True(w.P90 <= 2.0001);
        for (int i = 0; i < 4; i++) w.Add(90, t); // a burst after a hitch: under 10% of the window
        for (int i = 0; i < 4; i++) { w.Add(2, t); t += 16; }
        Check.True(w.P90 <= 2.0001);
        for (int i = 0; i < 20; i++) { w.Add(40, t); t += 16; } // sustained jitter does count
        Check.True(w.P90 >= 39.9);
        t += 5000;                                              // all of it older than the window
        w.Add(3, t);
        Check.True(Near(w.Percentile(t, 0.9), 3, 1e-4));
        w.Clear();
        Check.True(Near(w.P90, 0));
    }

    private static void ViewportMargin()
    {
        Check.Equal(6, ViewportRules.MarginCells(20));
        Check.Equal(16, ViewportRules.MarginCells(80));
        Check.Equal(6, ViewportRules.MarginCells(-3));
        // 80x45 view at (100, 50): x margin 16, y margin 9
        Check.True(ViewportRules.Contains(84, 50, 100, 50, 180, 95));
        Check.False(ViewportRules.Contains(83, 50, 100, 50, 180, 95));
        Check.True(ViewportRules.Contains(195, 103, 100, 50, 180, 95));
        Check.False(ViewportRules.Contains(196, 50, 100, 50, 180, 95));
        Check.False(ViewportRules.Contains(120, 104, 100, 50, 180, 95));
        Check.True(ViewportRules.Contains(120, 41, 100, 50, 180, 95));
        Check.False(ViewportRules.Contains(120, 40, 100, 50, 180, 95));
    }

    /// <summary>Host at <paramref name="speed"/>x sampling every <paramref name="sampleGameSeconds"/>; returns (max lead, max |lead| after settle, stalls after warm-up).</summary>
    private static (double MaxLead, double SettledLead, int Steps, int LateStalls) SimulateClock(double speed, double sampleGameSeconds, double stallFrom, double stallTo, double seconds)
    {
        var slew = new Shared.Time.ClientClockSlew();
        double real = 0, host = 50000, client = 50000, nextSample = host;
        double maxLead = 0, settled = 0;
        int steps = 0, lateStalls = 0;
        bool stallEnded = false;
        double dt = 1.0 / 60;
        for (int frame = 0; frame < (int)(seconds * 60); frame++)
        {
            real += dt;
            bool stalled = real >= stallFrom && real < stallTo;
            if (!stalled)
            {
                // ONI clamps a frame to 0.2 game seconds: the frame that ends the stall advances only that much.
                host += (!stallEnded && real >= stallTo && stallTo > stallFrom) ? 0.2 : speed * dt;
                if (real >= stallTo) stallEnded = true;
                if (host >= nextSample)
                {
                    nextSample = host + sampleGameSeconds;
                    if (slew.OnSample(host, real, client) != Shared.Time.ClockStepKind.None) steps++;
                }
            }
            float d = slew.Adjust((float)(speed * dt), real, client, speed, out bool clockStalled);
            Check.True(d >= 0f && d <= speed * dt * Shared.Time.ClientClockSlew.MaxFactor + 1e-4);
            client += d;
            double lead = client - host;
            if (lead > maxLead) maxLead = lead;
            if (real > stallTo + 4.0 && System.Math.Abs(lead) > settled) settled = System.Math.Abs(lead);
            if (clockStalled && real > 3.0 && (real < stallFrom || real > stallTo + 1.0)) lateStalls++;
        }
        return (maxLead, settled, steps, lateStalls);
    }

    private static void ClockSlewStall()
    {
        // Dedicated 3x: a sample every 0.2 game seconds; a 2.05 s QuickCheckpoint stall (the c366 log's 6 s leads).
        var r = SimulateClock(3.0, 0.2, 20.0, 22.05, 40.0);
        Check.Equal(0, r.Steps);              // no rewind (the old rule rewound at a 2 s lead)
        Check.True(r.MaxLead <= 1.2);         // was ~6 s
        Check.True(r.SettledLead < 0.1);      // back on the host within 4 s
        Check.Equal(0, r.LateStalls);
    }

    private static void ClockSlewListen()
    {
        var r = SimulateClock(1.0, 1.0, 1e9, 1e9, 30.0);
        Check.Equal(0, r.Steps);
        Check.Equal(0, r.LateStalls);         // 2 x the measured 1 s spacing: never stands still between samples
        Check.True(r.MaxLead < 0.1);
    }

    private static void ClockSlewSteps()
    {
        var slew = new Shared.Time.ClientClockSlew();
        Check.Equal(Shared.Time.ClockStepKind.None, slew.OnSample(1000, 0, 1003));        // 3 s ahead: slewed
        Check.Equal(Shared.Time.ClockStepKind.None, slew.OnSample(1001, 0.1, 997));       // 4 s behind: slewed
        Check.Equal(Shared.Time.ClockStepKind.SnapForward, slew.OnSample(1002, 0.2, 990));
        Check.Equal(Shared.Time.ClockStepKind.Rewind, slew.OnSample(1003, 0.3, 1040));
        Check.True(Near(Shared.Time.ClientClockSlew.Factor(10), 1.5));
        Check.True(Near(Shared.Time.ClientClockSlew.Factor(-10), 0.5));
        Check.True(Near(Shared.Time.ClientClockSlew.Factor(0.5), 1.25));
        // The same host time again (second stream) does not move the anchor.
        var a = new Shared.Time.ClientClockSlew();
        a.OnSample(500, 10.0, 500);
        a.OnSample(500, 10.05, 500);
        Check.True(Near(a.EstimateHost(10.1, 3.0), 500.3, 1e-9));
    }

    private static void StatsClockLead()
    {
        MotionStats.ResetSession();
        MotionStats.RecordClockLead(0.5);
        MotionStats.RecordClockLead(-0.2);
        MotionStats.RecordClockLead(0.1);
        Check.True(System.Math.Abs(MotionStats.ClockLeadMax - 0.5) < 1e-9);
        Check.True(System.Math.Abs(MotionStats.ClockLeadMin + 0.2) < 1e-9);
        Check.Equal(3L, MotionStats.ClockSamples);
        MotionStats.ResetSession();
    }
}
