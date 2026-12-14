namespace Shared.Commands
{
    /// <summary>
    /// Whether a setting / assignment packet that is being sent while an object is torn down should be dropped.
    /// <para>
    /// The game's OnCleanUp methods reset the object they destroy (SingleEntityReceptacle cancels its request,
    /// Assignable unassigns and falls back to "public", EmptyConduitWorkable cancels the empty order, ...) and the
    /// mod's patches on those methods cannot tell that from a player's choice. Sent to the other side it either
    /// finds nothing, or - NetIds of buildings are derived from prefab, cell and layer - the building that replaced
    /// the destroyed one, or the host's copy that outlives the client's by a few frames (bug #6 of 2026-12-15).
    /// </para>
    /// <para>
    /// Only what is about the object in teardown is dropped: a change the teardown of one object makes to another,
    /// living object (a dying duplicant frees its bed) still goes out, and so does everything sent outside a
    /// teardown, also for an object already queued for destruction (the last action of a building that removes
    /// itself).
    /// </para>
    /// </summary>
    public static class TeardownSendRules
    {
        /// <param name="insideTeardown">Some object's OnDestroy / OnCleanUp is running right now.</param>
        /// <param name="targetNetId">The NetId the packet names; 0 when it addresses by cell only.</param>
        /// <param name="targetResolved">That NetId names a live object on this machine.</param>
        /// <param name="targetInTeardown">That object is one of the objects whose teardown is running.</param>
        /// <param name="targetPendingDestruction">That object is queued for destruction (KPrefabID.pendingDestruction).</param>
        public static bool ShouldSuppress(
            bool insideTeardown,
            int targetNetId,
            bool targetResolved,
            bool targetInTeardown,
            bool targetPendingDestruction)
        {
            if (!insideTeardown || targetNetId == 0)
                return false;
            // Its identity is already gone: the sender itself no longer knows the object it talks about.
            if (!targetResolved)
                return true;
            return targetInTeardown || targetPendingDestruction;
        }
    }
}
