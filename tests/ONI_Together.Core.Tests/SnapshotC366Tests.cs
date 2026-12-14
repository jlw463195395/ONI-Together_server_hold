using System.Collections.Generic;
using System.Linq;
using System.Text;
using Shared.Diagnostics;
using Shared.OxySync;
using Shared.Sync;
using Shared.Time;

/// <summary>Fixes from the first live sync snapshot (live_c366_1653, docs/progress/2026-12-14-snapshot-c366.md).</summary>
static class SnapshotC366Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("clock: the c366 client 125 s ahead is rewound to the host's time of day", ClockRewindsC366Lead),
        ("clock: small leads hold, cross-cycle leads hold until large", ClockHoldsSmallLeads),
        ("clock: behind still nudges or snaps forward, dead band does nothing", ClockForwardUnchanged),
        ("clock: hold budget spends the lead and is replaced by each sample", ClockHoldBudgetSpends),
        ("clock: sample filter drops stale and half-updated samples", ClockSampleFilter),
        ("netid collision: the building without the id by right moves to its own", NetIdCollisionDecides),
        ("storage step watch flags storages that crossed a mass step", StorageStepWatchFlags),
        ("digest schedule: urgent chunks skip the settle delay that busy chunks never pass", DigestScheduleUrgent),
        ("snapshot view: G records round-trip and pick the client's subscriptions", ViewRecordsRoundTrip),
        ("snapshot diff: SyncVars and visual states out of view are counted apart", DiffSplitsOutOfView),
        ("snapshot diff: without a subscription list the active world stands in", DiffApproximatesView),
        ("snapshot diff: storage drift inside the mass step is listed apart", DiffStorageDrift),
        ("snapshot report: clock lead in the summary and the top categories", ReportClockLead),
        ("snapshot report: chore helpers and untraced objects get honest origins", ReportOrigins),
    };

    // --- clock ---

    private static void ClockRewindsC366Lead()
    {
        // Host GameTimeSyncer sample (366, 89.383); client-3's clock at 219814.52 = cycle 366 + 214.52 s.
        var c = ClientClockCorrection.Decide(366, 89.383f, 366, 214.52f);
        Check.Equal(ClockCorrectionKind.Rewind, c.Kind);
        Check.Equal(366, c.TargetCycle);
        Check.True(System.Math.Abs(c.TargetCycleTime - 89.383f) < 0.001f);
        Check.Equal(ClockCorrectionKind.Rewind, ClientClockCorrection.Decide(366, 89.383f, 366, 251.22f).Kind);
    }

    private static void ClockHoldsSmallLeads()
    {
        var hold = ClientClockCorrection.Decide(100, 300f, 100, 300.5f);
        Check.Equal(ClockCorrectionKind.Hold, hold.Kind);
        Check.True(System.Math.Abs(hold.HoldSeconds - 0.5f) < 0.001f);
        // The client already crossed into the next cycle 5 s early: hold (do not fire NewDay twice).
        var cross = ClientClockCorrection.Decide(100, 597f, 101, 2f);
        Check.Equal(ClockCorrectionKind.Hold, cross.Kind);
        Check.True(System.Math.Abs(cross.HoldSeconds - 5f) < 0.01f);
        // A large cross-cycle lead is rewound anyway.
        var far = ClientClockCorrection.Decide(100, 590f, 101, 100f);
        Check.Equal(ClockCorrectionKind.Rewind, far.Kind);
        Check.Equal(100, far.TargetCycle);
    }

    private static void ClockForwardUnchanged()
    {
        Check.Equal(ClockCorrectionKind.None, ClientClockCorrection.Decide(5, 100f, 5, 100.04f).Kind);
        Check.Equal(ClockCorrectionKind.None, ClientClockCorrection.Decide(5, 100.04f, 5, 100f).Kind);
        var nudge = ClientClockCorrection.Decide(5, 100.5f, 5, 100f);
        Check.Equal(ClockCorrectionKind.Nudge, nudge.Kind);
        Check.True(System.Math.Abs(nudge.TargetTime - (5 * 600.0 + 100.25)) < 0.001);
        var snap = ClientClockCorrection.Decide(5, 110f, 5, 100f);
        Check.Equal(ClockCorrectionKind.SnapForward, snap.Kind);
        Check.True(System.Math.Abs(snap.TargetTime - 3110.0) < 0.001);
        Check.Equal(ClockCorrectionKind.SnapForward, ClientClockCorrection.Decide(6, 0.01f, 5, 599.99f).Kind);
    }

    private static void ClockHoldBudgetSpends()
    {
        var budget = new ClockHoldBudget();
        budget.Apply(ClientClockCorrection.Decide(1, 10f, 1, 10.5f));
        Check.True(System.Math.Abs(budget.Remaining - 0.5f) < 0.001f);
        Check.True(budget.Consume(0.2f) == 0f);
        Check.True(System.Math.Abs(budget.Consume(0.4f) - 0.1f) < 0.001f);
        Check.True(budget.Remaining == 0f);
        Check.True(budget.Consume(0.3f) == 0.3f);
        budget.Apply(ClientClockCorrection.Decide(1, 10f, 1, 10.5f));
        budget.Apply(ClientClockCorrection.Decide(1, 10.3f, 1, 10f)); // a later sample says behind: debt cleared
        Check.True(budget.Remaining == 0f);
        budget.Apply(new ClockCorrection(ClockCorrectionKind.Hold, 0, 0, 0f, 500f));
        Check.True(budget.Remaining == ClockHoldBudget.MaxHoldSeconds);
    }

    private static void ClockSampleFilter()
    {
        var f = new HostClockSampleFilter();
        Check.True(f.Accept(366, 599.8f, 100.0));
        Check.False(f.Accept(366, 599.5f, 100.1)); // older sample arriving late
        Check.False(f.Accept(367, 599.8f, 100.2)); // new cycle with the old time of day: 600 s ahead
        Check.False(f.Accept(366, 0.1f, 100.3)); // old cycle with the new time of day: 600 s behind
        Check.True(f.Accept(367, 0.4f, 100.4));
        Check.True(f.Accept(367, 0.4f, 105.0)); // paused: the same sample again
        Check.True(f.Accept(367, 30f, 115.0)); // 10 s at speed 3
        Check.False(f.Accept(-1, 1f, 116.0));
        // A host that really went back (no reload on this client) is taken after a few samples in a row.
        int accepted = 0;
        for (int i = 0; i < HostClockSampleFilter.AcceptAfterRejections; i++)
            if (f.Accept(300, 10f + i, 120.0 + i)) accepted++;
        Check.Equal(1, accepted);
        Check.True(f.Accept(300, 16f, 126.0));
        f.Reset();
        Check.True(f.Accept(1, 1f, 0.0));
    }

    // --- registry / storage reconciliation ---

    private static void NetIdCollisionDecides()
    {
        var taken = new HashSet<int> { 100 };
        // c366: GasConduit holds -1649264354 by right, LiquidConduit carries it wrongly.
        Check.Equal(NetIdCollisionFix.MoveOther, NetIdCollisionRule.Decide(100, 100, 200, taken.Contains));
        // The wrong one was found first: it leaves, the owner is promoted.
        Check.Equal(NetIdCollisionFix.MoveHolder, NetIdCollisionRule.Decide(100, 200, 100, taken.Contains));
        // Replaced in place: both own it by right; neither owns it: nothing to decide.
        Check.Equal(NetIdCollisionFix.None, NetIdCollisionRule.Decide(100, 100, 100, taken.Contains));
        Check.Equal(NetIdCollisionFix.None, NetIdCollisionRule.Decide(100, 300, 200, taken.Contains));
        taken.Add(200);
        Check.Equal(NetIdCollisionFix.None, NetIdCollisionRule.Decide(100, 100, 200, taken.Contains));
        Check.Equal(NetIdCollisionFix.None, NetIdCollisionRule.Decide(100, 100, 0, taken.Contains));
    }

    private static ulong Sig(int holder, params (int Id, float Kg)[] items)
    {
        ulong s = 0;
        foreach (var (id, kg) in items) s ^= StorageDigest.Item(holder, 0, id, 7, kg);
        return s;
    }

    private static void StorageStepWatchFlags()
    {
        var w = new StorageStepWatch<string>(20);
        w.Begin();
        Check.False(w.Observe("farm", Sig(1, (10, 20.008f)), 0));
        Check.False(w.Observe("still", Sig(2, (11, 1f)), 0));
        w.End();
        w.Begin();
        Check.False(w.Observe("farm", Sig(1, (10, 19.5f)), 2)); // same step as 20.008: nothing to send
        Check.True(w.Observe("still", Sig(2, (11, 3f)), 2));
        w.End();
        w.Begin();
        Check.True(w.Observe("farm", Sig(1, (10, 16.554f)), 4)); // the c366 farm: step 18 -> 17
        Check.False(w.Observe("still", Sig(2, (11, 9f)), 4)); // changed again within 20 s: waits
        w.End();
        w.Begin();
        Check.True(w.Observe("still", Sig(2, (11, 9f)), 22)); // not lost: marked once the interval is over
        w.End();
        w.Begin();
        Check.False(w.Observe("farm", Sig(1, (10, 16.554f)), 24));
        w.End(); // "still" was not seen: forgotten
        Check.Equal(1, w.Tracked);
        w.Begin();
        Check.False(w.Observe("still", Sig(2, (11, 50f)), 26)); // seen again: new, not a change
        Check.Equal(3L, w.Changes);
    }

    private static void DigestScheduleUrgent()
    {
        var s = new DigestSchedule(100, 2);
        var batch = new List<int>();
        for (int t = 0; t < 10; t++)
        {
            s.MarkChanged(42, t); // a pump storing every second never settles: only the map walk reaches it
            s.Next(8, t + 0.5, batch);
            Check.True(s.Pending >= 1);
        }
        s.MarkUrgent(42);
        s.MarkUrgent(7);
        s.MarkUrgent(500); // outside the map: ignored
        s.Next(8, 20, batch);
        Check.Equal(7, batch[0]);
        Check.Equal(42, batch[1]);
        Check.Equal(8, batch.Count);
        s.Next(8, 21, batch);
        Check.False(batch.Take(2).SequenceEqual(new[] { 7, 42 }));
        // Urgent chunks never take the walk's quarter.
        for (int i = 0; i < 20; i++) s.MarkUrgent(i);
        s.Next(8, 30, batch);
        Check.Equal(8, batch.Count);
        Check.True(batch.Take(6).SequenceEqual(new[] { 0, 1, 2, 3, 4, 5 }));
        // Nor crowd out a settled change (a building finished in chunk 60): half of the changed budget first.
        s.MarkChanged(60, 30);
        s.Next(8, 40, batch);
        Check.True(batch.Take(6).SequenceEqual(new[] { 6, 7, 8, 60, 9, 10 }));
    }

    // --- snapshot diagnostics ---

    private const int Width = 1978;

    private static int Group(int world, int cell) => InterestGroupIds.ForCell(world, cell % Width, cell / Width, 16);

    private static (SyncSnapshotDump Host, SyncSnapshotDump Client) Pair()
    {
        SyncSnapshotDump Make(string name)
        {
            var d = new SyncSnapshotDump();
            d.Header["name"] = name;
            d.Header["grid"] = Width + "x411";
            d.Header["time"] = "219689.52";
            d.Entities.Add(new EntityRecord { NetId = 1, Instance = 1, Prefab = "BatteryMedium", Cell = 100 * Width + 100, World = 4, Kind = "building", Mass = 200f });
            d.Entities.Add(new EntityRecord { NetId = 2, Instance = 2, Prefab = "ForestTreeBranch", Cell = 300 * Width + 30, World = 0, Kind = "plant", Mass = 1f });
            var t1 = new SnapshotState { NetId = 1, Instance = 1, Prefab = "BatteryMedium" };
            t1.Fields["m.BatteryMediumComplete.meter"] = "meter@0.5";
            d.States.Add(t1);
            var t2 = new SnapshotState { NetId = 2, Instance = 2, Prefab = "ForestTreeBranch" };
            t2.Fields["anim"] = "branch_a_grow";
            t2.Fields["owner"] = "Meep";
            d.States.Add(t2);
            d.SyncVars.Add(new SnapshotSyncVar { NetId = 1, Type = "BatterySyncer", BehaviourId = 3, Group = Group(4, 100 * Width + 100), Field = "_joulesAvailable", Value = "4945" });
            d.SyncVars.Add(new SnapshotSyncVar { NetId = 2, Type = "StatusItemsSyncer", BehaviourId = 4, Group = Group(0, 300 * Width + 30), Field = "_statusBlob", Value = "bytes:1:aa" });
            d.SyncVars.Add(new SnapshotSyncVar { NetId = 9, Type = "VitalStatsSyncer", BehaviourId = 5, Group = -1, Field = "_syncedVitals", Value = "bytes:2:bb" });
            return d;
        }
        var host = Make("host");
        var client = Make("client-3");
        client.Header["playerId"] = "3";
        client.Header["activeWorld"] = "4";
        client.Header["time"] = "219814.52";
        client.States[0].Fields["m.BatteryMediumComplete.meter"] = "meter@0.4";
        client.States[1].Fields["anim"] = "branch_a_idle_full";
        client.States[1].Fields["owner"] = "Bob";
        client.SyncVars[0].Value = "4312";
        client.SyncVars[1].Value = "null";
        client.SyncVars[2].Value = "bytes:2:cc";
        return (host, client);
    }

    private static string Text(SyncSnapshotDump d)
    {
        var sb = new StringBuilder();
        SyncSnapshotFormat.Write(sb, d);
        return sb.ToString();
    }

    private static void ViewRecordsRoundTrip()
    {
        var (host, client) = Pair();
        host.Views["3"] = new SortedSet<int> { Group(4, 100 * Width + 100), Group(4, 101 * Width + 117) };
        host.Views["4"] = new SortedSet<int>();
        var back = SyncSnapshotFormat.Parse(Text(host));
        Check.Equal(0, back.BadLines);
        Check.Equal(2, back.Views["3"].Count);
        Check.Equal(0, back.Views["4"].Count);
        var view = SyncSnapshotView.For(back, client);
        Check.True(view.Exact);
        Check.True(view.CoversCell(4, 100 * Width + 100));
        Check.False(view.CoversCell(4, 200 * Width + 100));
        Check.True(view.Covers(-1));
        Check.Equal(Width, SyncSnapshotView.GridWidthOf("1978x411"));
    }

    private static void DiffSplitsOutOfView()
    {
        var (host, client) = Pair();
        host.Views["3"] = new SortedSet<int> { Group(4, 100 * Width + 100) };
        host.States[0].Fields["m.DoorComplete_fg"] = "closed@0"; // playback time, not a level
        client.States[0].Fields["m.DoorComplete_fg"] = "closed@2.97";
        Check.True(SyncSnapshotDiff.SamePlayback("m.DoorComplete_fg", "closed@0", "closed@2.97"));
        Check.False(SyncSnapshotDiff.SamePlayback("m.BatteryMediumComplete.meter", "meter@0.65", "meter@0.9"));
        Check.False(SyncSnapshotDiff.SamePlayback("m.SolidTransferArmComplete.arm", "arm@0.1", "arm@0.5"));
        Check.False(SyncSnapshotDiff.SamePlayback("m.ReefGeneratorComplete_fg", "exhale_loop@0", "inhale_loop@40"));
        Check.False(SyncSnapshotDiff.SamePlayback("anim", "closed@0", "closed@1"));
        var r = SyncSnapshotDiff.Compare(host, client);
        // In view: the battery's SyncVar and meter, and the broadcast vitals.
        Check.Equal(2, r.SyncVars.Count);
        Check.True(r.SyncVars.Any(d => d.Prefab == "BatterySyncer"));
        Check.Equal(1, r.SyncVarsOutOfView);
        Check.Equal(1, r.SyncVarsOutOfViewByType["StatusItemsSyncer._statusBlob"]);
        // The branch's anim is out of view; its owner (sent by packets everywhere) still counts.
        Check.True(r.States.Any(d => d.Field == "m.BatteryMediumComplete.meter"));
        Check.True(r.States.Any(d => d.Field == "owner"));
        Check.False(r.States.Any(d => d.Field == "anim"));
        Check.Equal(1, r.StatesOutOfView);
        Check.Equal(1, r.StatesOutOfViewByField["anim"]);
    }

    private static void DiffApproximatesView()
    {
        var (host, client) = Pair();
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.False(r.View.Exact);
        Check.Equal(4, r.View.ActiveWorld);
        Check.Equal(1, r.SyncVarsOutOfView); // w0's status blob
        Check.Equal(2, r.SyncVars.Count);
        client.Header.Remove("activeWorld");
        var all = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(0, all.SyncVarsOutOfView);
        Check.Equal(3, all.SyncVars.Count);
    }

    private static void DiffStorageDrift()
    {
        var (host, client) = Pair();
        host.Storages.Add(new SnapshotStorage { Holder = 50, HolderPrefab = "HydroponicFarm", Index = 0, Cell = 10, World = 4, Count = 2, Mass = 21f, Items = "Dirt#1:16.554;DirtyWater#2:4.977" });
        client.Storages.Add(new SnapshotStorage { Holder = 50, HolderPrefab = "HydroponicFarm", Index = 0, Cell = 10, World = 4, Count = 2, Mass = 25f, Items = "Dirt#1:20.008;DirtyWater#2:4.883" });
        host.Storages.Add(new SnapshotStorage { Holder = 51, HolderPrefab = "HydroponicFarm", Index = 0, Cell = 11, World = 4, Count = 1, Mass = 9f, Items = "Dirt#3:9" });
        client.Storages.Add(new SnapshotStorage { Holder = 51, HolderPrefab = "HydroponicFarm", Index = 0, Cell = 11, World = 4, Count = 1, Mass = 9.5f, Items = "Dirt#3:9.5" });
        // An empty chunk the host keeps for reuse is no difference.
        host.Storages.Add(new SnapshotStorage { Holder = 52, HolderPrefab = "WashSink", Index = 0, Cell = 12, World = 0, Count = 2, Mass = 10f, Items = "DirtyWater#4:0;Water#5:10" });
        client.Storages.Add(new SnapshotStorage { Holder = 52, HolderPrefab = "WashSink", Index = 0, Cell = 12, World = 0, Count = 1, Mass = 10f, Items = "Water#5:10" });
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(3, r.StoragesCompared);
        Check.Equal(1, r.Storages.Count); // 16.554 vs 20.008 crosses a step: the reconciliation should have fixed it
        Check.Equal("content", r.Storages[0].Kind);
        Check.Equal(1, r.StorageDrift.Count);
        Check.Equal("drift", r.StorageDrift[0].Kind);
        // A pile that grew by a kilogram stays out of the top categories.
        host.Entities.Add(new EntityRecord { NetId = 77, Instance = 77, Prefab = "ToxicSand", Cell = 5, World = 4, Kind = "item", Mass = 67.2f });
        client.Entities.Add(new EntityRecord { NetId = 77, Instance = 77, Prefab = "ToxicSand", Cell = 5, World = 4, Kind = "item", Mass = 66.2f });
        var m = SyncSnapshotDiff.Compare(host, client);
        Check.Equal(1, m.MassWithinStep);
        Check.False(SyncSnapshotReport.TopCategories(m, 50).Any(kv => kv.Key.Contains("ToxicSand")));
    }

    private static void ReportClockLead()
    {
        var (host, client) = Pair();
        var r = SyncSnapshotDiff.Compare(host, client);
        Check.True(r.ClockLeadSeconds.HasValue && System.Math.Abs(r.ClockLeadSeconds.Value - 125.0) < 0.001);
        string summary = SyncSnapshotReport.Summary(r);
        Check.True(summary.StartsWith("client=client-3 missingOnClient=0", System.StringComparison.Ordinal));
        Check.True(summary.Contains(" clockLead=+125.00s "));
        Check.True(summary.Contains(" syncVarOutOfView=1 "));
        var top = SyncSnapshotReport.TopCategories(r, 3);
        Check.Equal("clock client ahead (s)", top[0].Key);
        Check.Equal(125, top[0].Value);
        var lines = SyncSnapshotReport.Format(r, host, client, 10);
        Check.True(lines.Any(l => l.StartsWith("  clock: client +125.00 s", System.StringComparison.Ordinal)));
        Check.True(lines.Any(l => l.StartsWith("  view: approximate", System.StringComparison.Ordinal)));
    }

    private static void ReportOrigins()
    {
        var host = new[] { new EntityRecord { NetId = 5, Instance = 5, Prefab = "RepairableStorageProxy", Cell = 1, Kind = "other" } };
        var client = new[]
        {
            new EntityRecord { NetId = 6, Instance = 6, Prefab = "SleepLocator", Cell = 2, Kind = "other" },
            new EntityRecord { NetId = 7, Instance = 7, Prefab = "Algae", Cell = 3, Kind = "item", Mass = 5.9f },
        };
        var report = EntityDiff.Compare(host, client);
        Check.Equal("invisible chore helper on the client only (chore monitors make them locally)", report.Entries.Single(e => e.Prefab == "SleepLocator").Origin);
        Check.Equal("no journal to trace (snapshot)", report.Entries.Single(e => e.Prefab == "Algae").Origin);
        Check.True(report.Entries.Single(e => e.Prefab == "RepairableStorageProxy").Helper); // a repair chore's box, host only
        Check.Equal(1, report.Divergent);
        var lines = EntityOrigin.Format(report, 10);
        int helper = lines.FindIndex(l => l.Contains("PREFAB SleepLocator"));
        int algae = lines.FindIndex(l => l.Contains("PREFAB Algae"));
        Check.True(algae >= 0 && helper > algae); // real divergences first
    }
}
