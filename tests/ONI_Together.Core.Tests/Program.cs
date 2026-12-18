using Shared.Networking;
using Shared.ServerMode;

var tests = new (string Name, System.Action Run)[]
{
    ("missing snapshot is stale", () => AssertTrue(SnapshotFreshness.IsStale(false, 0, 10, 2))),
    ("recent local receipt is fresh", () => AssertFalse(SnapshotFreshness.IsStale(true, 8.5, 10, 2))),
    ("receipt at threshold remains fresh", () => AssertFalse(SnapshotFreshness.IsStale(true, 8, 10, 2))),
    ("receipt older than threshold is stale", () => AssertTrue(SnapshotFreshness.IsStale(true, 7.999, 10, 2))),
    ("local clock rollback does not mark stale", () => AssertFalse(SnapshotFreshness.IsStale(true, 11, 10, 2))),
    ("older snapshot is rejected", () => AssertFalse(SnapshotOrdering.IsStrictlyNewer(100, 99))),
    ("duplicate snapshot is rejected", () => AssertFalse(SnapshotOrdering.IsStrictlyNewer(100, 100))),
    ("newer snapshot is accepted", () => AssertTrue(SnapshotOrdering.IsStrictlyNewer(100, 101))),
    ("frame queue preserves FIFO order", FrameQueuePreservesOrder),
    ("frame queue enforces per-drain budget", FrameQueueEnforcesBudget),
    ("frame queue continues after action failure", FrameQueueContinuesAfterFailure),
    ("frame queue survives error-handler failure", FrameQueueSurvivesErrorHandlerFailure),
    ("frame queue accepts concurrent producers", FrameQueueAcceptsConcurrentProducers),
    ("placement is recent inside its grace window", PlacementRecentInsideGrace),
    ("placement expires at the grace boundary", PlacementExpiresAtGrace),
    ("unknown cell is never recent", () => AssertFalse(new RecentPlacementTracker(3).IsRecent(7, 0))),
    ("re-marking a cell restarts its window", PlacementRemarkRestartsWindow),
    ("small clock rollback keeps a placement recent", PlacementSurvivesSmallRollback),
    ("prune drops only expired placements", PlacementPruneDropsExpiredOnly),
    ("tracker rejects a non-positive grace", PlacementRejectsBadGrace),
    ("hold pauses once for overlapping reasons", HoldPausesOnceForOverlappingReasons),
    ("hold resumes only when the last reason clears", HoldResumesWhenLastReasonClears),
    ("join after a save load resumes without an unpause", HoldJoinAfterLoadResumes),
    ("hold keeps a player's pause", HoldKeepsPlayerPause),
    ("player resume overrides the hold", HoldPlayerResumeOverrides),
    ("player pause after an override is kept", HoldKeepsPauseAfterOverride),
    ("new reason pauses again after an override", HoldRepausesForNewReason),
    ("one unpause clears stacked pauses", ToggleClearsStackedPauses),
    ("hold without resume stays paused for one unpause", HoldWithoutResumeNeedsOneUnpause),
    ("empty server pauses only when it empties", HoldEmptyActsOnChange),
    ("server emptying during a join keeps the hold", HoldEmptyDuringJoin),
    ("releasing an inactive reason changes nothing", HoldIgnoresInactiveRelease),
    ("hold rejects an empty or unknown reason", HoldRejectsBadReason),
    ("reset forgets the hold", HoldResetForgets),
    ("resume stops at the step limit", HoldResumeIsBounded),
}.Concat(EntityDiffTests.All).Concat(CellGatedQueueTests.All).Concat(EntityDigestTests.All).ToArray();

tests = tests.Concat(DeterministicHashTests.All).Concat(SharedUniverseTests.All).Concat(ClaimFlowTests.All).Concat(HomePickerTests.All).Concat(PlantBranchTests.All).Concat(StorageReconcileTests.All).Concat(ImmigrationTests.All).Concat(CommandTests.All).Concat(HostFlowTests.All).Concat(HighTickSyncTests.All).Concat(CellResyncTests.All).Concat(RocketTests.All).Concat(RocketFlightTests.All).Concat(PerPlayerTests.All).Concat(PodMailTests.All).Concat(QuickCheckpointTests.All).Concat(BehaviourLookupAndCritterOrderTests.All).Concat(Protocol22RegressionTests.All).Concat(Protocol23RegressionTests.All).Concat(Protocol24RegressionTests.All).Concat(Protocol25RegressionTests.All).Concat(Protocol26RegressionTests.All).Concat(Protocol27RegressionTests.All).Concat(Protocol28WorldTimelineTests.All).Concat(Protocol29NetcodeTests.All).Concat(DedicatedServerCoreTests.All).Concat(AuditFixRegressionTests.All).Concat(Wave1SyncTests.All).Concat(Protocol30Wave2Tests.All).Concat(Protocol30Wave3Tests.All).Concat(Protocol30Wave4Tests.All).Concat(DedicatedWebBridgeTests.All).Concat(DedicatedDiagnosticsTests.All).Concat(DesyncRulesTests.All).Concat(TextInputFocusTests.All).ToArray();

