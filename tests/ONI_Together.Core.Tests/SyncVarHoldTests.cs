using System;
using System.Collections.Generic;
using Shared.OxySync;

/// <summary>
/// Slice 2 review fix (protocol 39): SyncVar packets that overtake their entity's spawn (event lane ch3) wait in
/// SyncVarHold. Single-field SyncVarPacket and SyncVarBatchPacket share the queue; while the entity is unknown the per-frame
/// retry asks the quiet registry test only, so the counting lookup ([Registry] Lookup failed) never runs.
/// </summary>
static class SyncVarHoldTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("syncvar hold: a single field and a batch of an unknown entity are held and applied in arrival order once it spawns", SingleAndBatchInOrder),
        ("syncvar hold: while the entity is unknown the resolver never runs, so no lookup failure is counted", QuietWhileUnknown),
        ("syncvar hold: a packet of a known entity is not held (no lane race)", KnownNotHeld),
        ("syncvar hold: held packets expire after HoldSeconds; beyond MaxHeld they overflow", ExpiryAndOverflow),
        ("syncvar hold: FlushFor applies that entity's held packets, oldest first, and leaves the others", FlushForOneEntity),
    };

    sealed class Single { public int NetId; public string Tag; }
    sealed class Batch { public int NetId; public string Tag; }

    /// <summary>A registry stand-in: the quiet test, and a counting lookup like NetworkIdentityRegistry.TryGet.</summary>
    sealed class FakeRegistry
    {
        public readonly HashSet<int> Known = new HashSet<int>();
        public int LookupFailures;
        public readonly List<string> Applied = new List<string>();

        public bool IsKnownQuiet(int netId) => Known.Contains(netId);

        public bool TryApply(object item)
        {
            int netId = item is Single s ? s.NetId : ((Batch)item).NetId;
            if (!Known.Contains(netId)) { LookupFailures++; return false; } // the counting lookup
            Applied.Add(item is Single s2 ? "single:" + s2.Tag : "batch:" + ((Batch)item).Tag);
            return true;
        }
    }

    static void SingleAndBatchInOrder()
    {
        var reg = new FakeRegistry();
        var hold = new SyncVarHoldQueue<object>(512, 2.0);
        Check.True(hold.TryHold(new Single { NetId = 7, Tag = "a" }, 7, reg.IsKnownQuiet(7), 0.0));
        Check.True(hold.TryHold(new Batch { NetId = 7, Tag = "b" }, 7, reg.IsKnownQuiet(7), 0.01));
        Check.True(hold.TryHold(new Single { NetId = 7, Tag = "c" }, 7, reg.IsKnownQuiet(7), 0.02));
        Check.Equal(3, hold.Count);
        hold.Tick(0.1, reg.IsKnownQuiet, reg.TryApply);
        Check.Equal(3, hold.Count);
        Check.Equal(0, reg.Applied.Count);
        reg.Known.Add(7); // the spawn arrived on ch3
        hold.Tick(0.2, reg.IsKnownQuiet, reg.TryApply);
        Check.Equal(0, hold.Count);
        Check.Sequence(new[] { "single:a", "batch:b", "single:c" }, reg.Applied);
        Check.Equal(3L, hold.AppliedLate);
        Check.Equal(3L, hold.HeldTotal);
    }

    static void QuietWhileUnknown()
    {
        var reg = new FakeRegistry();
        var hold = new SyncVarHoldQueue<object>(512, 2.0);
        hold.TryHold(new Single { NetId = 9, Tag = "x" }, 9, reg.IsKnownQuiet(9), 0.0);
        hold.TryHold(new Batch { NetId = 9, Tag = "y" }, 9, reg.IsKnownQuiet(9), 0.0);
        for (int frame = 1; frame <= 100; frame++) // 100 frames (1.6 s at 60 fps) before the spawn
            hold.Tick(frame / 60.0, reg.IsKnownQuiet, reg.TryApply);
        Check.Equal(0, reg.LookupFailures);
        Check.Equal(200L, hold.QuietWaits);
        Check.Equal(2, hold.Count);
        reg.Known.Add(9);
        hold.Tick(1.7, reg.IsKnownQuiet, reg.TryApply);
        Check.Equal(0, reg.LookupFailures);
        Check.Equal(2, reg.Applied.Count);
    }

    static void KnownNotHeld()
    {
        var hold = new SyncVarHoldQueue<object>(512, 2.0);
        Check.False(hold.TryHold(new Single { NetId = 3 }, 3, entityKnown: true, 0.0));
        Check.False(hold.TryHold(null, 3, entityKnown: false, 0.0));
        Check.Equal(0, hold.Count);
        Check.Equal(0L, hold.HeldTotal);
    }

    static void ExpiryAndOverflow()
    {
        var reg = new FakeRegistry();
        var hold = new SyncVarHoldQueue<object>(4, 2.0);
        for (int i = 0; i < 6; i++)
            hold.TryHold(new Single { NetId = 100 + i, Tag = i.ToString() }, 100 + i, false, i * 0.5);
        Check.Equal(4, hold.Count);
        Check.Equal(2L, hold.Overflow);
        hold.Tick(2.2, reg.IsKnownQuiet, reg.TryApply); // held at 0.0 waited 2.2 s: expired; 0.5 waited 1.7 s: stays
        Check.Equal(3, hold.Count);
        Check.Equal(1L, hold.Expired);
        hold.Tick(3.6, reg.IsKnownQuiet, reg.TryApply);
        Check.Equal(0, hold.Count);
        Check.Equal(4L, hold.Expired);
        Check.Equal(0, reg.LookupFailures);
    }

    static void FlushForOneEntity()
    {
        var reg = new FakeRegistry();
        var hold = new SyncVarHoldQueue<object>(512, 2.0);
        hold.TryHold(new Batch { NetId = 1, Tag = "1a" }, 1, false, 0.0);
        hold.TryHold(new Single { NetId = 2, Tag = "2a" }, 2, false, 0.0);
        hold.TryHold(new Single { NetId = 1, Tag = "1b" }, 1, false, 0.0);
        reg.Known.Add(1);
        Check.Equal(2, hold.FlushFor(1, reg.TryApply)); // a newer packet of entity 1 resolved: its older ones first
        Check.Sequence(new[] { "batch:1a", "single:1b" }, reg.Applied);
        Check.Equal(1, hold.Count);
        Check.Equal(0, reg.LookupFailures);
    }
}
