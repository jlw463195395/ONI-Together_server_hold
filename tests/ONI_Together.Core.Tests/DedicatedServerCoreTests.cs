using System;
using System.Collections.Generic;
using Shared.ServerMode;
using Shared.SharedUniverse;

internal static class DedicatedServerCoreTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("Dedicated: Cold Boot freezes claimed homes+secondaries while Hot Reload preserves running state", ColdBootVsHotReloadFreezeTargets),
        ("Dedicated: A3 unclaimed-world rule + flying rocket + empty fresh universe idle detection", A3AllFrozenAndFlyingRocket),
        ("Dedicated: Cold-boot deadlock fix sets AutoGlobalPause even when SpeedControl already paused, then drains & wakes 64 FPS", ColdBootDeadlockFixAndSpaceWake),
        ("Dedicated: Transient operational hold blocks premature global unpause while keeping 64 FPS", TransientHoldAndManualOpPause),
        ("Dedicated: SpeedGovernanceModel single player free, multi-player min(desired), limiter lift on pause/disconnect/raise", SpeedGovernanceMinActiveRunning),
        ("Dedicated: SpeedGovernanceModel Free, Locked, OP override, unclaimed fallback, and bounds", SpeedGovernancePoliciesAndEdgeCases),
        ("Dedicated: JoinReplayBuffer FIFO order, overflow invalidation, expiry, world-transition, and coalesced clone", JoinReplayBufferBehavior),
        ("Dedicated: DedicatedCommandParser parses all 11 commands, enforces OP matrix, sanitizes tags, handles errors", CommandParserAndAuthorityMatrix),
        ("Dedicated: DedicatedServerConfigData defaults, clamping normalization, and admin key CRUD", ConfigDefaultsNormalizationAndAdmins),
        ("Dedicated: PauseHold SnapshotCapture transient reason integrates cleanly with PauseHold", PauseHoldSnapshotCaptureReason),
    };

    private static void ColdBootVsHotReloadFreezeTargets()
    {
        var homes = new[] { 3, 0, 1 };
        var secondaries = new[] { 5, 1, -1 };

        // Cold boot on dedicated server freezes all valid claimed homes + secondaries (deduped, sorted)
        var cold = DedicatedTimelinePolicy.ComputeColdBootFreezeTargets(homes, secondaries, isDedicatedServer: true, isHotReloadTransition: false);
        AssertSeq(new[] { 0, 1, 3, 5 }, cold);

        // Hot reload / QuickSL / Single-World Rollback preserves online players' running state (empty freeze list!)
        var hotReload = DedicatedTimelinePolicy.ComputeColdBootFreezeTargets(homes, secondaries, isDedicatedServer: true, isHotReloadTransition: true);
        AssertEqual(0, hotReload.Count);

        // Non-dedicated listen server never applies dedicated cold-boot freeze
        var listen = DedicatedTimelinePolicy.ComputeColdBootFreezeTargets(homes, secondaries, isDedicatedServer: false, isHotReloadTransition: false);
        AssertEqual(0, listen.Count);
    }

    private static void A3AllFrozenAndFlyingRocket()
    {
        var model = new WorldTimelineModel();
        var discovered = new[] { 0, 1, 2, 3, 4 }; // 0,1 claimed homes; 2,3,4 unclaimed shared worlds!
        var claimedHomes = new[] { 0, 1 };
        model.EnsureWorlds(discovered, 100.0);

        // Cold boot freezes claimed homes 0 & 1 with Offline; unclaimed 2,3,4 stay unpaused in model
        model.FreezePlayerOffline(claimedHomes, 100.0, 100.0);

        // Listen server: sees unclaimed 2,3,4 unpaused -> NOT allFrozen
        AssertFalse(DedicatedTimelinePolicy.IsAllFrozen(model, discovered, claimedHomes, null, hasFlyingRocketInterior: false, isDedicatedServer: false, onlineRemotePlayerCount: 0));

        // Dedicated server A3 rule: NO claimed home running & NO flying rocket -> allFrozen == true (even though 2,3,4 are unclaimed!)
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(model, discovered, claimedHomes, null, hasFlyingRocketInterior: false, isDedicatedServer: true, onlineRemotePlayerCount: 0));

        // Player 1 connects -> Offline converts to Player pause; STILL frozen until Space pressed!
        model.MarkPlayerReconnected(new[] { 0 });
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(model, discovered, claimedHomes, null, hasFlyingRocketInterior: false, isDedicatedServer: true, onlineRemotePlayerCount: 1));

        // P1-1: Empty 0-player dedicated server MUST sleep even with a flying rocket interior;
        // once >= 1 player is online, the flying rocket keeps the server awake even when all claimed homes are paused!
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(model, discovered, claimedHomes, null, hasFlyingRocketInterior: true, isDedicatedServer: true, onlineRemotePlayerCount: 0));
        AssertFalse(DedicatedTimelinePolicy.IsAllFrozen(model, discovered, claimedHomes, null, hasFlyingRocketInterior: true, isDedicatedServer: true, onlineRemotePlayerCount: 1));

        // Player 1 presses Space on home 0 -> unfreezes w0 -> server wakes up (and unclaimed shared worlds run too!)
        AssertTrue(model.ResumeWorld(0, WorldPauseReason.Player | WorldPauseReason.Offline | WorldPauseReason.Host, 120.0, out _));
        AssertFalse(DedicatedTimelinePolicy.IsAllFrozen(model, discovered, claimedHomes, null, hasFlyingRocketInterior: false, isDedicatedServer: true, onlineRemotePlayerCount: 1));

        // Player 1 disconnects -> w0 frozen Offline again -> back to allFrozen == true!
        model.FreezePlayerOffline(new[] { 0 }, 200.0, 100.0);
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(model, discovered, claimedHomes, null, hasFlyingRocketInterior: false, isDedicatedServer: true, onlineRemotePlayerCount: 0));

        // Fresh empty dedicated server (0 claimed homes, 0 online players) sleeps; wakes when first player joins to claim!
        var fresh = new WorldTimelineModel();
        fresh.EnsureWorlds(new[] { 0, 1 }, 0.0);
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(fresh, new[] { 0, 1 }, Array.Empty<int>(), null, false, isDedicatedServer: true, onlineRemotePlayerCount: 0));
        AssertFalse(DedicatedTimelinePolicy.IsAllFrozen(fresh, new[] { 0, 1 }, Array.Empty<int>(), null, false, isDedicatedServer: true, onlineRemotePlayerCount: 1));
    }

    private static void ColdBootDeadlockFixAndSpaceWake()
    {
        // Step 1: Cold boot where Game.OnSpawn ALREADY left speed.IsPaused == true and currentlyAutoGlobalPaused == false.
        var coldBoot = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
            allFrozen: true,
            currentlyAutoGlobalPaused: false,
            speedCurrentlyPaused: true,
            hasTransientOperationalHold: false,
            manualGlobalPauseByOp: false,
            isDedicatedServer: true,
            activeFrameRate: 64,
            idleFrameRate: 12);

        // MUST latch AutoGlobalPause = true even though speed was already paused! And drop FPS to 12.
        AssertTrue(coldBoot.AllFrozen);
        AssertTrue(coldBoot.NextAutoGlobalPauseFromAllWorlds);
        AssertEqual(GlobalPauseTransition.None, coldBoot.Transition); // already paused, don't double-stack!
        AssertEqual(12, coldBoot.TargetFrameRate);
        AssertFalse(coldBoot.ShouldWakeFrameSleep);

        // Step 2: Player presses Space -> allFrozen becomes false -> drains pause counts & wakes 64 FPS immediately!
        var wake = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
            allFrozen: false,
            currentlyAutoGlobalPaused: true,
            speedCurrentlyPaused: true,
            hasTransientOperationalHold: false,
            manualGlobalPauseByOp: false,
            isDedicatedServer: true,
            activeFrameRate: 64,
            idleFrameRate: 12);

        AssertFalse(wake.AllFrozen);
        AssertFalse(wake.NextAutoGlobalPauseFromAllWorlds);
        AssertEqual(GlobalPauseTransition.ReleaseAutoPauseAndDrain, wake.Transition);
        AssertEqual(64, wake.TargetFrameRate);
        AssertTrue(wake.ShouldWakeFrameSleep);

        // Step 3: Player disconnects while running -> engages global pause & drops back to 12 FPS!
        var sleep = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
            allFrozen: true,
            currentlyAutoGlobalPaused: false,
            speedCurrentlyPaused: false,
            hasTransientOperationalHold: false,
            manualGlobalPauseByOp: false,
            isDedicatedServer: true,
            activeFrameRate: 64,
            idleFrameRate: 12);

        AssertTrue(sleep.NextAutoGlobalPauseFromAllWorlds);
        AssertEqual(GlobalPauseTransition.EngageAutoPause, sleep.Transition);
        AssertEqual(12, sleep.TargetFrameRate);
    }

    private static void TransientHoldAndManualOpPause()
    {
        // Transient Joining / HardSync / SnapshotCapture hold blocks unpausing while keeping 64 FPS active.
        var held = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
            allFrozen: false,
            currentlyAutoGlobalPaused: false,
            speedCurrentlyPaused: true,
            hasTransientOperationalHold: true,
            manualGlobalPauseByOp: false,
            isDedicatedServer: true,
            activeFrameRate: 64,
            idleFrameRate: 12);

        AssertEqual(GlobalPauseTransition.None, held.Transition);
        AssertEqual(64, held.TargetFrameRate);
        AssertTrue(held.ShouldWakeFrameSleep);

        // Even when allFrozen == true (idle cold-boot server), a transient operational hold (Joining / HardSync / SnapshotCapture)
        // MUST keep ActiveFrameRate (64 FPS) and wake frame sleep so transfers/reloads do not crawl at 12 FPS!
        var heldWhileIdle = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
            allFrozen: true,
            currentlyAutoGlobalPaused: true,
            speedCurrentlyPaused: true,
            hasTransientOperationalHold: true,
            manualGlobalPauseByOp: false,
            isDedicatedServer: true,
            activeFrameRate: 64,
            idleFrameRate: 12);

        AssertTrue(heldWhileIdle.AllFrozen);
        AssertTrue(heldWhileIdle.NextAutoGlobalPauseFromAllWorlds);
        AssertEqual(GlobalPauseTransition.None, heldWhileIdle.Transition);
        AssertEqual(64, heldWhileIdle.TargetFrameRate);
        AssertTrue(heldWhileIdle.ShouldWakeFrameSleep);
        AssertTrue(DedicatedTimelinePolicy.MaxDrainUnpauseSteps >= 16);

        // OP manual global pause forces pause & idle FPS even when worlds are unpaused.
        var opPaused = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
            allFrozen: false,
            currentlyAutoGlobalPaused: false,
            speedCurrentlyPaused: false,
            hasTransientOperationalHold: false,
            manualGlobalPauseByOp: true,
            isDedicatedServer: true,
            activeFrameRate: 64,
            idleFrameRate: 12);

        AssertFalse(opPaused.NextAutoGlobalPauseFromAllWorlds);
        AssertEqual(GlobalPauseTransition.EngageAutoPause, opPaused.Transition);
        AssertEqual(12, opPaused.TargetFrameRate);

        AssertTrue(DedicatedTimelinePolicy.HasTransientOperationalHold(PauseHoldReason.Joining));
        AssertTrue(DedicatedTimelinePolicy.HasTransientOperationalHold(PauseHoldReason.HardSync));
        AssertTrue(DedicatedTimelinePolicy.HasTransientOperationalHold(PauseHoldReason.SnapshotCapture));
        AssertFalse(DedicatedTimelinePolicy.HasTransientOperationalHold(PauseHoldReason.Starting | PauseHoldReason.Empty));
    }

    private static void SpeedGovernanceMinActiveRunning()
    {
        var gov = new SpeedGovernanceModel();

        // Single running player A gets 100% free 1x / 2x / 3x
        var onlyA = new[] { new SpeedVoter("guid:aaa", "Alice", hasRunningOwnedHome: true, hasAnyOwnedHome: true) };
        gov.SetPlayerDesiredSpeed("guid:aaa", 2); // 3x
        var d1 = gov.Evaluate(onlyA);
        AssertEqual(2, d1.EffectiveSpeed);
        AssertFalse(d1.WasClamped);
        AssertTrue(d1.LimitingPlayerKey == null);
        AssertEqual(1, d1.ActiveVoterCount);

        // Player B joins and unpauses their home (defaults to 1x = 0) -> clamps Alice's 3x to 1x with Bob as limiter!
        var bothRunning = new[]
        {
            new SpeedVoter("guid:aaa", "Alice", hasRunningOwnedHome: true, hasAnyOwnedHome: true),
            new SpeedVoter("guid:bbb", "Bob", hasRunningOwnedHome: true, hasAnyOwnedHome: true),
        };
        var d2 = gov.Evaluate(bothRunning);
        AssertEqual(0, d2.EffectiveSpeed);
        AssertTrue(d2.WasClamped);
        AssertEqual("guid:bbb", d2.LimitingPlayerKey!);
        AssertEqual("Bob", d2.LimitingPlayerName!);
        AssertEqual(2, d2.ActiveVoterCount);

        // Bob raises desired speed to 2x (1) -> effective lifts to 2x, still limiting Alice (3x)
        gov.SetPlayerDesiredSpeed("guid:bbb", 1);
        var d3 = gov.Evaluate(bothRunning);
        AssertEqual(1, d3.EffectiveSpeed);
        AssertTrue(d3.WasClamped);
        AssertEqual("Bob", d3.LimitingPlayerName!);

        // Bob raises to 3x (2) -> no clamping, limiter clears
        gov.SetPlayerDesiredSpeed("guid:bbb", 2);
        var d4 = gov.Evaluate(bothRunning);
        AssertEqual(2, d4.EffectiveSpeed);
        AssertFalse(d4.WasClamped);
        AssertTrue(d4.LimitingPlayerKey == null);

        // Bob drops back to 1x (0), then pauses his home -> Alice immediately lifts back to 3x!
        gov.SetPlayerDesiredSpeed("guid:bbb", 0);
        var bobPaused = new[]
        {
            new SpeedVoter("guid:aaa", "Alice", hasRunningOwnedHome: true, hasAnyOwnedHome: true),
            new SpeedVoter("guid:bbb", "Bob", hasRunningOwnedHome: false, hasAnyOwnedHome: true),
        };
        var d5 = gov.Evaluate(bobPaused);
        AssertEqual(2, d5.EffectiveSpeed);
        AssertFalse(d5.WasClamped);
        AssertEqual(1, d5.ActiveVoterCount);

        // Bob unpauses then disconnects -> RemovePlayer + onlyA -> Alice stays 3x
        gov.RemovePlayer("guid:bbb");
        var d6 = gov.Evaluate(onlyA);
        AssertEqual(2, d6.EffectiveSpeed);
        AssertFalse(d6.WasClamped);
    }

    private static void SpeedGovernancePoliciesAndEdgeCases()
    {
        var gov = new SpeedGovernanceModel();

        // Boundary clamping (<0 and >2)
        gov.SetPlayerDesiredSpeed("guid:aaa", 99);
        AssertTrue(gov.TryGetPlayerDesiredSpeed("guid:aaa", out int clampedHigh) && clampedHigh == 2);
        gov.SetPlayerDesiredSpeed("guid:bbb", -5);
        AssertTrue(gov.TryGetPlayerDesiredSpeed("guid:bbb", out int clampedLow) && clampedLow == 0);

        // Unclaimed online player fallback: ignored while any claimed home is running, included if none is running
        var aliceRunningBobUnclaimed = new[]
        {
            new SpeedVoter("guid:aaa", "Alice", hasRunningOwnedHome: true, hasAnyOwnedHome: true),
            new SpeedVoter("guid:bbb", "Bob", hasRunningOwnedHome: false, hasAnyOwnedHome: false),
        };
        var dIgnored = gov.Evaluate(aliceRunningBobUnclaimed);
        AssertEqual(2, dIgnored.EffectiveSpeed); // Bob ignored because Alice's claimed home is running
        AssertEqual(1, dIgnored.ActiveVoterCount);

        var alicePausedBobUnclaimed = new[]
        {
            new SpeedVoter("guid:aaa", "Alice", hasRunningOwnedHome: false, hasAnyOwnedHome: true),
            new SpeedVoter("guid:bbb", "Bob", hasRunningOwnedHome: false, hasAnyOwnedHome: false),
        };
        var dFallback = gov.Evaluate(alicePausedBobUnclaimed);
        AssertEqual(0, dFallback.EffectiveSpeed); // Bob included as fallback voter
        AssertEqual(1, dFallback.ActiveVoterCount);

        // Free policy follows latest speed set
        gov.Policy = DedicatedSpeedPolicy.Free;
        gov.SetPlayerDesiredSpeed("guid:aaa", 2);
        AssertEqual(2, gov.Evaluate(aliceRunningBobUnclaimed).EffectiveSpeed);

        // Locked policy enforces LockedSpeed
        gov.Policy = DedicatedSpeedPolicy.Locked;
        gov.LockedSpeed = 1;
        var dLocked = gov.Evaluate(aliceRunningBobUnclaimed);
        AssertEqual(1, dLocked.EffectiveSpeed);
        AssertTrue(dLocked.WasClamped);

        // OP temporary override beats every policy until cleared with null (auto)
        gov.Policy = DedicatedSpeedPolicy.MinActiveRunning;
        gov.SetOpOverride(2);
        var dOp = gov.Evaluate(new[]
        {
            new SpeedVoter("guid:aaa", "Alice", true, true),
            new SpeedVoter("guid:bbb", "Bob", true, true),
        });
        AssertEqual(2, dOp.EffectiveSpeed);
        AssertTrue(dOp.IsOpOverride);

        gov.SetOpOverride(null);
        var dAuto = gov.Evaluate(new[]
        {
            new SpeedVoter("guid:aaa", "Alice", true, true),
            new SpeedVoter("guid:bbb", "Bob", true, true),
        });
        AssertEqual(0, dAuto.EffectiveSpeed);
        AssertFalse(dAuto.IsOpOverride);
    }

    private static void JoinReplayBufferBehavior()
    {
        // Bad constructor args
        AssertThrows<ArgumentOutOfRangeException>(() => new JoinReplayBuffer(0, 60.0, 0.0));
        AssertThrows<ArgumentOutOfRangeException>(() => new JoinReplayBuffer(1024, 0.0, 0.0));

        // FIFO order + empty payload tolerance + clone
        var buf = new JoinReplayBuffer(maxBytes: 32, maxAgeSeconds: 60.0, createdAtSeconds: 100.0);
        AssertTrue(buf.TryEnqueue(null, 1, false, 101.0));
        AssertTrue(buf.TryEnqueue(Array.Empty<byte>(), 1, false, 101.0));
        AssertEqual(0, buf.Count);

        var p1 = new byte[] { 1, 2, 3, 4 };
        var p2 = new byte[] { 5, 6, 7, 8, 9 };
        AssertTrue(buf.TryEnqueue(p1, 10, false, 102.0));
        AssertTrue(buf.TryEnqueue(p2, 20, true, 103.0));
        AssertEqual(2, buf.Count);
        AssertEqual(9, buf.TotalBytes);

        // Clone shares valid entries independently of parent mutations
        var clone = buf.TryClone(104.0);
        AssertTrue(clone != null);
        AssertEqual(2, clone!.Count);
        AssertEqual(9, clone.TotalBytes);

        // Drain parent verifies exact FIFO order and closes parent
        AssertTrue(buf.TryDrainAll(105.0, out var drained));
        AssertEqual(2, drained.Count);
        AssertEqual(10, drained[0].PacketId);
        AssertEqual(4, drained[0].Payload.Length);
        AssertEqual(20, drained[1].PacketId);
        AssertTrue(drained[1].IsPriority);
        AssertTrue(buf.IsInvalidated);
        AssertEqual(JoinReplayInvalidReason.Closed, buf.InvalidReason);
        AssertEqual(0, buf.TotalBytes);

        // Clone remained unaffected and can accept more until overflow
        AssertFalse(clone.IsInvalidated);
        AssertFalse(clone.TryEnqueue(new byte[30], 30, false, 106.0)); // 9 + 30 > 32 -> Overflow!
        AssertTrue(clone.IsInvalidated);
        AssertEqual(JoinReplayInvalidReason.Overflow, clone.InvalidReason);
        AssertEqual(0, clone.Count);
        AssertEqual(0, clone.TotalBytes);

        // Expiry check
        var expiring = new JoinReplayBuffer(maxBytes: 1024, maxAgeSeconds: 10.0, createdAtSeconds: 50.0);
        AssertTrue(expiring.TryEnqueue(new byte[4], 1, false, 59.5));
        AssertFalse(expiring.TryDrainAll(60.5, out var expiredList));
        AssertEqual(0, expiredList.Count);
        AssertEqual(JoinReplayInvalidReason.Expired, expiring.InvalidReason);

        // World transition invalidation
        var wt = new JoinReplayBuffer(maxBytes: 1024, maxAgeSeconds: 60.0, createdAtSeconds: 10.0);
        AssertTrue(wt.TryEnqueue(new byte[8], 7, false, 11.0));
        wt.Invalidate(JoinReplayInvalidReason.WorldTransition, "rollback");
        AssertTrue(wt.IsInvalidated);
        AssertEqual(JoinReplayInvalidReason.WorldTransition, wt.InvalidReason);
        AssertEqual(0, wt.TotalBytes);
        AssertFalse(wt.TryEnqueue(new byte[4], 8, false, 12.0));
        AssertTrue(wt.TryClone(12.0) == null);
    }

    private static void CommandParserAndAuthorityMatrix()
    {
        // Regular chat is ignored
        AssertFalse(DedicatedCommandParser.LooksLikeCommand("hello world"));
        AssertFalse(DedicatedCommandParser.LooksLikeCommand("/ "));
        AssertEqual(DedicatedCommandKind.None, DedicatedCommandParser.Parse("hello").Kind);

        // Control channel allows missing leading slash
        var consoleStop = DedicatedCommandParser.Parse("stop", allowMissingLeadingSlash: true);
        AssertEqual(DedicatedCommandKind.Stop, consoleStop.Kind);
        AssertTrue(consoleStop.RequiresAdmin);

        // Parse every command
        var help = DedicatedCommandParser.Parse("/help");
        AssertEqual(DedicatedCommandKind.Help, help.Kind);
        AssertFalse(help.RequiresAdmin);

        var status = DedicatedCommandParser.Parse("/status");
        AssertEqual(DedicatedCommandKind.Status, status.Kind);
        AssertFalse(status.RequiresAdmin);

        var save = DedicatedCommandParser.Parse("/save");
        AssertEqual(DedicatedCommandKind.Save, save.Kind);
        AssertTrue(save.RequiresAdmin);

        // Backup tag sanitization strips path traversal & slashes
        var backup = DedicatedCommandParser.Parse("/backup ../pre boss!@#");
        AssertEqual(DedicatedCommandKind.Backup, backup.Kind);
        AssertEqual("pre_boss", backup.Tag!);

        var pauseAll = DedicatedCommandParser.Parse("/pause");
        AssertEqual(DedicatedCommandKind.Pause, pauseAll.Kind);
        AssertTrue(pauseAll.TargetAll);

        var pauseWorld = DedicatedCommandParser.Parse("/pause w2");
        AssertEqual(DedicatedCommandKind.Pause, pauseWorld.Kind);
        AssertEqual(2, pauseWorld.WorldId!.Value);

        var unpauseWorld = DedicatedCommandParser.Parse("/unpause 0");
        AssertEqual(DedicatedCommandKind.Unpause, unpauseWorld.Kind);
        AssertEqual(0, unpauseWorld.WorldId!.Value);

        var speed3 = DedicatedCommandParser.Parse("/speed 3");
        AssertEqual(DedicatedCommandKind.Speed, speed3.Kind);
        AssertEqual(2, speed3.SpeedValue!.Value);

        var speedAuto = DedicatedCommandParser.Parse("/speed auto");
        AssertTrue(speedAuto.SpeedAuto);

        var speedBad = DedicatedCommandParser.Parse("/speed 9");
        AssertTrue(!string.IsNullOrEmpty(speedBad.ParseError));

        var kick = DedicatedCommandParser.Parse("/kick \"Bad Player\"");
        AssertEqual(DedicatedCommandKind.Kick, kick.Kind);
        AssertEqual("Bad Player", kick.TargetQuery!);

        var kickMissing = DedicatedCommandParser.Parse("/kick");
        AssertTrue(!string.IsNullOrEmpty(kickMissing.ParseError));

        var resyncAll = DedicatedCommandParser.Parse("/resync");
        AssertEqual(DedicatedCommandKind.Resync, resyncAll.Kind);
        AssertTrue(resyncAll.TargetAll);

        var resyncOne = DedicatedCommandParser.Parse("/resync Alice");
        AssertFalse(resyncOne.TargetAll);
        AssertEqual("Alice", resyncOne.TargetQuery!);

        var opAdd = DedicatedCommandParser.Parse("/op add guid:abcdef123456");
        AssertEqual(DedicatedCommandKind.Op, opAdd.Kind);
        AssertEqual("add", opAdd.OpAction!);
        AssertEqual("guid:abcdef123456", opAdd.TargetQuery!);
        AssertTrue(opAdd.IsSensitive);

        var opList = DedicatedCommandParser.Parse("/op list");
        AssertEqual("list", opList.OpAction!);

        var unknown = DedicatedCommandParser.Parse("/nonexistent");
        AssertEqual(DedicatedCommandKind.Unknown, unknown.Kind);

        // Permission evaluation matrix
        var admins = new[] { "guid:admin001" };
        AssertEqual(CommandAuthority.Console, DedicatedCommandParser.EvaluateAuthority(null, isConsole: true, isLocalListenHost: false, admins));
        AssertEqual(CommandAuthority.Admin, DedicatedCommandParser.EvaluateAuthority("GUID:ADMIN001", isConsole: false, isLocalListenHost: false, admins));
        AssertEqual(CommandAuthority.Admin, DedicatedCommandParser.EvaluateAuthority("guid:host", isConsole: false, isLocalListenHost: true, admins));
        AssertEqual(CommandAuthority.Player, DedicatedCommandParser.EvaluateAuthority("guid:guest", isConsole: false, isLocalListenHost: false, admins));

        // Authorization gate
        AssertTrue(DedicatedCommandParser.IsAuthorized(help, CommandAuthority.Player));
        AssertTrue(DedicatedCommandParser.IsAuthorized(status, CommandAuthority.Player));
        AssertFalse(DedicatedCommandParser.IsAuthorized(save, CommandAuthority.Player));
        AssertFalse(DedicatedCommandParser.IsAuthorized(consoleStop, CommandAuthority.Player));
        AssertTrue(DedicatedCommandParser.IsAuthorized(save, CommandAuthority.Admin));
        AssertTrue(DedicatedCommandParser.IsAuthorized(consoleStop, CommandAuthority.Console));
    }

    private static void ConfigDefaultsNormalizationAndAdmins()
    {
        var def = new DedicatedServerConfigData();
        def.Normalize();
        AssertEqual(7777, def.Port);
        AssertEqual(8, def.MaxPlayers);
        AssertEqual(64, def.ActiveFrameRate);
        AssertEqual(12, def.IdleFrameRate);
        AssertTrue(def.AutoLoadLatestSave);
        AssertTrue(def.AutoStartHost);
        AssertTrue(def.HotJoinEnabled);
        AssertEqual(24 * 1024 * 1024, def.HotJoinMaxBufferBytes);
        AssertEqual(180, def.HotJoinMaxSeconds);
        AssertEqual(DedicatedSpeedPolicy.MinActiveRunning, def.ResolvedSpeedPolicy);
        AssertEqual(0, def.LockedSpeed);
        AssertEqual(10, def.AutoSaveIntervalMinutes);
        AssertEqual(30, def.BackupIntervalMinutes);
        AssertEqual(24, def.BackupKeepCount);
        AssertEqual(500 * 1024, def.BandwidthCapBytesPerSecTotal);
        AssertEqual(390, def.LoadingClientTimeoutSeconds);
        AssertTrue(def.EnableHeadlessPatches);

        // Out-of-range normalization
        var bad = new DedicatedServerConfigData
        {
            Port = 99999,
            MaxPlayers = 0,
            ServerName = "   ",
            ActiveFrameRate = 20,
            IdleFrameRate = 50, // exceeds active -> clamped to ActiveFrameRate (20)
            HotJoinMaxBufferBytes = 10,
            HotJoinMaxSeconds = 1,
            SpeedPolicy = "bogus_policy",
            LockedSpeed = 7,
            AutoSaveIntervalMinutes = -5,
            BackupIntervalMinutes = -1,
            BackupKeepCount = 0,
            BandwidthCapBytesPerSecTotal = 100,
            LoadingClientTimeoutSeconds = 3,
            AdminPlayerKeys = new List<string> { " guid:abc ", "GUID:ABC", "", "guid:def" },
        };
        bad.Normalize();
        AssertEqual(7777, bad.Port);
        AssertEqual(1, bad.MaxPlayers);
        AssertEqual(DedicatedServerConfigData.DefaultServerName, bad.ServerName);
        AssertEqual(20, bad.ActiveFrameRate);
        AssertEqual(20, bad.IdleFrameRate);
        AssertEqual(1024 * 1024, bad.HotJoinMaxBufferBytes);
        AssertEqual(5, bad.HotJoinMaxSeconds);
        AssertEqual(DedicatedSpeedPolicy.MinActiveRunning, bad.ResolvedSpeedPolicy);
        AssertEqual(2, bad.LockedSpeed);
        AssertEqual(0, bad.AutoSaveIntervalMinutes);
        AssertEqual(0, bad.BackupIntervalMinutes);
        AssertEqual(1, bad.BackupKeepCount);
        AssertEqual(32 * 1024, bad.BandwidthCapBytesPerSecTotal);
        AssertEqual(15, bad.LoadingClientTimeoutSeconds);
        AssertEqual(2, bad.AdminPlayerKeys.Count);

        // Admin CRUD
        AssertTrue(bad.IsAdminKey("GUID:abc"));
        AssertFalse(bad.AddAdminKey("guid:abc"));
        AssertTrue(bad.AddAdminKey("guid:xyz"));
        AssertTrue(bad.RemoveAdminKey("GUID:DEF"));
        AssertFalse(bad.IsAdminKey("guid:def"));
        AssertFalse(bad.RemoveAdminKey("guid:missing"));
    }

    private static void PauseHoldSnapshotCaptureReason()
    {
        var hold = new PauseHold();
        AssertEqual(PauseHoldAction.Pause, hold.Acquire(PauseHoldReason.SnapshotCapture));
        AssertTrue(hold.OwnsPause);
        AssertEqual(PauseHoldAction.None, hold.Acquire(PauseHoldReason.Joining));
        AssertEqual(PauseHoldAction.None, hold.Release(PauseHoldReason.SnapshotCapture, true));
        AssertEqual(PauseHoldAction.Resume, hold.Release(PauseHoldReason.Joining, true));
        AssertFalse(hold.OwnsPause);
    }

    private static void AssertTrue(bool value)
    {
        if (!value) throw new InvalidOperationException("expected true");
    }

    private static void AssertFalse(bool value)
    {
        if (value) throw new InvalidOperationException("expected false");
    }

    private static void AssertEqual<T>(T expected, T actual) where T : notnull
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected '{expected}', got '{actual}'");
    }

    private static void AssertSeq(IReadOnlyList<int> expected, IReadOnlyList<int> actual)
    {
        if (expected.Count != actual.Count)
            throw new InvalidOperationException($"expected {expected.Count} items, got {actual.Count}");
        for (int i = 0; i < expected.Count; i++)
            AssertEqual(expected[i], actual[i]);
    }

    private static void AssertThrows<TException>(System.Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"expected {typeof(TException).Name}");
    }
}