tests = tests.Concat(SyncSnapshotTests.All).ToArray(); // own line: keeps merges with other branches' test lists clean
tests = tests.Concat(SnapshotC366Tests.All).ToArray(); // own line, as above
tests = tests.Concat(GameplayFixTests.All).ToArray(); // own line, as above
tests = tests.Concat(PerfMotionTests.All).ToArray(); // own line, as above
tests = tests.Concat(PerfNetTests.All).ToArray(); // own line, as above (perf/net)
tests = tests.Concat(UtilitySyncAuditTests.All).ToArray(); // own line, as above (utility/tube audit)
tests = tests.Concat(SyncSweepTests.All).ToArray(); // own line, as above (sync sweep 12-15)
tests = tests.Concat(ConsumablePermissionTests.All).ToArray(); // own line, as above (diet permissions 12-15)
tests = tests.Concat(WorldClockTests.All).ToArray(); // own line, as above (per-planet day clock 12-15)
tests = tests.Concat(CheckpointCommandTests.All).ToArray(); // own line, as above (/checkpoint command 12-15)
tests = tests.Concat(SolidConduitSyncTests.All).ToArray(); // own line, as above (solid conveyor sync 12-16)
tests = tests.Concat(WorldPinnedResourceTests.All).ToArray(); // own line, as above (pinned resources sync 12-16)
tests = tests.Concat(Protocol37LiveWorldSwapTests.All).ToArray(); // own line, as above (zero-disruption hot-join + live home swap 12-16)
tests = tests.Concat(Protocol38VacuumSyncTests.All).ToArray(); // own line, as above (3-layer vacuum sync + VacuumEchoQueue 12-18)
tests = tests.Concat(SimEdgePhase1Tests.All).ToArray(); // own line, as above (Phase 1 Sim-Edge + Phase 0 probes 12-18)
tests = tests.Concat(CellStepOrderTests.All).Concat(WorldEpochFilterTests.All).Concat(ReliableLatestTrackerTests.All).ToArray(); // own line: Slice 2 (protocol 39) cell order + reliable latest
tests = tests.Concat(ConduitCodecRoundTripTests.All).Concat(FallingBatchTests.All).ToArray(); // own line: Slice 2 (protocol 39) compact codecs + governor loss
tests = tests.Concat(SyncVarHoldTests.All).ToArray(); // own line: Slice 2 review fix (SyncVarHold for single fields, quiet retry)
tests = tests.Concat(HotCellSetTests.All).Concat(HotThresholdTests.All).ToArray(); // own line: Slice 3a hot cells
tests = tests.Concat(LogicTickPlayoutTests.All).ToArray(); // ---- Slice 3c: logic tick bundle ----
tests = tests.Concat(ConduitClientInterpolationTests.All).ToArray(); // own line: Slice 3b (frozen client pipes, tick-edge re-phase, pulses, 0.1 K)
tests = tests.Concat(LogicTickLiveSwapTests.All).ToArray(); // own line: Slice 4 (Slice 3 review: logic bundles across a live world swap)
tests = tests.Concat(MirrorWriteFilterTests.All).ToArray(); // own line: Slice 4a (native mirror write whitelist, callback handles)
tests = tests.Concat(TempRadCodecAndDeltaTests.All).ToArray(); // own line: Slice 4b (thermal streams: codecs, thresholds, shadows, caps)
tests = tests.Concat(RigCompareTests.All).ToArray(); // own line: Slice 4c (extreme-engineering rigs: host vs client compare rules)

var failures = 0;
foreach (var test in tests)
{
    try
    {
        test.Run();
        Console.WriteLine($"PASS {test.Name}");
    }
    catch (Exception ex)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {ex.Message}");
    }
}

Console.WriteLine($"RESULT {tests.Length - failures} passed, {failures} failed");
return failures == 0 ? 0 : 1;

