#nullable enable
using System;

namespace Shared.Perf
{
    /// <summary>
    /// perf/net M3 (P1-3, B-F4, B-F5, A-F5, A-F10): pure rules behind the animation channels.
    /// </summary>
    public static class AnimSendRules
    {
        /// <summary>PlayAnimPacket.Mode bit: clear the client's anim queue before applying (TransitionDriver's
        /// ClearQueue + Queue(loop); a packet with no anims and this bit is a bare ClearQueue). Wire change.</summary>
        public const int ClearQueueFlag = 0x100;
        private const int ModeMask = 0xFF;

        public static int EncodeMode(int playMode, bool clearQueueFirst) =>
            (playMode & ModeMask) | (clearQueueFirst ? ClearQueueFlag : 0);

        public static int DecodeMode(int raw, out bool clearQueueFirst)
        {
            clearQueueFirst = (raw & ClearQueueFlag) != 0;
            return raw & ModeMask;
        }

        /// <summary>Speed the client must use: it plays with its own PlaySpeedMultiplier of 1, the host's
        /// navigation transitions (TransitionDriver) scale the anim by theirs.</summary>
        public static float EffectiveSpeed(float speed, float playSpeedMultiplier)
        {
            if (float.IsNaN(playSpeedMultiplier) || float.IsInfinity(playSpeedMultiplier) || playSpeedMultiplier <= 0f)
                return speed;
            return speed * playSpeedMultiplier;
        }

        public static int SpeedKey(float speed) => (int)Math.Round(speed * 100.0);

        /// <summary>
        /// A non-queued Play of the same looping anim at the same speed right after the same Play changes nothing
        /// the client can see (it already loops it); sending it only restarts the loop there (a visible replay).
        /// </summary>
        public static bool IsRedundantLoopPlay(bool hasPrevious, int prevAnim, int prevMode, int prevSpeedKey, bool prevWasPlay,
            int anim, int mode, int speedKey, bool isQueue, int loopMode)
        {
            return hasPrevious && !isQueue && prevWasPlay
                && mode == loopMode && prevMode == loopMode
                && prevAnim == anim && prevSpeedKey == speedKey;
        }

        /// <summary>Non-looping anims: the client corrects elapsed time only past this drift; scaled with the game
        /// speed, since the 150-300 ms interpolation delay is that many anim seconds at 2x/3x.</summary>
        public static float RewindThreshold(float baseSeconds, float timeScale)
        {
            if (float.IsNaN(timeScale) || timeScale < 1f) timeScale = 1f;
            if (timeScale > 4f) timeScale = 4f;
            return baseSeconds * timeScale;
        }

        /// <summary>
        /// A-F10: the client's own building state machine just switched anims (local anim younger than
        /// <paramref name="settleSeconds"/>); the first host mismatch then waits for the host's confirmation
        /// (~1.5 s later) instead of fighting the local machine frame by frame. A settled local anim, or a
        /// mismatch seen before, is overridden at once.
        /// </summary>
        public static bool DeferBuildingOverride(float localElapsed, float settleSeconds, bool mismatchSeenBefore)
        {
            return !mismatchSeenBefore && localElapsed >= 0f && localElapsed < settleSeconds;
        }
    }

    /// <summary>
    /// perf/net M3 (B-F4): when the host sends an AnimSyncPacket for an entity. No periodic resend of an
    /// unchanged state any more: a change goes to every viewer, a viewer that just started seeing the entity gets
    /// it once, and one unreliable confirmation follows a change (covers a lost datagram).
    /// </summary>
    public static class AnimSyncSendRules
    {
        public const double ConfirmDelaySeconds = 1.5;
        public const double CritterPlayAnimSilenceSeconds = 10.0;

        public enum Action : byte { None = 0, SendAll = 1, SendNewViewers = 2, Confirm = 3 }

        /// <param name="activityChanged">the state key differs from the last one sent and the minimum gap passed</param>
        /// <param name="hasNewViewers">a viewer sees the entity now that did not at the last visit</param>
        /// <param name="confirmDue">a confirmation was scheduled and its time has come</param>
        /// <param name="playAnimDriven">a critter whose reliable PlayAnim stream spoke recently: AnimSync stays quiet</param>
        public static Action Decide(bool activityChanged, bool hasNewViewers, bool confirmDue, bool playAnimDriven)
        {
            if (playAnimDriven) return Action.None;
            if (activityChanged) return Action.SendAll;
            if (hasNewViewers) return Action.SendNewViewers;
            if (confirmDue) return Action.Confirm;
            return Action.None;
        }
    }
}
