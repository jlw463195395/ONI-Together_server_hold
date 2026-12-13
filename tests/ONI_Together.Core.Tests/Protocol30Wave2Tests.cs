using System;
using System.Collections.Generic;
using Shared.Sync;

static class Protocol30Wave2Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("P30-W2: WiltConditionMask encodes all 15 conditions with exact polarity and preserves plant subsets", WiltMaskRoundTripAndSubset),
        ("P30-W2: WiltConditionMask handles null, empty, and out-of-range keys safely", WiltMaskBoundaryGuards),
        ("P30-W2: WiltConditionMask join snapshot includes recovered plants that previously wilted", WiltJoinSnapshotIncludesRecovered),
        ("P30-W2: OperationalStateModel gates HasReceivedState before overriding local save/spawn values", OperationalHasReceivedStateGate),
        ("P30-W2: OperationalStateModel computes exact event diffs without steady-state storms", OperationalDiffEdgeDetection),
        ("P30-W2: OperationalStateModel only writes PoweredFlag when building has EnergyConsumer/flag", OperationalPoweredFlagGuard),
    };

    private static void WiltMaskRoundTripAndSubset()
    {
        var hostConditions = new Dictionary<int, bool>
        {
            [0] = true,  // Temperature OK
            [1] = false, // Pressure wilting
            [6] = false, // Irrigation wilting
            [10] = true, // Entombed OK
            [14] = false // GermPresence wilting
        };

        int mask = WiltConditionMask.Encode(hostConditions);
        if (!WiltConditionMask.HasAnyWiltCause(mask))
            throw new Exception("Expected failing conditions to register as wilt cause");
        if ((mask & (1 << 0)) == 0 || (mask & (1 << 10)) == 0)
            throw new Exception("Healthy conditions must stay bit=1");
        if ((mask & (1 << 1)) != 0 || (mask & (1 << 6)) != 0 || (mask & (1 << 14)) != 0)
            throw new Exception("Wilting conditions must clear bit=0");

        // Client plant only tracks a subset of keys (e.g. 0, 1, 6, 10) — ApplyToExisting must not inject key 14.
        var clientConditions = new Dictionary<int, bool>
        {
            [0] = false, // drifted locally
            [1] = true,  // drifted locally
            [6] = true,
            [10] = true,
        };
        var scratch = new List<int>();
        bool changed = WiltConditionMask.ApplyToExisting(clientConditions, mask, scratch);
        if (!changed)
            throw new Exception("Expected client conditions to update");
        if (clientConditions.Count != 4 || clientConditions.ContainsKey(14))
            throw new Exception("ApplyToExisting must not add unregistered condition keys");
        if (!clientConditions[0] || clientConditions[1] || clientConditions[6] || !clientConditions[10])
            throw new Exception("Client conditions did not match host mask");

        // Re-applying same mask must report no change (idempotent).
        if (WiltConditionMask.ApplyToExisting(clientConditions, mask, scratch))
            throw new Exception("Second apply of identical mask should report no change");

        // Recovering all conditions restores AllHealthyMask.
        if (WiltConditionMask.HasAnyWiltCause(WiltConditionMask.AllHealthyMask))
            throw new Exception("AllHealthyMask should have no wilt causes");
    }

    private static void WiltMaskBoundaryGuards()
    {
        if (WiltConditionMask.Encode(null) != WiltConditionMask.AllHealthyMask)
            throw new Exception("Null dictionary must encode as AllHealthyMask");

        var weird = new Dictionary<int, bool>
        {
            [-1] = false,
            [15] = false,
            [99] = false,
            [7] = false,
        };
        int mask = WiltConditionMask.Encode(weird);
        if (mask != (WiltConditionMask.AllHealthyMask & ~(1 << 7)))
            throw new Exception("Out-of-range keys must be ignored");

        if (WiltConditionMask.ApplyToExisting(null, 0))
            throw new Exception("Null target must return false");
        if (WiltConditionMask.ApplyToExisting(new Dictionary<int, bool>(), 0))
            throw new Exception("Empty target must return false");
    }

    private static void WiltJoinSnapshotIncludesRecovered()
    {
        if (WiltConditionMask.ShouldSendJoinSnapshot(isWilting: false, WiltConditionMask.AllHealthyMask, hasEverBeenWilted: false))
            throw new Exception("Always-healthy plant should not be sent in wilt join snapshot");
        if (!WiltConditionMask.ShouldSendJoinSnapshot(isWilting: true, WiltConditionMask.AllHealthyMask, hasEverBeenWilted: false))
            throw new Exception("Currently wilting plant must be sent in wilt join snapshot");
        if (!WiltConditionMask.ShouldSendJoinSnapshot(isWilting: false, WiltConditionMask.AllHealthyMask & ~(1 << 2), hasEverBeenWilted: false))
            throw new Exception("Plant with any failing wilt condition bit must be sent in wilt join snapshot");
        if (!WiltConditionMask.ShouldSendJoinSnapshot(isWilting: false, WiltConditionMask.AllHealthyMask, hasEverBeenWilted: true))
            throw new Exception("Previously-wilted plant that recovered must still be sent in wilt join snapshot so hot-join saves recover");
    }

    private static void OperationalHasReceivedStateGate()
    {
        if (OperationalStateModel.ShouldUseSyncedState(isClient: true, isSpawned: true, hasReceivedState: false))
            throw new Exception("Must not use synced defaults before first host OperationalStatePacket arrives");
        if (OperationalStateModel.ShouldUseSyncedState(isClient: false, isSpawned: true, hasReceivedState: true))
            throw new Exception("Host must never use client receiver");
        if (OperationalStateModel.ShouldUseSyncedState(isClient: true, isSpawned: false, hasReceivedState: true))
            throw new Exception("Unspawned building must fall through");
        if (!OperationalStateModel.ShouldUseSyncedState(isClient: true, isSpawned: true, hasReceivedState: true))
            throw new Exception("Spawned client with received state must use authoritative state");
    }

    private static void OperationalDiffEdgeDetection()
    {
        var same = new OperationalSnapshot(true, true, false, true);
        var steadyDiff = OperationalStateModel.ComputeDiff(hadReceivedState: true, same, same);
        if (steadyDiff.FunctionalChanged || steadyDiff.OperationalChanged || steadyDiff.ActiveChanged || steadyDiff.GlobalChanged)
            throw new Exception("Identical state must fire zero events (no 5Hz storm)");

        var nextActive = new OperationalSnapshot(true, true, true, true);
        var activeDiff = OperationalStateModel.ComputeDiff(hadReceivedState: true, same, nextActive);
        if (activeDiff.FunctionalChanged || activeDiff.OperationalChanged || !activeDiff.ActiveChanged || !activeDiff.GlobalChanged)
            throw new Exception("Active-only transition must trigger ActiveChanged + Global only");

        var powerLoss = new OperationalSnapshot(false, true, false, false);
        var powerDiff = OperationalStateModel.ComputeDiff(hadReceivedState: false, same, powerLoss);
        if (powerDiff.FunctionalChanged || !powerDiff.OperationalChanged || powerDiff.ActiveChanged || !powerDiff.GlobalChanged)
            throw new Exception("Operational drop must trigger OperationalChanged + Global");
    }

    private static void OperationalPoweredFlagGuard()
    {
        if (OperationalStateModel.ShouldWritePoweredFlag(hasEnergyConsumerOrFlag: false))
            throw new Exception("Non-electrical buildings must not receive synthetic PoweredFlag entries");
        if (!OperationalStateModel.ShouldWritePoweredFlag(hasEnergyConsumerOrFlag: true))
            throw new Exception("Electrical buildings must update PoweredFlag from host state");
    }
}