static void FrameQueuePreservesOrder()
{
    var queue = new FrameActionQueue();
    var observed = new List<int>();
    queue.Enqueue(() => observed.Add(1));
    queue.Enqueue(() => observed.Add(2));
    queue.Enqueue(() => observed.Add(3));

    AssertEqual(3, queue.Drain(10));
    AssertSequence(new[] { 1, 2, 3 }, observed);
    AssertEqual(0, queue.Count);
}

static void FrameQueueEnforcesBudget()
{
    var queue = new FrameActionQueue();
    var executed = 0;
    for (var i = 0; i < 5; i++)
        queue.Enqueue(() => executed++);

    AssertEqual(2, queue.Drain(2));
    AssertEqual(2, executed);
    AssertEqual(3, queue.Count);
    AssertEqual(3, queue.Drain(10));
    AssertEqual(5, executed);
}

static void FrameQueueContinuesAfterFailure()
{
    var queue = new FrameActionQueue();
    var executed = false;
    Exception? observed = null;
    queue.Enqueue(() => throw new InvalidOperationException("boom"));
    queue.Enqueue(() => executed = true);

    AssertEqual(2, queue.Drain(10, ex => observed = ex));
    AssertTrue(executed);
    AssertTrue(observed is InvalidOperationException);
}

static void FrameQueueSurvivesErrorHandlerFailure()
{
    var queue = new FrameActionQueue();
    var executed = false;
    queue.Enqueue(() => throw new InvalidOperationException("action failed"));
    queue.Enqueue(() => executed = true);

    AssertEqual(2, queue.Drain(10, _ => throw new InvalidOperationException("logger failed")));
    AssertTrue(executed);
}

static void FrameQueueAcceptsConcurrentProducers()
{
    var queue = new FrameActionQueue();
    var executed = 0;
    Parallel.For(0, 1000, _ => queue.Enqueue(() => Interlocked.Increment(ref executed)));

    AssertEqual(1000, queue.Count);
    AssertEqual(1000, queue.Drain(1000));
    AssertEqual(1000, executed);
}

static void PlacementRecentInsideGrace()
{
    var tracker = new RecentPlacementTracker(3);
    tracker.Mark(5, 10);
    AssertTrue(tracker.IsRecent(5, 10));
    AssertTrue(tracker.IsRecent(5, 12.999));
}

static void PlacementExpiresAtGrace()
{
    var tracker = new RecentPlacementTracker(3);
    tracker.Mark(5, 10);
    AssertFalse(tracker.IsRecent(5, 13));
}

static void PlacementRemarkRestartsWindow()
{
    var tracker = new RecentPlacementTracker(3);
    tracker.Mark(5, 10);
    tracker.Mark(5, 12);
    AssertTrue(tracker.IsRecent(5, 14.5));
    AssertEqual(1, tracker.Count);
}

static void PlacementSurvivesSmallRollback()
{
    var tracker = new RecentPlacementTracker(3);
    tracker.Mark(5, 10);
    AssertTrue(tracker.IsRecent(5, 9));
    AssertFalse(tracker.IsRecent(5, 6));
}

static void PlacementPruneDropsExpiredOnly()
{
    var tracker = new RecentPlacementTracker(3);
    tracker.Mark(1, 0);
    tracker.Mark(2, 9);
    AssertEqual(1, tracker.Prune(10));
    AssertEqual(1, tracker.Count);
    AssertFalse(tracker.IsRecent(1, 10));
    AssertTrue(tracker.IsRecent(2, 10));
}

static void PlacementRejectsBadGrace()
{
    AssertThrows<ArgumentOutOfRangeException>(() => new RecentPlacementTracker(0));
    AssertThrows<ArgumentOutOfRangeException>(() => new RecentPlacementTracker(double.NaN));
}

static void HoldPausesOnceForOverlappingReasons()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    AssertEqual(PauseHoldAction.Pause, Applied(hold.Acquire(PauseHoldReason.Starting), game));
    AssertEqual(PauseHoldAction.None, Applied(hold.Acquire(PauseHoldReason.Joining), game));
    AssertEqual(PauseHoldAction.None, Applied(hold.Acquire(PauseHoldReason.HardSync), game));
    AssertEqual(1, game.Count);
    AssertTrue(hold.OwnsPause);
}

