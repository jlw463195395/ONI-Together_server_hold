#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.ServerMode
{
    /// <summary>
    /// Thread-safe, bounded-memory diagnostic log rate limiter keyed by <typeparamref name="TKey"/>.
    /// Callers check <see cref="ShouldEmit"/> BEFORE formatting log strings so suppressed hot-path
    /// events perform zero string allocations and zero closure allocations.
    /// </summary>
    public sealed class DiagnosticLogRateLimiter<TKey> where TKey : notnull
    {
        public const int DefaultMaxKeys = 256;

        private struct Entry
        {
            public double LastEmitSeconds;
            public double CooldownSeconds;
            public int SuppressedCount;
        }

        private readonly object _gate = new object();
        private readonly int _maxKeys;
        private readonly Dictionary<TKey, Entry> _entries;

        public DiagnosticLogRateLimiter(int maxKeys = DefaultMaxKeys, IEqualityComparer<TKey>? comparer = null)
        {
            if (maxKeys <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxKeys), maxKeys, "maxKeys must be positive");
            _maxKeys = maxKeys;
            _entries = new Dictionary<TKey, Entry>(Math.Min(maxKeys, 32), comparer);
        }

        public int MaxKeys => _maxKeys;

        public int TrackedKeyCount
        {
            get { lock (_gate) return _entries.Count; }
        }

        /// <summary>
        /// Returns <c>true</c> if a diagnostic line for <paramref name="key"/> should be emitted at
        /// <paramref name="nowSeconds"/>; otherwise increments the suppressed count and returns <c>false</c>.
        /// When returning <c>true</c>, <paramref name="suppressedSinceLast"/> reports how many occurrences
        /// were suppressed since the previous emission for this key.
        /// </summary>
        public bool ShouldEmit(TKey key, double nowSeconds, double cooldownSeconds, out int suppressedSinceLast)
        {
            if (key == null
                || double.IsNaN(nowSeconds) || double.IsInfinity(nowSeconds)
                || double.IsNaN(cooldownSeconds) || double.IsInfinity(cooldownSeconds)
                || cooldownSeconds <= 0.0)
            {
                suppressedSinceLast = 0;
                return true;
            }

            lock (_gate)
            {
                if (_entries.TryGetValue(key, out Entry existing))
                {
                    double elapsed = nowSeconds - existing.LastEmitSeconds;
                    if (elapsed >= 0.0 && elapsed < cooldownSeconds)
                    {
                        if (existing.SuppressedCount < int.MaxValue)
                            existing.SuppressedCount++;
                        _entries[key] = existing;
                        suppressedSinceLast = 0;
                        return false;
                    }

                    suppressedSinceLast = existing.SuppressedCount;
                    _entries[key] = new Entry
                    {
                        LastEmitSeconds = nowSeconds,
                        CooldownSeconds = cooldownSeconds,
                        SuppressedCount = 0,
                    };
                    return true;
                }

                if (_entries.Count >= _maxKeys)
                    EvictLocked(nowSeconds);

                _entries[key] = new Entry
                {
                    LastEmitSeconds = nowSeconds,
                    CooldownSeconds = cooldownSeconds,
                    SuppressedCount = 0,
                };
                suppressedSinceLast = 0;
                return true;
            }
        }

        public void Clear()
        {
            lock (_gate)
                _entries.Clear();
        }

        public static string FormatSuppressedSuffix(int suppressed)
        {
            return suppressed > 0 ? $" (suppressed={suppressed})" : string.Empty;
        }

        private void EvictLocked(double nowSeconds)
        {
            // First pass: drop keys whose cooldown already elapsed (or whose clock rolled back).
            List<TKey>? expired = null;
            bool hasOldest = false;
            TKey oldestKey = default!;
            double oldestTime = double.PositiveInfinity;

            foreach (var kv in _entries)
            {
                double elapsed = nowSeconds - kv.Value.LastEmitSeconds;
                if (elapsed < 0.0 || elapsed >= kv.Value.CooldownSeconds)
                {
                    expired ??= new List<TKey>();
                    expired.Add(kv.Key);
                }
                else if (!hasOldest || kv.Value.LastEmitSeconds < oldestTime)
                {
                    hasOldest = true;
                    oldestKey = kv.Key;
                    oldestTime = kv.Value.LastEmitSeconds;
                }
            }

            if (expired != null && expired.Count > 0)
            {
                for (int i = 0; i < expired.Count; i++)
                    _entries.Remove(expired[i]);
                return;
            }

            if (hasOldest)
                _entries.Remove(oldestKey);
        }
    }
}
