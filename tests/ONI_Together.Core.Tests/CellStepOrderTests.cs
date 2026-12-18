using Shared.Sync;

/// <summary>Slice 2 (protocol 39): per-cell host frame order on the client (CellOrderFilter.Accept / MarkEvent).</summary>
static class CellStepOrderTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("cell order: newer and equal host frames apply, older ones are dropped", NewerEqualOlder),
        ("cell order: an out-of-order mass delta cannot roll back a newer element change; later drift heals at once", NoRollbackAfterElementChange),
        ("cell order: a dig event makes host frames up to frame+1 stale (double-buffered native frames)", EventMarksTwoFrames),
        ("cell order: an event never lowers a newer cell frame; cells outside the grid always pass", EventKeepsNewerAndRange),
        ("cell order: EnsureSize keeps state for the same grid and starts over for another", EnsureSizeResets),
    };

    static void NewerEqualOlder()
    {
        var f = new CellOrderFilter();
        f.Reset(16);
        Check.True(f.Accept(5, 10));
        Check.Equal(10u, f.FrameOf(5));
        Check.True(f.Accept(5, 10)); // the same host Grid: same values, harmless
        Check.False(f.Accept(5, 9));
        Check.Equal(1L, f.StaleCells);
        Check.True(f.Accept(5, 11));
        Check.Equal(11u, f.FrameOf(5));
        Check.True(f.Accept(6, 1)); // other cells are independent
    }

    static void NoRollbackAfterElementChange()
    {
        // The case the 2 s ReliableElemGuard covered: gas -> 700 g water arrives (frame 100), then a delayed unreliable
        // gas mass delta scanned at frame 98. The old guard also blocked a genuine fix for 2 s; the order does not.
        var f = new CellOrderFilter();
        f.Reset(64);
        int cell = 33;
        Check.True(f.Accept(cell, 100)); // element change
        Check.False(f.Accept(cell, 98)); // older delta: dropped
        Check.True(f.Accept(cell, 101)); // the next real change applies right away
        Check.Equal(1L, f.StaleCells);
    }

    static void EventMarksTwoFrames()
    {
        var f = new CellOrderFilter();
        f.Reset(8);
        f.Accept(2, 40);
        f.MarkEvent(2, 50); // dig completed at host frame 50: its messages run in frame 51, returned by call 52
        Check.Equal(52u, f.FrameOf(2));
        Check.False(f.Accept(2, 50));
        Check.False(f.Accept(2, 51));
        Check.True(f.Accept(2, 52));
        Check.Equal(1L, f.Events);
    }

    static void EventKeepsNewerAndRange()
    {
        var f = new CellOrderFilter();
        f.Reset(8);
        f.Accept(3, 500);
        f.MarkEvent(3, 10);
        Check.Equal(500u, f.FrameOf(3));
        f.MarkEvent(3, uint.MaxValue - 1); // saturates instead of wrapping to a small frame
        Check.Equal(uint.MaxValue, f.FrameOf(3));
        Check.True(f.Accept(-1, 0));
        Check.True(f.Accept(8, 0));
        f.MarkEvent(99, 1); // ignored
    }

    static void EnsureSizeResets()
    {
        var f = new CellOrderFilter();
        f.EnsureSize(10);
        f.Accept(4, 7);
        f.EnsureSize(10);
        Check.Equal(7u, f.FrameOf(4));
        f.EnsureSize(12);
        Check.Equal(12, f.CellCount);
        Check.Equal(0u, f.FrameOf(4));
        Check.Equal(0L, f.StaleCells);
    }
}
