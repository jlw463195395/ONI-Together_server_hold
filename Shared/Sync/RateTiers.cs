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

    /// <summary>
    /// Host: when each entity's low-rate snapshot for players on other worlds is due. Each entity keeps a fixed
    /// phase inside the interval (from its id), so a crew's snapshots spread over the interval instead of going
    /// out in one tick. A missed slot is skipped, never repeated.
    /// </summary>
    public sealed class OffWorldSchedule
    {
        private readonly Dictionary<long, double> _next = new Dictionary<long, double>();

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

        /// <summary>Offset of an entity inside the interval, in [0, interval).</summary>
        public static double Phase(long entityId, double intervalSeconds)
        {
            ulong h = EntityDigest.Mix((ulong)entityId);
            return (h % 1024UL) / 1024.0 * intervalSeconds;
        }

        public void Forget(long entityId) => _next.Remove(entityId);

        public void Clear() => _next.Clear();
    }
}