static void HoldResumesWhenLastReasonClears()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    Applied(hold.Acquire(PauseHoldReason.Starting), game);
    Applied(hold.Acquire(PauseHoldReason.Joining), game);
    AssertEqual(PauseHoldAction.None, Applied(hold.Release(PauseHoldReason.Joining, true), game));
    AssertTrue(game.IsPaused);
    AssertEqual(PauseHoldAction.Resume, Applied(hold.Release(PauseHoldReason.Starting, true), game));
    AssertEqual(0, game.Count);
    AssertFalse(hold.OwnsPause);
}

static void HoldJoinAfterLoadResumes()
{
    // 188 baseline: load pause + server start + save request left three pauses.
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    game.Pause(); // Game.OnSpawn pauses every loaded save
    Applied(hold.Acquire(PauseHoldReason.Starting), game);
    Applied(hold.Acquire(PauseHoldReason.Joining), game);
    AssertEqual(2, game.Count);
    AssertEqual(PauseHoldAction.Resume, Applied(hold.Release(PauseHoldReason.All, true), game));
    AssertFalse(game.IsPaused);
}

static void HoldKeepsPlayerPause()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    game.Toggle(); // a player pauses
    AssertTrue(hold.PlayerPaused);
    Applied(hold.Acquire(PauseHoldReason.Joining), game);
    AssertEqual(2, game.Count);
    AssertEqual(PauseHoldAction.Unpause, Applied(hold.Release(PauseHoldReason.All, true), game));
    AssertEqual(1, game.Count);
    game.Toggle(); // one press resumes
    AssertFalse(game.IsPaused);
}

static void HoldPlayerResumeOverrides()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    game.Pause(); // load pause under the hold
    Applied(hold.Acquire(PauseHoldReason.Joining), game);
    game.Toggle(); // one press, although two pauses are counted
    AssertFalse(game.IsPaused);
    AssertFalse(hold.OwnsPause);
    AssertEqual(PauseHoldReason.Joining, hold.Reasons);
    AssertEqual(PauseHoldAction.None, Applied(hold.Release(PauseHoldReason.All, true), game));
    AssertFalse(game.IsPaused);
}

static void HoldKeepsPauseAfterOverride()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    Applied(hold.Acquire(PauseHoldReason.HardSync), game);
    game.Toggle(); // player resumes
    game.Toggle(); // and pauses again
    AssertEqual(1, game.Count);
    AssertEqual(PauseHoldAction.None, Applied(hold.Release(PauseHoldReason.All, true), game));
    AssertEqual(1, game.Count);
}

static void HoldRepausesForNewReason()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    Applied(hold.Acquire(PauseHoldReason.Joining), game);
    game.Toggle(); // player resumes during the first join
    AssertEqual(PauseHoldAction.Pause, Applied(hold.Acquire(PauseHoldReason.Joining), game));
    AssertEqual(1, game.Count);
    AssertTrue(hold.OwnsPause);
}

static void ToggleClearsStackedPauses()
{
    var hold = new PauseHold();
    var host = new FakeSpeedControl(hold);
    host.Pause();
    host.Pause();
    host.Pause();
    host.Toggle();
    AssertEqual(0, host.Count);

    var client = new FakeSpeedControl(null); // clients only mirror the host
    client.Pause();
    client.Pause();
    client.Toggle();
    AssertEqual(0, client.Count);
}

static void HoldWithoutResumeNeedsOneUnpause()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    game.Pause();
    Applied(hold.Acquire(PauseHoldReason.Starting), game);
    AssertEqual(PauseHoldAction.None, Applied(hold.Release(PauseHoldReason.All, false), game));
    AssertTrue(game.IsPaused);
    AssertFalse(hold.OwnsPause);
    game.Toggle();
    AssertFalse(game.IsPaused);
}

static void HoldEmptyActsOnChange()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    AssertEqual(PauseHoldAction.Pause, Applied(hold.Set(PauseHoldReason.Empty, true, true), game));
    game.Toggle(); // someone resumes the empty server on purpose
    AssertEqual(PauseHoldAction.None, Applied(hold.Set(PauseHoldReason.Empty, true, true), game));
    AssertFalse(game.IsPaused);
    AssertEqual(PauseHoldAction.None, Applied(hold.Set(PauseHoldReason.Empty, false, true), game));
    AssertEqual(PauseHoldAction.Pause, Applied(hold.Set(PauseHoldReason.Empty, true, true), game));
    AssertEqual(1, game.Count);
}

