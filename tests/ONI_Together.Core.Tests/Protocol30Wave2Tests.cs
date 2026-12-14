using System;
using System.Collections.Generic;
using System.Net;
using Shared.Networking;
using Shared.Sync;

static class Protocol30Wave2Tests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("P30-W2: WiltConditionMask encodes all 15 conditions with exact polarity and preserves plant subsets", WiltMaskRoundTripAndSubset),
        ("P30-W2: WiltConditionMask handles null, empty, and out-of-range keys safely", WiltMaskBoundaryGuards),
        ("P30-W2: WiltConditionMask join snapshot includes recovered plants that previously wilted", WiltJoinSnapshotIncludesRecovered),
        ("P30-W2: WiltConditionMask detects stuck wilting plants with orphaned recovery timer", WiltStuckSelfHealPredicate),
        ("P30-W2: TcpTransferPacer exempts RFC1918/loopback LAN peers and keeps WAN/Tailscale paced", TcpLanExemptionClassification),
        ("P30-W2: OperationalStateModel gates HasReceivedState before overriding local save/spawn values", OperationalHasReceivedStateGate),
        ("P30-W2: OperationalStateModel computes exact event diffs without steady-state storms", OperationalDiffEdgeDetection),
        ("P30-W2: OperationalStateModel only writes PoweredFlag when building has EnergyConsumer/flag", OperationalPoweredFlagGuard),
        ("P30-W2: CritterVisibilityRules restores hidden activeSelf=true critters, suppresses hidden-in-storage host sync, and preserves critter carry NetId", CritterVisibilityAndCarryRules),
        ("P30-W2: CritterVisibilityRules quantizes critter vitals while preserving Wildness>0 tame boundary and timed critter effects", CritterVitalsAndEffectRules),
        ("P33: EffectSyncRules resolves real string Effect.Id for removal and parses fallback raw hex hash tokens", EffectRemovalWireIdAndLegacyHashFallback),
        ("P33: EffectSyncRules resets trapped client BladderMonitor/MournMonitor states once host vitals/effects clear", ClientBladderAndMournMonitorResetRules),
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

    private static void WiltStuckSelfHealPredicate()
    {
        if (WiltConditionMask.ShouldSelfHealStuckWilt(isWilting: false, WiltConditionMask.AllHealthyMask, goingToWilt: false, healthyDurationSec: 30f, recoveryDelaySec: 5f))
            throw new Exception("Healthy non-wilting plant must not trigger self-heal");
        if (WiltConditionMask.ShouldSelfHealStuckWilt(isWilting: true, WiltConditionMask.AllHealthyMask & ~(1 << 6), goingToWilt: false, healthyDurationSec: 30f, recoveryDelaySec: 5f))
            throw new Exception("Plant with active irrigation wilt cause must not trigger self-heal");
        if (WiltConditionMask.ShouldSelfHealStuckWilt(isWilting: true, WiltConditionMask.AllHealthyMask, goingToWilt: true, healthyDurationSec: 30f, recoveryDelaySec: 5f))
            throw new Exception("Plant with goingToWilt=true must not trigger self-heal");
        if (WiltConditionMask.ShouldSelfHealStuckWilt(isWilting: true, WiltConditionMask.AllHealthyMask, goingToWilt: false, healthyDurationSec: 9f, recoveryDelaySec: 5f))
            throw new Exception("Plant inside normal RecoveryDelay + 5s grace window must not trigger self-heal yet");
        if (!WiltConditionMask.ShouldSelfHealStuckWilt(isWilting: true, WiltConditionMask.AllHealthyMask, goingToWilt: false, healthyDurationSec: 10f, recoveryDelaySec: 5f))
            throw new Exception("Plant stuck wilting with all conditions healthy past RecoveryDelay + 5s must self-heal");
    }

    private static void TcpLanExemptionClassification()
    {
        if (!TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.Parse("127.0.0.1")))
            throw new Exception("Loopback IPv4 must be LAN-exempt");
        if (!TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.Parse("192.168.0.105")))
            throw new Exception("192.168.x.x must be LAN-exempt");
        if (!TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.Parse("10.0.0.12")))
            throw new Exception("10.x.x.x must be LAN-exempt");
        if (!TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.Parse("172.16.4.5")))
            throw new Exception("172.16.x.x must be LAN-exempt");
        if (!TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.Parse("::ffff:192.168.0.105")))
            throw new Exception("IPv4-mapped IPv6 LAN address must be LAN-exempt");
        if (!TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.IPv6Loopback))
            throw new Exception("::1 must be LAN-exempt");
        if (TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.Parse("27.18.161.20")))
            throw new Exception("Public WAN IP must stay paced");
        if (TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.Parse("100.76.148.124")))
            throw new Exception("Tailscale CGNAT 100.64.0.0/10 must stay paced");
        if (TcpTransferPacer.IsPrivateOrLoopbackAddress(IPAddress.Parse("172.32.0.1")))
            throw new Exception("172.32.x.x is public and must stay paced");
        if (TcpTransferPacer.IsPrivateOrLoopbackAddress(null))
            throw new Exception("Null IP must return false");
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

    private static void CritterVisibilityAndCarryRules()
    {
        // Host suppresses transform sync ONLY for critters hidden inside a dupe/trap storage.
        if (!CritterVisibilityRules.ShouldSuppressHostCritterTransformSync(true, inStorage: true, isActive: true, animEnabled: false))
            throw new Exception("Critter hidden in dupe storage (animEnabled=false) must suppress host transform sync");
        if (!CritterVisibilityRules.ShouldSuppressHostCritterTransformSync(true, inStorage: true, isActive: false, animEnabled: true))
            throw new Exception("Inactive critter in storage must suppress host transform sync");
        if (CritterVisibilityRules.ShouldSuppressHostCritterTransformSync(true, inStorage: true, isActive: true, animEnabled: true))
            throw new Exception("Visible critter inside EggIncubator must NOT suppress host transform sync");
        if (CritterVisibilityRules.ShouldSuppressHostCritterTransformSync(true, inStorage: false, isActive: true, animEnabled: true))
            throw new Exception("Free critter in world must NOT suppress host transform sync");

        // Client restores whenever activeSelf OR animEnabled OR selectableEnabled is false (even when activeSelf==true!).
        if (!CritterVisibilityRules.NeedsClientCritterVisibilityRestore(false, false, true, isActive: true, animEnabled: false, selectableEnabled: true))
            throw new Exception("Active critter with disabled KAnimControllerBase must trigger client visibility restore");
        if (!CritterVisibilityRules.NeedsClientCritterVisibilityRestore(false, false, true, isActive: true, animEnabled: true, selectableEnabled: false))
            throw new Exception("Active critter with disabled KSelectable must trigger client visibility restore");
        if (!CritterVisibilityRules.NeedsClientCritterVisibilityRestore(false, false, true, isActive: false, animEnabled: true, selectableEnabled: true))
            throw new Exception("Inactive critter must trigger client visibility restore");
        if (CritterVisibilityRules.NeedsClientCritterVisibilityRestore(false, false, true, isActive: true, animEnabled: true, selectableEnabled: true))
            throw new Exception("Fully visible critter should not trigger restore");
        if (CritterVisibilityRules.NeedsClientCritterVisibilityRestore(true, false, true, isActive: false, animEnabled: false, selectableEnabled: false))
            throw new Exception("Host must never run client visibility restore");

        // Walking critter auto-frees stale wrangled state; stationary incubator baby stays wrangled.
        if (CritterVisibilityRules.ShouldAutoFreeWrangledCritter(true, 0.01f))
            throw new Exception("Stationary wrangled critter must not auto-free");
        if (!CritterVisibilityRules.ShouldAutoFreeWrangledCritter(true, 0.5f))
            throw new Exception("Moving wrangled critter must auto-free stale wrangled visual");

        // Dupe storage removal preserves living critter NetId even when storage empties, while food sends 0.
        if (CritterVisibilityRules.ResolveDupeRemovedCarryNetId(isLivingCritter: true, itemNetId: 2049823697, remainingItemCount: 0) != 2049823697)
            throw new Exception("Living critter removed from empty dupe storage must keep its real NetId");
        if (CritterVisibilityRules.ResolveDupeRemovedCarryNetId(isLivingCritter: false, itemNetId: 12345, remainingItemCount: 0) != 0)
            throw new Exception("Non-critter item emptying dupe storage must send NetId=0 to clear carry proxy");
        if (CritterVisibilityRules.ResolveDupeRemovedCarryNetId(isLivingCritter: false, itemNetId: 12345, remainingItemCount: 1) != 12345)
            throw new Exception("Non-critter item with remaining carried items must keep its itemNetId");
    }

    private static void CritterVitalsAndEffectRules()
    {
        if (CritterVisibilityRules.QuantizeCritterAmount("Wildness", 0f) != 0f)
            throw new Exception("Wildness 0 must stay exact 0 (Tame)");
        if (CritterVisibilityRules.QuantizeCritterAmount("Wildness", 0.1f) <= 0f)
            throw new Exception("Positive Wildness 0.1 must stay > 0 so WildnessMonitor does not prematurely flip to Tame");
        if (CritterVisibilityRules.IsWildFromAmount(0f))
            throw new Exception("Wildness 0 must be Tame");
        if (!CritterVisibilityRules.IsWildFromAmount(0.5f))
            throw new Exception("Wildness 0.5 must be Wild");
        if (CritterVisibilityRules.QuantizeCritterAmount("Calories", 6543210f) != 6540000f)
            throw new Exception("Calories should quantize to 10kcal buckets");
        if (!CritterVisibilityRules.ShouldSyncCritterEffect(isCritter: true, isRegisteredInDb: true, duration: 600f))
            throw new Exception("Timed critter effect (e.g. Ranched) must sync");
        if (CritterVisibilityRules.ShouldSyncCritterEffect(isCritter: true, isRegisteredInDb: true, duration: 0f))
            throw new Exception("Untimed critter effect (e.g. Overcrowded/Wild) must not be force-synced via ToggleEffectPacket");
    }

    private static void EffectRemovalWireIdAndLegacyHashFallback()
    {
        int negHash = unchecked((int)0xD3B19A7F);
        string resolved = EffectSyncRules.ResolveRemovalWireId("Mourning", negHash);
        if (resolved != "Mourning")
            throw new Exception($"Expected string Effect.Id 'Mourning', got '{resolved}'");

        string fallback = EffectSyncRules.ResolveRemovalWireId(null, negHash);
        if (fallback != "0xD3B19A7F")
            throw new Exception($"Expected fallback hex token '0xD3B19A7F', got '{fallback}'");

        if (!EffectSyncRules.TryParseRawHashToken(fallback, out int parsed) || parsed != negHash)
            throw new Exception($"Fallback hex token failed round-trip: parsed={parsed}, expected={negHash}");

        if (EffectSyncRules.TryParseRawHashToken("Mourning", out _))
            throw new Exception("Normal effect id 'Mourning' must not parse as raw hex hash");
        if (EffectSyncRules.TryParseRawHashToken("FullBladder", out _))
            throw new Exception("Normal effect id 'FullBladder' must not parse as raw hex hash");
        if (EffectSyncRules.TryParseRawHashToken("0xNotHex", out _))
            throw new Exception("Invalid hex token must not parse");
    }

    private static void ClientBladderAndMournMonitorResetRules()
    {
        if (!EffectSyncRules.ShouldResetClientBladderMonitor(true, false, needsToPee: false, wantsToPee: false))
            throw new Exception("Client trapped in urgentwant with Bladder<100 must reset to satisfied");
        if (EffectSyncRules.ShouldResetClientBladderMonitor(true, false, needsToPee: true, wantsToPee: true))
            throw new Exception("Client in urgentwant with Bladder>=100 must remain in urgentwant");
        if (!EffectSyncRules.ShouldResetClientBladderMonitor(false, true, needsToPee: false, wantsToPee: false))
            throw new Exception("Client trapped in breakwant with !WantsToPee must reset to satisfied");
        if (EffectSyncRules.ShouldResetClientBladderMonitor(false, true, needsToPee: false, wantsToPee: true))
            throw new Exception("Client in breakwant while still WantsToPee must remain in breakwant");

        if (!EffectSyncRules.ShouldClearClientFullBladderEffect(45.4f, hasFullBladderEffect: true))
            throw new Exception("Lingering FullBladder effect with Bladder<100 must be cleared");
        if (EffectSyncRules.ShouldClearClientFullBladderEffect(100f, hasFullBladderEffect: true))
            throw new Exception("FullBladder effect with Bladder==100 must not be cleared prematurely");
        if (EffectSyncRules.ShouldClearClientFullBladderEffect(float.NaN, hasFullBladderEffect: true))
            throw new Exception("NaN bladder value must not trigger effect removal");

        if (!EffectSyncRules.ShouldResetClientMournMonitor(isInsideNeedsToMourn: true, hasMourningEffect: false))
            throw new Exception("Client MournMonitor stuck in needsToMourn after Mourning expires must reset to idle");
        if (EffectSyncRules.ShouldResetClientMournMonitor(isInsideNeedsToMourn: true, hasMourningEffect: true))
            throw new Exception("Client MournMonitor while Mourning is active must remain in needsToMourn");
    }
}
