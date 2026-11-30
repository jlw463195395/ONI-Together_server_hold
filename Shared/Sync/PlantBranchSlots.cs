using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>What a client does with the host's report of a new branch (<see cref="PlantBranchSlots.Decide"/>).</summary>
    public enum BranchSpawnAction : byte
    {
        /// <summary>A branch with the host's NetId exists already: only its growth is updated.</summary>
        Known = 0,
        /// <summary>The trunk's slot holds a branch under another NetId (loaded from the save): it takes the host's NetId.</summary>
        Adopt,
        /// <summary>Grow the branch in that slot of that trunk, the way the trunk grows its own.</summary>
        Spawn,
        /// <summary>The trunk has not arrived or started yet (its spawn may still be in flight): try again shortly.</summary>
        WaitForTrunk,
        /// <summary>The report does not fit this trunk (other branch prefab, slot out of range or off the trunk's offsets,
        /// cell taken by something else): nothing is created.</summary>
        Reject,
    }

    /// <summary>What the client found for one branch report.</summary>
    public struct BranchSpawnFacts
    {
        public bool KnownByNetId;
        public bool TrunkFound;
        /// <summary>The trunk's state machine runs and its slot array exists (PlantBranchGrower.Instance.StartSM).</summary>
        public bool TrunkReady;
        /// <summary>The trunk's branch prefab is the reported one.</summary>
        public bool PrefabMatches;
        public int SlotCount;
        public int Slot;
        /// <summary>The slot's offset from the client's trunk cell lands on the reported branch cell.</summary>
        public bool CellMatchesSlot;
        public bool SlotOccupied;
        /// <summary>The branch cell holds a plant-layer object that is neither the trunk nor the slot's branch.</summary>
        public bool CellTakenByOther;
    }

    /// <summary>
    /// Branches of branching plants (Arbor tree, Bonbon tree). PlantBranchGrower keeps one slot per entry of its
    /// BRANCH_OFFSETS and grows a branch only through its trunk (SpawnBranchAtIndex: instantiate, SetTrunk, store the slot);
    /// a branch has no trunk of its own otherwise, and PlantBranch.Instance.StartSM destroys a branch without one ("Tree
    /// Branch loaded with missing trunk reference"). So the host grows the branches and reports trunk and slot, and a
    /// client grows the same branch in the same slot of its copy of the trunk; clients never grow branches by themselves
    /// (each side's growth is random: different slots, times and NetIds).
    /// </summary>
    public static class PlantBranchSlots
    {
        /// <summary>A client gives up on a branch whose trunk has not shown up after this many tries.</summary>
        public const int MaxTrunkWaits = 50;

        /// <summary>Seconds between tries while waiting for the trunk.</summary>
        public const float TrunkWaitSeconds = 0.1f;

        /// <summary>The slot whose offset from the trunk's cell is the branch's cell, or -1.</summary>
        public static int SlotOf(int trunkX, int trunkY, int branchX, int branchY, IReadOnlyList<(int X, int Y)>? offsets)
        {
            if (offsets == null)
                return -1;
            int dx = branchX - trunkX, dy = branchY - trunkY;
            for (int i = 0; i < offsets.Count; i++)
                if (offsets[i].X == dx && offsets[i].Y == dy)
                    return i;
            return -1;
        }

        /// <summary>Branches grow on the host, offline, and on a client only when the host's report is applied.</summary>
        public static bool MayGrowLocally(bool isClient) => !isClient;

        public static BranchSpawnAction Decide(BranchSpawnFacts facts)
        {
            if (facts.KnownByNetId)
                return BranchSpawnAction.Known;
            if (!facts.TrunkFound || !facts.TrunkReady)
                return BranchSpawnAction.WaitForTrunk;
            if (!facts.PrefabMatches || facts.Slot < 0 || facts.Slot >= facts.SlotCount || !facts.CellMatchesSlot)
                return BranchSpawnAction.Reject;
            if (facts.SlotOccupied)
                return BranchSpawnAction.Adopt;
            if (facts.CellTakenByOther)
                return BranchSpawnAction.Reject;
            return BranchSpawnAction.Spawn;
        }

        /// <summary>WaitForTrunk is retried until <see cref="MaxTrunkWaits"/>; every other action is final.</summary>
        public static bool ShouldRetry(BranchSpawnAction action, int attempt) =>
            action == BranchSpawnAction.WaitForTrunk && attempt < MaxTrunkWaits;
    }
}
