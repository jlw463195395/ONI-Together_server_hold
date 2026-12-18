using Shared.Sync;

/// <summary>Slice 2 (protocol 39): per-world epochs on the client (CellOrderFilter.AcceptPacket / OnWorldSwapped).</summary>
static class WorldEpochFilterTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("world epoch: the first packet of a world sets its epoch, other epochs are dropped", FirstPacketSetsEpoch),
        ("world epoch: after a live swap old-epoch packets are dropped and the swapped rect starts over", SwapDropsOldEpoch),
        ("world epoch: a foreign epoch is adopted after 3 s without a known-epoch packet in between", AdoptAfterTimeout),
        ("world epoch: worlds are independent and out-of-range worlds pass", WorldsIndependent),
    };

    static void FirstPacketSetsEpoch()
    {
        var f = new CellOrderFilter();
        f.Reset(16);
        Check.False(f.IsKnown(3));
        Check.True(f.AcceptPacket(3, 7, 0.0)); // a client that joined after the world's last swap
        Check.True(f.IsKnown(3));
        Check.Equal((byte)7, f.EpochOf(3));
        Check.True(f.AcceptPacket(3, 7, 0.1));
        Check.False(f.AcceptPacket(3, 6, 0.2));
        Check.Equal(1L, f.StalePackets);
    }

    static void SwapDropsOldEpoch()
    {
        var f = new CellOrderFilter();
        int width = 8;
        f.Reset(width * 8);
        f.AcceptPacket(1, 4, 0.0);
        int inside = 2 * width + 3, outside = 6 * width + 6;
        f.Accept(inside, 900);
        f.Accept(outside, 900);
        f.OnWorldSwapped(1, 5, 0, 0, 5, 5, width); // rect [0,5) x [0,5)
        Check.Equal(0u, f.FrameOf(inside)); // the swapped history starts over
        Check.Equal(900u, f.FrameOf(outside));
        Check.False(f.AcceptPacket(1, 4, 0.5)); // in flight from before the swap
        Check.True(f.AcceptPacket(1, 5, 0.6));
        Check.True(f.Accept(inside, 10)); // post-swap data of any frame applies again
        Check.Equal((byte)5, f.EpochOf(1));
        // epochs are bytes: 255 -> 0 is just another epoch
        f.OnWorldSwapped(1, 0, 0, 0, 0, 0, width);
        Check.True(f.AcceptPacket(1, 0, 0.7));
        Check.False(f.AcceptPacket(1, 255, 0.8));
    }

    static void AdoptAfterTimeout()
    {
        var f = new CellOrderFilter();
        f.Reset(4);
        f.AcceptPacket(2, 1, 0.0);
        Check.False(f.AcceptPacket(2, 9, 10.0));
        Check.False(f.AcceptPacket(2, 9, 12.0));
        Check.True(f.AcceptPacket(2, 1, 12.5)); // a known-epoch packet: the foreign one starts over
        Check.False(f.AcceptPacket(2, 9, 13.0));
        Check.False(f.AcceptPacket(2, 9, 15.9));
        Check.True(f.AcceptPacket(2, 9, 16.0)); // 3 s of only epoch 9: a swap this client missed
        Check.Equal((byte)9, f.EpochOf(2));
        Check.Equal(1L, f.AdoptedEpochs);
        Check.False(f.AcceptPacket(2, 1, 16.1));
    }

    static void WorldsIndependent()
    {
        var f = new CellOrderFilter();
        f.Reset(4);
        f.AcceptPacket(0, 3, 0.0);
        f.AcceptPacket(1, 8, 0.0);
        f.OnWorldSwapped(0, 4, 0, 0, 0, 0, 2);
        Check.True(f.AcceptPacket(1, 8, 0.1));
        Check.False(f.AcceptPacket(0, 3, 0.1));
        Check.True(f.AcceptPacket(-1, 0, 0.1));
        Check.True(f.AcceptPacket(256, 0, 0.1));
        Check.True(f.AcceptPacket(255, 1, 0.1));
    }
}
