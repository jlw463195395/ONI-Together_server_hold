using System;
using System.Collections.Generic;

namespace Shared.Networking
{
    /// <summary>
    /// Remembers when a cell was last marked locally so periodic host reconciliation does
    /// not delete markers (dig, mop) that the host has not received yet.
    /// </summary>
    public sealed class RecentPlacementTracker
    {
        private readonly Dictionary<int, double> _markedAt = new Dictionary<int, double>();
        private readonly List<int> _expired = new List<int>();
        private readonly double _graceSeconds;

        public RecentPlacementTracker(double graceSeconds)
        {
            if (!(graceSeconds > 0))
                throw new ArgumentOutOfRangeException(nameof(graceSeconds));

            _graceSeconds = graceSeconds;
        }

        public int Count => _markedAt.Count;

        public void Mark(int cell, double now) => _markedAt[cell] = now;

        /// <summary>
        /// True while <paramref name="now"/> is within the grace window of the last mark,
        /// in either direction, so a small clock step backwards never deletes a marker.
        /// </summary>
        public bool IsRecent(int cell, double now)
        {
            return _markedAt.TryGetValue(cell, out double markedAt) && IsWithinGrace(now - markedAt);
        }

        /// <summary>Drops entries outside their grace window and returns how many were removed.</summary>
        public int Prune(double now)
        {
            _expired.Clear();
            foreach (var entry in _markedAt)
            {
                if (!IsWithinGrace(now - entry.Value))
                    _expired.Add(entry.Key);
            }

            foreach (int cell in _expired)
                _markedAt.Remove(cell);

            return _expired.Count;
        }

        public void Clear() => _markedAt.Clear();

        private bool IsWithinGrace(double age) => age < _graceSeconds && age > -_graceSeconds;
    }
}
