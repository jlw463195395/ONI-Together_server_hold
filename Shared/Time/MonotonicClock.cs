using System;
using System.Diagnostics;

namespace Shared.Time
{
    /// <summary>
    /// High-precision 64-bit monotonic clock backed by <see cref="Stopwatch.GetTimestamp"/>.
    /// Avoids Unity's 32-bit float <c>Time.unscaledTime</c> / <c>Time.realtimeSinceStartup</c>
    /// mantissa degradation (31-125 ms quantization after 3-14 days of 7x24 uptime).
    /// </summary>
    public static class MonotonicClock
    {
        private static readonly double _invFreq = 1.0 / Stopwatch.Frequency;
        private static readonly double _ticksToMs = 1000.0 / Stopwatch.Frequency;

        private static volatile Func<double>? _clockOverride;

        /// <summary>Test-only deterministic override returning monotonic seconds.</summary>
        internal static Func<double>? ClockOverride
        {
            get => _clockOverride;
            set => _clockOverride = value;
        }

        public static double Seconds
        {
            get
            {
                var hook = _clockOverride;
                return hook != null ? hook() : Stopwatch.GetTimestamp() * _invFreq;
            }
        }

        public static long Milliseconds
        {
            get
            {
                var hook = _clockOverride;
                return hook != null
                    ? (long)(hook() * 1000.0)
                    : (long)(Stopwatch.GetTimestamp() * _ticksToMs);
            }
        }
    }
}
