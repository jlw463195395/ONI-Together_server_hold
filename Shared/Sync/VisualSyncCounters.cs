namespace Shared.Sync
{
    /// <summary>
    /// Client-side counters of how host-synced entities (duplicants, critters) are moved and animated, for the
    /// netstats report and the sync HUD (play test 2026-11-30: client duplicants "twitch"). Main thread only;
    /// reset together with NetStats. Rates are derived from the NetStats window.
    /// </summary>
    public static class EntitySyncCounters
    {
        /// <summary>Position snapshots added to an interpolation buffer.</summary>
        public static long Samples;
        /// <summary>Unreliable position updates older than the newest one seen (dropped).</summary>
        public static long OutOfOrderDrops;
        /// <summary>Host clock offset estimates restarted because a sample was more than 1 s off.</summary>
        public static long ClockResets;
        /// <summary>Entity moved more than snapThreshold tiles in one frame (teleport instead of smoothing).</summary>
        public static long Snaps;
        /// <summary>Consecutive samples more than NetworkTransform.TeleportDistance apart (rocket doors): a cut, not interpolated.</summary>
        public static long Teleports;
        /// <summary>Client asked the host for an entity's full position (no update for 2 s while in view).</summary>
        public static long ResyncRequests;
        /// <summary>Full-position replies applied: the entity jumps to the host's current (unbuffered) position.</summary>
        public static long ResyncApplied;
        /// <summary>Frames in which playback ran past the newest snapshot and short extrapolation bridged it.</summary>
        public static long Extrapolations;
        /// <summary>Frames in which playback ran past the newest snapshot for longer: the entity stands still (buffer underrun).</summary>
        public static long Holds;
        /// <summary>Sum and count of the interpolation delay used per entity per frame (mean = playback delay).</summary>
        public static long BufferMsSum, BufferFrames;
        /// <summary>Facing / nav type / animation events held back to line up with the delayed position.</summary>
        public static long VisualsDeferred, VisualsApplied, VisualsDropped;
        /// <summary>Client: half the transport round trip, added to the skew-free position age (set by the client's stats loop).</summary>
        public static double RttHalfMs;
        /// <summary>Latest per-entity host clock estimate: local Stopwatch ms minus host UTC ms at the fastest arrival.</summary>
        public static double LastClockOffsetMs;
        public static bool HasClockOffset;

        public static void Reset()
        {
            Samples = OutOfOrderDrops = ClockResets = Snaps = Teleports = ResyncRequests = ResyncApplied = 0;
            Extrapolations = Holds = BufferMsSum = BufferFrames = 0;
            VisualsDeferred = VisualsApplied = VisualsDropped = 0;
        }
    }

    /// <summary>Client-side counters of animation packets applied to host-synced entities (see EntitySyncCounters).</summary>
    public static class AnimSyncCounters
    {
        /// <summary>PlayAnimPacket applied (played or queued on the entity).</summary>
        public static long PlayApplied;
        /// <summary>PlayAnimPacket older than the last one applied to the entity (dropped).</summary>
        public static long PlayStale;
        /// <summary>Periodic state packets (DuplicantStatePacket, AnimSyncPacket) whose anim differed and replaced the current one.</summary>
        public static long ReconcileOverrides;
        /// <summary>Periodic state packets that only corrected the elapsed time of the current anim.</summary>
        public static long ReconcileElapsedFixes;
        /// <summary>Periodic state packets ignored because a PlayAnimPacket for the entity arrived recently or is still held back.</summary>
        public static long ReconcileSkipped;

        public static void Reset()
        {
            PlayApplied = PlayStale = ReconcileOverrides = ReconcileElapsedFixes = ReconcileSkipped = 0;
        }
    }
}
