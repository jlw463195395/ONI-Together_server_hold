using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>Which rate a player gets for an entity, from the world it views and the entity's world.</summary>
    public static class ViewerTier
    {
        /// <summary>
        /// Full rate when the player views the entity's world. An unknown world on either side (negative) also
        /// gets full rate: a client that never reported its view, or an entity between worlds, keeps the old
        /// broadcast behaviour.
        /// </summary>
        public static bool FullRate(int viewerWorld, int entityWorld) =>
            viewerWorld < 0 || entityWorld < 0 || viewerWorld == entityWorld;
    }

    public enum EntitySyncCategory : byte
    {
        Duplicant = 0,
        Critter = 1,
        Pickupable = 2,
        Other = 3,
    }

    public enum EntityVisibilityTier : byte
    {
        ActiveViewport = 0,
        SameWorldOffViewport = 1,
        OtherActiveWorld = 2,
        FrozenWorld = 3,
    }

    /// <summary>
    /// Tiered 64-tick authoritative entity transform sync intervals:
    /// - Active viewport Duplicants: 64 Hz (1/64 s) in 64-tick/dedicated mode (30 Hz in legacy listen mode)
    /// - Active viewport Critters &amp; moving Pickupables: 32 Hz (1/32 s) in 64-tick/dedicated mode (20 Hz legacy)
    /// - Same-world off-viewport Duplicants/Critters: 10 Hz (0.1 s)
    /// - Other active worlds: 3 Hz (1/3 s)
    /// - Frozen worlds: periodic sync disabled (Infinity)
    /// </summary>
    public static class EntitySyncRatePolicy
    {
        public const float DuplicantViewportInterval64Hz = 1f / 64f;
        public const float CritterViewportInterval32Hz = 1f / 32f;
        public const float LegacyDuplicantViewportInterval30Hz = 0.033f;
        public const float LegacyCritterViewportInterval20Hz = 0.05f;
        public const float SameWorldOffViewportInterval10Hz = 0.1f;
        public const float OtherActiveWorldInterval3Hz = 1f / 3f;

        public static double ComputeTransformInterval(
            EntitySyncCategory category,
            EntityVisibilityTier tier,
            float baseIntervalSeconds,
            bool highTick64Enabled)
        {
            switch (tier)
            {
                case EntityVisibilityTier.FrozenWorld:
                    return double.PositiveInfinity;
                case EntityVisibilityTier.OtherActiveWorld:
                    return OtherActiveWorldInterval3Hz;
                case EntityVisibilityTier.SameWorldOffViewport:
                    return category == EntitySyncCategory.Pickupable
                        ? OtherActiveWorldInterval3Hz
                        : SameWorldOffViewportInterval10Hz;
                case EntityVisibilityTier.ActiveViewport:
                default:
                    if (!highTick64Enabled)
                    {
                        return category switch
                        {
                            EntitySyncCategory.Duplicant => Math.Max(baseIntervalSeconds, LegacyDuplicantViewportInterval30Hz),
                            EntitySyncCategory.Critter => Math.Max(baseIntervalSeconds, LegacyCritterViewportInterval20Hz),
                            EntitySyncCategory.Pickupable => Math.Max(baseIntervalSeconds, LegacyCritterViewportInterval20Hz),
                            _ => baseIntervalSeconds,
                        };
                    }
                    return category switch
                    {
                        EntitySyncCategory.Duplicant => DuplicantViewportInterval64Hz,
                        EntitySyncCategory.Critter => CritterViewportInterval32Hz,
                        EntitySyncCategory.Pickupable => CritterViewportInterval32Hz,
                        _ => baseIntervalSeconds,
                    };
            }
        }
    }

    /// <summary>
    /// Host: when each entity's low-rate snapshot for players on other worlds is due. Each entity keeps a fixed
    /// phase inside the interval (from its id), so a crew's snapshots spread over the interval instead of going
    /// out in one tick. A missed slot is skipped, never repeated. A slot only carries a snapshot when the entity
    /// changed since the last one (<see cref="MarkChanged"/>, <see cref="TakeDue"/>): an idle duplicant costs
    /// nothing (188, shared universe: unconditional 4 Hz snapshots of the host's crew cost more than the 30 Hz deltas
    /// they replaced).
    /// </summary>
    public sealed class OffWorldSchedule
    {
        private readonly Dictionary<long, double> _next = new Dictionary<long, double>();
        private readonly HashSet<long> _changed = new HashSet<long>();

        public int Count => _next.Count;

        /// <summary>True when the entity's snapshot is due now; schedules the next one. <paramref name="intervalSeconds"/> may change between calls.</summary>
        public bool IsDue(long entityId, double now, double intervalSeconds)
        {
            if (intervalSeconds <= 0 || double.IsNaN(intervalSeconds)) return true;
            if (!_next.TryGetValue(entityId, out double due))
            {
                _next[entityId] = now + Phase(entityId, intervalSeconds);
                return false;
            }
            if (now < due) return false;
            double next = due + intervalSeconds;
            if (next <= now) next = now + intervalSeconds;
            _next[entityId] = next;
            return true;
        }

        /// <summary>A change of the entity went to the players viewing its world only; the others need a snapshot.</summary>
        public void MarkChanged(long entityId) => _changed.Add(entityId);

        /// <summary>
        /// <see cref="IsDue"/>, and whether the entity changed since the last due slot (<paramref name="changed"/>;
        /// the mark is consumed by a due slot, so a snapshot goes out once per change burst and slot).
        /// </summary>
        public bool TakeDue(long entityId, double now, double intervalSeconds, out bool changed)
        {
            changed = false;
            if (!IsDue(entityId, now, intervalSeconds)) return false;
            changed = _changed.Remove(entityId);
            return true;
        }

        /// <summary>Offset of an entity inside the interval, in [0, interval).</summary>
        public static double Phase(long entityId, double intervalSeconds)
        {
            ulong h = EntityDigest.Mix((ulong)entityId);
            return (h % 1024UL) / 1024.0 * intervalSeconds;
        }

        public void Forget(long entityId)
        {
            _next.Remove(entityId);
            _changed.Remove(entityId);
        }

        public void Clear()
        {
            _next.Clear();
            _changed.Clear();
        }
    }
}
