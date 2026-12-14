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
