#nullable enable
using System;
using System.Collections.Generic;
using Shared.SharedUniverse;

namespace Shared.ServerMode
{
    public enum GlobalPauseTransition
    {
        None = 0,
        EngageAutoPause = 1,
        ReleaseAutoPauseAndDrain = 2,
    }

    public readonly struct DedicatedGlobalPauseDecision
    {
        public readonly bool AllFrozen;
        public readonly bool NextAutoGlobalPauseFromAllWorlds;
        public readonly GlobalPauseTransition Transition;
        public readonly int TargetFrameRate;
        public readonly bool ShouldWakeFrameSleep;

        public DedicatedGlobalPauseDecision(
            bool allFrozen,
            bool nextAutoGlobalPauseFromAllWorlds,
            GlobalPauseTransition transition,
            int targetFrameRate,
            bool shouldWakeFrameSleep)
        {
            AllFrozen = allFrozen;
            NextAutoGlobalPauseFromAllWorlds = nextAutoGlobalPauseFromAllWorlds;
            Transition = transition;
            TargetFrameRate = targetFrameRate;
            ShouldWakeFrameSleep = shouldWakeFrameSleep;
        }
    }

    /// <summary>
    /// Pure, deterministic state-transition rules for Dedicated Server P0-1:
    /// - Cold Boot freezes all claimed homes (and claimed secondary worlds) with <see cref="WorldPauseReason.Offline"/>.
    /// - Hot Reload / Single-World Rollback / QuickSL preserves online players' running state.
    /// - A3 rule: unclaimed shared worlds follow active claimed homes or flying rockets; when NO claimed home
    ///   is unpaused and NO rocket interior is in flight, the server auto-pauses globally (even if SpeedControlScreen
    ///   was already paused on cold boot!) and drops to IdleFrameRate (12 FPS).
    /// - When any claimed home unfreezes (or a rocket flies) and no transient operational hold is active,
    ///   drains stacked pauses cleanly, raises to ActiveFrameRate (64 FPS), and wakes frame sleep.
    /// </summary>
    public static class DedicatedTimelinePolicy
    {
        public const int MaxDrainUnpauseSteps = 16;

        /// <summary>
        /// Computes which worlds must be frozen with <see cref="WorldPauseReason.Offline"/> on server boot.
        /// Returns empty on non-dedicated hosts or during Hot Reload / Single-World Rollback / QuickSL transitions.
        /// </summary>
        public static List<int> ComputeColdBootFreezeTargets(
            IReadOnlyCollection<int>? claimedHomeWorldIds,
            IReadOnlyCollection<int>? claimedSecondaryWorldIds,
            bool isDedicatedServer,
            bool isHotReloadTransition)
        {
            var result = new List<int>();
            if (!isDedicatedServer || isHotReloadTransition)
                return result;

            var seen = new HashSet<int>();
            if (claimedHomeWorldIds != null)
            {
                foreach (int wid in claimedHomeWorldIds)
                {
                    if (wid >= 0 && seen.Add(wid))
                        result.Add(wid);
                }
            }
            if (claimedSecondaryWorldIds != null)
            {
                foreach (int wid in claimedSecondaryWorldIds)
                {
                    if (wid >= 0 && seen.Add(wid))
                        result.Add(wid);
                }
            }
            result.Sort();
            return result;
        }

