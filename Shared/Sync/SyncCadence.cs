using System;

namespace Shared.Sync
{
    /// <summary>
    /// When a sync behaviour with send interval <c>interval</c> is due on a server tick (OxySyncManager). The sync tick runs
    /// at most once per frame, so the time since the last send comes in whole tick or frame steps. Requiring the full
    /// interval sent on the tick after the due time: at 31 fps (32 ms frames, the dedicated server in play test 1 and every
    /// 188 run) a 33 ms duplicant interval was met only every other frame, 64 ms or 15.6 Hz instead of 30. Half a server
    /// tick of slack sends on the tick nearest the due time instead.
    /// </summary>
    public static class SyncCadence
    {
        public static bool IsDue(double sinceLastSend, double interval, double tickInterval)
        {
            double slack = 0.5 * Math.Max(0.0, Math.Min(tickInterval, interval));
            return sinceLastSend >= interval - slack;
        }
    }

    /// <summary>
    /// Pure 1024-slot timing wheel math for <c>OxySyncManager</c>, supporting 64 Hz (16 s horizon)
    /// and 120 Hz (8.5 s horizon) without prematurely clamping or wrapping multi-second sync intervals.
    /// </summary>
    public static class OxySyncWheelMath
    {
        public const int WheelSize = 1024;
        public const int WheelMask = WheelSize - 1;

        public static int ComputeTicksAhead(float syncIntervalSeconds, float tickIntervalSeconds)
        {
            int ticksAhead = tickIntervalSeconds > 0f
                ? (int)Math.Round(syncIntervalSeconds / tickIntervalSeconds, MidpointRounding.AwayFromZero)
                : 1;
            if (ticksAhead < 1) ticksAhead = 1;
            if (ticksAhead > WheelMask) ticksAhead = WheelMask;
            return ticksAhead;
        }

        public static int ComputeTargetSlot(int currentSlot, int ticksAhead, bool staggerInitial, int staggerIndex)
        {
            int clampedAhead = ticksAhead < 1 ? 1 : (ticksAhead > WheelMask ? WheelMask : ticksAhead);
            int offset = staggerInitial ? (((staggerIndex & int.MaxValue) % clampedAhead) + 1) : clampedAhead;
            return (currentSlot + offset) & WheelMask;
        }
    }
}
