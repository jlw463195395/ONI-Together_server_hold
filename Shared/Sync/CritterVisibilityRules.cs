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

        /// <summary>
        /// Quantizes critter VitalStatsSyncer Amount values to avoid steady-state packet churn
        /// from sub-unit simulation ticks while preserving exact 0/boundary transitions (e.g. Wildness == 0 => Tame).
        /// </summary>
        public static float QuantizeCritterAmount(string amountId, float value)
        {
            if (float.IsNaN(value) || float.IsInfinity(value))
                return 0f;
            if (value <= 0f)
                return 0f;
            if (amountId == "Wildness")
            {
                // Preserve strict > 0f boundary so a critter with 0.1% Wildness stays Wild until 0.0%.
                float q = (float)System.Math.Round(value * 2f) * 0.5f;
                return q <= 0f ? 0.5f : q;
            }
            if (amountId == "Calories")
                return (float)System.Math.Round(value / 10000f) * 10000f;
            if (amountId == "Age")
                return (float)System.Math.Round(value * 10f) * 0.1f;
            return (float)System.Math.Round(value * 2f) * 0.5f;
        }

        /// <summary>
        /// Matches vanilla WildnessMonitor.IsWild (wildness.value &gt; 0f).
        /// </summary>
        public static bool IsWildFromAmount(float wildnessValue) => wildnessValue > 0f;

        /// <summary>
        /// Critter effects synced from host via ToggleEffectPacket: only timed work/grooming effects
        /// (e.g. Ranched, EggHug, CritterCondo, Fountain); untimed state-machine effects (Wild, Tame,
        /// Overcrowded, Confined) remain driven by their state machines + synced Amounts.
        /// </summary>
        public static bool ShouldSyncCritterEffect(bool isCritter, bool isRegisteredInDb, float duration)
        {
            return isCritter && isRegisteredInDb && duration > 0f;
        }
    }
}