static void HoldEmptyDuringJoin()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    Applied(hold.Acquire(PauseHoldReason.Joining), game);
    // The joining player dropped and nobody is left: empty first, then the join ends.
    AssertEqual(PauseHoldAction.None, Applied(hold.Set(PauseHoldReason.Empty, true, true), game));
    AssertEqual(PauseHoldAction.None, Applied(hold.Release(PauseHoldReason.Joining | PauseHoldReason.HardSync, true), game));
    AssertEqual(1, game.Count);
    AssertEqual(PauseHoldReason.Empty, hold.Reasons);
    AssertEqual(PauseHoldAction.Resume, Applied(hold.Release(PauseHoldReason.All, true), game));
    AssertEqual(0, game.Count);
}

static void HoldIgnoresInactiveRelease()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    Applied(hold.Acquire(PauseHoldReason.Starting), game);
    AssertEqual(PauseHoldAction.None, Applied(hold.Release(PauseHoldReason.HardSync, true), game));
    AssertEqual(PauseHoldReason.Starting, hold.Reasons);
    AssertTrue(hold.OwnsPause);
    AssertEqual(1, game.Count);
}

static void HoldRejectsBadReason()
{
    AssertThrows<ArgumentOutOfRangeException>(() => new PauseHold().Acquire(PauseHoldReason.None));
    AssertThrows<ArgumentOutOfRangeException>(() => new PauseHold().Acquire((PauseHoldReason)64));
    AssertThrows<ArgumentOutOfRangeException>(() => new PauseHold().Set(PauseHoldReason.None, true, true));
}

static void HoldResetForgets()
{
    var hold = new PauseHold();
    var game = new FakeSpeedControl(hold);
    game.Toggle();
    Applied(hold.Acquire(PauseHoldReason.Starting | PauseHoldReason.Empty), game);
    hold.Reset();
    AssertEqual(PauseHoldReason.None, hold.Reasons);
    AssertFalse(hold.OwnsPause);
    AssertFalse(hold.PlayerPaused);
    AssertEqual(PauseHoldAction.Pause, hold.Acquire(PauseHoldReason.Starting));
}

static void HoldResumeIsBounded()
{
    var stuck = new StuckPauseCounter();
    PauseHold.Apply(PauseHoldAction.Resume, stuck);
    AssertEqual(PauseHold.MaxResumeSteps, stuck.Unpauses);
}

static PauseHoldAction Applied(PauseHoldAction action, IPauseCounter game)
{
    PauseHold.Apply(action, game);
    return action;
}

static void AssertThrows<TException>(System.Action action) where TException : Exception
{
    try
    {
        action();
    }
    catch (TException)
    {
        return;
    }

    throw new InvalidOperationException($"expected {typeof(TException).Name}");
}

static void AssertEqual<T>(T expected, T actual) where T : notnull
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"expected {expected}, got {actual}");
}

static void AssertSequence(IReadOnlyList<int> expected, IReadOnlyList<int> actual)
{
    if (expected.Count != actual.Count)
        throw new InvalidOperationException($"expected {expected.Count} items, got {actual.Count}");

    for (var i = 0; i < expected.Count; i++)
        AssertEqual(expected[i], actual[i]);
}

static void AssertTrue(bool value)
{
    if (!value)
        throw new InvalidOperationException("expected true");
}

static void AssertFalse(bool value)
{
    if (value)
        throw new InvalidOperationException("expected false");
}

/// <summary>
/// ONI's SpeedControlScreen pause counter (Pause adds one, Unpause removes one down to zero,
/// TogglePause picks by IsPaused) plus what the mod's Harmony patches report to the hold.
/// </summary>
sealed class FakeSpeedControl : IPauseCounter
{
    private readonly PauseHold? _hold;

    public FakeSpeedControl(PauseHold? hold) => _hold = hold;

    public int Count { get; private set; }

    public bool IsPaused => Count > 0;

    public void Pause() => Count++;

    public void Unpause()
    {
        Count = Math.Max(0, Count - 1);
        if (Count == 0)
            _hold?.OnRunning(); // Unpause postfix
    }

    /// <summary>A player's toggle: ONI's TogglePause, then the mod's TogglePause postfix.</summary>
    public void Toggle()
    {
        bool wasPaused = IsPaused;
        if (wasPaused)
            Unpause();
        else
            Pause();

        var action = _hold != null ? _hold.OnToggle(wasPaused, IsPaused) : PauseHold.ResolveToggle(wasPaused, IsPaused);
        PauseHold.Apply(action, this);
    }
}

/// <summary>A counter that never clears, to prove Resume terminates.</summary>
sealed class StuckPauseCounter : IPauseCounter
{
    public int Unpauses { get; private set; }

    public bool IsPaused => true;

    public void Pause() { }

    public void Unpause() => Unpauses++;
}