        /// <summary>
        /// Evaluates whether all active worlds are frozen under Dedicated Server A3 rules
        /// (or legacy listen-server rules when <paramref name="isDedicatedServer"/> is false).
        /// </summary>
        public static bool IsAllFrozen(
            WorldTimelineModel model,
            IReadOnlyCollection<int> discoveredWorldIds,
            IReadOnlyCollection<int>? claimedHomeWorldIds,
            IReadOnlyCollection<int>? claimedSecondaryWorldIds,
            bool hasFlyingRocketInterior,
            bool isDedicatedServer,
            int onlineRemotePlayerCount)
        {
            if (model == null)
                return false;

            // P1-1 & P0-4: An empty 0-player dedicated server MUST always pause & sleep at IdleFrameRate (12 FPS),
            // even when a rocket interior is in flight or immediately after QuickSL / Single-World Rollback!
            // Once onlineRemotePlayerCount >= 1, flying rockets and unpaused claimed homes resume per A3.
            if (isDedicatedServer && onlineRemotePlayerCount <= 0)
                return true;

            if (hasFlyingRocketInterior)
                return false;

            if (!isDedicatedServer)
                return model.ShouldPauseGlobalSim(discoveredWorldIds);

            // Dedicated Server A3 rule:
            // Unclaimed shared worlds follow claimed worlds & flying rockets.
            // Server is idle-frozen whenever NO claimed world is running and NO rocket is in flight.
            int claimedCount = 0;
            if (claimedHomeWorldIds != null)
            {
                foreach (int wid in claimedHomeWorldIds)
                {
                    if (wid < 0)
                        continue;
                    claimedCount++;
                    if (!model.IsWorldPaused(wid))
                        return false;
                }
            }
            if (claimedSecondaryWorldIds != null)
            {
                foreach (int wid in claimedSecondaryWorldIds)
                {
                    if (wid < 0)
                        continue;
                    claimedCount++;
                    if (!model.IsWorldPaused(wid))
                        return false;
                }
            }

            if (claimedCount > 0)
                return true;

            // Fresh dedicated universe before any player has claimed a home:
            // stay idle-frozen while empty; once a player connects to pick a home, wake up unless every discovered world is paused.
            if (onlineRemotePlayerCount <= 0)
                return true;

            return model.ShouldPauseGlobalSim(discoveredWorldIds);
        }

        /// <summary>
        /// Evaluates global pause transition and target FPS for dedicated (or listen) host.
        /// Fixes cold-boot deadlock by setting <see cref="DedicatedGlobalPauseDecision.NextAutoGlobalPauseFromAllWorlds"/>
        /// to true when <paramref name="allFrozen"/> is true EVEN IF <paramref name="speedCurrentlyPaused"/> was already true!
        /// </summary>
        public static DedicatedGlobalPauseDecision EvaluateGlobalPauseTransition(
            bool allFrozen,
            bool currentlyAutoGlobalPaused,
            bool speedCurrentlyPaused,
            bool hasTransientOperationalHold,
            bool manualGlobalPauseByOp,
            bool isDedicatedServer,
            int activeFrameRate,
            int idleFrameRate,
            bool manualGlobalPauseByClient = false)
        {
            int activeFps = activeFrameRate > 0 ? activeFrameRate : DedicatedServerConfigData.DefaultActiveFrameRate;
            int idleFps = idleFrameRate > 0 ? Math.Min(idleFrameRate, activeFps) : DedicatedServerConfigData.DefaultIdleFrameRate;

            if (manualGlobalPauseByOp)
            {
                return new DedicatedGlobalPauseDecision(
                    allFrozen: allFrozen,
                    nextAutoGlobalPauseFromAllWorlds: false,
                    transition: speedCurrentlyPaused ? GlobalPauseTransition.None : GlobalPauseTransition.EngageAutoPause,
                    targetFrameRate: isDedicatedServer ? idleFps : activeFps,
                    shouldWakeFrameSleep: false);
            }

            if (allFrozen)
            {
                // Critical P0-1 fix: mark auto-global-pause TRUE even when SpeedControlScreen.IsPaused was already true
                // (e.g. cold boot after Game.OnSpawn), so Space-to-unfreeze on a player's home immediately wakes the server.
                // If a transient operational lock (Joining / HardSync / SnapshotCapture) is active, stay at ActiveFrameRate
                // so transfers and reloads finish fast instead of crawling at IdleFrameRate.
                return new DedicatedGlobalPauseDecision(
                    allFrozen: true,
                    nextAutoGlobalPauseFromAllWorlds: true,
                    transition: speedCurrentlyPaused ? GlobalPauseTransition.None : GlobalPauseTransition.EngageAutoPause,
                    targetFrameRate: isDedicatedServer ? (hasTransientOperationalHold ? activeFps : idleFps) : activeFps,
                    shouldWakeFrameSleep: isDedicatedServer && hasTransientOperationalHold);
            }

            // At least one claimed home is unpaused or a rocket is in flight.
            if (hasTransientOperationalHold)
            {
                // Transient operational lock (Joining / HardSync / SnapshotCapture) owns the pause right now;
                // stay at ActiveFrameRate so transfer/reload finishes fast without sleeping.
                return new DedicatedGlobalPauseDecision(
                    allFrozen: false,
                    nextAutoGlobalPauseFromAllWorlds: false,
                    transition: GlobalPauseTransition.None,
                    targetFrameRate: activeFps,
                    shouldWakeFrameSleep: isDedicatedServer);
            }

            // P0-3 (a): In a 0-claimed-home Shared Universe dedicated server, respect an explicit client global pause
            // instead of immediately draining pause on the next tick.
            if (manualGlobalPauseByClient && speedCurrentlyPaused)
            {
                return new DedicatedGlobalPauseDecision(
                    allFrozen: false,
                    nextAutoGlobalPauseFromAllWorlds: false,
                    transition: GlobalPauseTransition.None,
                    targetFrameRate: isDedicatedServer ? idleFps : activeFps,
                    shouldWakeFrameSleep: false);
            }

            bool shouldUnpause = speedCurrentlyPaused && (currentlyAutoGlobalPaused || isDedicatedServer);
            return new DedicatedGlobalPauseDecision(
                allFrozen: false,
                nextAutoGlobalPauseFromAllWorlds: false,
                transition: shouldUnpause ? GlobalPauseTransition.ReleaseAutoPauseAndDrain : GlobalPauseTransition.None,
                targetFrameRate: activeFps,
                shouldWakeFrameSleep: isDedicatedServer && (shouldUnpause || currentlyAutoGlobalPaused));
        }

