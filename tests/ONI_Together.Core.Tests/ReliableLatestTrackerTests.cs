using System;
using System.Collections.Generic;
using Shared.Sync;

/// <summary>Slice 2 (protocol 39): reliable latest for the unreliable cell stream (host tracker, client ack state).</summary>
static class ReliableLatestTrackerTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("reliable latest: acknowledged packets are never declared lost", AckedNotLost),
        ("reliable latest: an unacknowledged packet is lost after the RTO = max(2 RTT, 100 ms)", LostAfterRto),
        ("reliable latest: the RTO follows the measured ack delay (SRTT + 4 RTTVAR); late acks count as spurious", AdaptiveRto),
        ("reliable latest: a cell sent again later is not resent (the newer value supersedes it)", SupersededNotResent),
        ("reliable latest: a resend that is acknowledged counts as a recovery with its latency", ResendRecovery),
        ("reliable latest: sequence numbers wrap 65535 -> 0 for sending and acknowledging", SeqWraparound),
        ("reliable latest: ack bit i acknowledges latest - 1 - i across the wrap", AckBitmap),
        ("reliable latest: a paused world drains: lost cells are reported until their resend is acknowledged", PauseDrain),
        ("reliable latest: a slot reused 256 packets later while unacknowledged is lost", ReuseUnackedSlot),
        ("reliable latest: untracked (reliable lane) packets advance seq and supersede, but are not tracked", UntrackedSupersede),
        ("reliable latest: loss rate rises on losses and falls on acks; oversized tracked packets are refused", LossRateAndGuard),
        ("cell ack state: newest + 64-bit history, duplicates, wrap, and a new stream far behind", AckStateHistory),
    };

    static int[] Cells(params int[] c) => c;

    static void AckedNotLost()
    {
        var t = new ReliableLatestTracker(64);
        t.OnSent(0, Cells(1, 2), 2, true, 0.0);
        t.OnSent(1, Cells(3), 1, true, 0.0);
        t.OnSent(2, Cells(4), 1, true, 0.0);
        Check.Equal(3, t.InFlight);
        Check.Equal(3, t.OnAck(2, 0b11, 0.02));
        var lost = new List<int>();
        Check.Equal(0, t.CollectLost(1.0, 0.1, lost));
        Check.Equal(0, lost.Count);
        Check.Equal(0, t.InFlight);
        Check.Equal(3L, t.Acked);
    }

    static void LostAfterRto()
    {
        Check.True(Math.Abs(ReliableLatestTracker.BaseRto(0.002) - 0.1) < 1e-9); // LAN: the 100 ms floor
        Check.True(Math.Abs(ReliableLatestTracker.BaseRto(0.08) - 0.16) < 1e-9);
        var t = new ReliableLatestTracker(64);
        t.OnSent(0, Cells(1, 2), 2, true, 0.0);
        var lost = new List<int>();
        Check.Equal(0, t.CollectLost(0.05, 0.1, lost));
        Check.Equal(1, t.CollectLost(0.1, 0.1, lost));
        Check.Equal(2, lost.Count);
        Check.True(lost.Contains(1) && lost.Contains(2));
        Check.Equal(1L, t.Lost);
        Check.Equal(2, t.AwaitingResend);
        Check.Equal(0, t.OnAck(0, 0, 0.2)); // a late ack of a packet already declared lost acknowledges nothing ...
        Check.Equal(1L, t.SpuriousLosses); // ... but is counted, and its delay measured
        Check.True(Math.Abs(t.AckRttSeconds - 0.2) < 1e-9);
    }

    static void AdaptiveRto()
    {
        var t = new ReliableLatestTracker(64);
        Check.True(Math.Abs(t.Rto(0.001) - ReliableLatestTracker.InitialRtoSeconds) < 1e-9); // nothing measured yet
        double now = 0.0;
        for (int i = 0; i < 40; i++) // acks always 150 ms after the send (frames + the 30 Hz cursor)
        {
            ushort s = t.NextSeq;
            t.OnSent(s, Cells(i), 1, true, now);
            t.OnAck(s, 0, now + 0.15);
            now += 0.2;
        }
        Check.True(Math.Abs(t.AckRttSeconds - 0.15) < 0.01);
        double rto = t.Rto(0.001);
        Check.True(rto >= 0.15 && rto < 0.2); // above the delay, far below the 300 ms start
        Check.True(t.Rto(0.5) >= 1.0); // a slow transport RTT still sets the floor
        Check.True(t.Rto(5.0) <= ReliableLatestTracker.MaxRtoSeconds);
        var lost = new List<int>();
        t.OnSent(t.NextSeq, Cells(50), 1, true, now);
        Check.Equal(0, t.CollectLost(now + 0.12, rto, lost)); // a 120 ms ack is no loss any more
    }

    static void SupersededNotResent()
    {
        var t = new ReliableLatestTracker(64);
        t.OnSent(0, Cells(5, 6), 2, true, 0.0);
        t.OnSent(1, Cells(6), 1, true, 0.01);
        t.OnAck(1, 0, 0.02); // only the newer packet arrived
        var lost = new List<int>();
        t.CollectLost(0.2, 0.1, lost);
        Check.Equal(1, lost.Count);
        Check.Equal(5, lost[0]);
        Check.Equal(1L, t.SupersededCells);
        Check.Equal(2L, t.LostCells);
    }

    static void ResendRecovery()
    {
        var t = new ReliableLatestTracker(64);
        t.OnSent(0, Cells(5), 1, true, 0.0);
        var lost = new List<int>();
        t.CollectLost(0.2, 0.1, lost);
        t.OnSent(1, Cells(5, 9), 2, true, 0.2); // the current value of 5, plus an unrelated change
        Check.Equal(1L, t.ResentCells);
        Check.Equal(0, t.AwaitingResend);
        t.OnAck(1, 0, 0.25);
        Check.Equal(1, t.RecoveryCount);
        Check.True(Math.Abs(t.RecoveryPercentile(0.95) - 0.05) < 1e-9);
    }

    static void SeqWraparound()
    {
        var t = new ReliableLatestTracker(64, initialSeq: 65533);
        for (int i = 0; i < 6; i++) // 65533, 65534, 65535, 0, 1, 2
            t.OnSent(t.NextSeq, Cells(10 + i), 1, true, 0.0);
        Check.Equal((ushort)3, t.NextSeq);
        Check.Equal(6, t.OnAck(2, 0b11111, 0.01));
        var lost = new List<int>();
        Check.Equal(0, t.CollectLost(1.0, 0.1, lost));
        bool threw = false;
        try { t.OnSent(7, Cells(1), 1, true, 0.0); } catch (ArgumentException) { threw = true; }
        Check.True(threw); // the caller must use NextSeq
    }

    static void AckBitmap()
    {
        var t = new ReliableLatestTracker(64, initialSeq: 65534);
        // 65534, 65535, 0, 1, 2
        for (int i = 0; i < 5; i++)
            t.OnSent(t.NextSeq, Cells(i), 1, true, 0.0);
        // latest 2; bit 0 -> 1, bit 1 -> 0, bit 2 -> 65535 (not set), bit 3 -> 65534
        ulong bits = (1UL << 0) | (1UL << 1) | (1UL << 3);
        Check.Equal(4, t.OnAck(2, bits, 0.01));
        var lost = new List<int>();
        t.CollectLost(0.5, 0.1, lost);
        Check.Equal(1, lost.Count);
        Check.Equal(1, lost[0]); // cell 1 rode in seq 65535
    }

    static void PauseDrain()
    {
        // A paused world: no new scans, but its lost cells keep coming back until a resend is acknowledged.
        var t = new ReliableLatestTracker(64);
        t.OnSent(0, Cells(7, 8), 2, true, 0.0);
        var lost = new List<int>();
        t.CollectLost(0.1, 0.1, lost);
        Check.Equal(2, lost.Count);
        lost.Clear();
        t.OnSent(1, Cells(7, 8), 2, true, 0.1); // resend, lost again
        t.CollectLost(0.2, 0.1, lost);
        Check.Equal(2, lost.Count);
        lost.Clear();
        t.OnSent(2, Cells(7, 8), 2, true, 0.2);
        t.OnAck(2, 0, 0.21);
        t.CollectLost(1.0, 0.1, lost);
        Check.Equal(0, lost.Count);
        Check.Equal(0, t.InFlight);
        Check.Equal(0, t.AwaitingResend);
        Check.Equal(1, t.RecoveryCount);
    }

    static void ReuseUnackedSlot()
    {
        var t = new ReliableLatestTracker(1024);
        var lostOnReuse = new List<int>();
        for (int i = 0; i < ReliableLatestTracker.Slots; i++)
            t.OnSent(t.NextSeq, Cells(i), 1, true, 0.0, lostOnReuse);
        Check.Equal(0, lostOnReuse.Count);
        t.OnSent(t.NextSeq, Cells(900), 1, true, 0.01, lostOnReuse); // seq 256 reuses slot 0 (seq 0, never acked)
        Check.Equal(1, lostOnReuse.Count);
        Check.Equal(0, lostOnReuse[0]);
        Check.Equal(1L, t.ReusedUnacked);
        Check.Equal(ReliableLatestTracker.Slots, t.InFlight);
    }

    static void UntrackedSupersede()
    {
        var t = new ReliableLatestTracker(64);
        t.OnSent(0, Cells(3, 4), 2, true, 0.0);
        t.OnSent(1, Cells(3), 1, false, 0.0); // a reliable-lane packet carries cell 3 again
        Check.Equal(1, t.InFlight);
        Check.Equal(1L, t.TrackedSent);
        var lost = new List<int>();
        t.CollectLost(0.2, 0.1, lost);
        Check.Equal(1, lost.Count);
        Check.Equal(4, lost[0]);
        Check.Equal(0, t.OnAck(1, 0, 0.3)); // nothing to acknowledge for the untracked packet
    }

    static void LossRateAndGuard()
    {
        var t = new ReliableLatestTracker(512);
        for (int i = 0; i < 20; i++) t.OnSent(t.NextSeq, Cells(i), 1, true, 0.0);
        t.CollectLost(1.0, 0.1, new List<int>());
        double afterLoss = t.LossRate;
        Check.True(afterLoss > 0.2);
        for (int i = 0; i < 20; i++)
        {
            ushort s = t.NextSeq;
            t.OnSent(s, Cells(100 + i), 1, true, 1.0);
            t.OnAck(s, 0, 1.01);
        }
        Check.True(t.LossRate < afterLoss);
        var big = new int[ReliableLatestTracker.MaxCellsPerPacket + 1];
        bool threw = false;
        try { t.OnSent(t.NextSeq, big, big.Length, true, 2.0); } catch (ArgumentOutOfRangeException) { threw = true; }
        Check.True(threw);
    }

    static void AckStateHistory()
    {
        var a = new CellAckState();
        Check.False(a.TryGet(out _, out _));
        a.OnReceived(5);
        a.OnReceived(7);
        a.OnReceived(6);
        a.OnReceived(6);
        Check.True(a.TryGet(out ushort latest, out ulong bits));
        Check.Equal((ushort)7, latest);
        Check.Equal(0b11UL, bits); // 6 and 5
        Check.Equal(1L, a.Duplicates);
        a.OnReceived(100); // 93 newer: the history before it is out of the window
        a.TryGet(out latest, out bits);
        Check.Equal((ushort)100, latest);
        Check.Equal(0UL, bits);
        a.OnReceived(90); // 10 behind: just history
        a.TryGet(out latest, out bits);
        Check.Equal((ushort)100, latest);
        Check.Equal(1UL << 9, bits);
        a.OnReceived(63636); // 2000 behind 100 (mod 65536): a new host stream
        a.TryGet(out latest, out bits);
        Check.Equal((ushort)63636, latest);
        Check.Equal(0UL, bits);
        Check.Equal(1L, a.NewStreams);
        a.Reset();
        a.OnReceived(65535);
        a.OnReceived(1); // wraps: 2 newer
        a.TryGet(out latest, out bits);
        Check.Equal((ushort)1, latest);
        Check.Equal(0b10UL, bits); // bit 1 = 65535, bit 0 (seq 0) missing
    }
}
