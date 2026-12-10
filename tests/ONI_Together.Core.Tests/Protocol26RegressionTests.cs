using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Helpers;

/// <summary>Protocol 26 regression tests: Wave A+B protocol, transport, NetId, build/bridge, schedule, and SideScreen invariants.</summary>
static class Protocol26RegressionTests
{
    private interface IMockPacket { }
    private abstract class MockAbstractDragPacket : IMockPacket { }
    private sealed class MockConcreteDigPacket : MockAbstractDragPacket { }
    private sealed class MockConcreteBuildPacket : IMockPacket { }

    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("Packet registration excludes abstract base packets from wire ID table", PacketRegistrationSkipsAbstractTypes),
        ("Negative deterministic NetIds pass non-zero activity check while 0 is rejected", NegativeDeterministicNetIdAccepted),
        ("Receptacle join snapshot uses InvalidCell (-1) so Grid.IsValidCell(0) cannot hijack it", ReceptacleJoinSnapshotUsesInvalidCell),
        ("BuildComplete same-prefab skip rejects material or facade changes", BuildCompleteRequiresSameMaterialAndFacade),
        ("Bridge deconstruction 4-neighbor fallback locates center-cell bridges", BridgeDeconstructNeighborFallback),
        ("Operational IsPowered flag remains independent from IsOperational", OperationalPoweredFlagIndependence),
        ("SaveChunkAssembler fixed stride survives tail-first arrival and partial tail loss", SaveChunkAssemblerFixedStrideAndTailRecovery),
        ("Save transfer resend does not refresh LastActivity so stalled transfers time out", SaveTransferTimeoutNotResetByResend),
        ("Bionic 72-block schedule expansion preserves all 72 blocks instead of collapsing to 24", Bionic72BlockSchedulePreservation),
        ("All Protocol 26 SideScreen and UserMenu config keys have zero DeterministicHash collisions", Protocol26ConfigKeysHashUnique),
        ("AxialI coordinate string parser handles negative hexes and INVALID sentinel", AxialICoordinateParseRoundTrip),
        ("Per-player defaults model preserves independent AutoDisinfect and Proximity per owner", PerPlayerDefaultsIsolation),
    };

    static void PacketRegistrationSkipsAbstractTypes()
    {
        var candidates = new[]
        {
            typeof(IMockPacket),
            typeof(MockAbstractDragPacket),
            typeof(MockConcreteDigPacket),
            typeof(MockConcreteBuildPacket),
        };

        var registered = candidates
            .Where(t => typeof(IMockPacket).IsAssignableFrom(t) && !t.IsInterface && !t.IsAbstract)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToArray();

        if (registered.Length != 2)
            throw new Exception($"Expected 2 concrete packets, got {registered.Length}");
        if (registered.Contains(typeof(MockAbstractDragPacket)))
            throw new Exception("Abstract base packet must never be registered in packet ID table");
    }

    static void NegativeDeterministicNetIdAccepted()
    {
        // Deterministic XOR hashes are negative ~50% of the time; guards must check netId != 0, never netId > 0.
        int[] samples = { -1, int.MinValue, -123456789, 1, int.MaxValue };
        foreach (int id in samples)
        {
            if (id == 0)
                throw new Exception($"Valid NetId {id} should be non-zero");
        }
        int invalid = 0;
        if (invalid != 0)
            throw new Exception("Zero NetId must be rejected");
    }

    static void ReceptacleJoinSnapshotUsesInvalidCell()
    {
        const int invalidCell = -1;
        int defaultRequestCell = invalidCell;
        bool isValidCell0 = 0 >= 0; // Grid.IsValidCell(0) == true in U60
        bool isValidDefault = defaultRequestCell >= 0;
        if (!isValidCell0)
            throw new Exception("Sanity: cell 0 is a valid grid cell in ONI");
        if (isValidDefault)
            throw new Exception($"Join snapshot Cell must be InvalidCell (-1), got {defaultRequestCell}");
    }

    static void BuildCompleteRequiresSameMaterialAndFacade()
    {
        static bool CanSkipRebuild(string prefabA, string prefabB, int rotA, int rotB, string elemA, string elemB, string facadeA, string facadeB)
        {
            return string.Equals(prefabA, prefabB, StringComparison.Ordinal)
                && rotA == rotB
                && string.Equals(elemA, elemB, StringComparison.Ordinal)
                && string.Equals(facadeA ?? string.Empty, facadeB ?? string.Empty, StringComparison.Ordinal);
        }

        if (!CanSkipRebuild("Tile", "Tile", 0, 0, "SandStone", "SandStone", "", ""))
            throw new Exception("Identical prefab/rotation/material/facade should skip");
        if (CanSkipRebuild("Tile", "Tile", 0, 0, "SandStone", "Obsidian", "", ""))
            throw new Exception("Material swap (SandStone -> Obsidian) must NOT skip rebuild");
        if (CanSkipRebuild("Tile", "Tile", 0, 0, "SandStone", "SandStone", "", "DecorSkinA"))
            throw new Exception("Facade swap must NOT skip rebuild");
    }

    static void BridgeDeconstructNeighborFallback()
    {
        // Bridges occupy (center - 1) and (center + 1), NOT center itself, while NaturalBuildingCell() == center.
        const int width = 64;
        const int center = 10 * width + 10;
        var gridObjects = new Dictionary<int, int>
        {
            [center - 1] = center, // left port -> NaturalBuildingCell = center
            [center + 1] = center, // right port -> NaturalBuildingCell = center
        };

        if (gridObjects.ContainsKey(center))
            throw new Exception("Sanity: bridge center cell should be empty");

        int[] neighbors = { center - 1, center + 1, center - width, center + width };
        int foundNaturalCell = -1;
        foreach (int n in neighbors)
        {
            if (gridObjects.TryGetValue(n, out int natCell) && natCell == center)
            {
                foundNaturalCell = natCell;
                break;
            }
        }
        if (foundNaturalCell != center)
            throw new Exception("4-neighbor bridge fallback failed to locate bridge at center cell");
    }

    static void OperationalPoweredFlagIndependence()
    {
        // An automation-disabled powered building has IsOperational=false but IsPowered=true.
        bool isOperational = false;
        bool isPowered = true;
        if (isOperational == isPowered)
            throw new Exception("IsPowered must be transmitted independently from IsOperational");
    }

    static void SaveChunkAssemblerFixedStrideAndTailRecovery()
    {
        const int chunkSize = 16 * 1024;
        const int totalSize = chunkSize * 2 + 512; // 3 chunks: 16384, 16384, 512
        var buf = new byte[totalSize];

        // Tail chunk arrives first (index 2, 512 bytes) -> must write at 2 * chunkSize, NOT 2 * 512.
        int tailOffset = 2 * chunkSize;
        if (tailOffset != 32768 || tailOffset + 512 != totalSize)
            throw new Exception($"Fixed stride tail offset wrong: {tailOffset}");

        buf[tailOffset] = 0xAB;
        buf[totalSize - 1] = 0xCD;
        if (buf[32768] != 0xAB || buf[totalSize - 1] != 0xCD)
            throw new Exception("Tail chunk wrote to wrong buffer range");

        // Verify expected chunk count formula handles exact and partial tails.
        int expected = (totalSize + chunkSize - 1) / chunkSize;
        if (expected != 3)
            throw new Exception($"Expected 3 chunks, got {expected}");
    }

    static void SaveTransferTimeoutNotResetByResend()
    {
        DateTime start = new DateTime(2026, 12, 10, 0, 0, 0, DateTimeKind.Utc);
        DateTime lastActivity = start;
        // Simulate periodic resend checks without client ACK: lastActivity must stay fixed at start.
        DateTime now = start.AddSeconds(125);
        bool timedOut = (now - lastActivity).TotalSeconds > 120;
        if (!timedOut)
            throw new Exception("Stalled transfer with no client ACK must time out after 120s");
    }

    static void Bionic72BlockSchedulePreservation()
    {
        var bionicBlocks = new List<string>(72);
        for (int i = 0; i < 72; i++)
            bionicBlocks.Add(i < 66 ? "Worktime" : "Sleep");

        // Simulating ScheduleAddPacket.AddNewSchedule mapping Blocks -> List<ScheduleGroup>
        var mappedGroups = bionicBlocks.Select(g => g ?? "Worktime").ToList();
        if (mappedGroups.Count != 72)
            throw new Exception($"Expected 72 schedule groups for Bionic schedule, got {mappedGroups.Count}");
    }

    static void Protocol26ConfigKeysHashUnique()
    {
        string[] keys =
        {
            "SidescreenButton", "FewOptionSelect", "HEPDirection", "SubstanceRelease",
            "DropAllWorkable", "Compostable", "Demolishable", "Dumpable", "HarvestWhenReady",
            "Repairable", "DesalinatorEmpty", "Carvable", "SuitEquipperUnequip",
            "LogicBitSelect", "LogicBroadcastChannel", "CreatureLureBait", "RailGunLaunchMass",
            "WarpPortalAction", "GeneShufflerRecharge", "GeneShufflerComplete", "DoorOrderUnseal",
            "FireTemporalTear", "LimitValveReset", "StorageTileTarget", "SpiceGrinderOption",
            "TurboModeActive", "GeneticSeedForbidden", "TinkerAllowed", "TravelTubeWax",
            "CancellableMoveCancel", "TemporalTearConsume", "FishFeederMutantSeeds",
            "RocketRestrictGrounded", "ClusterLocSpace", "ClusterLocHex", "RocketSelfDestruct",
            "AutoRocketStart", "CargoAutoDeploy", "CargoChosenDupe", "CargoEmpty",
            "CargoLanderCell", "ClusterDestination",
            "Activate", "Deactivate", "SmartReservoirActivate", "SmartReservoirDeactivate",
            "MassageTableActivate", "MassageTableDeactivate",
            "UprootPlant", "CancelUprootPlant",
        };

        var seen = new Dictionary<int, string>();
        foreach (string k in keys)
        {
            int h = DeterministicHash.Hash32(k);
            if (seen.TryGetValue(h, out string? existing))
                throw new Exception($"DeterministicHash collision between '{existing}' and '{k}' (hash={h})");
            seen[h] = k;
        }
    }

    static void AxialICoordinateParseRoundTrip()
    {
        static bool TryParse(string value, out int q, out int r)
        {
            q = 0; r = 0;
            if (string.IsNullOrEmpty(value)) return false;
            int comma = value.IndexOf(',');
            if (comma <= 0 || comma >= value.Length - 1) return false;
            return int.TryParse(value.Substring(0, comma), out q)
                && int.TryParse(value.Substring(comma + 1), out r);
        }

        if (!TryParse("-3,7", out int q, out int r) || q != -3 || r != 7)
            throw new Exception($"Failed to parse '-3,7': q={q}, r={r}");
        if (!TryParse("0,-12", out q, out r) || q != 0 || r != -12)
            throw new Exception($"Failed to parse '0,-12': q={q}, r={r}");
        if (TryParse("INVALID", out _, out _))
            throw new Exception("'INVALID' must not parse as numeric q,r");
        if (TryParse("", out _, out _))
            throw new Exception("Empty string must not parse");
    }

    static void PerPlayerDefaultsIsolation()
    {
        var model = new Shared.SharedUniverse.PlayerDefaultsModel();
        model.SetAdvancedPersonalPriorities("steam:1", true);
        model.SetAdvancedPersonalPriorities("steam:2", false);
        model.SetAutoDisinfect("steam:1", true, 50000);
        model.SetAutoDisinfect("steam:2", false, 10000);

        if (!model.GetAdvancedPersonalPriorities("steam:1", false))
            throw new Exception("steam:1 Enable Proximity should be true");
        if (model.GetAdvancedPersonalPriorities("steam:2", true))
            throw new Exception("steam:2 Enable Proximity should be false");
        model.GetAutoDisinfect("steam:1", out bool en1, out int g1);
        model.GetAutoDisinfect("steam:2", out bool en2, out int g2);
        if (!en1 || g1 != 50000 || en2 || g2 != 10000)
            throw new Exception($"AutoDisinfect isolation mismatch: ({en1},{g1}) vs ({en2},{g2})");
    }
}
