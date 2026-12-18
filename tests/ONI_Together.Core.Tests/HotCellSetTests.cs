using System;
using Shared.Sync;

/// <summary>Slice 3a: the host's hot-cell set (fixed arrays, ring of active cells, O(1) promote / lookup / expire, zero GC).</summary>
static class HotCellSetTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("hot cells: a promotion lasts its steps (exclusive deadline), then the cell is Normal again", Deadline),
        ("hot cells: a renewal keeps the higher class and the later deadline; an expired cell takes the new class", RenewalRules),
        ("hot cells: a radius promotes the clipped square and counts its chunk", RadiusAndChunks),
        ("hot cells: expire reclaims passed cells, rotates renewed ones, and empties the chunk counts", ExpireRotates),
        ("hot cells: a full ring evicts its oldest entries (overwrite)", FullRingOverwrite),
        ("hot cells: steps compare across the uint wrap", StepWrap),
        ("hot cells: promote / lookup / radius / expire / count allocate nothing", ZeroAllocation),
    };

    const int W = 64, H = 48; // 4 x 3 chunks of 16 x 16

    static void Deadline()
    {
        var set = new HotCellSet(W * H, W);
        Check.True(set.Promote(100, HotClass.Hot, 1000, 10));
        Check.Equal(HotClass.Hot, set.ClassOf(100, 1000));
        Check.Equal(HotClass.Hot, set.ClassOf(100, 1009));
        Check.Equal(HotClass.Normal, set.ClassOf(100, 1010));
        Check.Equal(HotClass.Normal, set.ClassOf(101, 1000));
        Check.False(set.Promote(-1, HotClass.Hot, 1000, 10));
        Check.False(set.Promote(W * H, HotClass.Hot, 1000, 10));
        Check.False(set.Promote(5, HotClass.Normal, 1000, 10));
        Check.False(set.Promote(5, HotClass.Hot, 1000, 0));
        Check.Equal(1, set.Count);
    }

    static void RenewalRules()
    {
        var set = new HotCellSet(W * H, W);
        set.Promote(7, HotClass.Hot, 0, 10);
        Check.False(set.Promote(7, HotClass.Fine, 5, 3)); // higher class, earlier deadline (8 < 10)
        Check.Equal(HotClass.Fine, set.ClassOf(7, 9));
        Check.Equal(HotClass.Normal, set.ClassOf(7, 10));
        set.Promote(7, HotClass.Critical, 9, 10); // until 19
        set.Promote(7, HotClass.Hot, 12, 20);     // lower class, later deadline: class stays, deadline moves to 32
        Check.Equal(HotClass.Critical, set.ClassOf(7, 31));
        Check.Equal(HotClass.Normal, set.ClassOf(7, 32));
        set.Promote(8, HotClass.Critical, 0, 5);
        set.Promote(8, HotClass.Hot, 10, 5); // the Critical promotion had expired: the new one stands alone
        Check.Equal(HotClass.Hot, set.ClassOf(8, 12));
        Check.Equal(2, set.Count);
        Check.Equal(2L, set.Added);
        Check.Equal(4L, set.Renewed);
    }

    static void RadiusAndChunks()
    {
        var set = new HotCellSet(W * H, W);
        int center = 20 * W + 20; // chunk (1, 1) = 5
        Check.Equal(9, set.PromoteRadius(center, 1, HotClass.Critical, 0, 10));
        Check.Equal(9, set.ChunkCount(5));
        for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
                Check.Equal(HotClass.Critical, set.ClassOf(center + dy * W + dx, 1));
        Check.Equal(HotClass.Normal, set.ClassOf(center + 2, 1));
        Check.Equal(4, set.PromoteRadius(0, 1, HotClass.Hot, 0, 10)); // corner: clipped to 2 x 2
        Check.Equal(4, set.ChunkCount(0));
        int edge = 15 * W + 15; // the square crosses into chunks 0, 1, 4 and 5
        set.PromoteRadius(edge, 1, HotClass.Hot, 0, 10);
        Check.Equal(4 + 4, set.ChunkCount(0));
        Check.Equal(2, set.ChunkCount(1));
        Check.Equal(2, set.ChunkCount(4));
        Check.Equal(9 + 1, set.ChunkCount(5));
        Check.Equal(0, set.ChunkCount(11));
        Check.Equal(0, set.ChunkCount(99));
    }

    static void ExpireRotates()
    {
        var set = new HotCellSet(W * H, W);
        set.Promote(1, HotClass.Hot, 0, 5);
        set.Promote(2, HotClass.Hot, 0, 5);
        set.Promote(3, HotClass.Hot, 0, 50);
        set.Promote(1, HotClass.Hot, 4, 20); // renewed: survives the first expiry
        Check.Equal(1, set.Expire(10, 100));
        Check.Equal(2, set.Count);
        Check.Equal(HotClass.Hot, set.ClassOf(1, 10));
        Check.Equal(HotClass.Normal, set.ClassOf(2, 10));
        Check.Equal(2, set.ChunkCount(0));
        Check.Equal(0, set.Expire(10, 100));
        Check.Equal(2, set.Expire(100, 100));
        Check.Equal(0, set.Count);
        Check.Equal(0, set.ChunkCount(0));
        Check.Equal(3L, set.Expired);
        // bounded work: at most maxChecks entries per call
        for (int c = 0; c < 10; c++) set.Promote(c, HotClass.Hot, 0, 1);
        Check.Equal(3, set.Expire(5, 3));
        Check.Equal(7, set.Count);
    }

    static void FullRingOverwrite()
    {
        var set = new HotCellSet(W * H, W, capacity: 4);
        for (int c = 0; c < 6; c++) set.Promote(10 + c, HotClass.Hot, 0, 100);
        Check.Equal(4, set.Count);
        Check.Equal(2L, set.Evicted);
        Check.Equal(HotClass.Normal, set.ClassOf(10, 1));
        Check.Equal(HotClass.Normal, set.ClassOf(11, 1));
        for (int c = 12; c < 16; c++) Check.Equal(HotClass.Hot, set.ClassOf(c, 1));
        Check.Equal(4, set.ChunkCount(0));
        var counts = new int[4];
        set.CountByClass(1, counts);
        Check.Equal(4, counts[(int)HotClass.Hot]);
        set.Clear();
        Check.Equal(0, set.Count);
        Check.Equal(0, set.ChunkCount(0));
    }

    static void StepWrap()
    {
        var set = new HotCellSet(W * H, W);
        uint start = uint.MaxValue - 2;
        set.Promote(9, HotClass.Fine, start, 10); // deadline wraps to 7
        Check.Equal(HotClass.Fine, set.ClassOf(9, uint.MaxValue));
        Check.Equal(HotClass.Fine, set.ClassOf(9, 6));
        Check.Equal(HotClass.Normal, set.ClassOf(9, 7));
        set.Promote(10, HotClass.Hot, uint.MaxValue, 1); // deadline would be 0 (= "not in the set"): stored as 1
        Check.Equal(HotClass.Hot, set.ClassOf(10, uint.MaxValue));
    }

    static void ZeroAllocation()
    {
        var set = new HotCellSet(W * H, W, capacity: 256);
        var counts = new int[4];
        void Work(uint baseStep)
        {
            for (int i = 0; i < 2000; i++)
            {
                uint step = baseStep + (uint)(i / 10);
                int cell = (i * 37) % (W * H);
                set.Promote(cell, (HotClass)(1 + i % 3), step, 10);
                if ((i & 7) == 0) set.PromoteRadius(cell, 1, HotClass.Critical, step, 5);
                set.ClassOf(cell, step);
                set.ChunkCount(i % 12);
                if ((i & 31) == 0) set.Expire(step, 64);
            }
            set.CountByClass(baseStep, counts);
        }
        Work(0); // warm-up (JIT)
        long before = GC.GetAllocatedBytesForCurrentThread();
        Work(1000);
        long after = GC.GetAllocatedBytesForCurrentThread();
        Check.Equal(0L, after - before);
    }
}
