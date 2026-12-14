using Shared.Perf;

/// <summary>perf/net: pure logic behind the bandwidth / jitter work (Shared/Perf).</summary>
static partial class PerfNetTests
{
    public static (string Name, System.Action Run)[] All => M1.ToArray();

    static readonly System.Collections.Generic.List<(string Name, System.Action Run)> M1 = new()
    {
        ("perf m1: keyed rates add, label once and rank by bytes", KeyedRatesRank),
        ("perf m1: keyed rates fold extra keys into one overflow row", KeyedRatesOverflow),
        ("perf m1: window is due after its interval and restarts on a clock rollback", WindowDue),
        ("perf m1: rate formatting is culture-invariant and scaled", FormatRates),
    };

    static void KeyedRatesRank()
    {
        var k = new KeyedRates<(int, int)>();
        var a = k.Add((1, 1), 2, 100, out bool newA);
        if (newA) a.Label = "a";
        var a2 = k.Add((1, 1), 1, 50, out bool newA2);
        var b = k.Add((2, 1), 10, 20, out bool newB);
        if (newB) b.Label = "b";
        Check.Equal(true, newA);
        Check.Equal(false, newA2);
        Check.Equal(true, ReferenceEquals(a, a2));
        Check.Equal(3L, a.Msgs);
        Check.Equal(150L, a.Bytes);
        Check.Equal(13L, k.TotalMsgs);
        Check.Equal(170L, k.TotalBytes);
        var byBytes = k.Top(5);
        Check.Equal("a", byBytes[0].Label);
        var byMsgs = k.Top(5, byBytes: false);
        Check.Equal("b", byMsgs[0].Label);
        Check.Equal(1, k.Top(1).Count);
        k.Clear();
        Check.Equal(0, k.Count);
        Check.Equal(0L, k.TotalBytes);
    }

    static void KeyedRatesOverflow()
    {
        var k = new KeyedRates<int>();
        for (int i = 0; i < KeyedRates<int>.MaxRows + 10; i++)
            k.Add(i, 1, 1, out _);
        Check.Equal(KeyedRates<int>.MaxRows, k.Count);
        long total = 0;
        foreach (var row in k.Top(KeyedRates<int>.MaxRows + 5)) total += row.Msgs;
        Check.Equal((long)KeyedRates<int>.MaxRows + 10, total);
    }

    static void WindowDue()
    {
        var w = new PerfWindow(30);
        Check.Equal(false, w.IsDue(100));
        Check.Equal(false, w.IsDue(129.9));
        Check.Equal(true, w.IsDue(130));
        Check.Equal(30.0, w.Elapsed(130));
        w.Restart(130);
        Check.Equal(false, w.IsDue(131));
        Check.Equal(false, w.IsDue(50)); // clock went backwards: restart, not due
        Check.Equal(false, w.IsDue(79));
        Check.Equal(true, w.IsDue(80));
    }

    static void FormatRates()
    {
        var saved = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            Check.Equal("1.5KB/s", NetPerfFormat.ByteRate(3000, 2));
            Check.Equal("2.00MB/s", NetPerfFormat.ByteRate(4_000_000, 2));
            Check.Equal("500B/s", NetPerfFormat.ByteRate(1000, 2));
            Check.Equal("2.5/s", NetPerfFormat.MsgRate(5, 2));
            Check.Equal("551/s", NetPerfFormat.MsgRate(1102, 2));
            Check.Equal(0.0, NetPerfFormat.PerSecond(10, 0));
            Check.Equal(50, NetPerfFormat.Percent(1, 2));
            Check.Equal(0, NetPerfFormat.Percent(1, 0));
        }
        finally
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = saved;
        }
    }
}
