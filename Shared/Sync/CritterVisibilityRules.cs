namespace Shared.Sync
{
    /// <summary>
    /// Pure decision rules preventing living critters from getting stuck invisible or wrangled on clients
    /// across wrangle -> dupe carry -> CritterPickUp / CritterDropOff / EggIncubator / Trap transitions.
    /// </summary>
    public static class CritterVisibilityRules
    {
        public const float AutoFreeMoveDistSqrThreshold = 0.25f;

        /// <summary>
        /// Host: suppress transform SyncVars while a living critter is hidden inside a dupe's storage or trap
        /// (activeSelf == false or KAnimControllerBase.enabled == false). As soon as it is free in the world
        /// (or visible inside an EggIncubator), host transform SyncVars resume and act as an authoritative
        /// visibility signal for clients.
        /// </summary>
        public static bool ShouldSuppressHostCritterTransformSync(
            bool isLivingCritter,
            bool inStorage,
            bool isActive,
            bool animEnabled)
        {
            if (!isLivingCritter || !inStorage)
                return false;
            return !isActive || !animEnabled;
        }

        /// <summary>
        /// Client: returns true whenever a living critter receiving authoritative world transform state
        /// has any hidden visual/selection component (even if gameObject.activeSelf is already true).
        /// </summary>
        public static bool NeedsClientCritterVisibilityRestore(
            bool isServer,
            bool isMinion,
            bool isLivingCritter,
            bool isActive,
            bool animEnabled,
            bool selectableEnabled)
        {
            if (isServer || isMinion || !isLivingCritter)
                return false;
            return !isActive || !animEnabled || !selectableEnabled;
        }

        /// <summary>
        /// Client: a wrangled critter cannot walk on its own. If host position moves by more than 0.5 cells
        /// while the critter is visible/free on host, clear any stale client-side wrangled flag/animation.
        /// </summary>
        public static bool ShouldAutoFreeWrangledCritter(bool isWrangled, float movedDistSqr)
        {
            return isWrangled && movedDistSqr >= AutoFreeMoveDistSqrThreshold;
        }

        /// <summary>
        /// Host StorageRemovePatch on duplicant storage: living critters MUST keep their real NetId so
        /// DuplicantCarryItemPacket.HandlePutDown restores their visibility even when the dupe's storage
        /// becomes empty, whereas non-critter items (e.g. split Berry Sludge portions) send 0 when storage
        /// empties to sweep any unmatched "{dupe}_0_CarriedItem" proxy.
        /// </summary>
        public static int ResolveDupeRemovedCarryNetId(bool isLivingCritter, int itemNetId, int remainingItemCount)
        {
            if (isLivingCritter)
                return itemNetId;
            return remainingItemCount <= 0 ? 0 : itemNetId;
        }
    }
}
