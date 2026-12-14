using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Shared.ServerMode;

internal static class DedicatedDiagnosticsTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("Diagnostics: DedicatedHealthFormatter renders all required fields, sanitizes names, clamps invalid numbers, and stays locale-invariant", HealthFormatterFullAndEdgeCases),
        ("Diagnostics: NetRateDeltaTracker handles 60s window, counter reset, rollback, NaN non-corruption, and throughput math", NetRateDeltaTrackerAndThroughputMath),
        ("Diagnostics: DiagnosticLogRateLimiter enforces cooldown, suppression counts, bounded eviction, null keys, rollback, and concurrency", RateLimiterCooldownSuppressionEvictionAndConcurrency),
        ("Diagnostics: DedicatedLogRingBuffer extracts all upgraded diagnostic subsystem tags cleanly", DedicatedLogRingBufferParsesAllNewDiagnosticTags),
        ("Diagnostics: DedicatedHealthFormatter.SanitizeInline collapses control chars, preserves exact-cap trailing whitespace, and protects UTF-16 surrogates", SanitizeInlineEdgeCases),
        ("Diagnostics: HealthWindowFrameTracker captures full 60s stalls, exact avg/max past capacity, consume-reset, and concurrency", HealthWindowFrameTrackerEdgeCases),
        ("Diagnostics: JoinReplayBuffer overflow preserves InvalidReason.Overflow across CheckExpiry", JoinReplayBufferOverflowReasonPreservedAcrossCheckExpiry),
    };

    private static void HealthFormatterFullAndEdgeCases()
    {
        var snap = new DedicatedHealthSnapshot
        {
            State = "running",
            Cycle = 42,
            Fps = 59.84,
            TargetFps = 64,
            FrameAvgMs = 16.24,
            FrameP95Ms = 19.81,
            FrameMaxMs = 34.56,
            Sim200msMs = 4.32,
            MemMB = 1840,
            GcHeapMB = 312,
            Players = new List<DedicatedHealthPlayerSample>
            {
                new DedicatedHealthPlayerSample(2, "Alice", 18, 0),
                new DedicatedHealthPlayerSample(3, "Bob(1,2)\r\n[x]", -1, -1),
                new DedicatedHealthPlayerSample(4, "   ", 0, 5),
            },
            ActiveWorlds = 2,
            PausedWorlds = 4,
            NetTxKBps = 45.24,
            NetRxKBps = 12.81,
            StorageBackoffs = 1,
            StorageMismatches = 3,
            EntityDiffs = 5,
            OxyDirty = 14,
            WiltingPlants = 2,
        };

        // Run under German decimal-comma locale to prove InvariantCulture is always enforced.
        var prevCulture = Thread.CurrentThread.CurrentCulture;
        string formatted;
        try
        {
            Thread.CurrentThread.CurrentCulture = CultureInfo.GetCultureInfo("de-DE");
            formatted = DedicatedHealthFormatter.Format(snap);
        }
        finally
        {
            Thread.CurrentThread.CurrentCulture = prevCulture;
        }

        AssertFalse(formatted.Contains('\n'));
        AssertFalse(formatted.Contains('\r'));
        AssertTrue(formatted.StartsWith("[DedicatedHealth] ", StringComparison.Ordinal));
        AssertEqual("DedicatedHealth", DedicatedLogRingBuffer.ParseTag(formatted));
        AssertTrue(formatted.Contains("state=running"));
        AssertTrue(formatted.Contains("cycle=42"));
        AssertTrue(formatted.Contains("fps=59.8/64"));
        AssertTrue(formatted.Contains("frameMs=16.2/19.8/34.6"));
        AssertTrue(formatted.Contains("sim200msMs=4.3"));
        AssertTrue(formatted.Contains("memMB=1840 gcHeapMB=312"));
        AssertTrue(formatted.Contains("players=3[Alice(18ms,w0),Bob_1_2_ _x_(?ms,w?),p4(0ms,w5)]"));
        AssertTrue(formatted.Contains("worlds=active:2/paused:4"));
        AssertTrue(formatted.Contains("net(tx/rx)=45.2/12.8KB/s"));
        AssertTrue(formatted.Contains("sync(storageBackoffs=1/mismatches=3,entityDiffs=5,oxyDirty=14,wiltingPlants=2)"));

        // Healthy [DedicatedHealth] output must not trip Web Panel's WARN/ERROR word-boundary heuristics.
        AssertFalse(Regex.IsMatch(formatted, @"\b(warn|warning|timeout|mismatch|backoff|retrying|desync|dropped|stale)\b", RegexOptions.IgnoreCase));
        AssertFalse(Regex.IsMatch(formatted, @"\b(exception|nullreferenceexception|crash|fatal|unhandled|stacktrace|failed to load|corrupt)\b", RegexOptions.IgnoreCase));

        // Null snapshot and NaN/Infinity/negative values clamp safely without throwing.
        string nullLine = DedicatedHealthFormatter.Format(null);
        AssertTrue(nullLine.StartsWith("[DedicatedHealth] ", StringComparison.Ordinal));
        AssertTrue(nullLine.Contains("players=0[]"));

        var bad = new DedicatedHealthSnapshot
        {
            State = "  \t\n ",
            Cycle = -5,
            Fps = double.NaN,
            TargetFps = -1,
            FrameAvgMs = double.PositiveInfinity,
            FrameP95Ms = double.NegativeInfinity,
            FrameMaxMs = -9.0,
            Sim200msMs = double.NaN,
            MemMB = -100,
            GcHeapMB = -50,
            ActiveWorlds = -2,
            PausedWorlds = -3,
            NetTxKBps = double.NaN,
            NetRxKBps = -4.0,
            StorageBackoffs = -1,
            StorageMismatches = -2,
            EntityDiffs = -3,
            OxyDirty = -4,
            WiltingPlants = -5,
        };
        string clamped = DedicatedHealthFormatter.Format(bad);
        AssertTrue(clamped.Contains("state=unknown"));
        AssertTrue(clamped.Contains("cycle=0 fps=0.0/0 frameMs=0.0/0.0/0.0 sim200msMs=0.0 memMB=0 gcHeapMB=0"));
        AssertTrue(clamped.Contains("worlds=active:0/paused:0 net(tx/rx)=0.0/0.0KB/s"));
        AssertTrue(clamped.Contains("sync(storageBackoffs=0/mismatches=0,entityDiffs=0,oxyDirty=0,wiltingPlants=0)"));

        // Player list caps at MaxPlayersListed and appends +Nmore.
        var crowded = new DedicatedHealthSnapshot();
        for (int i = 0; i < DedicatedHealthFormatter.MaxPlayersListed + 5; i++)
            crowded.Players.Add(new DedicatedHealthPlayerSample((ulong)(i + 2), $"P{i}", 10, 0));
        string crowdedLine = DedicatedHealthFormatter.Format(crowded);
        AssertTrue(crowdedLine.Contains($"players={DedicatedHealthFormatter.MaxPlayersListed + 5}["));
        AssertTrue(crowdedLine.Contains(",+5more]"));
    }

    private static void NetRateDeltaTrackerAndThroughputMath()
    {
        var tracker = new NetRateDeltaTracker();

        // First sample initializes and returns fallback bandwidth in KB/s.
        tracker.Sample(100.0, 10240, 20480, fallbackTxBytesPerSec: 4096.0, fallbackRxBytesPerSec: 2048.0, out double tx0, out double rx0);
        AssertApprox(4.0, tx0);
        AssertApprox(2.0, rx0);

        // 60-second window: +614,400 bytes TX (= 10 KB/s), +153,600 bytes RX (= 2.5 KB/s).
        tracker.Sample(160.0, 10240 + 614400, 20480 + 153600, 99999.0, 99999.0, out double tx1, out double rx1);
        AssertApprox(10.0, tx1);
        AssertApprox(2.5, rx1);

        // Counter reset (cur < prev) falls back safely instead of going negative.
        tracker.Sample(220.0, 1000, 500, 3072.0, 1024.0, out double txReset, out double rxReset);
        AssertApprox(3.0, txReset);
        AssertApprox(1.0, rxReset);

        // Clock rollback (now < prev) falls back safely and re-primes.
        tracker.Sample(210.0, 5000, 2500, 512.0, 256.0, out double txBack, out double rxBack);
        AssertApprox(0.5, txBack);
        AssertApprox(0.25, rxBack);

        // Sub-0.5s sample falls back safely without dividing by tiny dt.
        tracker.Sample(210.2, 9000, 4500, 1024.0, 512.0, out double txTiny, out double rxTiny);
        AssertApprox(1.0, txTiny);
        AssertApprox(0.5, rxTiny);

        // NaN/Infinity timestamp must return fallback WITHOUT corrupting _prevTimeSec or baseline counters.
        tracker.Prime(100.0, 1000, 2000);
        tracker.Sample(double.NaN, 999999, 999999, 2048.0, 1024.0, out double txNan, out double rxNan);
        AssertApprox(2.0, txNan);
        AssertApprox(1.0, rxNan);
        tracker.Sample(double.PositiveInfinity, 999999, 999999, 512.0, 256.0, out double txInf, out double rxInf);
        AssertApprox(0.5, txInf);
        AssertApprox(0.25, rxInf);
        // Next valid sample at t=160 (dt=60s) must still delta against the intact t=100 baseline!
        tracker.Sample(160.0, 1000 + 61440, 2000 + 30720, 0.0, 0.0, out double txAfterNan, out double rxAfterNan);
        AssertApprox(1.0, txAfterNan);
        AssertApprox(0.5, rxAfterNan);

        // Throughput helper boundaries.
        AssertApprox(100.0, DedicatedHealthFormatter.ComputeKBps(102400.0, 1.0));
        AssertApprox(8.0, DedicatedHealthFormatter.ComputeMbps(1_000_000.0, 1.0));
        AssertApprox(0.0, DedicatedHealthFormatter.ComputeKBps(0.0, 1.0));
        AssertApprox(0.0, DedicatedHealthFormatter.ComputeKBps(-100.0, 1.0));
        AssertApprox(0.0, DedicatedHealthFormatter.ComputeKBps(100.0, 0.0));
        AssertApprox(0.0, DedicatedHealthFormatter.ComputeKBps(double.NaN, 1.0));
        AssertApprox(0.0, DedicatedHealthFormatter.ComputeMbps(1000.0, double.PositiveInfinity));
    }

    private static void RateLimiterCooldownSuppressionEvictionAndConcurrency()
    {
        AssertThrows<ArgumentOutOfRangeException>(() => new DiagnosticLogRateLimiter<string>(0));
        AssertThrows<ArgumentOutOfRangeException>(() => new DiagnosticLogRateLimiter<string>(-5));

        var limiter = new DiagnosticLogRateLimiter<(ulong Peer, int Kind)>(maxKeys: 3);

        // First emit immediate with 0 suppressed.
        AssertTrue(limiter.ShouldEmit((2UL, 1), 10.0, 5.0, out int sup));
        AssertEqual(0, sup);

        // Within cooldown: suppressed.
        AssertFalse(limiter.ShouldEmit((2UL, 1), 10.0, 5.0, out sup));
        AssertEqual(0, sup);
        AssertFalse(limiter.ShouldEmit((2UL, 1), 12.5, 5.0, out sup));
        AssertFalse(limiter.ShouldEmit((2UL, 1), 14.999, 5.0, out sup));

        // Different key emits immediately without interference.
        AssertTrue(limiter.ShouldEmit((2UL, 2), 11.0, 5.0, out sup));
        AssertEqual(0, sup);

        // Exact cooldown boundary re-emits and reports suppressed=3, then resets counter.
        AssertTrue(limiter.ShouldEmit((2UL, 1), 15.0, 5.0, out sup));
        AssertEqual(3, sup);
        AssertTrue(limiter.ShouldEmit((2UL, 1), 20.0, 5.0, out sup));
        AssertEqual(0, sup);

        // Clock rollback emits cleanly instead of jamming silent.
        AssertTrue(limiter.ShouldEmit((2UL, 1), 18.0, 5.0, out sup));
        AssertEqual(0, sup);

        // Non-positive or NaN cooldown always emits.
        AssertTrue(limiter.ShouldEmit((2UL, 1), 18.1, 0.0, out sup));
        AssertTrue(limiter.ShouldEmit((2UL, 1), 18.1, -1.0, out sup));
        AssertTrue(limiter.ShouldEmit((2UL, 1), 18.1, double.NaN, out sup));

        // Bounded eviction: maxKeys=3.
        limiter.Clear();
        AssertEqual(0, limiter.TrackedKeyCount);
        AssertTrue(limiter.ShouldEmit((1UL, 0), 100.0, 10.0, out _));
        AssertTrue(limiter.ShouldEmit((2UL, 0), 101.0, 10.0, out _));
        AssertTrue(limiter.ShouldEmit((3UL, 0), 102.0, 10.0, out _));
        AssertEqual(3, limiter.TrackedKeyCount);
        // Inserting 4th while all 3 active evicts oldest (key 1 @ t=100.0).
        AssertTrue(limiter.ShouldEmit((4UL, 0), 103.0, 10.0, out _));
        AssertEqual(3, limiter.TrackedKeyCount);
        // Key 2 is still active -> suppressed at t=104.0; key 1 was evicted -> emits fresh.
        AssertFalse(limiter.ShouldEmit((2UL, 0), 104.0, 10.0, out _));
        AssertTrue(limiter.ShouldEmit((1UL, 0), 104.0, 10.0, out _));
        AssertEqual(3, limiter.TrackedKeyCount);

        // Suffix formatting
        AssertEqual(string.Empty, DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(0));
        AssertEqual(string.Empty, DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(-2));
        AssertEqual(" (suppressed=7)", DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(7));

        // Null reference-type key must never throw ArgumentNullException on a diagnostic log path.
        var strLimiter = new DiagnosticLogRateLimiter<string>(maxKeys: 4);
        AssertTrue(strLimiter.ShouldEmit(null!, 10.0, 5.0, out int nullSup));
        AssertEqual(0, nullSup);
        AssertEqual(0, strLimiter.TrackedKeyCount);

        // Concurrent stress test
        var conc = new DiagnosticLogRateLimiter<int>(maxKeys: 64);
        Parallel.For(0, 10000, i =>
        {
            conc.ShouldEmit(i % 500, 1000.0 + (i * 0.001), 0.5, out _);
        });
        AssertTrue(conc.TrackedKeyCount <= 64);
    }

    private static void DedicatedLogRingBufferParsesAllNewDiagnosticTags()
    {
        var samples = new (string ExpectedTag, string Level, string Line)[]
        {
            ("DedicatedHealth", "info", "[DedicatedHealth] state=running cycle=10 fps=60.0/64"),
            ("Handshake", "info", "[Handshake] Accepted conn=2 name='Alice' key=guid:1234... ip=127.0.0.1:50000 rttMs=12 proto=30"),
            ("LiteNetLibServer", "warn", "[LiteNetLibServer] Peer disconnected: actor='Alice'(p2) ip=127.0.0.1:50000 reason=Timeout rttMs=80"),
            ("TcpFileTransfer", "info", "[TcpFileTransfer] Sent 'Colony.sav' conn=2 ip=127.0.0.1:50001 bytes=102400/102400 duration=0.50s throughput=200.0KB/s"),
            ("TcpFallback", "warn", "[TcpFallback] Client 'Alice'(p2) ip=127.0.0.1:50000 rttMs=18 requested UDP fallback"),
            ("SaveFileRequest", "info", "[SaveFileRequest] Snapshot 'Colony.sav' (100.0 KiB) captured in 0.42s mode=hot-join targets=1 delivered=1"),
            ("HotJoin", "info", "[HotJoin] Promoted conn=2 ('Alice') ip=127.0.0.1:50000 rttMs=12 to Live: duration=4.20s barrierMs=3.1 replayed=12/12 (8.4 KiB) failed=0"),
            ("Commands", "info", "[Commands] Rejected actor='Alice'(p2) cmd=Dig#4@00000001 status=Rejected reason=rejected: obstacle rejectedCells=1/1"),
            ("DedicatedCmd", "warn", "[DedicatedCmd] Rejected actor='Bob'(p3) cmd='/stop' reason=unauthorized(authority=Player)"),
            ("StorageReconciler", "info", "[StorageReconciler] Resync served: target='Alice'(p2) chunks=[12,13] storages=4 items=9 totalStatesSent=2"),
            ("EntityReconciler", "info", "[EntityReconciler] Resync served: target='Alice'(p2) chunks=[12] buildings=5 items=2 totalStatesSent=1"),
            ("WorldTimeline", "info", "[WorldTimeline] Dedicated targetFps changed: 12 -> 64 (wakeSleep=True, autoGlobalPaused=False, manualOpPause=False)"),
        };

        var ring = new DedicatedLogRingBuffer(capacity: 32);
        foreach (var s in samples)
        {
            var entry = ring.Append(s.Level, s.Line, defaultTag: "ONI_Together");
            AssertEqual(s.ExpectedTag, entry.Tag);
            AssertEqual(s.Level, entry.Level);
        }
        AssertEqual(samples.Length, ring.Count);
    }

    private static void SanitizeInlineEdgeCases()
    {
        AssertEqual("fallback", DedicatedHealthFormatter.SanitizeInline(null, 20, "fallback"));
        AssertEqual("fallback", DedicatedHealthFormatter.SanitizeInline("  \r\n\t ", 20, "fallback"));
        AssertEqual("fallback", DedicatedHealthFormatter.SanitizeInline("\u0001\u0002", 20, "fallback"));
        AssertEqual("hello world", DedicatedHealthFormatter.SanitizeInline("  hello\r\n\t  world  ", 40));

        // Exact-cap string followed by trailing whitespace/newlines must NOT be falsely truncated!
        AssertEqual("1234567890", DedicatedHealthFormatter.SanitizeInline("1234567890\r\n  ", maxLength: 10));
        AssertEqual("abcd", DedicatedHealthFormatter.SanitizeInline("abcd\n", maxLength: 4));

        // Real overflow still clips cleanly to <= maxLength.
        string clipped = DedicatedHealthFormatter.SanitizeInline("abcdefghijklmnopqrstuvwxyz", maxLength: 10);
        AssertTrue(clipped.Length <= 10);
        AssertTrue(clipped.EndsWith("...", StringComparison.Ordinal));
        AssertEqual("abcdefg...", clipped);

        // Clipping across a UTF-16 surrogate pair (e.g. emoji) must NEVER leave a lone high surrogate!
        string emojiClipped = DedicatedHealthFormatter.SanitizeInline("abcdef\U0001F525ghi", maxLength: 10);
        AssertTrue(emojiClipped.Length <= 10);
        AssertEqual("abcdef...", emojiClipped);
        for (int i = 0; i < emojiClipped.Length; i++)
            AssertFalse(char.IsSurrogate(emojiClipped[i]));
    }

    private static void HealthWindowFrameTrackerEdgeCases()
    {
        AssertThrows<ArgumentOutOfRangeException>(() => new HealthWindowFrameTracker(0));
        AssertThrows<ArgumentOutOfRangeException>(() => new HealthWindowFrameTracker(-1));

        // Empty consume returns zeroed snapshot.
        var tracker = new HealthWindowFrameTracker(capacity: 20);
        var empty = tracker.ConsumeSnapshot();
        AssertEqual(0, empty.SampleCount);
        AssertApprox(0.0, empty.AvgMs);
        AssertApprox(0.0, empty.P95Ms);
        AssertApprox(0.0, empty.MaxMs);

        // Invalid values are ignored; multi-second hitches (2500ms..60000ms) ARE captured.
        tracker.RecordFrameMs(double.NaN);
        tracker.RecordFrameMs(double.PositiveInfinity);
        tracker.RecordFrameMs(0.0);
        tracker.RecordFrameMs(-5.0);
        tracker.RecordFrameMs(60001.0);
        AssertEqual(0, tracker.ConsumeSnapshot().SampleCount);

        // Record 50 frames (> capacity 20) with a 2500ms stall on frame #1 (evicted from ring by frame #50).
        // Exact window avg and max MUST still retain the 2500ms stall, while p95 reflects recent frames!
        tracker.RecordFrameMs(2500.0);
        for (int i = 0; i < 49; i++)
            tracker.RecordFrameMs(10.0);

        var snap = tracker.ConsumeSnapshot();
        AssertEqual(50, snap.SampleCount);
        AssertApprox((2500.0 + 49 * 10.0) / 50.0, snap.AvgMs);
        AssertApprox(10.0, snap.P95Ms);
        AssertApprox(2500.0, snap.MaxMs);

        // Consume resets the window cleanly so the next 60s window starts fresh.
        var afterConsume = tracker.ConsumeSnapshot();
        AssertEqual(0, afterConsume.SampleCount);

        // Concurrent recording stress test.
        var conc = new HealthWindowFrameTracker(capacity: 128);
        Parallel.For(0, 2000, i => conc.RecordFrameMs(1.0 + (i % 10)));
        var concSnap = conc.ConsumeSnapshot();
        AssertEqual(2000, concSnap.SampleCount);
        AssertApprox(10.0, concSnap.MaxMs);
    }

    private static void JoinReplayBufferOverflowReasonPreservedAcrossCheckExpiry()
    {
        var buf = new JoinReplayBuffer(maxBytes: 16, maxAgeSeconds: 60.0, createdAtSeconds: 100.0);
        AssertFalse(buf.TryEnqueue(new byte[32], packetId: 1, isPriority: false, nowSeconds: 101.0));
        AssertTrue(buf.IsInvalidated);
        AssertEqual(JoinReplayInvalidReason.Overflow, buf.InvalidReason);
        // CheckExpiry returns true for already-invalidated buffers, but InvalidReason stays Overflow (NOT Expired).
        AssertTrue(buf.CheckExpiry(102.0));
        AssertEqual(JoinReplayInvalidReason.Overflow, buf.InvalidReason);
    }

    private static void AssertTrue(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }

    private static void AssertFalse(bool value)
    {
        if (value) throw new InvalidOperationException("expected false");
    }

    private static void AssertEqual<T>(T expected, T actual) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected '{expected}', got '{actual}'");
    }

    private static void AssertApprox(double expected, double actual, double eps = 0.001)
    {
        if (Math.Abs(expected - actual) > eps)
            throw new InvalidOperationException($"expected ~{expected}, got {actual}");
    }

    private static void AssertThrows<TException>(System.Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"expected {typeof(TException).Name}");
    }
}
