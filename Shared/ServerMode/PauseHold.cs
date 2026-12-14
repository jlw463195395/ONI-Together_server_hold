using System;

namespace Shared.ServerMode
{
    /// <summary>Why the mod itself wants the simulation to stand still.</summary>
    [Flags]
    public enum PauseHoldReason
    {
        None = 0,

        /// <summary>The server has started and nobody has finished joining yet.</summary>
        Starting = 1 << 0,

        /// <summary>A joining player is receiving the save and loading it.</summary>
        Joining = 1 << 1,

        /// <summary>A hard sync is reloading every client.</summary>
        HardSync = 1 << 2,

        /// <summary>Server use: nobody is connected.</summary>
        Empty = 1 << 3,

        /// <summary>Dedicated hot-join: brief main-thread serialization barrier while taking a snapshot or replaying delta.</summary>
        SnapshotCapture = 1 << 4,

        /// <summary>Diagnostic synchronized sync snapshot (<c>/snapshot</c>): independent from hot-join SnapshotCapture so concurrent joins or unrelated client disconnects cannot prematurely resume it.</summary>
        SyncSnapshot = 1 << 5,

        /// <summary>Transient operational locks owned by MultiplayerPauseHold even when Per-World Pause owns idle pause.</summary>
        TransientOperational = Joining | HardSync | SnapshotCapture | SyncSnapshot,

        All = Starting | Joining | HardSync | Empty | SnapshotCapture | SyncSnapshot,
    }

    /// <summary>What the caller has to do to the game's pause counter.</summary>
    public enum PauseHoldAction
    {
        None,

        /// <summary>Pause once: the hold's single pause.</summary>
        Pause,

        /// <summary>Unpause once: gives the hold's pause back and keeps a pause a player asked for.</summary>
        Unpause,

        /// <summary>
        /// Unpause until the game runs: nobody asked for a pause, so leftovers such as the pause
        /// ONI adds when a save loads go as well.
        /// </summary>
        Resume,
    }

    /// <summary>The game's pause counter, as ONI's SpeedControlScreen implements it.</summary>
    public interface IPauseCounter
    {
        bool IsPaused { get; }

        /// <summary>Adds one pause.</summary>
        void Pause();

        /// <summary>Removes one pause; the game runs once none is left.</summary>
        void Unpause();
    }

    /// <summary>
    /// One pause for all of the mod's own reasons to stop the world (server start, save transfer,
    /// hard sync, empty server). ONI counts pauses and one unpause removes only one of them, so
    /// pausing again for every reason and never unpausing left the host needing several unpauses
    /// after a join. The hold pauses once when the first reason appears and gives that pause back
    /// once the last one clears; a pause a player asked for stays. Pure logic: the caller applies
    /// the returned action and reports what players did, so the rules run in the core tests.
    /// </summary>
    public sealed class PauseHold
    {
        /// <summary>Upper bound for <see cref="PauseHoldAction.Resume"/>; ONI never stacks this many.</summary>
        public const int MaxResumeSteps = 16;

        /// <summary>Reasons that are active now.</summary>
        public PauseHoldReason Reasons { get; private set; }

        /// <summary>True while the hold's own pause is still counted by the game.</summary>
        public bool OwnsPause { get; private set; }

        /// <summary>True after a player paused on purpose, until the game runs again.</summary>
        public bool PlayerPaused { get; private set; }

        /// <summary>
        /// A reason starts now. Pauses unless the hold's pause is still counted, also when a player
        /// resumed during an earlier reason: a new join or hard sync needs the world to stand still.
        /// </summary>
        public PauseHoldAction Acquire(PauseHoldReason reason)
        {
            Validate(reason);
            Reasons |= reason;
            if (OwnsPause)
                return PauseHoldAction.None;

            OwnsPause = true;
            return PauseHoldAction.Pause;
        }

        /// <summary>
        /// A reason that lasts while a condition holds (an empty server). Acts only when the
        /// condition changes, so a player who resumes an empty server is not paused again until
        /// it has filled and emptied again.
        /// </summary>
        public PauseHoldAction Set(PauseHoldReason reason, bool active, bool resume)
        {
            Validate(reason);
            bool present = (Reasons & reason) == reason;
            if (active)
                return present ? PauseHoldAction.None : Acquire(reason);

            return present ? Release(reason, resume) : PauseHoldAction.None;
        }

        /// <summary>
        /// Reasons end. When the last one goes while the hold still owns its pause, says how to give
        /// it back: Unpause if a player has paused on purpose in the meantime (their pause stays),
        /// otherwise Resume. With <paramref name="resume"/> false the game stays paused and the
        /// hold's pause becomes an ordinary one that a single unpause clears.
        /// </summary>
        public PauseHoldAction Release(PauseHoldReason reasons, bool resume)
        {
            if ((Reasons & reasons) == PauseHoldReason.None)
                return PauseHoldAction.None;

            Reasons &= ~reasons;
            if (Reasons != PauseHoldReason.None || !OwnsPause)
                return PauseHoldAction.None;

            OwnsPause = false;
            if (PlayerPaused)
                return PauseHoldAction.Unpause;

            return resume ? PauseHoldAction.Resume : PauseHoldAction.None;
        }

        /// <summary>
        /// A player toggled pause: space bar, pause button, or a client's request that the host
        /// applies through the toggle. A toggle that paused records the player's pause; for an
        /// unpause see <see cref="ResolveToggle"/>.
        /// </summary>
        public PauseHoldAction OnToggle(bool wasPaused, bool isPaused)
        {
            if (!wasPaused && isPaused)
                PlayerPaused = true;

            return ResolveToggle(wasPaused, isPaused);
        }

        /// <summary>
        /// ONI's toggle removes a single pause, so a toggle that meant to unpause but left the game
        /// paused returns Resume: one press is enough however many pauses had piled up, and it
        /// overrides the hold. Stateless, for clients that only mirror the host.
        /// </summary>
        public static PauseHoldAction ResolveToggle(bool wasPaused, bool isPaused)
        {
            return wasPaused && isPaused ? PauseHoldAction.Resume : PauseHoldAction.None;
        }

        /// <summary>Marks the pause as sticky (e.g. a player disconnected mid-game) until someone manually unpauses.</summary>
        public void MarkPlayerPaused()
        {
            PlayerPaused = true;
        }

        /// <summary>The pause counter reached zero: whatever pause the hold or a player had is gone.</summary>
        public void OnRunning()
        {
            OwnsPause = false;
            PlayerPaused = false;
        }

        /// <summary>Forgets everything, for a new session.</summary>
        public void Reset()
        {
            Reasons = PauseHoldReason.None;
            OwnsPause = false;
            PlayerPaused = false;
        }

        /// <summary>Applies <paramref name="action"/> to the game's pause counter.</summary>
        public static void Apply(PauseHoldAction action, IPauseCounter game)
        {
            switch (action)
            {
                case PauseHoldAction.Pause:
                    game.Pause();
                    break;
                case PauseHoldAction.Unpause:
                    game.Unpause();
                    break;
                case PauseHoldAction.Resume:
                    for (int i = 0; i < MaxResumeSteps && game.IsPaused; i++)
                        game.Unpause();
                    break;
            }
        }

        private static void Validate(PauseHoldReason reason)
        {
            if (reason == PauseHoldReason.None || (reason & ~PauseHoldReason.All) != PauseHoldReason.None)
                throw new ArgumentOutOfRangeException(nameof(reason));
        }
    }
}
