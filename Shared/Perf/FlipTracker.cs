#nullable enable
using System.Collections.Generic;

namespace Shared.Perf
{
    /// <summary>
    /// perf/net M8 (B-F11): detects a client storage that the reconciliation keeps flipping (spawn the host's item,
    /// then remove it again, then spawn...). Flow buffers (pumps, vents, toilets, converters) refill and drain every
    /// tick on both sides at different phases, so their digests rarely match and the client destroyed / created
    /// about one object a second for nothing. Once a key alternated <see cref="Threshold"/> times within
    /// <see cref="WindowSeconds"/>, <see cref="Observe"/> returns true (the caller backs the chunk off) and the key
    /// starts over.
    /// </summary>
    public sealed class FlipTracker<TKey> where TKey : notnull
    {
        private struct State
        {
            public double FirstAt;
            public int Alternations;
            public int LastSign;
        }

        public double WindowSeconds { get; set; } = 60.0;
        public int Threshold { get; set; } = 3;
        public int MaxKeys { get; set; } = 4096;

        private readonly Dictionary<TKey, State> _states = new Dictionary<TKey, State>();

        public int Count => _states.Count;

        /// <param name="sign">+1 the correction spawned items, -1 it removed items.</param>
        public bool Observe(TKey key, int sign, double now)
        {
            if (sign == 0) return false;
            sign = sign > 0 ? 1 : -1;
            if (!_states.TryGetValue(key, out var s) || now - s.FirstAt > WindowSeconds || now < s.FirstAt)
            {
                if (_states.Count >= MaxKeys && !_states.ContainsKey(key))
                    _states.Clear();
                _states[key] = new State { FirstAt = now, Alternations = 1, LastSign = sign };
                return Threshold <= 1;
            }
            if (sign != s.LastSign)
            {
                s.Alternations++;
                s.LastSign = sign;
            }
            if (s.Alternations >= Threshold)
            {
                _states.Remove(key);
                return true;
            }
            _states[key] = s;
            return false;
        }

        public void Clear() => _states.Clear();
    }
}
