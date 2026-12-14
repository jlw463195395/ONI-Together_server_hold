using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Shared.ServerMode;
using Shared.SharedUniverse;

internal static class DedicatedWebBridgeTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("WebBridge: 24-world Classic layout registration, DLC lookup, and YAML integrity", Classic24LayoutIntegrity),
        ("WebBridge: DedicatedLogRingBuffer tag parsing, rollover, sinceSeq tail/incremental, and thread safety", LogRingBufferAndTagParsing),
        ("WebBridge: FrameTimeStats avg/p95/max calculation, rollover, invalid filtering, and Sim200ms smoothing", FrameTimeStatsAccuracyAndRollover),
        ("WebBridge: Bridge auth token, port parsing, query parsing, rich-text strip, packet categories, and Klei Base36", BridgeHelpersAndAuth),
        ("WebBridge: Coordinate parser, GameMode/Story/Mixing normalization aliases", CoordinateAndSettingAliases),
        ("WebBridge: Real loopback HttpListener auth, routing, and concurrent TaskCompletionSource queue", LoopbackHttpListenerQueueAndAuth),
        ("WebBridge: DedicatedCommandParser supports /pause world, /unpause world, /broadcast, /op <key>, and /deop", ExtendedDedicatedCommands),
        ("WebBridge: Extended NewUniverseRequest defaults, overrides, and status snapshot clone", ExtendedNewUniverseRequestAndSnapshot),
    };

    private static void Classic24LayoutIntegrity()
    {
        string id = SharedUniverseLayout.Medium24ClassicClusterId;
        AssertEqual("clusters/OniTogetherSharedUniverse24Classic", id);
        AssertTrue(SharedUniverseLayout.IsSharedUniverseCluster(id));
        AssertTrue(SharedUniverseLayout.IsSharedUniverseCluster(id.ToUpperInvariant()));
        AssertEqual(8, SharedUniverseLayout.HomeCountOf(id));
        AssertEqual(8, SharedUniverseLayout.HomeCountFor(UniverseScale.Medium24));
        AssertEqual(16, SharedUniverseLayout.SharedWorldCountFor(UniverseScale.Medium24));
        AssertEqual(24, SharedUniverseLayout.WorldPlacementCountFor(UniverseScale.Medium24));
        AssertEqual(id, SharedUniverseLayout.ClusterIdFor(UniverseScale.Medium24, UniverseStartStyle.Classic));
        AssertTrue(SharedUniverseLayout.TryParsePreset(id, out var scale, out var style));
        AssertEqual(UniverseScale.Medium24, scale);
        AssertEqual(UniverseStartStyle.Classic, style);

        var homes = SharedUniverseLayout.HomeWorldsFor(UniverseScale.Medium24, UniverseStartStyle.Classic);
        AssertEqual(8, homes.Count);
        foreach (string h in homes)
        {
            AssertTrue(SharedUniverseLayout.IsHomeWorld(h));
            AssertTrue(SharedUniverseLayout.IsClassicHomeWorld(h));
            AssertTrue(SharedUniverseLayout.FindHomeProfile(h).Biome != HomeBiome.Unknown);
        }

        // RequiredDlcIdsFor(string) works for Medium24, Large, Standard, and H2..H6 without throwing.
        AssertEqual(4, SharedUniverseLayout.RequiredDlcIdsFor(id).Count);
        AssertEqual(4, SharedUniverseLayout.RequiredDlcIdsFor(SharedUniverseLayout.ClusterIdFor(UniverseScale.Large, UniverseStartStyle.Classic)).Count);
        AssertEqual(1, SharedUniverseLayout.RequiredDlcIdsFor(SharedUniverseLayout.ClusterIdFor(2)).Count);

        // Verify YAML file exists with coordinatePrefix ONITSU24C-C, numRings 15, 8 homes + 16 shared = 24 unique worlds, 0 unused.
        string yamlPath = FindRepoFile(Path.Combine("ONI_Together", "ModAssets", "worldgen", "clusters", "OniTogetherSharedUniverse24Classic.yaml"));
        string text = File.ReadAllText(yamlPath);
        AssertTrue(Regex.IsMatch(text, @"^coordinatePrefix:\s*ONITSU24C-C\s*$", RegexOptions.Multiline));
        AssertTrue(Regex.IsMatch(text, @"^numRings:\s*15\s*$", RegexOptions.Multiline));

        var matches = Regex.Matches(text, @"^- world:\s*(\S+)", RegexOptions.Multiline);
        var placedWorlds = matches.Cast<Match>().Select(m => m.Groups[1].Value).ToList();
        AssertEqual(24, placedWorlds.Count);
        AssertEqual(24, placedWorlds.Distinct(StringComparer.Ordinal).Count());
        AssertEqual(8, placedWorlds.Count(SharedUniverseLayout.IsHomeWorld));
        foreach (string w in placedWorlds)
            AssertFalse(SharedUniverseLayout.UnusedVanillaWorlds.Contains(w));
    }

    private static void LogRingBufferAndTagParsing()
    {
        // Tag parsing edge cases
        AssertEqual("DedicatedBootstrap", DedicatedLogRingBuffer.ParseTag("[DedicatedBootstrap] Starting server"));
        AssertEqual("WorldTimeline", DedicatedLogRingBuffer.ParseTag("[ONI_Together] [WorldTimeline] Froze world 1"));
        AssertEqual("Sync", DedicatedLogRingBuffer.ParseTag("-[ERROR] [ONI_Together] [Sync] Mismatch detected"));
        AssertEqual("ONI_Together", DedicatedLogRingBuffer.ParseTag("[ONI_Together] Plain mod message"));
        AssertEqual("General", DedicatedLogRingBuffer.ParseTag("No tag message"));
        AssertEqual("Unity", DedicatedLogRingBuffer.ParseTag("No tag message", "Unity"));
        AssertEqual("General", DedicatedLogRingBuffer.ParseTag("[] empty brackets"));
        AssertEqual("General", DedicatedLogRingBuffer.ParseTag("[unterminated tag"));
        AssertEqual("General", DedicatedLogRingBuffer.ParseTag("[" + new string('A', 60) + "] too long"));

        // Rollover & sinceSeq behavior
        var ring = new DedicatedLogRingBuffer(capacity: 5);
        for (int i = 1; i <= 8; i++)
            ring.Append(i % 2 == 0 ? "WARNING" : "info", $"[Tag{i}] line {i}\r\n");

        AssertEqual(5, ring.Count);
        AssertEqual(8L, ring.LatestSeq);

        // sinceSeq=0 with limit=3 returns the 3 NEWEST entries (seq 6, 7, 8) in ascending order
        var tail3 = ring.ReadSince(0, 3, out long latest1);
        AssertEqual(8L, latest1);
        AssertEqual(3, tail3.Count);
        AssertEqual(6L, tail3[0].Seq);
        AssertEqual(7L, tail3[1].Seq);
        AssertEqual(8L, tail3[2].Seq);
        AssertEqual("warn", tail3[0].Level);
        AssertEqual("Tag6", tail3[0].Tag);
        AssertEqual("[Tag6] line 6", tail3[0].Message);

        // Incremental sinceSeq=6 returns 7 and 8
        var inc = ring.ReadSince(6, 50, out long latest2);
        AssertEqual(8L, latest2);
        AssertEqual(2, inc.Count);
        AssertEqual(7L, inc[0].Seq);
        AssertEqual(8L, inc[1].Seq);

        // sinceSeq >= latest returns empty list
        var none = ring.ReadSince(8, 50, out long latest3);
        AssertEqual(8L, latest3);
        AssertEqual(0, none.Count);

        // Concurrent append safety
        var bigRing = new DedicatedLogRingBuffer(capacity: 200);
        Parallel.For(0, 1000, i => bigRing.Append("info", $"[Worker] msg {i}"));
        AssertEqual(200, bigRing.Count);
        AssertEqual(1000L, bigRing.LatestSeq);
        var all = bigRing.ReadSince(0, 500, out long latestConc);
        AssertEqual(1000L, latestConc);
        AssertEqual(200, all.Count);
        AssertEqual(801L, all[0].Seq);
        AssertEqual(1000L, all[199].Seq);

        AssertThrows<ArgumentOutOfRangeException>(() => new DedicatedLogRingBuffer(0));
    }

    private static void FrameTimeStatsAccuracyAndRollover()
    {
        var stats = new FrameTimeStats(capacity: 100);
        var empty = stats.GetSnapshot();
        AssertEqual(0, empty.SampleCount);
        AssertEqual(0.0, empty.AvgMs);
        AssertEqual(0.0, empty.P95Ms);
        AssertEqual(0.0, empty.MaxMs);

        // Invalid values are ignored
        stats.RecordFrameMs(double.NaN);
        stats.RecordFrameMs(double.PositiveInfinity);
        stats.RecordFrameMs(0.0);
        stats.RecordFrameMs(-5.0);
        stats.RecordFrameMs(99999.0);
        AssertEqual(0, stats.GetSnapshot().SampleCount);

        // Feed 1..100 ms in reverse order -> Avg=50.5, P95=95.0, Max=100.0
        for (int i = 100; i >= 1; i--)
            stats.RecordFrameMs(i);

        var snap = stats.GetSnapshot();
        AssertEqual(100, snap.SampleCount);
        AssertTrue(Math.Abs(snap.AvgMs - 50.5) < 0.001);
        AssertTrue(Math.Abs(snap.P95Ms - 95.0) < 0.001);
        AssertTrue(Math.Abs(snap.MaxMs - 100.0) < 0.001);

        // Overwrite full ring with constant 16.0 ms -> rollover clears old 100 ms max!
        for (int i = 0; i < 100; i++)
            stats.RecordFrameMs(16.0);

        var rolled = stats.GetSnapshot();
        AssertEqual(100, rolled.SampleCount);
        AssertTrue(Math.Abs(rolled.AvgMs - 16.0) < 0.001);
        AssertTrue(Math.Abs(rolled.P95Ms - 16.0) < 0.001);
        AssertTrue(Math.Abs(rolled.MaxMs - 16.0) < 0.001);

        // Sim200ms smoothing
        stats.RecordSim200ms(10.0);
        AssertTrue(Math.Abs(stats.Sim200msMs - 10.0) < 0.001);
        stats.RecordSim200ms(20.0);
        AssertTrue(Math.Abs(stats.Sim200msMs - 12.0) < 0.001);
        AssertTrue(Math.Abs(stats.LastSim200msMs - 20.0) < 0.001);

        AssertThrows<ArgumentOutOfRangeException>(() => new FrameTimeStats(0));
    }

    private static void BridgeHelpersAndAuth()
    {
        // Port parsing
        AssertTrue(DedicatedBridgeHelpers.TryParseBridgePort("18081", out int p1) && p1 == 18081);
        AssertTrue(DedicatedBridgeHelpers.TryParseBridgePort(" 1 ", out int p2) && p2 == 1);
        AssertTrue(DedicatedBridgeHelpers.TryParseBridgePort("65535", out int p3) && p3 == 65535);
        AssertFalse(DedicatedBridgeHelpers.TryParseBridgePort(null, out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseBridgePort("", out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseBridgePort("0", out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseBridgePort("65536", out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseBridgePort("-1", out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseBridgePort("abc", out _));

        // Token validation
        AssertTrue(DedicatedBridgeHelpers.ValidateBridgeToken(null, null));
        AssertTrue(DedicatedBridgeHelpers.ValidateBridgeToken("", "anything"));
        AssertTrue(DedicatedBridgeHelpers.ValidateBridgeToken("secret-123", "secret-123"));
        AssertFalse(DedicatedBridgeHelpers.ValidateBridgeToken("secret-123", null));
        AssertFalse(DedicatedBridgeHelpers.ValidateBridgeToken("secret-123", ""));
        AssertFalse(DedicatedBridgeHelpers.ValidateBridgeToken("secret-123", "secret-124"));
        AssertFalse(DedicatedBridgeHelpers.ValidateBridgeToken("secret-123", "secret-12"));
        AssertFalse(DedicatedBridgeHelpers.ValidateBridgeToken("secret-123", "SECRET-123"));

        // Query string parsing
        DedicatedBridgeHelpers.ParseLogsQuery("?sinceSeq=42&limit=100", out long seq, out int lim);
        AssertEqual(42L, seq);
        AssertEqual(100, lim);

        DedicatedBridgeHelpers.ParseLogsQuery("sinceSeq=-5&limit=99999", out long seq2, out int lim2);
        AssertEqual(0L, seq2);
        AssertEqual(DedicatedLogRingBuffer.DefaultCapacity, lim2);

        DedicatedBridgeHelpers.ParseLogsQuery("", out long seq3, out int lim3);
        AssertEqual(0L, seq3);
        AssertEqual(500, lim3);

        // Rich-text stripping
        AssertEqual("Terra Asteroid", DedicatedBridgeHelpers.StripRichText("<style=\"KKeyword\"><color=#FF0000>Terra</color></style> <b>Asteroid</b>"));
        AssertEqual("Plain <3 text", DedicatedBridgeHelpers.StripRichText("Plain <3 text"));

        // Packet classification
        AssertEqual("Cells", DedicatedBridgeHelpers.ClassifyPacketCategory("WorldUpdatePacket"));
        AssertEqual("Storage", DedicatedBridgeHelpers.ClassifyPacketCategory("StorageChunkStatePacket"));
        AssertEqual("Logic", DedicatedBridgeHelpers.ClassifyPacketCategory("LogicStatePacket"));
        AssertEqual("Rockets", DedicatedBridgeHelpers.ClassifyPacketCategory("RocketFlightStatePacket"));
        AssertEqual("Duplicants", DedicatedBridgeHelpers.ClassifyPacketCategory("DuplicantDeathPacket"));

        // Klei reversed-Base36 round-trip (least-significant digit first!)
        AssertEqual("0", DedicatedBridgeHelpers.KleiBinaryToBase36(BigInteger.Zero));
        AssertEqual("01", DedicatedBridgeHelpers.KleiBinaryToBase36(new BigInteger(36))); // 36 % 36 = '0', 1 % 36 = '1' -> "01"
        AssertTrue(DedicatedBridgeHelpers.TryKleiBase36ToBinary("01", out var decoded36) && decoded36 == 36);

        var bigVal = BigInteger.Parse("1234567890123456789012345");
        string encoded = DedicatedBridgeHelpers.KleiBinaryToBase36(bigVal);
        AssertTrue(DedicatedBridgeHelpers.TryKleiBase36ToBinary(encoded, out var roundTripped));
        AssertEqual(bigVal, roundTripped);
        AssertFalse(DedicatedBridgeHelpers.TryKleiBase36ToBinary("BAD!CHAR", out _));
    }

    private static void CoordinateAndSettingAliases()
    {
        // GameMode aliases (both native NoSweat and Web Panel no_sweat)
        AssertTrue(DedicatedBridgeHelpers.IsNoSweatGameMode("NoSweat"));
        AssertTrue(DedicatedBridgeHelpers.IsNoSweatGameMode("no_sweat"));
        AssertTrue(DedicatedBridgeHelpers.IsNoSweatGameMode("NO-SWEAT"));
        AssertFalse(DedicatedBridgeHelpers.IsNoSweatGameMode("Survival"));
        AssertFalse(DedicatedBridgeHelpers.IsNoSweatGameMode(null));
        AssertFalse(DedicatedBridgeHelpers.IsNoSweatGameMode(""));

        // Story level normalization (including Web Panel's "Off"!)
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("Guaranteed", out string st1) && st1 == "Guaranteed");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("on", out string st2) && st2 == "Guaranteed");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("Enabled", out string st3) && st3 == "Guaranteed");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("true", out string st4) && st4 == "Guaranteed");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("1", out string st5) && st5 == "Guaranteed");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("Disabled", out string st6) && st6 == "Disabled");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("Off", out string st7) && st7 == "Disabled");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("None", out string st8) && st8 == "Disabled");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("Forbidden", out string st9) && st9 == "Disabled");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("false", out string st10) && st10 == "Disabled");
        AssertTrue(DedicatedBridgeHelpers.TryNormalizeStoryLevel("0", out string st11) && st11 == "Disabled");
        AssertFalse(DedicatedBridgeHelpers.TryNormalizeStoryLevel("maybe", out _));
        AssertFalse(DedicatedBridgeHelpers.TryNormalizeStoryLevel("", out _));

        // Mixing spelling alias for Klei's literal typo "GuranteeMixing"
        AssertEqual("GuranteeMixing", DedicatedBridgeHelpers.NormalizeMixingLevelAlias("GuaranteeMixing"));
        AssertEqual("GuranteeMixing", DedicatedBridgeHelpers.NormalizeMixingLevelAlias("guaranteemixing"));
        AssertEqual("GuranteeMixing", DedicatedBridgeHelpers.NormalizeMixingLevelAlias("GuranteeMixing"));
        AssertEqual("TryMixing", DedicatedBridgeHelpers.NormalizeMixingLevelAlias(" TryMixing "));

        // Strict coordinate parsing: 6-part, 5-part, 4-part, multi-hyphen prefix, and malformed rejections
        AssertTrue(DedicatedBridgeHelpers.TryParseCoordinateParts(
            "ONITSU24C-C-424242-A1-B2-C3",
            out string pfx1, out int seed1, out string q1, out string s1, out string m1, out bool hs1, out bool hm1));
        AssertEqual("ONITSU24C-C", pfx1);
        AssertEqual(424242, seed1);
        AssertEqual("A1", q1);
        AssertEqual("B2", s1);
        AssertEqual("C3", m1);
        AssertTrue(hs1);
        AssertTrue(hm1);

        AssertTrue(DedicatedBridgeHelpers.TryParseCoordinateParts(
            "V-SNDST-C-12345-0-0-0",
            out string pfxMulti, out int seedMulti, out string qMulti, out string sMulti, out string mMulti, out bool hsMulti, out bool hmMulti));
        AssertEqual("V-SNDST-C", pfxMulti);
        AssertEqual(12345, seedMulti);
        AssertEqual("0", qMulti);
        AssertEqual("0", sMulti);
        AssertEqual("0", mMulti);
        AssertTrue(hsMulti && hmMulti);

        AssertTrue(DedicatedBridgeHelpers.TryParseCoordinateParts(
            "ONITSU24C-C-99-1A-2B",
            out string pfx5, out int seed5, out string q5, out string s5, out string m5, out bool hs5, out bool hm5));
        AssertEqual("ONITSU24C-C", pfx5);
        AssertEqual(99, seed5);
        AssertEqual("1A", q5);
        AssertEqual("2B", s5);
        AssertEqual("0", m5);
        AssertTrue(hs5);
        AssertFalse(hm5);

        AssertTrue(DedicatedBridgeHelpers.TryParseCoordinateParts(
            "SNDST-C-7-0",
            out string pfx4, out int seed4, out string q4, out string s4, out string m4, out bool hs4, out bool hm4));
        AssertEqual("SNDST-C", pfx4);
        AssertEqual(7, seed4);
        AssertEqual("0", q4);
        AssertEqual("0", s4);
        AssertEqual("0", m4);
        AssertFalse(hs4);
        AssertFalse(hm4);

        // Malformed coordinates must be rejected
        AssertFalse(DedicatedBridgeHelpers.TryParseCoordinateParts("ONITSU24C-C--0-0-0", out _, out _, out _, out _, out _, out _, out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseCoordinateParts("ONITSU24C-C-abc-def", out _, out _, out _, out _, out _, out _, out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseCoordinateParts("ONITSU24C-C-9999999999999-0-0-0", out _, out _, out _, out _, out _, out _, out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseCoordinateParts("ONITSU24C-C-424242-BAD!-0-0", out _, out _, out _, out _, out _, out _, out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseCoordinateParts("ONITSU24C-C-424242-0-0-0-EXTRA", out _, out _, out _, out _, out _, out _, out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseCoordinateParts("not-a-coord", out _, out _, out _, out _, out _, out _, out _));
        AssertFalse(DedicatedBridgeHelpers.TryParseCoordinateParts("", out _, out _, out _, out _, out _, out _, out _));
    }

    private static void LoopbackHttpListenerQueueAndAuth()
    {
        if (!HttpListener.IsSupported)
            return;

        int port = AllocateLoopbackPort();
        const string token = "bridge-secret-token-42";
        var queue = new Queue<(string Path, TaskCompletionSource<(int Status, string Json)> Tcs)>();
        var queueLock = new object();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        listener.Start();

        var cts = new CancellationTokenSource();
        var serverTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await listener.GetContextAsync(); }
                catch { break; }

                _ = Task.Run(() =>
                {
                    try
                    {
                        var req = ctx.Request;
                        var res = ctx.Response;
                        string? hdr = req.Headers[DedicatedBridgeHelpers.BridgeTokenHeader];
                        if (!DedicatedBridgeHelpers.ValidateBridgeToken(token, hdr))
                        {
                            WriteJson(res, 401, "{\"ok\":false,\"error\":\"unauthorized\"}");
                            return;
                        }

                        string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
                        var tcs = new TaskCompletionSource<(int, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
                        lock (queueLock)
                            queue.Enqueue((path, tcs));

                        if (!tcs.Task.Wait(250))
                            tcs.TrySetResult((503, "{\"ok\":false,\"error\":\"bridge_timeout\"}"));

                        var r = tcs.Task.GetAwaiter().GetResult();
                        WriteJson(res, r.Item1, r.Item2);
                    }
                    catch { }
                });
            }
        });

        // Simulated Unity main thread draining queued requests (except /timeout which tests timeout boundary).
        var drainTask = Task.Run(async () =>
        {
            while (!cts.IsCancellationRequested)
            {
                (string Path, TaskCompletionSource<(int Status, string Json)> Tcs)? item = null;
                lock (queueLock)
                {
                    if (queue.Count > 0) item = queue.Dequeue();
                }
                if (item.HasValue)
                {
                    if (item.Value.Path == "/api/bridge/timeout")
                    {
                        // Intentionally sleep past worker timeout to exercise concurrent TrySetResult race!
                        await Task.Delay(300);
                        item.Value.Tcs.TrySetResult((200, "{\"ok\":true,\"late\":true}"));
                    }
                    else
                    {
                        item.Value.Tcs.TrySetResult((200, $"{{\"ok\":true,\"path\":\"{item.Value.Path}\"}}"));
                    }
                }
                else
                {
                    await Task.Delay(5);
                }
            }
        });

        try
        {
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

            // 1. Missing token -> 401
            var r401Missing = client.GetAsync("/api/bridge/health").GetAwaiter().GetResult();
            AssertEqual(HttpStatusCode.Unauthorized, r401Missing.StatusCode);

            // 2. Wrong token -> 401
            using (var badReq = new HttpRequestMessage(HttpMethod.Get, "/api/bridge/health"))
            {
                badReq.Headers.Add(DedicatedBridgeHelpers.BridgeTokenHeader, "wrong-token");
                var r401Wrong = client.SendAsync(badReq).GetAwaiter().GetResult();
                AssertEqual(HttpStatusCode.Unauthorized, r401Wrong.StatusCode);
            }

            // 3. Concurrent burst of 12 authorized requests -> all 200
            var tasks = new Task<HttpResponseMessage>[12];
            for (int i = 0; i < tasks.Length; i++)
            {
                var msg = new HttpRequestMessage(HttpMethod.Get, $"/api/bridge/health?i={i}");
                msg.Headers.Add(DedicatedBridgeHelpers.BridgeTokenHeader, token);
                tasks[i] = client.SendAsync(msg);
            }
            Task.WaitAll(tasks);
            for (int i = 0; i < tasks.Length; i++)
            {
                AssertEqual(HttpStatusCode.OK, tasks[i].Result.StatusCode);
                string body = tasks[i].Result.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                AssertTrue(body.Contains("\"ok\":true"));
            }

            // 4. Timeout race -> clean 503 with bridge_timeout and zero ObjectDisposedException
            using (var toReq = new HttpRequestMessage(HttpMethod.Get, "/api/bridge/timeout"))
            {
                toReq.Headers.Add(DedicatedBridgeHelpers.BridgeTokenHeader, token);
                var r503 = client.SendAsync(toReq).GetAwaiter().GetResult();
                AssertEqual(HttpStatusCode.ServiceUnavailable, r503.StatusCode);
                string body = r503.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                AssertTrue(body.Contains("bridge_timeout"));
            }
        }
        finally
        {
            cts.Cancel();
            try { listener.Stop(); } catch { }
            try { Task.WaitAll(new[] { serverTask, drainTask }, 2000); } catch { }
        }
    }

    private static int AllocateLoopbackPort()
    {
        using var sock = new TcpListener(IPAddress.Loopback, 0);
        sock.Start();
        return ((IPEndPoint)sock.LocalEndpoint).Port;
    }

    private static void WriteJson(HttpListenerResponse res, int status, string json)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        res.StatusCode = status;
        res.ContentType = "application/json; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        using var s = res.OutputStream;
        s.Write(bytes, 0, bytes.Length);
    }

    private static void ExtendedDedicatedCommands()
    {
        // /pause world <id> and /unpause world <id>
        var pw = DedicatedCommandParser.Parse("/pause world 3");
        AssertEqual(DedicatedCommandKind.Pause, pw.Kind);
        AssertTrue(string.IsNullOrEmpty(pw.ParseError));
        AssertEqual(3, pw.WorldId!.Value);

        var uw = DedicatedCommandParser.Parse("/unpause world w5");
        AssertEqual(DedicatedCommandKind.Unpause, uw.Kind);
        AssertTrue(string.IsNullOrEmpty(uw.ParseError));
        AssertEqual(5, uw.WorldId!.Value);

        var badPw = DedicatedCommandParser.Parse("/pause world");
        AssertTrue(!string.IsNullOrEmpty(badPw.ParseError));

        // /broadcast <msg> and /say <msg>
        var bc = DedicatedCommandParser.Parse("/broadcast Server restart in 5 minutes!");
        AssertEqual(DedicatedCommandKind.Broadcast, bc.Kind);
        AssertTrue(bc.RequiresAdmin);
        AssertTrue(string.IsNullOrEmpty(bc.ParseError));
        AssertEqual("Server restart in 5 minutes!", bc.Message!);

        var say = DedicatedCommandParser.Parse("say Hello \"friends\"!", allowMissingLeadingSlash: true);
        AssertEqual(DedicatedCommandKind.Broadcast, say.Kind);
        AssertEqual("Hello \"friends\"!", say.Message!);

        var emptyBc = DedicatedCommandParser.Parse("/broadcast   ");
        AssertTrue(!string.IsNullOrEmpty(emptyBc.ParseError));

        // /op <key> shorthand and /deop <key>
        var opShort = DedicatedCommandParser.Parse("/op guid:abc123");
        AssertEqual(DedicatedCommandKind.Op, opShort.Kind);
        AssertEqual("add", opShort.OpAction!);
        AssertEqual("guid:abc123", opShort.TargetQuery!);
        AssertTrue(string.IsNullOrEmpty(opShort.ParseError));

        var deop = DedicatedCommandParser.Parse("/deop guid:abc123");
        AssertEqual(DedicatedCommandKind.Op, deop.Kind);
        AssertEqual("remove", deop.OpAction!);
        AssertEqual("guid:abc123", deop.TargetQuery!);
        AssertTrue(string.IsNullOrEmpty(deop.ParseError));

        var badDeop = DedicatedCommandParser.Parse("/deop");
        AssertTrue(!string.IsNullOrEmpty(badDeop.ParseError));
    }

    private static void ExtendedNewUniverseRequestAndSnapshot()
    {
        var req = new NewUniverseRequest
        {
            Seed = 424242,
            ClusterId = SharedUniverseLayout.Medium24ClassicClusterId,
            GameMode = "NoSweat",
            Coordinate = "ONITSU24C-C-424242-0-0-0",
            QualitySettings = new Dictionary<string, string> { ["ImmuneSystem"] = "Weak", ["CalorieBurn"] = "Easy" },
            StorySettings = new Dictionary<string, string> { ["MegaBrainTank"] = "Guaranteed" },
            MixingSettings = new Dictionary<string, string> { ["DLC2_ID"] = "Enabled" },
            SharedUniverseOverrides = new SharedUniverseSettingsOverrides { PerWorldPause = true, PodMailTransitCycles = 0.25f },
        };
        AssertTrue(req.SharedUniverseOverrides.HasAny);
        AssertFalse(new SharedUniverseSettingsOverrides().HasAny);

        var snap = new NewUniverseStatusSnapshot
        {
            JobId = "job1",
            Running = true,
            Step = "worldgen",
            Percent = 42.5,
            Seed = 424242,
            Attempt = 1,
            MaxAttempts = 10,
            Coordinate = "ONITSU24C-C-424242-0-0-0",
        };
        var clone = snap.Clone();
        clone.Percent = 99.0;
        AssertTrue(Math.Abs(snap.Percent - 42.5) < 0.001);
        AssertEqual("job1", clone.JobId);
    }

    private static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        string fromCwd = Path.Combine(Directory.GetCurrentDirectory(), relative);
        if (File.Exists(fromCwd)) return fromCwd;
        throw new FileNotFoundException($"{relative} not found above {AppContext.BaseDirectory}");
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

    private static void AssertThrows<TException>(System.Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"expected {typeof(TException).Name}");
    }
}
