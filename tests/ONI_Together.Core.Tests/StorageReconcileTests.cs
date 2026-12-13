using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Diagnostics;
using Shared.Sync;

/// <summary>Host-authoritative storage contents (Shared/Sync/StorageReconcile.cs) and the per-storage diff.</summary>
static class StorageReconcileTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("storage digest: same contents in any order give the same digest", DigestIgnoresOrder),
        ("storage digest: holder, storage index, NetId, prefab and mass step all count", DigestSeesEveryField),
        ("storage digest: mass inside one step does not flag, empty chunks are left out", DigestMassStepAndEmpty),
        ("storage plan: matching contents only update values", PlanMatchingUpdates),
        ("storage plan: a missing host item is spawned, an extra local one removed first", PlanSpawnAndRemove),
        ("storage plan: a local stack of the same prefab adopts the host NetId", PlanAdopts),
        ("storage plan: a host NetId the client has elsewhere is moved in", PlanMovesIn),
        ("storage plan: same NetId as another prefab is replaced", PlanReplacesWrongPrefab),
        ("storage plan: an item the host lists in another storage stays for that storage", PlanLeavesClaimedItems),
        ("storage plan: two host stacks of one prefab keep the local one and add one", PlanTwoStacks),
        ("storage plan: host items without a NetId adopt or spawn", PlanUnidentifiedHostItems),
        ("storage plan: a local item drained to zero mass under a host NetId is refilled, not respawned", PlanRefillsDrained),
        ("correction budget: a frame always takes its first storage, then stays within budget", BudgetPerFrame),
        ("entity diff: stored differences are listed per storage", DiffGroupsByStorage),
        ("entity diff: stored mass counts only beyond the mass step", DiffStoredMassBeyondStep),
        ("entity diff: locators and empty chunks are not internal", DiffHelpersAndEmpty),
        ("storage backoff: working storages in a chunk prevent unresolved-holder blackout", BackoffIgnoredWhenChunkMakesProgress),
        ("storage backoff: unresolved-only chunk backs off at threshold and resets counter", BackoffTriggersAndResetsAtThreshold),
        ("storage backoff: zero unresolved holders resets failure streak", BackoffResetsOnCleanBatch),
        ("anim sync throttle: fast wilt1->grow transition is not swallowed", AnimThrottleDoesNotSwallowFastReversal),
    };

    private static ChunkDigest Digest(params (int holder, int index, int id, int prefab, float mass)[] items)
    {
        var d = default(ChunkDigest);
        foreach (var i in items) d.Add(StorageDigest.Item(i.holder, i.index, i.id, i.prefab, i.mass));
        return d;
    }

    private static void DigestIgnoresOrder()
    {
        var a = Digest((7, 0, 100, 11, 5f), (7, 1, 101, 12, 200f), (8, 0, 102, 11, 1f));
        var b = Digest((8, 0, 102, 11, 1f), (7, 0, 100, 11, 5f), (7, 1, 101, 12, 200f));
        True(a.Equals(b));
        Equal(3, a.Count);
    }

    private static void DigestSeesEveryField()
    {
        ulong baseline = StorageDigest.Item(7, 0, 100, 11, 5f);
        True(baseline != StorageDigest.Item(8, 0, 100, 11, 5f));
        True(baseline != StorageDigest.Item(7, 1, 100, 11, 5f));
        True(baseline != StorageDigest.Item(7, 0, 101, 11, 5f));
        True(baseline != StorageDigest.Item(7, 0, 100, 12, 5f));
        True(baseline != StorageDigest.Item(7, 0, 100, 11, 50f));
        // A stored item never collides with a loose item's entry of the same numbers.
        True(baseline != EntityDigest.Item(100, 11, 7, 5f));
    }

    private static void DigestMassStepAndEmpty()
    {
        Equal(StorageDigest.Item(7, 0, 100, 11, 100f), StorageDigest.Item(7, 0, 100, 11, 104f));
        True(StorageDigest.SameStep(100f, 104f));
        True(!StorageDigest.SameStep(100f, 150f));
        True(StorageDigest.Counts(0.0001f));
        True(!StorageDigest.Counts(0f));
        True(!StorageDigest.Counts(-1f));
        True(!StorageDigest.Counts(float.NaN));
    }

    private static StoredItemFacts F(int id, int prefab, float mass = 1f) => new StoredItemFacts(id, prefab, mass);

    private static List<StorageStep> Plan(StoredItemFacts[] host, StoredItemFacts[] local, int[]? elsewhere = null, int[]? claimed = null) =>
        StoragePlanner.Plan(host, local, id => elsewhere != null && elsewhere.Contains(id), id => claimed != null && claimed.Contains(id));

    private static string Kinds(List<StorageStep> steps) => string.Join(",", steps.Select(s => s.Kind.ToString()));

    private static void PlanMatchingUpdates()
    {
        var steps = Plan(new[] { F(1, 11, 5f), F(2, 12) }, new[] { F(2, 12), F(1, 11, 4f) });
        Equal("Update,Update", Kinds(steps));
        Equal(0, StorageDigest.HeavySteps(steps));
        Equal(1, steps.Single(s => s.Host == 0).Local);
    }

    private static void PlanSpawnAndRemove()
    {
        // 188: ZincOre the host's dupes delivered to a rock crusher; a client-made chunk the host does not have.
        var steps = Plan(new[] { F(1, 11), F(2, 13) }, new[] { F(1, 11), F(9, 14) });
        Equal("Remove,Update,Spawn", Kinds(steps));
        Equal(1, steps[0].Local);
        Equal(1, steps[2].Host);
        Equal(2, StorageDigest.HeavySteps(steps));
    }

    private static void PlanAdopts()
    {
        // Both sides filled a toilet's water chunk on their own: the client's takes the host's NetId instead of being rebuilt.
        var steps = Plan(new[] { F(1, 11, 5f) }, new[] { F(9, 11, 4.5f) });
        Equal("Adopt", Kinds(steps));
        Equal(0, steps[0].Host);
        Equal(0, steps[0].Local);
        Equal(0, StorageDigest.HeavySteps(steps));
    }

    private static void PlanMovesIn()
    {
        // The client still has the item lying where the dupe picked it up, or in the fabricator's other storage.
        var steps = Plan(new[] { F(1, 11) }, new StoredItemFacts[0], elsewhere: new[] { 1 });
        Equal("MoveIn", Kinds(steps));
        // ... and a local item of the same prefab is not adopted for it then.
        steps = Plan(new[] { F(1, 11) }, new[] { F(9, 11) }, elsewhere: new[] { 1 });
        Equal("Remove,MoveIn", Kinds(steps));
    }

    private static void PlanReplacesWrongPrefab()
    {
        var steps = Plan(new[] { F(1, 11) }, new[] { F(1, 12) });
        Equal("Remove,Spawn", Kinds(steps));
    }

    private static void PlanLeavesClaimedItems()
    {
        // Fabricator: the host moved item 5 from the input to the build storage; the input's pass must not delete it.
        var steps = Plan(new StoredItemFacts[0], new[] { F(5, 11) }, claimed: new[] { 5 });
        Equal(0, steps.Count);
        // Nor is it adopted for a host item of the same prefab in this storage.
        steps = Plan(new[] { F(1, 11) }, new[] { F(5, 11) }, claimed: new[] { 5 });
        Equal("Spawn", Kinds(steps));
    }

    private static void PlanTwoStacks()
    {
        var steps = Plan(new[] { F(1, 11, 16f), F(2, 11, 2.7f) }, new[] { F(1, 11, 18.7f) });
        Equal("Update,Spawn", Kinds(steps));
        Equal(1, steps[1].Host);
    }

    private static void PlanRefillsDrained()
    {
        // 188 (scenario_storage): Desalinator Water 4.65 kg on the host, the client's chunk drained to 0 kg by its own
        // conduit dispenser. The digest leaves it out; the state must refill it, not try a second object under its NetId.
        var hostIds = new HashSet<int> { 1, 2 };
        True(StorageDigest.RefillsDrained(0f, 1, hostIds));
        True(!StorageDigest.RefillsDrained(0f, 3, hostIds));
        True(!StorageDigest.RefillsDrained(0.5f, 1, hostIds));
        True(!StorageDigest.RefillsDrained(0f, 0, new HashSet<int> { 0 }));
        True(!StorageDigest.RefillsDrained(0f, 1, null!));
        var steps = Plan(new[] { F(1, 11, 4.65f), F(2, 12) }, new[] { F(1, 11, 0f), F(2, 12) });
        Equal("Update,Update", Kinds(steps));
        Equal(0, StorageDigest.HeavySteps(steps));
    }

    private static void PlanUnidentifiedHostItems()
    {
        var steps = Plan(new[] { F(0, 11), F(0, 12) }, new[] { F(9, 11) });
        Equal("Adopt,Spawn", Kinds(steps));
    }

    private static void BudgetPerFrame()
    {
        var budget = new CorrectionBudget(24);
        True(budget.TryTake(40)); // the first storage of a frame always goes, however big
        True(!budget.TryTake(1));
        budget.NewFrame();
        True(budget.TryTake(20));
        True(budget.TryTake(4));
        True(!budget.TryTake(1));
        True(budget.TryTake(0) || budget.Used == 24);
        Throws(() => new CorrectionBudget(0));
    }

    private static EntityRecord S(int id, string prefab, int holder, int index, float mass, string holderPrefab = "RockCrusher") =>
        new EntityRecord { NetId = id, Instance = id, Prefab = prefab, Cell = 500, Kind = "stored", Mass = mass, Holder = holder, StorageIndex = index, HolderPrefab = holderPrefab };

    private static void DiffGroupsByStorage()
    {
        var host = new[] { S(1, "ZincOre", 7, 0, 100f), S(2, "ZincOre", 7, 0, 200f), S(3, "Sand", 7, 2, 50f), S(4, "Water", 8, 0, 5f, "FlushToilet") };
        var client = new[] { S(3, "Sand", 7, 2, 50f), S(9, "Water", 8, 0, 5f, "FlushToilet"), S(10, "DirtyWater", 8, 0, 1f, "FlushToilet") };
        var report = EntityDiff.Compare(host, client);
        Equal(3, report.Internal);
        Equal(0, report.Divergent);
        Equal(1, report.StoredIdMismatch);
        var groups = EntityDiff.ByStorage(report);
        Equal(2, groups.Count);
        Equal("FlushToilet#8:0", groups[0].Key); // two each: ties go by name
        Equal("RockCrusher#7:0", groups[1].Key);
        Equal(2, groups[1].Count());
        var lines = EntityOrigin.FormatStorages(report, 10);
        Equal(2, lines.Count);
        True(lines[1].StartsWith("  STORAGE RockCrusher#7:0 hostOnly=2 clientOnly=0", StringComparison.Ordinal));
        True(lines[0].Contains("-DirtyWater#10 1kg") && lines[0].Contains("=Water#4/9"));
        True(EntityOrigin.Format(report, 0)[0].Contains(" storedId=1 storedMass=0 helpers=0 emptyStored=0"));
    }

    private static void DiffStoredMassBeyondStep()
    {
        var report = EntityDiff.Compare(new[] { S(1, "Water", 8, 0, 100f), S(2, "Algae", 8, 1, 10f) },
            new[] { S(1, "Water", 8, 0, 104f), S(2, "Algae", 8, 1, 30f) });
        Equal(2, report.Count(EntityDiffKind.MassMismatch));
        Equal(1, report.StoredMassMismatch);
        Equal("RockCrusher#8:1", EntityDiff.ByStorage(report).Single().Key);
    }

    private static void DiffHelpersAndEmpty()
    {
        var locator = new EntityRecord { NetId = 30, Instance = 30, Prefab = "SleepLocator", Cell = 9, Kind = "other" };
        var report = EntityDiff.Compare(new[] { S(1, "DirtyWater", 8, 0, 0f, "WashSink") }, new[] { locator });
        Equal(0, report.Internal);
        Equal(0, report.Divergent);
        Equal(1, report.Helpers);
        Equal(1, report.EmptyStored);
        Equal(0, EntityDiff.ByStorage(report).Count);
    }

    private static void BackoffIgnoredWhenChunkMakesProgress()
    {
        // Chunk 1684 scenario: 1 transient unresolved construction site alongside 16 live HydroponicFarm tiles
        // updating Ethanol must NEVER blackhole the chunk for 60s.
        StorageBackoffRules.EvaluateBatch(2, unresolvedCount: 1, appliedAnyChange: true, out int nextFails, out bool shouldBackoff);
        Equal(0, nextFails);
        True(!shouldBackoff);
    }

    private static void BackoffTriggersAndResetsAtThreshold()
    {
        StorageBackoffRules.EvaluateBatch(0, unresolvedCount: 2, appliedAnyChange: false, out int f1, out bool b1);
        Equal(1, f1); True(!b1);
        StorageBackoffRules.EvaluateBatch(f1, unresolvedCount: 1, appliedAnyChange: false, out int f2, out bool b2);
        Equal(2, f2); True(!b2);
        StorageBackoffRules.EvaluateBatch(f2, unresolvedCount: 1, appliedAnyChange: false, out int f3, out bool b3);
        Equal(0, f3); True(b3); // backed off AND reset so post-backoff recovery gets fresh retries
    }

    private static void BackoffResetsOnCleanBatch()
    {
        StorageBackoffRules.EvaluateBatch(2, unresolvedCount: 0, appliedAnyChange: false, out int nextFails, out bool shouldBackoff);
        Equal(0, nextFails);
        True(!shouldBackoff);
    }

    private static void AnimThrottleDoesNotSwallowFastReversal()
    {
        const int wiltKey = 101;
        const int growKey = 202;
        // First observation always sends.
        True(AnimSyncThrottleRules.ShouldSendActivityChange(false, 0, wiltKey, now: 10.0, lastSentTime: 0.0, minInterval: 2.0));
        // Reversal within 2.0s is deferred (caller must NOT overwrite lastSentActivityKey!).
        True(!AnimSyncThrottleRules.ShouldSendActivityChange(true, wiltKey, growKey, now: 11.0, lastSentTime: 10.0, minInterval: 2.0));
        // Once minInterval elapses, because lastSentActivityKey remained wiltKey, growKey immediately sends!
        True(AnimSyncThrottleRules.ShouldSendActivityChange(true, wiltKey, growKey, now: 12.1, lastSentTime: 10.0, minInterval: 2.0));
        // Same key after committing does not re-trigger fast path.
        True(!AnimSyncThrottleRules.ShouldSendActivityChange(true, growKey, growKey, now: 15.0, lastSentTime: 12.1, minInterval: 2.0));
    }

    private static void Throws(System.Action action)
    {
        try { action(); }
        catch (ArgumentOutOfRangeException) { return; }
        throw new InvalidOperationException("expected ArgumentOutOfRangeException");
    }

    private static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    private static void True(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }
}
