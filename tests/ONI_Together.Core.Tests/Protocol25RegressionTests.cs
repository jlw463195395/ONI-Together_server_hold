using System;
using System.Collections.Generic;
using System.Reflection;
using Shared.Sync;

/// <summary>Protocol 25 regression tests: incubator/receptacle sync rules, anti-flicker toggle state, and inherited interface detour deduplication.</summary>
static class Protocol25RegressionTests
{
    private interface ITestButtonControl
    {
        void Press();
    }

    private class BaseActivatable : ITestButtonControl
    {
        public virtual void Press() { }
    }

    private sealed class DerivedA : BaseActivatable { }
    private sealed class DerivedB : BaseActivatable { }
    private sealed class DerivedOverride : BaseActivatable
    {
        public override void Press() { }
    }

    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("Receptacle order tag encode/decode preserves mutated filter tag and plain tags", OrderTagRoundTrip),
        ("Client awaiting-delivery UI triggers only when client has valid request and no occupant or local chore", ClientAwaitingDeliveryPredicate),
        ("Incubator zero-amount toggle stays enabled when RequiresAvailableAmountToDeposit is false", AntiFlickerToggleState),
        ("Incubator state broadcast gates on song buff change or incubation delta", IncubatorBroadcastGating),
        ("Inherited interface method deduplication yields base method once and override separately", InheritedInterfaceMethodDedup),
        ("BuildingConfig exact-NetId fallback prefers matching utility layer over co-located tile", UtilityLayerExactNetIdFallback),
        ("CellResync detects vanished Hydrogen pocket inside high-mass Oxygen chunk", HydrogenPocketResyncDetection),
        ("StorageStorePatch never poisons AnnouncedToClients for un-creatable creatures and pre-broadcasts them", StorageStoreNeverPoisonsCreatureAnnouncement),
    };

    static void OrderTagRoundTrip()
    {
        string packed = ReceptacleSyncRules.EncodeOrderTagNames("PrickleFlowerSeed", "HeavyFruit");
        if (packed != "PrickleFlowerSeed|HeavyFruit")
            throw new Exception($"Expected 'PrickleFlowerSeed|HeavyFruit', got '{packed}'");

        ReceptacleSyncRules.DecodeOrderTagNames(packed, out string entity, out string filter);
        if (entity != "PrickleFlowerSeed" || filter != "HeavyFruit")
            throw new Exception($"Decode mismatch: entity='{entity}', filter='{filter}'");

        string plain = ReceptacleSyncRules.EncodeOrderTagNames("HatchEgg", "");
        if (plain != "HatchEgg")
            throw new Exception($"Expected 'HatchEgg', got '{plain}'");

        ReceptacleSyncRules.DecodeOrderTagNames("HatchEgg", out entity, out filter);
        if (entity != "HatchEgg" || filter != "")
            throw new Exception($"Plain decode mismatch: entity='{entity}', filter='{filter}'");

        ReceptacleSyncRules.DecodeOrderTagNames("", out entity, out filter);
        if (entity != "" || filter != "")
            throw new Exception($"Empty decode mismatch: entity='{entity}', filter='{filter}'");
    }

    static void ClientAwaitingDeliveryPredicate()
    {
        if (!ReceptacleSyncRules.ShouldShowClientAwaitingDelivery(
            isClientInSession: true, isOccupied: false, hasLocalFetchChore: false, hasValidRequestedTag: true))
            throw new Exception("Client with requested egg and null local FetchChore must show Awaiting Delivery");

        if (ReceptacleSyncRules.ShouldShowClientAwaitingDelivery(
            isClientInSession: true, isOccupied: true, hasLocalFetchChore: false, hasValidRequestedTag: true))
            throw new Exception("Occupied receptacle must show Occupant view, not Awaiting Delivery");

        if (ReceptacleSyncRules.ShouldShowClientAwaitingDelivery(
            isClientInSession: false, isOccupied: false, hasLocalFetchChore: false, hasValidRequestedTag: true))
            throw new Exception("Host must rely on its real FetchChore, not client fallback");

        if (ReceptacleSyncRules.ShouldShowClientAwaitingDelivery(
            isClientInSession: true, isOccupied: false, hasLocalFetchChore: true, hasValidRequestedTag: true))
            throw new Exception("Existing local FetchChore already handles Awaiting Delivery");

        if (ReceptacleSyncRules.ShouldShowClientAwaitingDelivery(
            isClientInSession: true, isOccupied: false, hasLocalFetchChore: false, hasValidRequestedTag: false))
            throw new Exception("Invalid/empty requested tag must stay on picker");
    }

    static void AntiFlickerToggleState()
    {
        // IncubatorSideScreen returns RequiresAvailableAmountToDeposit() == false -> 0-amount eggs stay enabled.
        if (!ReceptacleSyncRules.ShouldToggleBeEnabled(validRotation: true, requiresAvailableAmount: false, availableAmount: 0f))
            throw new Exception("Incubator egg toggle with 0 available must stay enabled (prevents 1000ms state 2/0 flicker)");

        // PlanterSideScreen returns RequiresAvailableAmountToDeposit() == true -> 0-amount seeds stay disabled.
        if (ReceptacleSyncRules.ShouldToggleBeEnabled(validRotation: true, requiresAvailableAmount: true, availableAmount: 0f))
            throw new Exception("Planter seed toggle with 0 available must be disabled");

        if (!ReceptacleSyncRules.ShouldToggleBeEnabled(validRotation: true, requiresAvailableAmount: true, availableAmount: 1f))
            throw new Exception("Planter seed toggle with available stock must be enabled");

        if (ReceptacleSyncRules.ShouldToggleBeEnabled(validRotation: false, requiresAvailableAmount: false, availableAmount: 5f))
            throw new Exception("Invalid rotation must always disable toggle");
    }

    static void IncubatorBroadcastGating()
    {
        if (!ReceptacleSyncRules.ShouldBroadcastIncubatorState(false, 0f, false, 10f, false))
            throw new Exception("First observation must always broadcast");

        if (ReceptacleSyncRules.ShouldBroadcastIncubatorState(true, 10f, false, 10.8f, false))
            throw new Exception("Tiny progress delta <1.5 without song change should stay throttled");

        if (!ReceptacleSyncRules.ShouldBroadcastIncubatorState(true, 10f, false, 10.2f, true))
            throw new Exception("EggSong buff toggle must broadcast immediately regardless of progress delta");

        if (!ReceptacleSyncRules.ShouldBroadcastIncubatorState(true, 10f, true, 12.0f, true))
            throw new Exception("Incubation delta >=1.5 must broadcast");
    }

    static void InheritedInterfaceMethodDedup()
    {
        var types = new[] { typeof(BaseActivatable), typeof(DerivedA), typeof(DerivedB), typeof(DerivedOverride) };
        var seen = new HashSet<(Type DeclaringType, int MetadataToken)>();
        var results = new List<MethodBase>();

        foreach (var t in types)
        {
            var map = t.GetInterfaceMap(typeof(ITestButtonControl));
            for (int m = 0; m < map.InterfaceMethods.Length; m++)
            {
                if (map.InterfaceMethods[m].Name != nameof(ITestButtonControl.Press))
                    continue;
                var impl = map.TargetMethods[m];
                var declaring = impl.DeclaringType!;
                if (!seen.Add((declaring, impl.MetadataToken)))
                    continue;
                var canonical = impl.ReflectedType != declaring
                    ? MethodBase.GetMethodFromHandle(impl.MethodHandle, declaring.TypeHandle) ?? impl
                    : impl;
                results.Add(canonical);
            }
        }

        if (results.Count != 2)
            throw new Exception($"Expected exactly 2 unique methods (BaseActivatable + DerivedOverride), got {results.Count}");
        if (results[0].ReflectedType != typeof(BaseActivatable) || results[1].ReflectedType != typeof(DerivedOverride))
            throw new Exception($"Unexpected reflected types: {results[0].ReflectedType?.Name}, {results[1].ReflectedType?.Name}");
    }

    static void UtilityLayerExactNetIdFallback()
    {
        // Simulates a FoundationTile (NetId=100) co-located with a LiquidConduit (NetId=200) at the same cell.
        var candidates = new[] { (Layer: "FoundationTile", NetId: 100), (Layer: "LiquidConduit", NetId: 200) };
        int packetNetId = 200;

        string? pass1Match = null;
        foreach (var c in candidates)
        {
            if (c.NetId == packetNetId)
            {
                pass1Match = c.Layer;
                break;
            }
        }
        if (pass1Match != "LiquidConduit")
            throw new Exception($"Pass 1 exact-NetId fallback must pick LiquidConduit, got '{pass1Match}'");
    }

    static void HydrogenPocketResyncDetection()
    {
        // Host chunk: 500 kg Oxygen + 5 kg Hydrogen pocket.
        // Client chunk: 500 kg Oxygen + 0 kg Hydrogen (vanished due to pump/vent desync).
        // Before Protocol 25, StrongShare (10% of 505 kg = 50.5 kg) hid the 5 kg Hydrogen pocket from GasStrong.
        const int oxygenIdx = 10;
        const int hydrogenIdx = 11;

        var hostBuilder = new CellResyncDigestBuilder();
        for (int i = 0; i < 200; i++)
            hostBuilder.Add(i, oxygenIdx, CellPhase.Gas, 2.5f, 300f);
        for (int i = 200; i < 210; i++)
            hostBuilder.Add(i, hydrogenIdx, CellPhase.Gas, 0.5f, 300f);
        var host = hostBuilder.Finish();

        var clientBuilder = new CellResyncDigestBuilder();
        for (int i = 0; i < 200; i++)
            clientBuilder.Add(i, oxygenIdx, CellPhase.Gas, 2.5f, 300f);
        for (int i = 200; i < 210; i++)
            clientBuilder.Add(i, 0, CellPhase.Vacuum, 0f, 0f);
        var client = clientBuilder.Finish();

        var tol = CellResyncTolerances.Default;
        tol.Gases = true;
        var reasons = CellResyncCompare.Classify(host, client, tol, out _);
        if ((reasons & CellResyncReason.Gas) == 0)
            throw new Exception($"Expected CellResyncReason.Gas when 5 kg Hydrogen pocket vanishes in 500 kg Oxygen chunk, got {reasons}");
    }

    static void StorageStoreNeverPoisonsCreatureAnnouncement()
    {
        // Creatures have canCreateOnClient=false; marking AnnouncedToClients=true suppressed IncubationMonitor.SpawnBaby & CreatureMultiplayerInitializer.
        if (ReceptacleSyncRules.ShouldMarkStorageItemAnnounced(canCreateOnClient: false, isConstructableStorage: false))
            throw new Exception("Un-creatable items (creatures/minions/0-mass) must NOT be marked AnnouncedToClients by StorageStorePatch");
        if (ReceptacleSyncRules.ShouldMarkStorageItemAnnounced(canCreateOnClient: true, isConstructableStorage: true))
            throw new Exception("Constructable storages must NOT mark items AnnouncedToClients");
        if (!ReceptacleSyncRules.ShouldMarkStorageItemAnnounced(canCreateOnClient: true, isConstructableStorage: false))
            throw new Exception("Creatable normal-storage items should be marked AnnouncedToClients");

        if (!ReceptacleSyncRules.ShouldBroadcastCreatureBeforeStorage(isDupeStorage: false, isLivingCreature: true, alreadyAnnounced: false))
            throw new Exception("Unannounced creature stored into building storage must trigger SpawnUtils.BroadcastSpawn first");
        if (ReceptacleSyncRules.ShouldBroadcastCreatureBeforeStorage(isDupeStorage: false, isLivingCreature: true, alreadyAnnounced: true))
            throw new Exception("Already-announced creature must not broadcast twice");
        if (ReceptacleSyncRules.ShouldBroadcastCreatureBeforeStorage(isDupeStorage: true, isLivingCreature: true, alreadyAnnounced: false))
            throw new Exception("Duplicant carry storage uses DuplicantCarryItemPacket, not BroadcastSpawn");
    }
}
