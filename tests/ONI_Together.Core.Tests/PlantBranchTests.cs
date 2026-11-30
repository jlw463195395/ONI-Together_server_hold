using System.Collections.Generic;
using Shared.Sync;

/// <summary>Host-grown branches on clients (Shared/Sync/PlantBranchSlots.cs).</summary>
static class PlantBranchTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("branch slot: the offset from the trunk cell picks the slot", SlotFromOffsets),
        ("branch slot: a cell off the trunk's offsets has no slot", NoSlotOffTheTrunk),
        ("branch report: a branch the client knows is only updated", KnownBranchIsUpdated),
        ("branch report: no trunk yet waits, then gives up", MissingTrunkWaitsThenGivesUp),
        ("branch report: grown in the trunk's free slot", FreeSlotSpawns),
        ("branch report: a slot filled from the save adopts the host id", FilledSlotAdopts),
        ("branch report: a mismatch with the trunk creates nothing", MismatchRejects),
        ("branch growth: clients never grow branches themselves", OnlyHostGrows),
    };

    // ForestTreeConfig.BRANCH_OFFSETS (U60-764961): left side bottom to top, top row, right side top to bottom.
    private static readonly List<(int X, int Y)> ForestOffsets = new List<(int X, int Y)>
    {
        (-1, 0), (-1, 1), (-1, 2), (0, 2), (1, 2), (1, 1), (1, 0),
    };

    private static BranchSpawnFacts Ready(int slot) => new BranchSpawnFacts
    {
        TrunkFound = true,
        TrunkReady = true,
        PrefabMatches = true,
        SlotCount = ForestOffsets.Count,
        Slot = slot,
        CellMatchesSlot = true,
    };

    private static void SlotFromOffsets()
    {
        // Trunk at (243,102): its branch cells are (242..244, 102..104).
        Equal(0, PlantBranchSlots.SlotOf(243, 102, 242, 102, ForestOffsets));
        Equal(3, PlantBranchSlots.SlotOf(243, 102, 243, 104, ForestOffsets));
        Equal(6, PlantBranchSlots.SlotOf(243, 102, 244, 102, ForestOffsets));
        Equal(4, PlantBranchSlots.SlotOf(10, 20, 11, 22, ForestOffsets));
    }

    private static void NoSlotOffTheTrunk()
    {
        Equal(-1, PlantBranchSlots.SlotOf(243, 102, 243, 102, ForestOffsets)); // the trunk's own cell
        Equal(-1, PlantBranchSlots.SlotOf(243, 102, 243, 103, ForestOffsets)); // the trunk's second cell
        Equal(-1, PlantBranchSlots.SlotOf(243, 102, 245, 102, ForestOffsets));
        Equal(-1, PlantBranchSlots.SlotOf(243, 102, 242, 102, null));
        Equal(-1, PlantBranchSlots.SlotOf(243, 102, 242, 102, new List<(int X, int Y)>()));
    }

    private static void KnownBranchIsUpdated()
    {
        // Known wins over everything: a repeated report never grows a second branch.
        Equal(BranchSpawnAction.Known, PlantBranchSlots.Decide(new BranchSpawnFacts { KnownByNetId = true }));
        var facts = Ready(2);
        facts.KnownByNetId = true;
        facts.SlotOccupied = true;
        Equal(BranchSpawnAction.Known, PlantBranchSlots.Decide(facts));
    }

    private static void MissingTrunkWaitsThenGivesUp()
    {
        Equal(BranchSpawnAction.WaitForTrunk, PlantBranchSlots.Decide(new BranchSpawnFacts { Slot = 1, SlotCount = 7 }));
        var notStarted = Ready(1);
        notStarted.TrunkReady = false;
        Equal(BranchSpawnAction.WaitForTrunk, PlantBranchSlots.Decide(notStarted));
        True(PlantBranchSlots.ShouldRetry(BranchSpawnAction.WaitForTrunk, 0));
        True(PlantBranchSlots.ShouldRetry(BranchSpawnAction.WaitForTrunk, PlantBranchSlots.MaxTrunkWaits - 1));
        False(PlantBranchSlots.ShouldRetry(BranchSpawnAction.WaitForTrunk, PlantBranchSlots.MaxTrunkWaits));
        foreach (var final in new[] { BranchSpawnAction.Known, BranchSpawnAction.Adopt, BranchSpawnAction.Spawn, BranchSpawnAction.Reject })
            False(PlantBranchSlots.ShouldRetry(final, 0));
        True(PlantBranchSlots.MaxTrunkWaits * PlantBranchSlots.TrunkWaitSeconds >= 3f); // a trunk spawn a few frames late still lands
    }

    private static void FreeSlotSpawns()
    {
        for (int slot = 0; slot < ForestOffsets.Count; slot++)
            Equal(BranchSpawnAction.Spawn, PlantBranchSlots.Decide(Ready(slot)));
    }

    private static void FilledSlotAdopts()
    {
        var facts = Ready(5);
        facts.SlotOccupied = true;
        Equal(BranchSpawnAction.Adopt, PlantBranchSlots.Decide(facts));
        facts.CellTakenByOther = true; // the slot's own branch is what holds the cell
        Equal(BranchSpawnAction.Adopt, PlantBranchSlots.Decide(facts));
    }

    private static void MismatchRejects()
    {
        var otherPrefab = Ready(1);
        otherPrefab.PrefabMatches = false;
        Equal(BranchSpawnAction.Reject, PlantBranchSlots.Decide(otherPrefab));
        Equal(BranchSpawnAction.Reject, PlantBranchSlots.Decide(Ready(-1)));
        Equal(BranchSpawnAction.Reject, PlantBranchSlots.Decide(Ready(ForestOffsets.Count)));
        var offTrunk = Ready(3);
        offTrunk.CellMatchesSlot = false;
        Equal(BranchSpawnAction.Reject, PlantBranchSlots.Decide(offTrunk));
        var taken = Ready(3);
        taken.CellTakenByOther = true;
        Equal(BranchSpawnAction.Reject, PlantBranchSlots.Decide(taken));
    }

    private static void OnlyHostGrows()
    {
        True(PlantBranchSlots.MayGrowLocally(isClient: false));
        False(PlantBranchSlots.MayGrowLocally(isClient: true));
    }

    static void True(bool value)
    {
        if (!value) throw new System.Exception("expected true");
    }

    static void False(bool value)
    {
        if (value) throw new System.Exception("expected false");
    }

    static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new System.Exception($"expected {expected}, got {actual}");
    }
}
