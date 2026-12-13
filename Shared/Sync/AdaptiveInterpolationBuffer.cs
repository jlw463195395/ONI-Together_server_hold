using System;

namespace Shared.Sync
{
    /// <summary>
    /// Pure RTT/jitter-adaptive client snapshot interpolation buffer calculator.
    /// Keeps LAN latency snappy (~45-55 ms) while expanding smoothly for Tailscale (~65-95 ms)
    /// and high-jitter WAN links (up to 180 ms) to prevent buffer underruns.
    /// </summary>
    public static class AdaptiveInterpolationBuffer
    {
        public const long MinBufferMs = 45L;
        public const long MaxBufferMs = 180L;
        public const long LegacyMinBufferMs = 150L;

        public static bool AdaptiveEnabled { get; set; } = true;

        public static long ComputeBufferMs(float syncIntervalSec, float jitterMs, int rttMs, bool adaptiveEnabled = true)
        {
            float safeInterval = float.IsNaN(syncIntervalSec) || float.IsInfinity(syncIntervalSec) || syncIntervalSec < 0f
                ? 0f
                : Math.Min(syncIntervalSec, 10f);
            float safeJitter = float.IsNaN(jitterMs) || float.IsInfinity(jitterMs) || jitterMs < 0f
                ? 0f
                : Math.Min(jitterMs, 10000f);
            int safeRtt = rttMs > 0 ? Math.Min(rttMs, 60000) : 0;

            if (!adaptiveEnabled)
            {
                long legacyBase = Math.Max(LegacyMinBufferMs, (long)(safeInterval * 2.5f * 1000f));
                return legacyBase + (long)safeJitter;
            }

            long baseMs = Math.Max(MinBufferMs, (long)(safeInterval * 1800f));
            long totalMs = baseMs + (long)(safeJitter * 2f) + (long)(safeRtt * 0.25f);
            if (totalMs < MinBufferMs) return MinBufferMs;
            if (totalMs > MaxBufferMs) return MaxBufferMs;
            return totalMs;
        }
    }
}
