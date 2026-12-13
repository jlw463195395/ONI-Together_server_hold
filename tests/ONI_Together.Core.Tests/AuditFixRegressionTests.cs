using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using Shared.Networking;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Sync;

internal static class AuditFixRegressionTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("P0-2: ReceiveContext clears peer/channel in finally and resolves host vs remote unambiguously", ReceiveContextClearAndAttribution),
        ("P0-3: Classic & 0-claimed-home dedicated unpause + SnapshotCapture never force-unpauses paused server", ClassicUnpauseAndSnapshotCaptureGuard),
        ("P0-4/P1-1: Empty 0-player dedicated server pauses after QuickSL/rollback and with flying rocket", EmptyDedicatedServerAlwaysPauses),
        ("P0-5: CellSyncSanitizer preserves 0K Unobtanium/Vacuum/Void and clamps invalid ordinary temps", CellSyncSanitizerPreservesZeroKNeutronium),
        ("P1-2: WorkshopModSyncRules matches Local numeric Workshop IDs symmetrically against Steam mods", WorkshopModSyncLocalAndSteamMatch),
        ("P1-7: BuildingReconcileKey includes Orientation so rotated buildings/bridges reconcile cleanly", BuildingReconcileKeyOrientationDiff),
        ("P1-10: IPv4 ExclusiveAddressUse probe detects occupied port immediately", Ipv4ExclusiveProbeDetectsPortConflict),
        ("P1-11: EndpointListParser.ResolveReconnectTarget retains full multi-endpoint list across reconnect", MultiEndpointListRetainedOnReconnect),
        ("P2-2: TcpTransferPacer chunk sizing, pacing sleep bounds, and DedicatedServerConfigData cap normalization", TcpPacingMathAndConfigBounds),
    };

    private static void ReceiveContextClearAndAttribution()
    {
        ReceiveContext.Clear();
        AssertEqual(0UL, ReceiveContext.CurrentRxPeer);
        AssertEqual(TrafficChannel.Unknown, ReceiveContext.CurrentRxChannel);
        AssertFalse(ReceiveContext.IsRemoteClientDispatch(hostUserId: 1UL));
        AssertEqual(1UL, ReceiveContext.ResolveAuthoritativePeer(fallbackPeerId: 99UL, hostUserId: 1UL, isHost: true));

        // Simulate receiving a packet from remote peer 7 that throws mid-dispatch; finally must restore 0.
        try
        {
            ReceiveContext.Set(7UL, reliable: true);
            AssertEqual(7UL, ReceiveContext.CurrentRxPeer);
            AssertEqual(TrafficChannel.Reliable, ReceiveContext.CurrentRxChannel);
            AssertTrue(ReceiveContext.IsRemoteClientDispatch(hostUserId: 1UL));
            AssertEqual(7UL, ReceiveContext.ResolveAuthoritativePeer(fallbackPeerId: 1UL, hostUserId: 1UL, isHost: true));
            throw new InvalidOperationException("simulated handler error");
        }
        catch (InvalidOperationException)
        {
            // expected
        }
        finally
        {
            ReceiveContext.Clear();
        }

        // Subsequent synchronous host call sees CurrentRxPeer == 0 and is never misattributed to peer 7!
        AssertEqual(0UL, ReceiveContext.CurrentRxPeer);
        AssertEqual(TrafficChannel.Unknown, ReceiveContext.CurrentRxChannel);
        AssertFalse(ReceiveContext.IsRemoteClientDispatch(hostUserId: 1UL));
        AssertEqual(1UL, ReceiveContext.ResolveAuthoritativePeer(fallbackPeerId: 0UL, hostUserId: 1UL, isHost: true));

        // 1-arg external transport Set + host-matching peer check + client fallback check
        ReceiveContext.Set(1UL);
        AssertEqual(TrafficChannel.Unknown, ReceiveContext.CurrentRxChannel);
        AssertFalse(ReceiveContext.IsRemoteClientDispatch(hostUserId: 1UL));
        ReceiveContext.Clear();
        AssertEqual(42UL, ReceiveContext.ResolveAuthoritativePeer(fallbackPeerId: 42UL, hostUserId: 1UL, isHost: false));
    }

    private static void ClassicUnpauseAndSnapshotCaptureGuard()
    {
        // P0-3 (a): Classic dedicated server (per-world pause off) allows remote client unpause unless OP-paused or transient-held.
        AssertTrue(DedicatedTimelinePolicy.CanRemoteClientUnpauseGlobal(
            isDedicatedServer: true, isPerWorldPauseActive: false, claimedHomeCount: 0,
            isManualGlobalPauseByOp: false, hasTransientOperationalHold: false));
        AssertFalse(DedicatedTimelinePolicy.CanRemoteClientUnpauseGlobal(
            isDedicatedServer: true, isPerWorldPauseActive: false, claimedHomeCount: 0,
            isManualGlobalPauseByOp: true, hasTransientOperationalHold: false));
        AssertFalse(DedicatedTimelinePolicy.CanRemoteClientUnpauseGlobal(
            isDedicatedServer: true, isPerWorldPauseActive: false, claimedHomeCount: 0,
            isManualGlobalPauseByOp: false, hasTransientOperationalHold: true));

        // P0-3 (a): 0-claimed-home Shared Universe dedicated server ALSO allows remote client unpause.
        AssertTrue(DedicatedTimelinePolicy.CanRemoteClientUnpauseGlobal(
            isDedicatedServer: true, isPerWorldPauseActive: true, claimedHomeCount: 0,
            isManualGlobalPauseByOp: false, hasTransientOperationalHold: false));

        // Per-world pause WITH claimed homes requires per-world Space unfreeze, not direct global unpause.
        AssertFalse(DedicatedTimelinePolicy.CanRemoteClientUnpauseGlobal(
            isDedicatedServer: true, isPerWorldPauseActive: true, claimedHomeCount: 1,
            isManualGlobalPauseByOp: false, hasTransientOperationalHold: false));

        // Non-dedicated listen server does not use dedicated client global-unpause path.
        AssertFalse(DedicatedTimelinePolicy.CanRemoteClientUnpauseGlobal(
            isDedicatedServer: false, isPerWorldPauseActive: false, claimedHomeCount: 0,
            isManualGlobalPauseByOp: false, hasTransientOperationalHold: false));

        // P0-3 (a): 0-claimed-home Shared Universe dedicated server respects explicit client global pause
        // instead of auto-unpausing on the very next PollDedicatedIdleCheck tick!
        var clientPausedDecision = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
            allFrozen: false,
            currentlyAutoGlobalPaused: false,
            speedCurrentlyPaused: true,
            hasTransientOperationalHold: false,
            manualGlobalPauseByOp: false,
            isDedicatedServer: true,
            activeFrameRate: 64,
            idleFrameRate: 12,
            manualGlobalPauseByClient: true);
        AssertEqual(GlobalPauseTransition.None, clientPausedDecision.Transition);
        AssertEqual(12, clientPausedDecision.TargetFrameRate);
        AssertFalse(clientPausedDecision.ShouldWakeFrameSleep);

        // Once client clears manual pause (Space again), normal dedicated auto-unpause resumes
        var clientResumedDecision = DedicatedTimelinePolicy.EvaluateGlobalPauseTransition(
            allFrozen: false,
            currentlyAutoGlobalPaused: false,
            speedCurrentlyPaused: true,
            hasTransientOperationalHold: false,
            manualGlobalPauseByOp: false,
            isDedicatedServer: true,
            activeFrameRate: 64,
            idleFrameRate: 12,
            manualGlobalPauseByClient: false);
        AssertEqual(GlobalPauseTransition.ReleaseAutoPauseAndDrain, clientResumedDecision.Transition);
        AssertEqual(64, clientResumedDecision.TargetFrameRate);

        // P0-3 (b): SnapshotCapture release resumes ONLY if genuinely running before capture & not frozen/OP-paused/empty/player-paused.
        AssertTrue(DedicatedTimelinePolicy.ShouldResumeAfterSnapshotCapture(
            wasRunningBeforeCapture: true, isAllFrozen: false, isManualGlobalPauseByOp: false));
        AssertFalse(DedicatedTimelinePolicy.ShouldResumeAfterSnapshotCapture(
            wasRunningBeforeCapture: false, isAllFrozen: false, isManualGlobalPauseByOp: false));
        AssertFalse(DedicatedTimelinePolicy.ShouldResumeAfterSnapshotCapture(
            wasRunningBeforeCapture: true, isAllFrozen: true, isManualGlobalPauseByOp: false));
        AssertFalse(DedicatedTimelinePolicy.ShouldResumeAfterSnapshotCapture(
            wasRunningBeforeCapture: true, isAllFrozen: false, isManualGlobalPauseByOp: true));
        AssertFalse(DedicatedTimelinePolicy.ShouldResumeAfterSnapshotCapture(
            wasRunningBeforeCapture: true, isAllFrozen: false, isManualGlobalPauseByOp: false, isEmptyDedicatedServer: true));
        AssertFalse(DedicatedTimelinePolicy.ShouldResumeAfterSnapshotCapture(
            wasRunningBeforeCapture: true, isAllFrozen: false, isManualGlobalPauseByOp: false, isPlayerPaused: true));
    }

    private static void EmptyDedicatedServerAlwaysPauses()
    {
        var model = new WorldTimelineModel();
        var discovered = new[] { 0, 1, 2 };
        var claimedHomes = new[] { 0, 1 };
        model.EnsureWorlds(discovered, 500.0);

        // P0-4: Immediately after QuickSL / Single-World Rollback, claimed homes remain unpaused in model
        // (hot-reload transition skipped Offline freeze), but onlineRemotePlayerCount == 0!
        // Dedicated server MUST treat this as allFrozen == true so it pauses & drops to 12 FPS while empty.
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(
            model, discovered, claimedHomes, null,
            hasFlyingRocketInterior: false, isDedicatedServer: true, onlineRemotePlayerCount: 0));

        // P1-1: Even with a flying rocket interior, 0-player dedicated server MUST sleep at 12 FPS!
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(
            model, discovered, claimedHomes, null,
            hasFlyingRocketInterior: true, isDedicatedServer: true, onlineRemotePlayerCount: 0));
        // Defensive negative count also sleeps on dedicated server
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(
            model, discovered, claimedHomes, null,
            hasFlyingRocketInterior: true, isDedicatedServer: true, onlineRemotePlayerCount: -1));
        // Listen server (non-dedicated) with local host player still keeps flying rocket running at 0 remote players
        AssertFalse(DedicatedTimelinePolicy.IsAllFrozen(
            model, discovered, claimedHomes, null,
            hasFlyingRocketInterior: true, isDedicatedServer: false, onlineRemotePlayerCount: 0));

        // Once a player reconnects (onlineRemotePlayerCount == 1), unpaused claimed home resumes cleanly.
        AssertFalse(DedicatedTimelinePolicy.IsAllFrozen(
            model, discovered, claimedHomes, null,
            hasFlyingRocketInterior: false, isDedicatedServer: true, onlineRemotePlayerCount: 1));

        // Freeze all claimed homes: with 1 online player and a flying rocket, server stays awake per A3.
        model.FreezePlayerOffline(claimedHomes, 510.0, 500.0);
        AssertFalse(DedicatedTimelinePolicy.IsAllFrozen(
            model, discovered, claimedHomes, null,
            hasFlyingRocketInterior: true, isDedicatedServer: true, onlineRemotePlayerCount: 1));
        AssertTrue(DedicatedTimelinePolicy.IsAllFrozen(
            model, discovered, claimedHomes, null,
            hasFlyingRocketInterior: false, isDedicatedServer: true, onlineRemotePlayerCount: 1));
    }

    private static void CellSyncSanitizerPreservesZeroKNeutronium()
    {
        // Unobtanium (Neutronium) has mass=20000f and temperature=0f — MUST stay 0f, never 293.15f!
        AssertEqual(0f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: true, mass: 20000f, temperature: 0f));
        AssertEqual(0f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: true, mass: 20000f, temperature: float.NaN));
        AssertEqual(0f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: true, mass: 20000f, temperature: -5f));

        // Vacuum / zero-mass cells stay 0f
        AssertEqual(0f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: true, mass: 0f, temperature: 0f));
        AssertEqual(0f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 0f, temperature: 300f));

        // Ordinary element with valid positive temperature (including sub-1K cryo temps > 0K up to 10000K) stays untouched
        AssertEqual(312.5f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 1000f, temperature: 312.5f, elementDefaultTemp: 293.15f));
        AssertEqual(0.5f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 100f, temperature: 0.5f, elementDefaultTemp: 298.15f));
        AssertEqual(1.0f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 100f, temperature: 1.0f, elementDefaultTemp: 298.15f));

        // Ordinary element with invalid <= 0K / > 10000K / NaN / Infinity clamps to element default (or 293.15f fallback)
        AssertEqual(298.15f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 100f, temperature: 0f, elementDefaultTemp: 298.15f));
        AssertEqual(298.15f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 100f, temperature: -10f, elementDefaultTemp: 298.15f));
        AssertEqual(298.15f, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 100f, temperature: 15000f, elementDefaultTemp: 298.15f));
        AssertEqual(CellSyncSanitizer.FallbackTemperatureK, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 100f, temperature: float.NaN, elementDefaultTemp: 0f));
        AssertEqual(CellSyncSanitizer.FallbackTemperatureK, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 100f, temperature: float.NegativeInfinity, elementDefaultTemp: -1f));
        AssertEqual(CellSyncSanitizer.FallbackTemperatureK, CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowedElement: false, mass: 100f, temperature: float.PositiveInfinity, elementDefaultTemp: -1f));

        // Unchanged 0K Unobtanium (Neutronium) skips SimMessages.ModifyCell so ONI never logs zero-temp warning or overwrites it
        AssertTrue(CellSyncSanitizer.ShouldSkipUnchangedZeroKPositiveMassCell(true, 42, 42, 20000f, 20000f, 0f, 0f));
        AssertFalse(CellSyncSanitizer.ShouldSkipUnchangedZeroKPositiveMassCell(true, 10, 42, 1000f, 20000f, 293.15f, 0f));
        AssertFalse(CellSyncSanitizer.ShouldSkipUnchangedZeroKPositiveMassCell(false, 42, 42, 20000f, 20000f, 0f, 0f));
        AssertFalse(CellSyncSanitizer.ShouldSkipUnchangedZeroKPositiveMassCell(true, 42, 42, 0f, 0f, 0f, 0f));
    }

    private static void WorkshopModSyncLocalAndSteamMatch()
    {
        // Dedicated server running 4 Steam Workshop mods placed under mods/Local/<workshopId> + local dev ONI_Together_dev
        var hostInstalled = new[]
        {
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1717463209", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1838445101", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1960947963", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "2435244304", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "ONI_Together_dev", isEnabled: true), // non-numeric ignored
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "9999999999", isEnabled: false), // disabled ignored
        };
        var hostIds = WorkshopModSyncRules.CollectActiveWorkshopIds(hostInstalled);
        AssertEqual(4, hostIds.Count);

        // Steam client with the exact 4 Workshop mods enabled -> 100% synced, ZERO popup!
        var matchingClient = new[]
        {
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1717463209", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1838445101", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1960947963", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "2435244304", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "ONI_Together_dev", isEnabled: true),
        };
        bool synced = WorkshopModSyncRules.EvaluateModListSync(hostIds, matchingClient, out var toEnable, out var toDisable, out var missing);
        AssertTrue(synced);
        AssertEqual(0, toEnable.Count);
        AssertEqual(0, toDisable.Count);
        AssertEqual(0, missing.Count);

        // Client with 1 disabled, 1 extra enabled, 1 missing -> reports all 3 accurately and returns false
        var mismatchedClient = new[]
        {
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1717463209", isEnabled: true),
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1838445101", isEnabled: false), // needs enable
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "1960947963", isEnabled: true),
            // 2435244304 missing!
            new ModEntrySnapshot(isSteamOrLocal: true, labelId: "5555555555", isEnabled: true), // needs disable
        };
        bool synced2 = WorkshopModSyncRules.EvaluateModListSync(hostIds, mismatchedClient, out toEnable, out toDisable, out missing);
        AssertFalse(synced2);
        AssertTrue(toEnable.Contains(1838445101UL));
        AssertTrue(toDisable.Contains(5555555555UL));
        AssertTrue(missing.Contains(2435244304UL));

        // Edge cases: invalid IDs rejected, Dev platform ignored, duplicate Steam+Local copy active if either enabled
        AssertFalse(WorkshopModSyncRules.TryExtractWorkshopId(true, "0", out _));
        AssertFalse(WorkshopModSyncRules.TryExtractWorkshopId(true, "-123", out _));
        AssertFalse(WorkshopModSyncRules.TryExtractWorkshopId(true, "1717463209abc", out _));
        AssertFalse(WorkshopModSyncRules.TryExtractWorkshopId(false, "1717463209", out _));
        var dupCopyClient = new[]
        {
            new ModEntrySnapshot(true, "1717463209", false),
            new ModEntrySnapshot(true, "1717463209", true),
        };
        AssertTrue(WorkshopModSyncRules.EvaluateModListSync(new[] { 1717463209UL }, dupCopyClient, out toEnable, out toDisable, out missing));
    }

    private static void BuildingReconcileKeyOrientationDiff()
    {
        var host = new[]
        {
            new BuildingReconcileKey(cell: 1024, objectLayer: 16, prefabId: "LiquidConduitBridge", orientation: 1), // R90
            new BuildingReconcileKey(cell: 2048, objectLayer: 1, prefabId: "InsulationTile", orientation: 0),
        };
        var local = new[]
        {
            new BuildingReconcileKey(cell: 1024, objectLayer: 16, prefabId: "LiquidConduitBridge", orientation: 3), // R270 diverged!
            new BuildingReconcileKey(cell: 2048, objectLayer: 1, prefabId: "InsulationTile", orientation: 0),
        };

        var toRemove = new List<BuildingReconcileKey>();
        var toBuild = new List<BuildingReconcileKey>();
        BuildingReconcileKey.ComputeDiff(host, local, toRemove, toBuild);

        AssertEqual(1, toRemove.Count);
        AssertEqual(3, toRemove[0].Orientation);
        AssertEqual(1, toBuild.Count);
        AssertEqual(1, toBuild[0].Orientation);

        // Once rebuilt at orientation 1, diff drops to 0 (no infinite resync loop).
        local[0] = new BuildingReconcileKey(1024, 16, "LiquidConduitBridge", 1);
        BuildingReconcileKey.ComputeDiff(host, local, toRemove, toBuild);
        AssertEqual(0, toRemove.Count);
        AssertEqual(0, toBuild.Count);

        // Same cell, different object layer (FoundationTile vs LiquidConduitTile) stay distinct
        var sameCellHost = new[]
        {
            new BuildingReconcileKey(500, 1, "InsulationTile", 0),
            new BuildingReconcileKey(500, 16, "LiquidConduit", 0),
        };
        var sameCellLocal = new[]
        {
            new BuildingReconcileKey(500, 1, "InsulationTile", 0),
        };
        BuildingReconcileKey.ComputeDiff(sameCellHost, sameCellLocal, toRemove, toBuild);
        AssertEqual(0, toRemove.Count);
        AssertEqual(1, toBuild.Count);
        AssertEqual("LiquidConduit", toBuild[0].PrefabId);
    }

    private static void Ipv4ExclusiveProbeDetectsPortConflict()
    {
        // 1) Live listening occupant on IPv4 MUST be detected immediately as AddressAlreadyInUse / AccessDenied.
        using (var occupant = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp))
        {
            occupant.ExclusiveAddressUse = true;
            occupant.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            occupant.Listen(1);
            int occupiedPort = ((IPEndPoint)occupant.LocalEndPoint!).Port;

            bool threwConflict = false;
            try
            {
                using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                probe.ExclusiveAddressUse = true;
                probe.Bind(new IPEndPoint(IPAddress.Loopback, occupiedPort));
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.SocketErrorCode == SocketError.AccessDenied)
            {
                threwConflict = true;
            }
            AssertTrue(threwConflict);
        }

        // 2) Server-side close into TIME_WAIT (e.g. right before QuickSL restart) MUST rebind cleanly on same port.
        var listener1 = new TcpListener(IPAddress.Loopback, 0);
        listener1.Server.ExclusiveAddressUse = true;
        listener1.Start();
        int rebindPort = ((IPEndPoint)listener1.LocalEndpoint).Port;
        using (var client = new TcpClient())
        {
            client.Connect(IPAddress.Loopback, rebindPort);
            using (var accepted = listener1.AcceptTcpClient())
            {
                accepted.GetStream().Write(new byte[] { 1, 2, 3, 4 }, 0, 4);
            }
            byte[] buf = new byte[4];
            int _ = client.GetStream().Read(buf, 0, 4);
        }
        listener1.Stop();

        var listener2 = new TcpListener(IPAddress.Loopback, rebindPort);
        listener2.Server.ExclusiveAddressUse = true;
        listener2.Start();
        listener2.Stop();
    }

    private static void MultiEndpointListRetainedOnReconnect()
    {
        const string multiSpec = "192.168.1.188:7777;100.64.0.5:7777;home.example.com:7778";
        EndpointListParser.ResolveReconnectTarget(
            configuredEndpointSpec: multiSpec,
            configuredDefaultPort: 7777,
            fallbackHost: "192.168.1.188",
            fallbackPort: 7777,
            out string spec,
            out int port);

        AssertEqual(multiSpec, spec);
        AssertEqual(7777, port);
        AssertEqual(3, EndpointListParser.Parse(spec, port).Count);

        // Fallback when configured spec is empty; invalid port falls back cleanly
        EndpointListParser.ResolveReconnectTarget(
            configuredEndpointSpec: null,
            configuredDefaultPort: 0,
            fallbackHost: "100.64.0.5",
            fallbackPort: 7780,
            out string fbSpec,
            out int fbPort);
        AssertEqual("100.64.0.5", fbSpec);
        AssertEqual(7780, fbPort);

        EndpointListParser.ResolveReconnectTarget(
            configuredEndpointSpec: multiSpec,
            configuredDefaultPort: 70000,
            fallbackHost: "192.168.1.188",
            fallbackPort: 0,
            out string badPortSpec,
            out int badPortResolved);
        AssertEqual(multiSpec, badPortSpec);
        AssertEqual(EndpointListParser.DefaultPort, badPortResolved);
    }

    private static void TcpPacingMathAndConfigBounds()
    {
        // Unlimited (0) => 64 KiB chunks, 0ms sleep
        AssertEqual(TcpTransferPacer.UnlimitedChunkBytes, TcpTransferPacer.ComputeChunkSize(0, 1024 * 1024));
        AssertEqual(0, TcpTransferPacer.ComputeSleepMilliseconds(512 * 1024, 0.01, 0));

        // Default 384 KiB/s => 24 KiB chunks (~16 slices/s)
        int cap = DedicatedServerConfigData.DefaultTcpTransferMaxBytesPerSecond;
        AssertEqual(384 * 1024, cap);
        AssertEqual(24 * 1024, TcpTransferPacer.ComputeChunkSize(cap, 1024 * 1024));
        AssertEqual(1000, TcpTransferPacer.ComputeChunkSize(cap, 1000));
        AssertEqual(0, TcpTransferPacer.ComputeChunkSize(cap, 0));
        AssertEqual(TcpTransferPacer.MinPacedChunkBytes, TcpTransferPacer.ComputeChunkSize(32 * 1024, 1024 * 1024));
        AssertEqual(TcpTransferPacer.MaxPacedChunkBytes, TcpTransferPacer.ComputeChunkSize(64 * 1024 * 1024, 1024 * 1024));

        // Sent 384 KiB in 0.5s at 384 KiB/s cap -> 0.5s ahead -> sleep clamped to MaxSleepStepMs (500ms)
        AssertEqual(500, TcpTransferPacer.ComputeSleepMilliseconds(cap, 0.5, cap));
        // Negative elapsed time treated as 0s (still clamped to 500ms)
        AssertEqual(500, TcpTransferPacer.ComputeSleepMilliseconds(cap, -1.0, cap));
        // Sent 384 KiB in 1.1s at 384 KiB/s cap -> behind budget -> 0ms sleep
        AssertEqual(0, TcpTransferPacer.ComputeSleepMilliseconds(cap, 1.1, cap));
        // Sent 24 KiB in 0.01s at 384 KiB/s cap -> target ~62.5ms -> ~53ms sleep
        int sleep = TcpTransferPacer.ComputeSleepMilliseconds(24 * 1024, 0.01, cap);
        AssertTrue(sleep >= 50 && sleep <= 60);

        // Concurrent download cap sharing across active clients
        AssertEqual(0, TcpTransferPacer.ComputePerClientCap(0, 4));
        AssertEqual(cap, TcpTransferPacer.ComputePerClientCap(cap, 1));
        AssertEqual(cap / 2, TcpTransferPacer.ComputePerClientCap(cap, 2));
        AssertEqual(cap / 4, TcpTransferPacer.ComputePerClientCap(cap, 4));
        AssertEqual(TcpTransferPacer.MinPerClientCapBytesPerSecond, TcpTransferPacer.ComputePerClientCap(cap, 100));

        // Config normalization bounds
        var cfg = new DedicatedServerConfigData { TcpTransferMaxBytesPerSecond = -10 };
        cfg.Normalize();
        AssertEqual(DedicatedServerConfigData.DefaultTcpTransferMaxBytesPerSecond, cfg.TcpTransferMaxBytesPerSecond);

        cfg.TcpTransferMaxBytesPerSecond = 0; // explicit unlimited for LAN
        cfg.Normalize();
        AssertEqual(0, cfg.TcpTransferMaxBytesPerSecond);

        cfg.TcpTransferMaxBytesPerSecond = 1024; // too small -> clamps to 32 KiB/s
        cfg.Normalize();
        AssertEqual(32 * 1024, cfg.TcpTransferMaxBytesPerSecond);

        cfg.TcpTransferMaxBytesPerSecond = 999 * 1024 * 1024; // clamps to 64 MiB/s
        cfg.Normalize();
        AssertEqual(64 * 1024 * 1024, cfg.TcpTransferMaxBytesPerSecond);
    }

    private static void AssertTrue(bool cond)
    {
        if (!cond) throw new Exception("Expected true, got false");
    }

    private static void AssertFalse(bool cond)
    {
        if (cond) throw new Exception("Expected false, got true");
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'");
    }
}
