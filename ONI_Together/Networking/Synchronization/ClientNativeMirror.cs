using System;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.SharedUniverse;
using Shared.Time;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Slice 4a (protocol 39, 2026-12-19): B0 client native mirror. A FeatureFlags bit (SyncFeature.ClientNativeMirror,
    /// "synccfg nativemirror=0/1" on the host, default on in this branch) that the host pushes to every client. On a client:
    /// <list type="bullet">
    /// <item>every native frame goes out with elapsed 0 (SimMessages.NewGameFrame prefix, Priority.Last: after
    /// WorldTimelineSimPatches has taken paused worlds' regions out, so the region set stays the host's; the real regions
    /// are kept). The native sim still takes every message and returns its data (Phase 0: G2, B0 without traps), so the
    /// client's cells are exactly what the host sent and the host's per-client shadow stays exact;</item>
    /// <item>ClientSimWriteFilter blocks local writes into the sim outside the host's scopes;</item>
    /// <item>building / item temperatures and the radiation field, which only the native step moves, come from the host
    /// at 1 Hz (Slice 4b).</item>
    /// </list>
    /// A live world swap is left alone (its own 0 s frames; regular frames pass with the real elapsed while it runs).
    /// Off: the Slice 3 behaviour, live, no restart (the client's sim resumes from the mirrored state).
    /// The ~120 per-system client guards stay in place, so the off path is unchanged.
    /// </summary>
    internal static class ClientNativeMirror
    {
        /// <summary>The switch in effect on this machine (FeatureFlags.ApplyLocal: the host's own, a client's from the host).</summary>
        public static bool Enabled { get; private set; } = true;

        /// <summary>A client in a session with the mirror on.</summary>
        public static bool Active => Enabled && MultiplayerSession.IsClient;

        /// <summary>A host with players and the mirror on: the Slice 4b streams run.</summary>
        public static bool HostStreams => Enabled && MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers;

        public static long FramesFrozen, FramesZero, FramesDuringSwap, FramesTestMode, TurnedOn, TurnedOff;

        /// <summary>
        /// The native frame of the current Game.UnsafeSim200ms call went out with elapsed 0 because of B0. ClientSimFlush
        /// then does not treat it as a native step: a step frame is skipped only because a 0 s call after it would wait
        /// for its physics, and a B0 frame has none (188, 2026-12-19: without this the cells showed one frame later).
        /// </summary>
        public static bool LastFrameFrozen { get; private set; }
        private static double _since = MonotonicClock.Seconds;

        internal static void SetEnabled(bool on)
        {
            if (Enabled == on) return;
            Enabled = on;
            if (on) TurnedOn++; else TurnedOff++;
            LastFrameFrozen = false;
            try
            {
                if (MultiplayerSession.IsHostInSession)
                {
                    // The clients' sims ran until now: freezing keeps whatever they drifted to, so their views go out again
                    // (CellResync's digests repair the rest).
                    foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
                        if (player != null && player.PlayerId != MultiplayerSession.HostUserID)
                            CellDeltaSyncer.ForceViewportCatchUpForPlayer(player.PlayerId);
                }
                if (!on) ClientSimWriteFilter.FlushCallbacksNow();
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[NativeMirror] switch {(on ? "on" : "off")}: {ex.Message}");
            }
            DebugConsole.Log($"[NativeMirror] native mirror {(on ? "on" : "off")} ({(MultiplayerSession.IsHost ? "host" : MultiplayerSession.IsClient ? "client" : "no session")})");
        }

        /// <summary>SimMessages.NewGameFrame prefix body (client): B0.</summary>
        internal static void OnNewGameFrame(ref float elapsedSeconds)
        {
            LastFrameFrozen = false;
            if (!Active) return;
            if (SimMirror.Mode != SimMirrorMode.Off)
            {
                FramesTestMode++; // a Phase 0 test mode owns the frame
                return;
            }
            if (LiveWorldSwapGuard.IsSwapping)
            {
                FramesDuringSwap++;
                return;
            }
            if (elapsedSeconds <= 0f)
            {
                FramesZero++;
                return;
            }
            elapsedSeconds = 0f;
            FramesFrozen++;
            LastFrameFrozen = true;
        }

        internal static void ResetOnLevelLoad()
        {
            ClientSimWriteFilter.ResetOnLevelLoad();
        }

        internal static void ResetCounters()
        {
            _since = MonotonicClock.Seconds;
            FramesFrozen = FramesZero = FramesDuringSwap = FramesTestMode = 0;
            ClientSimWriteFilter.ResetCounters();
        }

        /// <summary>netstats "nativeMirror" (both roles).</summary>
        internal static Dictionary<string, object> Describe()
        {
            double elapsed = MonotonicClock.Seconds - _since;
            var d = new Dictionary<string, object>
            {
                ["role"] = MultiplayerSession.IsHost ? "host" : MultiplayerSession.IsClient ? "client" : "none",
                ["enabled"] = Enabled,
                ["active"] = Active,
                ["hostStreams"] = HostStreams,
                ["turnedOn"] = TurnedOn,
                ["turnedOff"] = TurnedOff,
                ["elapsedS"] = Math.Round(elapsed, 2),
                ["framesFrozen"] = FramesFrozen,
                ["framesZero"] = FramesZero,
                ["framesDuringSwap"] = FramesDuringSwap,
                ["framesTestMode"] = FramesTestMode,
                ["filter"] = ClientSimWriteFilter.Describe(),
            };
            return d;
        }
    }
}
