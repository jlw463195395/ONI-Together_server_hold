using System;
using Shared.Sync;

static class Wave1SyncTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("Wave1: RemoteProgressInterpolator extrapolates smoothly between two host samples", ExtrapolatesBetweenSamples),
        ("Wave1: RemoteProgressInterpolator freezes and never expires under global or single-world pause", FreezesUnderGlobalAndSingleWorldPause),
        ("Wave1: RemoteProgressInterpolator stops extrapolating on reset drop and clamps lag spikes", HandlesResetAndLagSpikes),
        ("Wave1: RemoteProgressInterpolator falls back to WorkTimeRemaining on first sample without moving backwards", FirstSampleFallbackNeverRewinds),
    };

    private static void ExtrapolatesBetweenSamples()
    {
        var s1 = RemoteProgressInterpolator.RecordSample(false, default, now: 10.0f, percentComplete: 0.20f, true, 8f, 10f);
        var s2 = RemoteProgressInterpolator.RecordSample(true, s1, now: 10.2f, percentComplete: 0.30f, true, 7f, 10f);
        // Speed = (0.30 - 0.20) / 0.2 = 0.5 / s; at t=10.3 (+0.1s) expect 0.35.
        float pct = RemoteProgressInterpolator.EvaluatePercent(in s2, now: 10.3f, isGlobalPaused: false, isWorldPaused: false);
        AssertNear(0.35f, pct, 0.001f);
        if (RemoteProgressInterpolator.IsExpired(in s2, now: 11.0f, false, false))
            throw new Exception("Sample should not be expired within TTL");
        if (!RemoteProgressInterpolator.IsExpired(in s2, now: 12.0f, false, false))
            throw new Exception("Sample should expire past TTL when unpaused");
    }

    private static void FreezesUnderGlobalAndSingleWorldPause()
    {
        var s1 = RemoteProgressInterpolator.RecordSample(false, default, now: 10.0f, percentComplete: 0.40f, true, 6f, 10f);
        var s2 = RemoteProgressInterpolator.RecordSample(true, s1, now: 10.2f, percentComplete: 0.50f, true, 5f, 10f);

        // Global pause freezes progress and prevents expiry even well past TTL.
        AssertNear(0.50f, RemoteProgressInterpolator.EvaluatePercent(in s2, now: 20.0f, isGlobalPaused: true, isWorldPaused: false), 0.0001f);
        if (RemoteProgressInterpolator.IsExpired(in s2, now: 20.0f, isGlobalPaused: true, isWorldPaused: false))
            throw new Exception("Globally paused progress must not expire");

        // Per-world pause (other planets keep advancing Time.time) must freeze progress and prevent expiry.
        AssertNear(0.50f, RemoteProgressInterpolator.EvaluatePercent(in s2, now: 20.0f, isGlobalPaused: false, isWorldPaused: true), 0.0001f);
        if (RemoteProgressInterpolator.IsExpired(in s2, now: 20.0f, isGlobalPaused: false, isWorldPaused: true))
            throw new Exception("Single-world paused progress must not expire while other worlds tick");
    }

    private static void HandlesResetAndLagSpikes()
    {
        var s1 = RemoteProgressInterpolator.RecordSample(false, default, now: 10.0f, percentComplete: 0.80f, true, 2f, 10f);
        // New work order starts at 0.10 -> deltaPercent = -0.70 (< -0.05) -> must not extrapolate backwards/forwards from old job.
        var reset = RemoteProgressInterpolator.RecordSample(true, s1, now: 10.2f, percentComplete: 0.10f, true, 9f, 10f);
        AssertNear(0.10f, RemoteProgressInterpolator.EvaluatePercent(in reset, now: 10.5f, false, false), 0.0001f);

        // Huge speed spike gets clamped to MaxExtrapolationSpeed (5/s) and window clamped to 0.75s, result <= 1.
        var spike1 = RemoteProgressInterpolator.RecordSample(false, default, now: 20.0f, percentComplete: 0.10f, true, 9f, 10f);
        var spike2 = RemoteProgressInterpolator.RecordSample(true, spike1, now: 20.02f, percentComplete: 0.50f, true, 5f, 10f);
        float pct = RemoteProgressInterpolator.EvaluatePercent(in spike2, now: 25.0f, false, false);
        AssertNear(1.0f, pct, 0.0001f);

        // NaN guard
        var nan = RemoteProgressInterpolator.RecordSample(false, default, now: 30.0f, percentComplete: float.NaN, true, 0f, 0f);
        AssertNear(0.0f, RemoteProgressInterpolator.EvaluatePercent(in nan, now: 30.1f, false, false), 0.0001f);
    }

    private static void FirstSampleFallbackNeverRewinds()
    {
        // First sample with WorkTimeTotal=10, WorkTimeRemaining=6 (implied 0.4), PercentComplete=0.45
        var s = RemoteProgressInterpolator.RecordSample(false, default, now: 1.0f, percentComplete: 0.45f, true, 6f, 10f);
        // At +0.2s, remaining=5.8 -> 1 - 5.8/10 = 0.42 < 0.45 -> must not rewind below 0.45.
        AssertNear(0.45f, RemoteProgressInterpolator.EvaluatePercent(in s, now: 1.2f, false, false), 0.0001f);
        // At +0.75s (max window), remaining=5.25 -> 1 - 5.25/10 = 0.475 > 0.45 -> advances smoothly.
        AssertNear(0.475f, RemoteProgressInterpolator.EvaluatePercent(in s, now: 1.75f, false, false), 0.001f);
        // At +5.0s, window is clamped to 0.75s -> still 0.475.
        AssertNear(0.475f, RemoteProgressInterpolator.EvaluatePercent(in s, now: 6.0f, false, false), 0.001f);
    }

    private static void AssertNear(float expected, float actual, float eps)
    {
        if (Math.Abs(expected - actual) > eps)
            throw new Exception($"expected {expected:F4}, got {actual:F4}");
    }
}