        /// <summary>
        /// True when <see cref="PauseHoldReason"/> contains a transient operational lock
        /// (<c>Joining</c>, <c>HardSync</c>, or <c>SnapshotCapture</c>).
        /// </summary>
        public static bool HasTransientOperationalHold(PauseHoldReason reasons)
        {
            return (reasons & PauseHoldReason.TransientOperational) != PauseHoldReason.None;
        }

        /// <summary>
        /// P0-3 (a): True when a connected remote client pressing Space/Unpause or changing speed on a
        /// dedicated server is allowed to drain global pause (Classic saves OR 0-claimed-home Shared Universe,
        /// unless explicitly OP-paused or held by a transient operational lock).
        /// </summary>
        public static bool CanRemoteClientUnpauseGlobal(
            bool isDedicatedServer,
            bool isPerWorldPauseActive,
            int claimedHomeCount,
            bool isManualGlobalPauseByOp,
            bool hasTransientOperationalHold)
        {
            if (!isDedicatedServer || isManualGlobalPauseByOp || hasTransientOperationalHold)
                return false;
            return !isPerWorldPauseActive || claimedHomeCount <= 0;
        }

        /// <summary>
        /// P0-3 (b): Releasing <see cref="PauseHoldReason.SnapshotCapture"/> may ONLY resume the simulation
        /// if the simulation was genuinely running before capture started and is not all-frozen, OP-paused,
        /// player-paused, or an empty dedicated server.
        /// </summary>
        public static bool ShouldResumeAfterSnapshotCapture(
            bool wasRunningBeforeCapture,
            bool isAllFrozen,
            bool isManualGlobalPauseByOp,
            bool isEmptyDedicatedServer = false,
            bool isPlayerPaused = false)
        {
            return wasRunningBeforeCapture
                && !isAllFrozen
                && !isManualGlobalPauseByOp
                && !isEmptyDedicatedServer
                && !isPlayerPaused;
        }
    }
}
