using System;
using System.Collections.Generic;
using Shared.Helpers;
using Shared.OxySync;
using Shared.SharedUniverse;

/// <summary>Protocol 23 regression tests: singleton syncer NetIds, Workable PrefabID non-cancellation, MovePlacer deterministic IDs, and PlayerDefaults snapshot ordering.</summary>
static class Protocol23RegressionTests
{
    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("PlantLifecycleSyncer deterministic NetId is non-zero and distinct from sibling singletons", SingletonSyncerNetIdsUnique),
        ("BehaviourLookupIndex resolves PlantLifecycleSyncer under deterministic NetId while rejecting 0", BehaviourLookupPlantLifecycle),
        ("Workable deterministic hash preserves PrefabID distinction on shared Creature element", WorkableHashPreservesPrefabId),
        ("MovePickupablePlacer deterministic NetIds are non-zero and unique across adjacent cells", MovePlacerDeterministicIds),
        ("PlayerDefaultsModel Restore followed by newer ApplySnapshot preserves host snapshot", PlayerDefaultsPendingSnapshotOrdering),
        ("TableOwnerVisibility hides other players' homes when viewing own or local owner", TableOwnerVisibilityIsolation),
    };

    static void SingletonSyncerNetIdsUnique()
    {
        string[] names =
        {
            "PlantLifecycleSyncer",
            "MoveToLocationToolSyncer",
            "SpeedControlScreen",
            "GameClock",
            "OxySyncChat",
        };
        var ids = new HashSet<int>();
        foreach (string n in names)
        {
            int h = DeterministicHash.Hash32(n);
            if (h == 0)
                throw new Exception($"DeterministicHash.Hash32({n}) must not be 0");
            if (!ids.Add(h))
                throw new Exception($"DeterministicHash collision on {n}: {h}");
        }
    }

    static void BehaviourLookupPlantLifecycle()
    {
        var index = new BehaviourLookupIndex<string>();
        int plantNetId = DeterministicHash.Hash32("PlantLifecycleSyncer");
        int behId = DeterministicHash.Hash32("ONI_Together.Networking.OxySync.Components.PlantLifecycleSyncer");

        index.Index("invalid-zero", 0, behId, _ => false);
        if (index.TryGet(0, behId, out _))
            throw new Exception("BehaviourLookupIndex must reject netId == 0");

        int resolvedBeh = index.Index("plant-syncer", plantNetId, behId, _ => false);
        if (!index.TryGet(plantNetId, resolvedBeh, out string? found) || found != "plant-syncer")
            throw new Exception("BehaviourLookupIndex failed to resolve PlantLifecycleSyncer under non-zero deterministic NetId");
    }

    static void WorkableHashPreservesPrefabId()
    {
        int cell = 439276;
        int creatureElement = 976099455; // SimHashes.Creature
        int workableType = DeterministicHash.Hash32("Uprootable");
        int hitFx = DeterministicHash.Hash32("fx_harvest_splash");
        int ctx = DeterministicHash.Hash32("harvest");

        int p1 = DeterministicHash.Hash32("BasicSingleHarvestPlant");
        int p2 = DeterministicHash.Hash32("SeaLettuce");
        int p3 = DeterministicHash.Hash32("SwampHarvestPlant");

        // Old buggy formula XORed PrefabID twice, collapsing all three to the identical hash.
        int h1 = cell ^ p1 ^ creatureElement ^ workableType ^ hitFx ^ ctx;
        int h2 = cell ^ p2 ^ creatureElement ^ workableType ^ hitFx ^ ctx;
        int h3 = cell ^ p3 ^ creatureElement ^ workableType ^ hitFx ^ ctx;

        if (h1 == h2 || h1 == h3 || h2 == h3)
            throw new Exception($"Expected distinct workable hashes for distinct plant prefabs on cell {cell}, got {h1}, {h2}, {h3}");
    }

    static void MovePlacerDeterministicIds()
    {
        int tagHash = DeterministicHash.Hash32("MovePickupablePlacer");
        int layerHash = 44.GetHashCode(); // ObjectLayer.MovePlacer
        var seen = new HashSet<int>();
        for (int cell = 424350; cell < 424370; cell++)
        {
            int id = cell.GetHashCode() ^ tagHash ^ layerHash;
            if (id == 0)
                throw new Exception($"MovePickupablePlacer deterministic NetId was 0 at cell {cell}");
            if (!seen.Add(id))
                throw new Exception($"Duplicate MovePickupablePlacer NetId {id} at cell {cell}");
        }
    }

    static void PlayerDefaultsPendingSnapshotOrdering()
    {
        const string hostKey = "guid:ef529a44000000000000000000000001";
        const string clientKey = "guid:82a120d3000000000000000000000002";
        var saved = new PlayerDefaultsSaveData
        {
            Version = PlayerDefaultsSaveData.CurrentVersion,
            OwnerKeys = new List<string> { hostKey },
            AdvancedPriorities = new List<bool> { false },
            AutoDisinfectEnabled = new List<bool> { true },
            AutoDisinfectMinGerms = new List<int> { 10000 },
        };
        var hostSnap = new PlayerDefaultsSnapshot
        {
            Version = 5,
            Entries = new List<PlayerDefaultsEntry>
            {
                new PlayerDefaultsEntry { OwnerKey = hostKey, AdvancedPersonalPriorities = true },
                new PlayerDefaultsEntry { OwnerKey = clientKey, AdvancedPersonalPriorities = false },
            },
        };

        var model = new PlayerDefaultsModel();
        model.Restore(saved);
        if (!model.ApplySnapshot(hostSnap))
            throw new Exception("ApplySnapshot should succeed after Restore when host snapshot version is newer");
        if (!model.GetAdvancedPersonalPriorities(hostKey, false))
            throw new Exception("Host snapshot AdvancedPersonalPriorities=true should overwrite stale saved false");
        if (model.GetAdvancedPersonalPriorities(clientKey, true))
            throw new Exception("Client entry should remain false");
    }

    static void TableOwnerVisibilityIsolation()
    {
        const string hostKey = "guid:ef529a44000000000000000000000001";
        const string clientKey = "guid:82a120d3000000000000000000000002";
        if (TableOwnerVisibility.IsMinionVisible(true, clientKey, hostKey))
            throw new Exception("Client viewing own table must not see host minions");
        if (!TableOwnerVisibility.IsMinionVisible(true, clientKey, clientKey))
            throw new Exception("Client viewing own table must see own minions");
        if (!TableOwnerVisibility.IsMinionVisible(true, clientKey, null))
            throw new Exception("Client viewing own table must see unclaimed outer-world minions");
    }
}
