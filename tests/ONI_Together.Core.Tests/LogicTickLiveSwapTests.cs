using System;
using System.Collections.Generic;
using Shared.Sync;

/// <summary>
/// Slice 4 (Slice 3 review): logic tick bundles across a live world swap. The client drops the swapped world's host values
/// and door stamps before its logic networks are rebuilt (LogicTickBundleSync.OnWorldLiveSwapped), and the host sends it a
/// fresh keyframe once it ACKs the swap (LogicTickPeerSet.OnLiveSwapAck), so restored senders never take pre-swap values.
/// </summary>
static class LogicTickLiveSwapTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("logic tick live swap: the client forgets the swapped world's host values and door stamps, other worlds keep theirs", ClientForgetsSwappedWorld),
        ("logic tick live swap: the host re-keys a client after its swap ACK; the keyframe restores the values, late deltas stay dropped", HostResendsKeyframe),
        ("logic tick peers: not ready, a failed delta and a disconnect all lead to a keyframe; ACKs of unsynced clients count once", PeerSetTransitions),
    };

    const int Width = 100;

    // World A: x 0..49, world B: x 50..99 (rows 0..9).
    static bool InWorldA(int cell) => cell % Width < 50;

    static int Cell(int x, int y) => y * Width + x;

    static void Check(bool condition, string what)
    {
        if (!condition) throw new Exception(what);
    }

    static int Replay(LogicTickReplayer replayer, bool keyframe, uint tick, params LogicTickEntry[] entries)
    {
        var spans = new[] { new LogicTickSpan(tick, 0, entries.Length) };
        return replayer.Replay(keyframe, spans, entries, (cell, value) => { }, t => { });
    }

    static void ClientForgetsSwappedWorld()
    {
        var replayer = new LogicTickReplayer();
        int a1 = Cell(3, 2), a2 = Cell(49, 9), b1 = Cell(50, 0), b2 = Cell(77, 5);
        Replay(replayer, true, 10, new LogicTickEntry(a1, 1), new LogicTickEntry(a2, 7), new LogicTickEntry(b1, 1), new LogicTickEntry(b2, 0));
        Check(replayer.HostValues.Count == 4, "keyframe: four host values");

        int forgotten = replayer.ForgetCells(InWorldA);
        Check(forgotten == 2 && replayer.Forgotten == 2, $"world A: two values forgotten (got {forgotten})");
        Check(!replayer.TryGetHostValue(a1, out _) && !replayer.TryGetHostValue(a2, out _), "world A: no host value is left for a rebuild to write");
        Check(replayer.TryGetHostValue(b1, out int v1) && v1 == 1 && replayer.TryGetHostValue(b2, out int v2) && v2 == 0, "world B keeps its host values");
        Check(replayer.HasTick && replayer.LastTick == 10, "the tick order is kept (world B's deltas keep applying)");

        var doors = new DoorControlOrder();
        Check(!doors.IsStale(501, a1, 100) && !doors.IsStale(502, b1, 100), "first door events are applied");
        Check(doors.IsStale(501, a1, 90) && doors.IsStale(502, b1, 90), "older events are stale before the swap");
        int doorsForgotten = doors.ForgetCells(InWorldA);
        Check(doorsForgotten == 1 && doors.Count == 1, "world A's door stamp is dropped");
        Check(!doors.IsStale(501, a1, 95), "world A's respawned door takes the host's next event (its stamp is gone)");
        Check(doors.IsStale(502, b1, 95), "world B's door still refuses an older event");
        Check(doors.Stale == 3, $"three stale events counted (got {doors.Stale})");
    }

    static void HostResendsKeyframe()
    {
        var peers = new LogicTickPeerSet();
        const ulong client = 7;
        Check(peers.Classify(client, ready: true) == LogicTickTarget.Keyframe, "a new ready client gets a keyframe");
        peers.OnKeyframeSent(client);
        Check(peers.Classify(client, ready: true) == LogicTickTarget.Delta, "then deltas");

        // The client swaps world A: its host values there are forgotten, the host keeps sending deltas meanwhile.
        var replayer = new LogicTickReplayer();
        int a1 = Cell(10, 1), b1 = Cell(60, 1);
        Replay(replayer, true, 20, new LogicTickEntry(a1, 1), new LogicTickEntry(b1, 1));
        replayer.ForgetCells(InWorldA);
        Replay(replayer, false, 21, new LogicTickEntry(b1, 0));
        Check(!replayer.TryGetHostValue(a1, out _), "a delta for another world does not bring world A back");

        // ACK: the host re-keys the client; the keyframe holds every sender, world A's included.
        peers.OnLiveSwapAck(client);
        Check(peers.SwapResyncs == 1, "the ACK counts one re-key");
        Check(peers.Classify(client, ready: true) == LogicTickTarget.Keyframe, "after the ACK the client gets a keyframe");
        Replay(replayer, true, 23, new LogicTickEntry(a1, 0), new LogicTickEntry(b1, 0));
        peers.OnKeyframeSent(client);
        Check(replayer.TryGetHostValue(a1, out int va) && va == 0, "the keyframe restores world A's current host value");
        Check(peers.Classify(client, ready: true) == LogicTickTarget.Delta, "deltas again after the keyframe");

        // A delta from before the keyframe that arrives late is dropped; the next one applies.
        int late = Replay(replayer, false, 22, new LogicTickEntry(a1, 1));
        Check(late == 0 && replayer.LateTicks == 1, "a delta older than the keyframe is late");
        Check(replayer.TryGetHostValue(a1, out int vl) && vl == 0, "the late delta did not overwrite the keyframe value");
        Check(Replay(replayer, false, 24, new LogicTickEntry(a1, 1)) == 1 && replayer.TryGetHostValue(a1, out int vn) && vn == 1, "the next delta applies");
    }

    static void PeerSetTransitions()
    {
        var peers = new LogicTickPeerSet();
        Check(peers.Classify(1, ready: false) == LogicTickTarget.Skip, "a loading client is skipped");
        Check(peers.Classify(1, ready: true) == LogicTickTarget.Keyframe, "and gets a keyframe once ready");
        peers.OnKeyframeSent(1);
        peers.OnKeyframeSent(2);
        Check(peers.Count == 2, "two synced clients");

        Check(peers.Classify(1, ready: false) == LogicTickTarget.Skip && !peers.IsSynced(1), "reconnecting: dropped from the synced set");
        peers.OnSendFailed(2);
        Check(peers.Classify(2, ready: true) == LogicTickTarget.Keyframe, "a client that missed a delta gets a keyframe");

        peers.OnLiveSwapAck(3); // never synced
        Check(peers.SwapResyncs == 0, "an ACK from an unsynced client does not count");
        peers.OnKeyframeSent(3);
        peers.OnLiveSwapAck(3);
        peers.OnLiveSwapAck(3);
        Check(peers.SwapResyncs == 1, "two ACKs before the next keyframe count once");

        peers.OnKeyframeSent(4);
        peers.OnKeyframeSent(5);
        var connected = new HashSet<ulong> { 5 };
        peers.RemoveGone(id => connected.Contains(id));
        Check(!peers.IsSynced(4) && peers.IsSynced(5) && peers.Count == 1, "a disconnected client leaves the synced set");
        peers.Clear();
        Check(peers.Count == 0, "cleared");
    }
}
