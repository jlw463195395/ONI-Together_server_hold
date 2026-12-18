using System;
using System.Collections.Generic;
using Shared.Sync;

/// <summary>
/// Slice 4a (protocol 39): the native-mirror client's central sim write whitelist (MirrorWriteRules, as
/// ClientSimWriteFilter asks it) and the queue that honours the completion handles of the calls it drops.
/// </summary>
static class MirrorWriteFilterTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("mirror write rules: host, swap and test scopes authorise every kind; structural only replace / displace / dig; thermal only radiation and energy", ScopesAuthoriseTheirKinds),
        ("mirror write rules: outside every scope ReplaceElement / ReplaceAndDisplaceElement pass as structure, everything else is dropped", OutsideScopes),
        ("mirror write rules: the callback kind follows the call and needs a handle index", CallbackKinds),
        ("mirror callback queue: every dropped handle is honoured exactly once at the next native frame, also handles dropped while draining", CallbacksExactlyOnce),
        ("mirror callback queue: a released handle is counted as failed and never retried; a flush delivers everything", CallbackFailuresAndFlush),
        ("mirror write stats: counts by verdict and scope, caller samples are capped", StatsAndSamples),
    };

    static void Check(bool condition, string what)
    {
        if (!condition) throw new Exception(what);
    }

    static readonly MirrorWriteKind[] Kinds =
    {
        MirrorWriteKind.CellAdd, MirrorWriteKind.CellReplace, MirrorWriteKind.CellReplaceDisplace, MirrorWriteKind.Dig,
        MirrorWriteKind.ConsumeMass, MirrorWriteKind.EmitMass, MirrorWriteKind.Energy, MirrorWriteKind.Disease,
        MirrorWriteKind.Radiation, MirrorWriteKind.BuildingEnergy, MirrorWriteKind.ChunkEnergy,
    };

    static void ScopesAuthoriseTheirKinds()
    {
        Check(Kinds.Length == MirrorWriteRules.KindCount, "every kind listed");
        foreach (var scope in new[] { MirrorWriteScope.HostCells, MirrorWriteScope.LiveSwap, MirrorWriteScope.Test })
            foreach (var kind in Kinds)
                Check(MirrorWriteRules.Decide(kind, scope) == MirrorWriteVerdict.Allow, $"{scope} authorises {kind}");

        foreach (var kind in Kinds)
        {
            bool structural = kind == MirrorWriteKind.CellReplace || kind == MirrorWriteKind.CellReplaceDisplace || kind == MirrorWriteKind.Dig;
            var verdict = MirrorWriteRules.Decide(kind, MirrorWriteScope.Structural);
            if (structural)
                Check(verdict == MirrorWriteVerdict.Allow, $"a structural scope authorises {kind}");
            else
                Check(verdict == MirrorWriteVerdict.Block, $"a structural scope does not authorise {kind} (got {verdict})");

            bool thermal = kind == MirrorWriteKind.Radiation || kind == MirrorWriteKind.BuildingEnergy || kind == MirrorWriteKind.ChunkEnergy;
            verdict = MirrorWriteRules.Decide(kind, MirrorWriteScope.Thermal);
            if (thermal)
                Check(verdict == MirrorWriteVerdict.Allow, $"the thermal scope authorises {kind}");
            else if (kind == MirrorWriteKind.CellReplace || kind == MirrorWriteKind.CellReplaceDisplace)
                Check(verdict == MirrorWriteVerdict.Structural, $"{kind} inside the thermal scope still passes as structure");
            else
                Check(verdict == MirrorWriteVerdict.Block, $"the thermal scope does not authorise {kind} (got {verdict})");
        }

        // Two scopes at once: either one may authorise.
        Check(MirrorWriteRules.Decide(MirrorWriteKind.ConsumeMass, MirrorWriteScope.Structural | MirrorWriteScope.HostCells) == MirrorWriteVerdict.Allow,
            "structural + host cells authorises a consume");
        Check(MirrorWriteRules.Decide(MirrorWriteKind.Energy, MirrorWriteScope.Structural | MirrorWriteScope.Thermal) == MirrorWriteVerdict.Block,
            "structural + thermal does not authorise cell energy");

        for (int i = 0; i < MirrorWriteRules.ScopeCount; i++)
            Check(MirrorWriteRules.ScopeIndex(MirrorWriteRules.ScopeAt(i)) == i, $"scope index {i} round-trips");
        bool threw = false;
        try { MirrorWriteRules.ScopeIndex(MirrorWriteScope.HostCells | MirrorWriteScope.Test); }
        catch (ArgumentOutOfRangeException) { threw = true; }
        Check(threw, "a push of two scope bits at once is refused");
    }

    static void OutsideScopes()
    {
        foreach (var kind in Kinds)
        {
            var verdict = MirrorWriteRules.Decide(kind, MirrorWriteScope.None);
            if (kind == MirrorWriteKind.CellReplace || kind == MirrorWriteKind.CellReplaceDisplace)
                Check(verdict == MirrorWriteVerdict.Structural, $"{kind} passes as structure");
            else
                Check(verdict == MirrorWriteVerdict.Block, $"{kind} is dropped outside the scopes (got {verdict})");
        }
        // SimMessages.ReplaceType: 0 None (AddRemoveSubstance, ModifyMass), 1 Replace (ReplaceElement), 2 ReplaceAndDisplace.
        Check(MirrorWriteRules.CellKind(0) == MirrorWriteKind.CellAdd, "ReplaceType.None is an add");
        Check(MirrorWriteRules.CellKind(1) == MirrorWriteKind.CellReplace, "ReplaceType.Replace");
        Check(MirrorWriteRules.CellKind(2) == MirrorWriteKind.CellReplaceDisplace, "ReplaceType.ReplaceAndDisplace");
        Check(MirrorWriteRules.CellKind(7) == MirrorWriteKind.CellAdd, "an unknown replace type is filtered like an add");
    }

    static void CallbackKinds()
    {
        foreach (var kind in Kinds)
            Check(MirrorWriteRules.CallbackOf(kind, -1) == MirrorCallbackKind.None, $"{kind} without a handle has no callback");
        Check(MirrorWriteRules.CallbackOf(MirrorWriteKind.CellAdd, 12) == MirrorCallbackKind.Cell, "AddRemoveSubstance: cell handle");
        Check(MirrorWriteRules.CallbackOf(MirrorWriteKind.CellReplaceDisplace, 3) == MirrorCallbackKind.Cell, "door / tile displace: cell handle");
        Check(MirrorWriteRules.CallbackOf(MirrorWriteKind.Dig, 0) == MirrorCallbackKind.Cell, "dig: cell handle (index 0 is a handle)");
        Check(MirrorWriteRules.CallbackOf(MirrorWriteKind.ConsumeMass, 9) == MirrorCallbackKind.MassConsumed, "consume: mass consumed");
        Check(MirrorWriteRules.CallbackOf(MirrorWriteKind.EmitMass, 9) == MirrorCallbackKind.MassEmitted, "emit: mass emitted");
        Check(MirrorWriteRules.CallbackOf(MirrorWriteKind.Energy, 9) == MirrorCallbackKind.None, "energy has no handle");
    }

    static MirrorPendingCallback Item(int handle, long frame, MirrorCallbackKind kind = MirrorCallbackKind.Cell) =>
        new MirrorPendingCallback { Kind = kind, CallbackIdx = handle, Cell = handle * 3, Frame = frame };

    static void CallbacksExactlyOnce()
    {
        var queue = new MirrorCallbackQueue();
        var delivered = new List<int>();
        long frame = 5;
        for (int h = 1; h <= 4; h++) queue.Enqueue(Item(h, frame));

        // Same frame: nothing yet (the sim would answer at the next native frame).
        Check(queue.Drain(frame, x => { delivered.Add(x.CallbackIdx); return true; }) == 0 && delivered.Count == 0, "nothing in the frame it was dropped in");

        // Next frame: all four, in order; one delivery drops another call (handle 9) that must wait.
        frame++;
        int n = queue.Drain(frame, x =>
        {
            delivered.Add(x.CallbackIdx);
            if (x.CallbackIdx == 2) queue.Enqueue(Item(9, frame));
            return true;
        });
        Check(n == 4 && string.Join(",", delivered) == "1,2,3,4", $"four delivered in order (got {string.Join(",", delivered)})");
        Check(queue.Count == 1, "the handle dropped while draining waits");

        frame++;
        n = queue.Drain(frame, x => { delivered.Add(x.CallbackIdx); return true; });
        Check(n == 1 && delivered[delivered.Count - 1] == 9 && queue.Count == 0, "and comes at the following frame");
        Check(queue.Queued == 5 && queue.Delivered == 5 && queue.Failed == 0 && queue.MaxDepth == 4, "five queued, five delivered");

        var seen = new HashSet<int>(delivered);
        Check(seen.Count == delivered.Count, "no handle delivered twice");
        Check(queue.Drain(frame + 10, x => { delivered.Add(x.CallbackIdx); return true; }) == 0, "an empty queue delivers nothing");
    }

    static void CallbackFailuresAndFlush()
    {
        var queue = new MirrorCallbackQueue();
        queue.Enqueue(Item(1, 1, MirrorCallbackKind.MassConsumed));
        queue.Enqueue(Item(2, 1, MirrorCallbackKind.MassEmitted));
        queue.Enqueue(Item(3, 1));
        int tries = 0;
        queue.Drain(2, x => { tries++; return x.CallbackIdx != 2; }); // handle 2: its owner released it already
        Check(tries == 3 && queue.Delivered == 2 && queue.Failed == 1 && queue.Count == 0, "a released handle counts as failed and is gone");

        // The mirror is switched off: a flush delivers what was dropped in this very frame too.
        queue.Enqueue(Item(4, 7));
        queue.Enqueue(Item(5, 7));
        int flushed = queue.Drain(long.MaxValue, x => true);
        Check(flushed == 2 && queue.Count == 0, "a flush delivers everything");
        queue.Enqueue(Item(6, 8));
        queue.Clear();
        Check(queue.Count == 0, "a level load clears the queue");
    }

    static void StatsAndSamples()
    {
        var stats = new MirrorWriteStats();
        stats.Count(MirrorWriteKind.CellReplace, MirrorWriteVerdict.Allow, MirrorWriteScope.HostCells, false);
        stats.Count(MirrorWriteKind.Dig, MirrorWriteVerdict.Allow, MirrorWriteScope.Structural | MirrorWriteScope.LiveSwap, true);
        stats.Count(MirrorWriteKind.CellReplaceDisplace, MirrorWriteVerdict.Structural, MirrorWriteScope.None, true);
        stats.Count(MirrorWriteKind.ConsumeMass, MirrorWriteVerdict.Block, MirrorWriteScope.None, true);
        stats.Count(MirrorWriteKind.CellAdd, MirrorWriteVerdict.Block, MirrorWriteScope.None, false);
        Check(stats.Allowed[(int)MirrorWriteKind.CellReplace] == 1 && stats.Allowed[(int)MirrorWriteKind.Dig] == 1, "allowed by kind");
        Check(stats.AllowedByScope[MirrorWriteRules.ScopeIndex(MirrorWriteScope.HostCells)] == 1
            && stats.AllowedByScope[MirrorWriteRules.ScopeIndex(MirrorWriteScope.Structural)] == 1
            && stats.AllowedByScope[MirrorWriteRules.ScopeIndex(MirrorWriteScope.LiveSwap)] == 1, "allowed by scope");
        Check(stats.Structural[(int)MirrorWriteKind.CellReplaceDisplace] == 1, "structural pass counted");
        Check(stats.TotalBlocked() == 2 && stats.BlockedWithCallback[(int)MirrorWriteKind.ConsumeMass] == 1, "blocked, one with a callback");

        // Samples: the first 64 blocked calls of a kind, then every 1024th.
        var s2 = new MirrorWriteStats();
        int sampled = 0;
        for (int i = 0; i < 3000; i++)
        {
            s2.Count(MirrorWriteKind.Energy, MirrorWriteVerdict.Block, MirrorWriteScope.None, false);
            if (s2.ShouldSample(MirrorWriteKind.Energy)) sampled++;
        }
        Check(sampled == 64 + 2, $"64 + every 1024th sampled (got {sampled})");

        for (int i = 0; i < MirrorWriteStats.MaxCallers + 10; i++) s2.AddCaller("Caller" + i);
        s2.AddCaller("Caller0");
        Check(s2.BlockedCallers.Count == MirrorWriteStats.MaxCallers + 1, "caller names are capped (plus one bucket for the rest)");
        Check(s2.BlockedCallers["Caller0"] == 2 && s2.BlockedCallers["(other)"] == 10, "known names keep counting, the rest goes to (other)");
        s2.Reset();
        Check(s2.TotalBlocked() == 0 && s2.BlockedCallers.Count == 0, "reset");
    }
}
