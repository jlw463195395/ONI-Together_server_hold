namespace Shared.Sync
{
    /// <summary>
    /// Which local motion a client keeps away from host-synced entities (perf audit 2026-12-14, A-F1): the host owns
    /// the position of every entity with a position handler, so the client's FallMonitor (falling / entombed checks
    /// and their recoveries) and any local navigator transition must not move it.
    /// </summary>
    public static class ClientMotionGuards
    {
        /// <summary>True when a local game write to the entity's position must be blocked.</summary>
        public static bool BlockLocalMotion(bool inActiveSession, bool isHost, bool hostSyncedPosition, bool guardEnabled) =>
            guardEnabled && inActiveSession && !isHost && hostSyncedPosition;

        /// <summary>True when the write is only counted (guard switched off): MotionStats.FallMonitorWrites.</summary>
        public static bool CountLocalMotion(bool inActiveSession, bool isHost, bool hostSyncedPosition, bool guardEnabled) =>
            !guardEnabled && inActiveSession && !isHost && hostSyncedPosition;
    }
}
