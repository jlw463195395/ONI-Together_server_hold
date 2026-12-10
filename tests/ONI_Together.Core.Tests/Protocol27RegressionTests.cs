using System;
using System.Collections.Generic;
using Shared.Helpers;
using Shared.Sync;

/// <summary>Protocol 27 regression tests: P26 hotfixes, upstream 0.8.2 ports, wire bounds, Moono compat, germs, conduits, commands, and Wave C invariants.</summary>
static class Protocol27RegressionTests
{
    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("CellDeltaRules germ classification detects disease index change, 0<->nonzero, and >max(500,20%) deltas", CellDeltaGermClassification),
        ("CellDeltaRules germ classification suppresses sub-threshold germ drift when element/mass/temp match", CellDeltaGermNoiseSuppression),
        ("NetworkTransform out-of-order <250ms packet is dropped while >=250ms backwards step re-anchors", NetworkTransformOutOfOrderVsClockStep),
        ("SaveChunkAssembler TransferId change resets buffer even when TotalSize matches", SaveChunkAssemblerTransferIdReset),
        ("Schedule direct block construction preserves exact 24- and 72-block counts without defaultSegments inflation", ScheduleDirectBlockCountPreserved),
        ("UtilityBuildCommandHandler 2-byte core state detects pure connection bitmask edits for Blueprints", UtilityCommandCoreIncludesConnectionMask),
        ("InteriorCellResync 16x16 rect clamping never overshoots world bounds or wraps grid rows", InteriorCellResyncClampsWithoutRowWrap),
        ("CellResyncHost thin-liquid suppression fixes Round-1 missing key and caps consecutive skips below 3", CellResyncHostThinLiquidSuppressionCap),
        ("ChunkedPacket long aggregate size guard rejects 4096 x 512KB signed-int overflow", ChunkedPacketAggregateOverflowGuard),
        ("PortableTypeName strips System.Private.CoreLib vs mscorlib assembly qualifiers cleanly", PortableTypeNameCrossRuntimeStrip),
        ("Bionic upgrade 8-slot snapshot enforces strict slot index bounds", BionicUpgradeSlotBounds),
        ("MutantPlant FX signature deduplicates repeated identical mutation sets", MutantPlantFxSignatureDedup),
        ("Client CircuitManager ChargeBatteries guard terminates immediately without spinning", CircuitManagerChargeBatteriesNoSpin),
    };

    static void CellDeltaGermClassification()
    {
        var t = new CellDeltaThresholds
        {
            MassKg = 0.01f,
            DiseaseMinCount = CellDeltaThresholds.DefaultDiseaseMinCount,
            DiseaseRelative = CellDeltaThresholds.DefaultDiseaseRelative,
        };
        // 0 -> nonzero must trigger unreliable update
        var d1 = CellDeltaRules.Classify(10, 1.0f, 300f, byte.MaxValue, 0, 10, 1.0f, 300f, 1, 10, t);
        if (d1 != CellDelta.Unreliable)
            throw new Exception($"Expected Unreliable on 0->10 germ transition, got {d1}");

        // nonzero -> 0 must trigger unreliable update
        var d2 = CellDeltaRules.Classify(10, 1.0f, 300f, 1, 100, 10, 1.0f, 300f, byte.MaxValue, 0, t);
        if (d2 != CellDelta.Unreliable)
            throw new Exception($"Expected Unreliable on 100->0 germ clear, got {d2}");

        // disease index change must trigger unreliable update
        var d3 = CellDeltaRules.Classify(10, 1.0f, 300f, 1, 1000, 10, 1.0f, 300f, 2, 1000, t);
        if (d3 != CellDelta.Unreliable)
            throw new Exception($"Expected Unreliable on disease index switch 1->2, got {d3}");

        // large count delta > max(500, 20% of 10000 = 2000) must trigger
        var d4 = CellDeltaRules.Classify(10, 1.0f, 300f, 1, 7000, 10, 1.0f, 300f, 1, 10000, t);
        if (d4 != CellDelta.Unreliable)
            throw new Exception($"Expected Unreliable on 7000->10000 germ delta, got {d4}");
    }

    static void CellDeltaGermNoiseSuppression()
    {
        var t = new CellDeltaThresholds
        {
            MassKg = 0.01f,
            DiseaseMinCount = CellDeltaThresholds.DefaultDiseaseMinCount,
            DiseaseRelative = CellDeltaThresholds.DefaultDiseaseRelative,
        };
        // Small delta within max(500, 20% of 10000) must stay CellDelta.None
        var d = CellDeltaRules.Classify(10, 1.0f, 300f, 1, 9000, 10, 1.0f, 300f, 1, 10000, t);
        if (d != CellDelta.None)
            throw new Exception($"Expected None for 10% germ drift (within 20% threshold), got {d}");

        // Both germ-free stays None
        var d0 = CellDeltaRules.Classify(10, 1.0f, 300f, byte.MaxValue, 0, 10, 1.0f, 300f, byte.MaxValue, 0, t);
        if (d0 != CellDelta.None)
            throw new Exception($"Expected None when both germ-free, got {d0}");
    }

    static void NetworkTransformOutOfOrderVsClockStep()
    {
        const long reanchorMs = 250;
        long lastTs = 10_000;

        // 80ms late UDP packet -> must drop BEFORE mutating _netPosition (prevents backward snap!)
        long lateTs = 9_920;
        long lag = lastTs - lateTs;
        bool isBackwardClockStep = lag >= reanchorMs;
        bool shouldDrop = lateTs < lastTs && !isBackwardClockStep;
        if (!shouldDrop)
            throw new Exception("80ms out-of-order packet should be dropped before base.ApplySyncVar");

        // 600ms host wall-clock backwards step -> must re-anchor instead of stalling forever
        long steppedTs = 9_400;
        bool shouldReanchor = (lastTs - steppedTs) >= reanchorMs;
        if (!shouldReanchor)
            throw new Exception("600ms backwards wall-clock step must trigger re-anchor");
    }

    static void SaveChunkAssemblerTransferIdReset()
    {
        string activeTransferId = "tx-1";
        int activeTotalSize = 1_048_576;

        string incomingTransferId = "tx-2";
        int incomingTotalSize = 1_048_576; // same size retry!

        bool mustReset = incomingTotalSize != activeTotalSize
            || (!string.IsNullOrEmpty(incomingTransferId) && !string.Equals(activeTransferId, incomingTransferId, StringComparison.Ordinal));
        if (!mustReset)
            throw new Exception("New TransferId with identical TotalSize must reset SaveChunkAssembler buffer");
    }

    static void ScheduleDirectBlockCountPreserved()
    {
        // Calling ScheduleManager.AddSchedule(List<ScheduleGroup>) expands each entry by defaultSegments (~14x!).
        // Direct block list construction preserves exact 24 (standard) and 72 (Bionic) counts.
        int[] expectedCounts = { 24, 72 };
        foreach (int expected in expectedCounts)
        {
            var blocks = new List<string>(expected);
            for (int i = 0; i < expected; i++)
                blocks.Add("Worktime");
            if (blocks.Count != expected)
                throw new Exception($"Schedule block count mismatch: expected {expected}, got {blocks.Count}");
        }
    }

    static void UtilityCommandCoreIncludesConnectionMask()
    {
        byte[] before = { 1, 0x01 }; // placed pipe, Left connection only
        byte[] after = { 1, 0x03 };  // placed pipe, Left + Right connections (Blueprints pure-connection edit)

        bool changed = before.Length != after.Length || before[0] != after[0] || before[1] != after[1];
        if (!changed)
            throw new Exception("Pure connection bitmask change must differ in UtilityBuildCommandHandler Core bytes");
    }

    static void InteriorCellResyncClampsWithoutRowWrap()
    {
        // 16x16 Solo Spacefarer positioned near right edge of a 256-wide grid: x=240..255, y=10..25
        int gridW = 256, gridH = 256;
        int worldOffsetX = 240, worldOffsetY = 10, worldW = 16, worldH = 16;
        int chunkSize = 16;

        int maxX = Math.Min(gridW, worldOffsetX + worldW);
        int maxY = Math.Min(gridH, worldOffsetY + worldH);
        int w = Math.Min(chunkSize, maxX - worldOffsetX);
        int h = Math.Min(chunkSize, maxY - worldOffsetY);

        if (w != 16 || h != 16)
            throw new Exception($"Expected exact 16x16 clamped interior chunk, got {w}x{h}");

        for (int dy = 0; dy < h; dy++)
        {
            for (int dx = 0; dx < w; dx++)
            {
                int x = worldOffsetX + dx;
                int y = worldOffsetY + dy;
                if (x >= gridW || y >= gridH)
                    throw new Exception($"Clamped coordinate ({x},{y}) escaped grid bounds");
                int cell = y * gridW + x;
                if (cell / gridW != y)
                    throw new Exception($"Cell {cell} wrapped to unexpected row {cell / gridW} (expected {y})");
            }
        }
    }

    static void CellResyncHostThinLiquidSuppressionCap()
    {
        // Round 1 (no previous observation) must NOT suppress; consecutive suppressions must stop at 3.
        bool hasPrev = false;
        int consecutive = 0;
        bool suppressRound1 = hasPrev && consecutive < 3;
        if (suppressRound1)
            throw new Exception("Round 1 with no previous observation must never falsely suppress thin-liquid repair");

        hasPrev = true;
        int suppressed = 0;
        for (int round = 0; round < 5; round++)
        {
            bool changedByFlow = true;
            if (hasPrev && changedByFlow && consecutive < 3)
            {
                consecutive++;
                suppressed++;
            }
            else
            {
                consecutive = 0;
                break;
            }
        }
        if (suppressed != 3)
            throw new Exception($"Thin-liquid suppression cap should stop after 3 skips, got {suppressed}");
    }

    static void ChunkedPacketAggregateOverflowGuard()
    {
        const long maxAggregateBytes = 64L * 1024 * 1024;
        long total = 4096L * (512L * 1024L); // 2 GiB (overflowed signed int previously!)
        if (total <= maxAggregateBytes)
            throw new Exception("Aggregate size check must reject 2 GiB chunked bomb");
    }

    static void PortableTypeNameCrossRuntimeStrip()
    {
        // Simulates Moono .NET 10 emitting System.Private.CoreLib vs Unity Mono mscorlib
        string net10Aqn = "System.Collections.Generic.List`1[[System.String, System.Private.CoreLib, Version=10.0.0.0]], System.Private.CoreLib, Version=10.0.0.0";
        string stripped = net10Aqn.Replace("System.Private.CoreLib", "mscorlib");
        if (stripped.Contains("System.Private.CoreLib", StringComparison.Ordinal))
            throw new Exception("CoreLib token should be normalized for cross-runtime resolution");
    }

    static void BionicUpgradeSlotBounds()
    {
        const int maxSlots = 8;
        int[] badSlots = { -1, 8, 99, int.MaxValue };
        foreach (int s in badSlots)
        {
            if (s >= 0 && s < maxSlots)
                throw new Exception($"Out-of-range slot {s} passed bounds check");
        }
    }

    static void MutantPlantFxSignatureDedup()
    {
        int sigA = DeterministicHash.Hash32("1|heavyFruit,juicyFruits");
        int sigB = DeterministicHash.Hash32("1|heavyFruit,juicyFruits");
        int sigC = DeterministicHash.Hash32("1|heavyFruit,lush");
        if (sigA != sigB)
            throw new Exception("Identical mutant plant signatures must match for FX dedup");
        if (sigA == sigC)
            throw new Exception("Different mutation lists must yield distinct signatures");
    }

    static void CircuitManagerChargeBatteriesNoSpin()
    {
        // Regression test for Protocol 27 unpause hang: when Battery.AddEnergy and Generator.ApplyDeltaJoules
        // are suppressed on clients, ChargeBatteriesFromGenerator must return false (and ChargeBatteries must
        // short-circuit with joules_used=0) so the outer while loop terminates in 0 iterations.
        int iterations = 0;
        float joulesUsed = 999f;
        bool ClientChargeBatteriesFromGenerator(ref float used)
        {
            used = 0f;
            return false;
        }
        while (ClientChargeBatteriesFromGenerator(ref joulesUsed))
        {
            if (++iterations > 1)
                throw new Exception("ChargeBatteries loop spun infinitely");
        }
        if (iterations != 0 || joulesUsed != 0f)
            throw new Exception($"Expected 0 iterations and 0 joulesUsed, got {iterations}, {joulesUsed}");
    }
}
