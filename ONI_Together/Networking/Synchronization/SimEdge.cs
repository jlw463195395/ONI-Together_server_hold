using System;
using System.Diagnostics;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.SharedUniverse;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Phase 1 Sim-Edge hub (2026-12-18). Game.UnsafeSim200ms is the only place the Grid changes: StepTheSim calls
    /// PrepareGameData and rebinds every Grid array to the new native frame. With dt &gt; 0 it is a native step (one per
    /// 0.2 s of game time, at most one per frame); with dt = 0 vanilla only flushes pending SimMessages (paused or very
    /// short frames). The host scans the viewport right after each step; the client knows when applied host cells
    /// reached its Grid (and can flush them at once, <see cref="ClientSimFlush"/>).
    /// </summary>
    internal static class SimEdge
    {
        /// <summary>Host: native steps since load (the step number of the latency probe).</summary>
        public static uint HostStep { get; private set; }
        /// <summary>
        /// Slice 2 (protocol 39): native calls (200 ms steps and 0 s frames) since the process started, counted in the
        /// prefix, so code inside a call sees the number of the Grid that call rebinds. The host stamps it on cell data
        /// (<see cref="CellOrder"/>). Never reset: a client keeps its per-cell order until it reloads, so the host's
        /// numbers must never go back (a host reload makes every client reload too).
        /// </summary>
        public static uint HostFrame { get; private set; }

        internal static void BeforeNativeCall() => HostFrame++;
        /// <summary>
        /// QPC timestamp (<see cref="SyncLatencyProbe.Now"/>) at the end of the last native step, both roles; only
        /// updated while the latency probe is on.
        /// </summary>
        public static long LastStepTimestamp { get; private set; }
        public static long HostEdges, Errors;

        public static void ResetOnLevelLoad()
        {
            HostStep = 0;
            LastStepTimestamp = 0;
            ClientSimFlush.Reset();
        }

        /// <summary>Game.UnsafeSim200ms postfix, every role. Never throws into the game loop.</summary>
        internal static void AfterNativeCall(float dt, long startTimestamp)
        {
            try
            {
                long now = Stopwatch.GetTimestamp();
                bool step = dt > 0f;
                SimNativeProbe.EndCall(step, startTimestamp, now);
                // The latency probe's machine-wide clock (QPC): Mono's Stopwatch counts from process start.
                if (step && SyncLatencyProbe.Enabled)
                    LastStepTimestamp = SyncLatencyProbe.Now();
                if (MultiplayerSession.IsHost)
                {
                    if (!step)
                        return;
                    HostStep++;
                    if (!MultiplayerSession.InActiveSession)
                        return;
                    HostEdges++;
                    CellDeltaSyncer.OnSimEdge();
                    return;
                }
                // Slice 4a: a step the native mirror sent with elapsed 0 has no physics to wait for (not a step for the flush).
                if (MultiplayerSession.InActiveSession)
                    ClientSimFlush.OnNativeCall(step && !ClientNativeMirror.LastFrameFrozen);
            }
            catch (Exception ex)
            {
                Errors++;
                if (Errors <= 5 || Errors % 100 == 0)
                    DebugConsole.LogError($"[SimEdge] native call hook failed (#{Errors}): {ex}");
            }
        }
    }

    /// <summary>
    /// Phase 1.2 client 0 s flush (default 1, pipelined, since 2026-12-18 after 188 rounds 2-4; "synccfg clientflush=0"
    /// on the client turns it off; stats in "simprobe"). Gate G1 on 188
    /// showed native frames are double-buffered: a cell handed to SimMessages reaches the Grid with the data of the second
    /// native call after it, i.e. up to two native steps (400 ms at 1x) later. The flush runs the missing calls as 0 s
    /// frames at the end of the frame (cheap: no physics), but never on a frame that just started a native step, whose
    /// in-flight frame a 0 s call would wait for (G4: one flush on such frames cost up to 16-21 ms).
    /// </summary>
    internal static class ClientSimFlush
    {
        /// <summary>
        /// 0 off. 1 pipelined (default when on): at most one native call per frame while cells wait; the native frame a
        /// call starts completes before the next frame's call returns it, so each call is cheap (owner's PC: p50 ~0.1 ms)
        /// and the cells show one frame later. A frame in which the game already made a native call is skipped: that call
        /// counts as one of the two, and a second one would wait for the frame it started (2026-12-18 local round 4: a
        /// dedicated server's client makes ~11 vanilla 0 s calls a second, and those flushes cost 2.5-4 ms). 2 immediate:
        /// the missing calls at once, visible this frame, but the second call waits for the frame the first one started
        /// (owner's PC: p50 ~4 ms per flush, 2026-12-18 local round 2).
        /// </summary>
        public static int Mode = 1;
        public static bool Enabled => Mode != 0;
        private static readonly ClientFlushState State = new ClientFlushState();
        private static readonly double[] Samples = new double[256];
        private static int _sampleNext, _sampleCount;
        private static int _lastStepFrame = -1, _lastCallFrame = -1;
        public static double TotalMs, MaxMs;
        public static long Failures, StepFrameSkips, CallFrameSkips;

        public static ClientFlushState Stats => State;

        public static void Reset()
        {
            State.Reset();
            _sampleNext = _sampleCount = 0;
            _lastStepFrame = _lastCallFrame = -1;
            TotalMs = MaxMs = 0;
            Failures = StepFrameSkips = CallFrameSkips = 0;
        }

        /// <summary>Host cells were handed to SimMessages (WorldUpdatePacket, chunk resync).</summary>
        public static void MarkApplied(int cells) => State.MarkApplied(cells);

        internal static void OnNativeCall(bool step)
        {
            int frame = Time.frameCount;
            if (step)
                _lastStepFrame = frame;
            _lastCallFrame = frame;
            State.OnNativeCall();
            SyncLatencyProbe.OnClientNativeCall();
        }

        /// <summary>SimEdgeBehaviour.LateUpdate: after every Update of the frame, so after this frame's packets.</summary>
        internal static void LateTick()
        {
            if (!State.Pending)
                return;
            if (Enabled)
            {
                int frame = Time.frameCount;
                if (_lastStepFrame == frame)
                {
                    StepFrameSkips++; // a native step started this frame: flush on the next one instead of waiting for it
                    return;
                }
                if (Mode == 1 && _lastCallFrame == frame)
                {
                    CallFrameSkips++; // the game's own 0 s call of this frame already did this frame's part
                    return;
                }
            }
            var game = Game.Instance;
            bool simReady = game != null && game.isSpawned && !game.isLoading
                && MultiplayerSession.IsClient
                && Grid.CellCount > 0
                && !LiveWorldSwapService.IsSwapInProgress;
            if (!State.ShouldFlush(Enabled, simReady))
                return;
            long start = Stopwatch.GetTimestamp();
            try
            {
                // Each call's postfix runs OnNativeCall; the second one returns the frame that applied the cells.
                int calls = Mode == 2 ? State.CallsNeeded : 1;
                for (; calls > 0 && State.Pending; calls--)
                    game.UnsafeSim200ms(0f);
            }
            catch (Exception ex)
            {
                Failures++;
                while (State.Pending)
                    State.OnNativeCall(); // give up on these cells: the next native steps bring them in
                if (Failures <= 5)
                    DebugConsole.LogWarning($"[ClientSimFlush] 0 s flush failed (#{Failures}): {ex.Message}");
                return;
            }
            double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            TotalMs += ms;
            if (ms > MaxMs) MaxMs = ms;
            Samples[_sampleNext] = ms;
            _sampleNext = (_sampleNext + 1) % Samples.Length;
            if (_sampleCount < Samples.Length) _sampleCount++;
        }

        /// <summary>Percentile over the last 256 flushes (G4: target under 0.3 ms).</summary>
        public static double RecentPercentile(double p)
        {
            if (_sampleCount == 0) return 0.0;
            var copy = new System.Collections.Generic.List<double>(_sampleCount);
            for (int i = 0; i < _sampleCount; i++) copy.Add(Samples[i]);
            copy.Sort();
            return Shared.Perf.LatencyMatcher.Percentile(copy, p);
        }
    }

    /// <summary>Per-frame driver for <see cref="ClientSimFlush"/> (on Multiplayer_Modules, DontDestroyOnLoad).</summary>
    internal sealed class SimEdgeBehaviour : MonoBehaviour
    {
        private void LateUpdate()
        {
            try
            {
                ClientSimFlush.LateTick();
                // Protocol 39: this frame's falling droplets, one batch per client.
                if (MultiplayerSession.IsHost)
                    ONI_Together.Networking.Packets.World.FallingParticleBatcher.Flush();
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[SimEdge] LateUpdate failed: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// The native call hook (all roles). Low priority: the postfix runs after the dedicated server's Sim200ms duration
    /// telemetry (Game_UnsafeSim200ms_TelemetryPatch), so the edge scan is not counted as simulation time.
    /// </summary>
    [HarmonyPatch(typeof(Game), "UnsafeSim200ms", new[] { typeof(float) })]
    internal static class Game_UnsafeSim200ms_SimEdgePatch
    {
        [HarmonyPriority(Priority.Low)]
        private static void Prefix(out long __state)
        {
            SimEdge.BeforeNativeCall();
            __state = SimNativeProbe.Enabled ? Stopwatch.GetTimestamp() : 0L;
            if (__state != 0L)
                SimNativeProbe.BeginCall();
        }

        [HarmonyPriority(Priority.Low)]
        private static void Postfix(float dt, long __state) => SimEdge.AfterNativeCall(dt, __state);
    }
}
