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
        /// <summary>Stopwatch ticks at the end of the last native step (both roles).</summary>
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
                if (step)
                    LastStepTimestamp = now;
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
                if (MultiplayerSession.InActiveSession)
                    ClientSimFlush.OnNativeCall(now);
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
    /// Phase 1.2 client 0 s flush (default off until the Phase 0 gate G4 measures its cost on 188): host cells applied
    /// with SimMessages after the last native call of a frame reach the Grid with one extra UnsafeSim200ms(0f) at the end
    /// of that frame (the call vanilla makes on every paused or very short frame) instead of at the next native step,
    /// up to 200 ms later at 1x. "synccfg clientflush=1" on the client; stats in "simprobe".
    /// </summary>
    internal static class ClientSimFlush
    {
        public static bool Enabled;
        private static readonly ClientFlushState State = new ClientFlushState();
        private static readonly double[] Samples = new double[256];
        private static int _sampleNext, _sampleCount;
        public static double TotalMs, MaxMs;
        public static long Failures;

        public static ClientFlushState Stats => State;

        public static void Reset()
        {
            State.Reset();
            _sampleNext = _sampleCount = 0;
            TotalMs = MaxMs = 0;
            Failures = 0;
        }

        /// <summary>Host cells were handed to SimMessages (WorldUpdatePacket, chunk resync).</summary>
        public static void MarkApplied(int cells) => State.MarkApplied(cells);

        internal static void OnNativeCall(long timestamp)
        {
            State.OnNativeCall();
            SyncLatencyProbe.OnClientNativeCall(timestamp);
        }

        /// <summary>SimEdgeBehaviour.LateUpdate: after every Update of the frame, so after this frame's packets.</summary>
        internal static void LateTick()
        {
            if (!State.Pending)
                return;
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
                game.UnsafeSim200ms(0f); // its postfix runs OnNativeCall, which clears the pending state
            }
            catch (Exception ex)
            {
                Failures++;
                State.OnNativeCall();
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
            __state = SimNativeProbe.Enabled ? Stopwatch.GetTimestamp() : 0L;
            if (__state != 0L)
                SimNativeProbe.BeginCall();
        }

        [HarmonyPriority(Priority.Low)]
        private static void Postfix(float dt, long __state) => SimEdge.AfterNativeCall(dt, __state);
    }
}
