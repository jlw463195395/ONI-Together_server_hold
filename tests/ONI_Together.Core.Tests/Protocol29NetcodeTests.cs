using System;
using System.Collections.Generic;
using Shared.Networking;
using Shared.Sync;
using Shared.Time;

internal static class Protocol29NetcodeTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("P29: MonotonicClock is monotonic and keeps 64-bit precision across 14-day uptime", MonotonicClockPrecisionAndOverride),
        ("P29: AdaptiveInterpolationBuffer scales across LAN, Tailscale, jittery WAN, and clamps bounds", AdaptiveInterpolationBufferProfiles),
        ("P29: AdaptiveBandwidthGovernor enforces 5 Mbps cap across players and runs AIMD backoff/recovery", AdaptiveBandwidthGovernorCapAndAimd),
        ("P29: EndpointListParser parses single, multi, IPv4, IPv6, hostnames, dedups and rejects malformed inputs", EndpointListParserValidation),
        ("P29: OxySync 1024-slot wheel schedules and wraps cleanly at 64 Hz and 120 Hz", OxySyncWheel1024At64And120Hz),
        ("P29: EntitySyncRatePolicy assigns tiered 64/32/10/3/0 Hz intervals across visibility tiers", EntitySyncRatePolicyTiers),
        ("P29: Ghost-host SessionPlayerCounter excludes HostUserID from remote counts and dedicated visibility", GhostHostRemotePlayerExclusion),
    };

    private static void MonotonicClockPrecisionAndOverride()
    {
        // Natural hardware monotonic clock should be positive and non-decreasing.
        double t0 = MonotonicClock.Seconds;
        long ms0 = MonotonicClock.Milliseconds;
        double t1 = MonotonicClock.Seconds;
        long ms1 = MonotonicClock.Milliseconds;
        AssertTrue(t0 > 0.0);
        AssertTrue(t1 >= t0);
        AssertTrue(ms1 >= ms0);

        // Deterministic override hook: verify 14-day uptime + 1/64 s step has zero float32 quantization drift.
        const double fourteenDaysSec = 14.0 * 86400.0; // 1,209,600 s (float32 ULP here is 0.125 s = 125 ms!)
        const double tick64 = 1.0 / 64.0;              // 0.015625 s
        double fakeNow = fourteenDaysSec;
        try
        {
            MonotonicClock.ClockOverride = () => fakeNow;
            double start = MonotonicClock.Seconds;
            AssertNear(fourteenDaysSec, start, 1e-12);
            AssertEqual(1_209_600_000L, MonotonicClock.Milliseconds);

            fakeNow += tick64;
            double afterOneTick = MonotonicClock.Seconds;
            AssertNear(tick64, afterOneTick - start, 1e-12);

            // Contrast with float32 which completely swallows a 15.625 ms step at 14-day uptime:
            float fStart = (float)fourteenDaysSec;
            float fNext = (float)(fourteenDaysSec + tick64);
            AssertEqual(0f, fNext - fStart);
            AssertTrue(afterOneTick - start > 0.0156);
        }
        finally
        {
            MonotonicClock.ClockOverride = null;
        }

        // After clearing override, live clock resumes cleanly.
        AssertTrue(MonotonicClock.Seconds >= t1);
    }

    private static void AdaptiveInterpolationBufferProfiles()
    {
        const float dupe64 = 1f / 64f; // 15.625 ms
        const float critter32 = 1f / 32f; // 31.25 ms

        // LAN: 5 ms RTT, 2 ms jitter -> ~50 ms (inside 45-55 ms target)
        long lanMs = AdaptiveInterpolationBuffer.ComputeBufferMs(dupe64, jitterMs: 2f, rttMs: 5, adaptiveEnabled: true);
        AssertTrue(lanMs >= 45L && lanMs <= 55L);
        AssertEqual(50L, lanMs);

        // Tailscale: 30 ms RTT, 8 ms jitter -> 45 + 16 + 7 = 68 ms (inside 65-95 ms target)
        long tailscaleMs = AdaptiveInterpolationBuffer.ComputeBufferMs(dupe64, jitterMs: 8f, rttMs: 30, adaptiveEnabled: true);
        AssertTrue(tailscaleMs >= 65L && tailscaleMs <= 95L);
        AssertEqual(68L, tailscaleMs);

        // Jittery WAN: 120 ms RTT, 50 ms jitter -> 45 + 100 + 30 = 175 ms
        long wanMs = AdaptiveInterpolationBuffer.ComputeBufferMs(dupe64, jitterMs: 50f, rttMs: 120, adaptiveEnabled: true);
        AssertEqual(175L, wanMs);

        // Extreme WAN spike clamps cleanly at 180 ms
        long extremeMs = AdaptiveInterpolationBuffer.ComputeBufferMs(dupe64, jitterMs: 90f, rttMs: 240, adaptiveEnabled: true);
        AssertEqual(AdaptiveInterpolationBuffer.MaxBufferMs, extremeMs);

        // Zero RTT/jitter clamps at 45 ms floor
        long floorMs = AdaptiveInterpolationBuffer.ComputeBufferMs(0.005f, jitterMs: 0f, rttMs: 0, adaptiveEnabled: true);
        AssertEqual(AdaptiveInterpolationBuffer.MinBufferMs, floorMs);

        // Critter 32 Hz baseMs = (long)(0.03125 * 1800) = 56 ms; + 2*2 + 0.25*5 = 61 ms
        long critterLan = AdaptiveInterpolationBuffer.ComputeBufferMs(critter32, jitterMs: 2f, rttMs: 5, adaptiveEnabled: true);
        AssertEqual(61L, critterLan);

        // Defensive handling of negative / NaN / Infinity inputs
        AssertEqual(AdaptiveInterpolationBuffer.MinBufferMs,
            AdaptiveInterpolationBuffer.ComputeBufferMs(float.NaN, float.PositiveInfinity, -50, adaptiveEnabled: true));

        // Legacy mode (adaptiveEnabled = false) keeps >= 150 ms floor
        long legacyMs = AdaptiveInterpolationBuffer.ComputeBufferMs(dupe64, jitterMs: 10f, rttMs: 5, adaptiveEnabled: false);
        AssertEqual(160L, legacyMs);
    }

    private static void AdaptiveBandwidthGovernorCapAndAimd()
    {
        const int baseBudget = 192 * 1024;
        const int uploadCap = 500 * 1024; // ~4 Mbps safely inside 5 Mbps uplink
        const int minBudget = AdaptiveBandwidthGovernor.MinPerPeerBytesPerSecond; // 24 KiB/s

        // Multi-player fair share cap check
        var g1 = new AdaptiveBandwidthGovernor();
        int b1 = g1.ComputeBudget(baseBudget, activeRemotePlayers: 1, uploadCap, peerRttMs: 5, reliableQueueDepth: 0, nowSeconds: 1.0);
        AssertEqual(baseBudget, b1);

        var g2 = new AdaptiveBandwidthGovernor();
        int b2 = g2.ComputeBudget(baseBudget, activeRemotePlayers: 2, uploadCap, peerRttMs: 10, reliableQueueDepth: 0, nowSeconds: 1.0);
        AssertEqual(baseBudget, b2);
        AssertTrue(b2 * 2 <= uploadCap);

        var g3 = new AdaptiveBandwidthGovernor();
        int b3 = g3.ComputeBudget(baseBudget, activeRemotePlayers: 3, uploadCap, peerRttMs: 15, reliableQueueDepth: 0, nowSeconds: 1.0);
        AssertTrue(b3 <= uploadCap / 3);
        AssertTrue(b3 * 3 <= uploadCap);
        AssertTrue(b3 >= minBudget);

        // Extreme player count still respects 24 KiB/s floor
        var g30 = new AdaptiveBandwidthGovernor();
        int b30 = g30.ComputeBudget(baseBudget, activeRemotePlayers: 30, uploadCap, peerRttMs: 20, reliableQueueDepth: 0, nowSeconds: 1.0);
        AssertEqual(minBudget, b30);

        // Congestion backoff (reliable queue spike + RTT spike) & smooth AIMD recovery
        var gov = new AdaptiveBandwidthGovernor();
        double t = 10.0;
        int steady = gov.ComputeBudget(baseBudget, activeRemotePlayers: 3, uploadCap, peerRttMs: 25, reliableQueueDepth: 0, nowSeconds: t);
        int prev = steady;

        for (int step = 0; step < 6; step++)
        {
            t += 0.5;
            int backed = gov.ComputeBudget(baseBudget, activeRemotePlayers: 3, uploadCap, peerRttMs: 280, reliableQueueDepth: 48, nowSeconds: t);
            AssertTrue(backed <= prev);
            AssertTrue(backed >= minBudget);
            prev = backed;
        }
        AssertTrue(prev < steady / 2);

        // Clear congestion -> smooth additive recovery back to steady cap
        int lowest = prev;
        for (int step = 0; step < 30; step++)
        {
            t += 0.5;
            int recovered = gov.ComputeBudget(baseBudget, activeRemotePlayers: 3, uploadCap, peerRttMs: 25, reliableQueueDepth: 0, nowSeconds: t);
            AssertTrue(recovered >= prev);
            AssertTrue(recovered <= steady);
            prev = recovered;
        }
        AssertTrue(prev > lowest);
        AssertEqual(steady, prev);

        // Reset restores scale to 1.0
        gov.Reset();
        AssertNear(1.0, gov.CurrentScale, 1e-9);

        // Bufferbloat detection (low baseline RTT 10 ms -> +95 ms bloat triggers backoff even with queue=0)
        // and backward clock step safety (never throws or produces out-of-range budget).
        var bloatGov = new AdaptiveBandwidthGovernor();
        int cleanBudget = bloatGov.ComputeBudget(baseBudget, activeRemotePlayers: 2, uploadCap, peerRttMs: 10, reliableQueueDepth: 0, nowSeconds: 100.0);
        int bloatedBudget = bloatGov.ComputeBudget(baseBudget, activeRemotePlayers: 2, uploadCap, peerRttMs: 105, reliableQueueDepth: 0, nowSeconds: 101.0);
        AssertTrue(bloatedBudget < cleanBudget);
        int rollbackBudget = bloatGov.ComputeBudget(baseBudget, activeRemotePlayers: 2, uploadCap, peerRttMs: 10, reliableQueueDepth: 0, nowSeconds: 50.0);
        AssertTrue(rollbackBudget >= minBudget && rollbackBudget <= baseBudget);
    }

    private static void EndpointListParserValidation()
    {
        // Single IPv4 with explicit port
        var single = EndpointListParser.Parse("192.168.0.188:7777");
        AssertEqual(1, single.Count);
        AssertEqual("192.168.0.188", single[0].Host);
        AssertEqual(7777, single[0].Port);

        // Single bare IPv4 uses default port
        var bare = EndpointListParser.Parse("100.64.0.5", defaultPort: 8888);
        AssertEqual(1, bare.Count);
        AssertEqual("100.64.0.5", bare[0].Host);
        AssertEqual(8888, bare[0].Port);

        // Multi-endpoint semicolon-separated (LAN + Tailscale + Public DNS)
        var multiSemi = EndpointListParser.Parse("192.168.0.188:7777;100.64.0.5:7777;home.example.com:17777");
        AssertEqual(3, multiSemi.Count);
        AssertEqual("192.168.0.188", multiSemi[0].Host);
        AssertEqual(7777, multiSemi[0].Port);
        AssertEqual("100.64.0.5", multiSemi[1].Host);
        AssertEqual(7777, multiSemi[1].Port);
        AssertEqual("home.example.com", multiSemi[2].Host);
        AssertEqual(17777, multiSemi[2].Port);

        // Comma-separated with whitespace, default port, and case-insensitive deduplication
        var multiComma = EndpointListParser.Parse(" 192.168.0.188 , HOME.example.com:7777 , home.example.com , 100.64.0.5:9000 ");
        AssertEqual(3, multiComma.Count);
        AssertEqual("192.168.0.188", multiComma[0].Host);
        AssertEqual(7777, multiComma[0].Port);
        AssertEqual("HOME.example.com", multiComma[1].Host);
        AssertEqual(7777, multiComma[1].Port);
        AssertEqual("100.64.0.5", multiComma[2].Host);
        AssertEqual(9000, multiComma[2].Port);

        // IPv6 literals
        var v6 = EndpointListParser.Parse("[::1]:7777;[2001:db8::1]");
        AssertEqual(2, v6.Count);
        AssertEqual("::1", v6[0].Host);
        AssertEqual(7777, v6[0].Port);
        AssertEqual("2001:db8::1", v6[1].Host);
        AssertEqual(7777, v6[1].Port);

        // Malformed entries must be rejected cleanly
        string[] malformed =
        {
            "", "   ", ":7777", "192.168.0.1:0", "192.168.0.1:65536", "192.168.0.1:-1",
            "192.168.0.1:abc", "192.168.0.1:", "999.999.999.999:7777", "1.2.3:7777",
            "http://home.example.com:7777", "bad host:7777", "user@host:7777",
            "[::1", "::1]", "-bad.example.com", "bad-.example.com", "a..b.com", "host/path:7777"
        };
        foreach (string bad in malformed)
        {
            AssertFalse(EndpointListParser.TryParseSingle(bad, 7777, out _));
            AssertEqual(0, EndpointListParser.Parse(bad).Count);
        }

        // Invalid defaultPort falls back cleanly to 7777
        var fallbackPort = EndpointListParser.Parse("192.168.0.50", defaultPort: -1);
        AssertEqual(1, fallbackPort.Count);
        AssertEqual(EndpointListParser.DefaultPort, fallbackPort[0].Port);

        // Mixed valid + malformed preserves only valid entries
        var mixed = EndpointListParser.Parse("bad:99999;192.168.0.10:7777;999.1.1.1;play.oni-server.net");
        AssertEqual(2, mixed.Count);
        AssertEqual("192.168.0.10", mixed[0].Host);
        AssertEqual("play.oni-server.net", mixed[1].Host);
    }

    private static void OxySyncWheel1024At64And120Hz()
    {
        AssertEqual(1024, OxySyncWheelMath.WheelSize);
        AssertEqual(1023, OxySyncWheelMath.WheelMask);

        const float tick64 = 1f / 64f;
        const float tick120 = 1f / 120f;

        // At 64 Hz, multi-second intervals (up to 15s = 960 ticks) fit without premature clamping!
        AssertEqual(32, OxySyncWheelMath.ComputeTicksAhead(0.5f, tick64));
        AssertEqual(128, OxySyncWheelMath.ComputeTicksAhead(2.0f, tick64));
        AssertEqual(320, OxySyncWheelMath.ComputeTicksAhead(5.0f, tick64));
        AssertEqual(640, OxySyncWheelMath.ComputeTicksAhead(10.0f, tick64));
        AssertEqual(960, OxySyncWheelMath.ComputeTicksAhead(15.0f, tick64));
        AssertEqual(1023, OxySyncWheelMath.ComputeTicksAhead(30.0f, tick64)); // clamped to WheelMask

        // At 120 Hz, 5s (600 ticks) and 8s (960 ticks) fit without wrapping or clamping at 255!
        AssertEqual(240, OxySyncWheelMath.ComputeTicksAhead(2.0f, tick120));
        AssertEqual(600, OxySyncWheelMath.ComputeTicksAhead(5.0f, tick120));
        AssertEqual(960, OxySyncWheelMath.ComputeTicksAhead(8.0f, tick120));
        AssertEqual(1023, OxySyncWheelMath.ComputeTicksAhead(15.0f, tick120));

        // Very short / zero intervals always advance at least 1 slot (never stall in current slot)
        AssertEqual(1, OxySyncWheelMath.ComputeTicksAhead(0f, tick64));
        AssertEqual(1, OxySyncWheelMath.ComputeTicksAhead(0.001f, tick64));

        // Wrap-around across slot 1023 -> 0
        AssertEqual(40, OxySyncWheelMath.ComputeTargetSlot(1000, 64, staggerInitial: false, staggerIndex: 0));
        AssertEqual(0, OxySyncWheelMath.ComputeTargetSlot(1023, 1, staggerInitial: false, staggerIndex: 0));
        AssertEqual(999, OxySyncWheelMath.ComputeTargetSlot(1000, 1023, staggerInitial: false, staggerIndex: 0));

        // Initial stagger never lands on currentSlot and spreads cleanly within [1..ticksAhead]
        var seenSlots = new HashSet<int>();
        for (int s = 0; s < 32; s++)
        {
            int slot = OxySyncWheelMath.ComputeTargetSlot(1010, 32, staggerInitial: true, staggerIndex: s);
            AssertTrue(slot >= 0 && slot < 1024);
            AssertTrue(slot != 1010);
            seenSlots.Add(slot);
        }
        AssertEqual(32, seenSlots.Count);
    }

    private static void EntitySyncRatePolicyTiers()
    {
        // Active viewport in 64-tick/dedicated mode: Duplicants 64 Hz, Critters & Pickupables 32 Hz
        AssertNear(1.0 / 64.0, EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Duplicant, EntityVisibilityTier.ActiveViewport, 0.033f, highTick64Enabled: true), 1e-6);
        AssertNear(1.0 / 32.0, EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Critter, EntityVisibilityTier.ActiveViewport, 0.05f, highTick64Enabled: true), 1e-6);
        AssertNear(1.0 / 32.0, EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Pickupable, EntityVisibilityTier.ActiveViewport, 0.05f, highTick64Enabled: true), 1e-6);

        // Same-world off-viewport: Duplicants & Critters 10 Hz (0.1 s)
        AssertNear(0.1, EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Duplicant, EntityVisibilityTier.SameWorldOffViewport, 0.033f, highTick64Enabled: true), 1e-6);
        AssertNear(0.1, EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Critter, EntityVisibilityTier.SameWorldOffViewport, 0.05f, highTick64Enabled: true), 1e-6);

        // Other active worlds: 3 Hz (1/3 s)
        AssertNear(1.0 / 3.0, EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Duplicant, EntityVisibilityTier.OtherActiveWorld, 0.033f, highTick64Enabled: true), 1e-6);
        AssertNear(1.0 / 3.0, EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Critter, EntityVisibilityTier.OtherActiveWorld, 0.05f, highTick64Enabled: true), 1e-6);

        // Frozen worlds: 0 Hz periodic (PositiveInfinity)
        AssertTrue(double.IsPositiveInfinity(EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Duplicant, EntityVisibilityTier.FrozenWorld, 0.033f, highTick64Enabled: true)));
        AssertTrue(double.IsPositiveInfinity(EntitySyncRatePolicy.ComputeTransformInterval(EntitySyncCategory.Critter, EntityVisibilityTier.FrozenWorld, 0.05f, highTick64Enabled: true)));
    }

    private static void GhostHostRemotePlayerExclusion()
    {
        // Dedicated server idle with only internal routing entry CLIENT_ID = 1
        var hostOnly = new ulong[] { 1UL };
        AssertEqual(0, SessionPlayerCounter.CountRemotePlayers(hostOnly, hostUserId: 1UL));
        AssertFalse(SessionPlayerCounter.HasRemotePlayers(hostOnly, hostUserId: 1UL));
        AssertEqual(0, SessionPlayerCounter.VisiblePlayerCount(connectedCount: 1, remotePlayerCount: 0, isHost: true, isDedicatedServer: true));
        AssertEqual(1, SessionPlayerCounter.VisiblePlayerCount(connectedCount: 1, remotePlayerCount: 0, isHost: true, isDedicatedServer: false));

        // Dedicated server with 2 remote clients + ghost host entry 1
        var withTwoRemotes = new ulong[] { 1UL, 2UL, 3UL };
        AssertEqual(2, SessionPlayerCounter.CountRemotePlayers(withTwoRemotes, hostUserId: 1UL));
        AssertTrue(SessionPlayerCounter.HasRemotePlayers(withTwoRemotes, hostUserId: 1UL));
        AssertEqual(2, SessionPlayerCounter.VisiblePlayerCount(connectedCount: 3, remotePlayerCount: 2, isHost: true, isDedicatedServer: true));
        AssertEqual(3, SessionPlayerCounter.VisiblePlayerCount(connectedCount: 3, remotePlayerCount: 2, isHost: true, isDedicatedServer: false));

        // Steam host id exclusion
        var steamPlayers = new ulong[] { 76561198000000001UL, 76561198000000002UL };
        AssertEqual(1, SessionPlayerCounter.CountRemotePlayers(steamPlayers, hostUserId: 76561198000000001UL));
        AssertTrue(SessionPlayerCounter.HasRemotePlayers(steamPlayers, hostUserId: 76561198000000001UL));

        // Empty / null safety
        AssertEqual(0, SessionPlayerCounter.CountRemotePlayers(Array.Empty<ulong>(), hostUserId: 1UL));
        AssertEqual(0, SessionPlayerCounter.CountRemotePlayers(null, hostUserId: 1UL));
        AssertFalse(SessionPlayerCounter.HasRemotePlayers(null, hostUserId: 1UL));
    }

    private static void AssertEqual<T>(T expected, T actual) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    private static void AssertNear(double expected, double actual, double tolerance)
    {
        if (Math.Abs(expected - actual) > tolerance)
            throw new InvalidOperationException($"expected {expected} +/- {tolerance}, got {actual}");
    }

    private static void AssertTrue(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }

    private static void AssertFalse(bool value)
    {
        if (value) throw new InvalidOperationException("expected false");
    }
}
