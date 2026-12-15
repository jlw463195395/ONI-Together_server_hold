#nullable enable
using System;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Pure day-phase math on a planet's own active seconds (WorldTimelineEntry.ActiveSeconds): the same numbers ONI's
    /// GameClock gives for the global clock (600 s cycles, 24 schedule blocks of 25 s, night from 87.5 %), so a planet
    /// that was paused keeps its own time of day instead of jumping to the global one.
    /// </summary>
    public static class WorldClockMath
    {
        public const double SecondsPerCycle = 600.0;
        public const int BlocksPerCycle = 24;
        public const double SecondsPerBlock = SecondsPerCycle / BlocksPerCycle;
        public const float NightStartPct = 0.875f;

        private static double Clean(double activeSeconds)
            => double.IsNaN(activeSeconds) || double.IsInfinity(activeSeconds) || activeSeconds < 0.0 ? 0.0 : activeSeconds;

        /// <summary>0-based, as GameClock.GetCycle().</summary>
        public static int GetCycleIndex(double activeSeconds)
        {
            double s = Clean(activeSeconds) / SecondsPerCycle;
            return s >= int.MaxValue ? int.MaxValue : (int)Math.Floor(s);
        }

        /// <summary>[0, 600), as GameClock.GetTimeSinceStartOfCycle().</summary>
        public static float GetTimeInCycle(double activeSeconds)
        {
            double s = Clean(activeSeconds);
            double t = s - Math.Floor(s / SecondsPerCycle) * SecondsPerCycle;
            if (t < 0.0 || t >= SecondsPerCycle)
                t = 0.0;
            float f = (float)t;
            return f >= (float)SecondsPerCycle ? 0f : f;
        }

        /// <summary>[0, 1), as GameClock.GetCurrentCycleAsPercentage().</summary>
        public static float GetCyclePct(double activeSeconds) => GetTimeInCycle(activeSeconds) / (float)SecondsPerCycle;

        /// <summary>0..23, as ScheduleManager.GetCurrentHour().</summary>
        public static int GetHour(double activeSeconds) => Math.Min((int)(GetCyclePct(activeSeconds) * BlocksPerCycle), BlocksPerCycle - 1);

        /// <summary>The 25 s block GameClock reports with NewBlock (floor(time in cycle / 25)).</summary>
        public static int GetBlock(double activeSeconds) => Math.Min((int)Math.Floor(GetTimeInCycle(activeSeconds) / SecondsPerBlock), BlocksPerCycle - 1);

        public static bool IsNight(double activeSeconds) => GetCyclePct(activeSeconds) >= NightStartPct;

        /// <summary>
        /// Schedule block index: the hour for a 24-block schedule; for an n-day schedule (bionic 72 blocks) the row is
        /// the planet's cycle modulo n, so it follows the planet and no shared, global row counter.
        /// </summary>
        public static int GetBlockIdx(double activeSeconds, int blockCount)
        {
            int hour = GetHour(activeSeconds);
            int days = blockCount / BlocksPerCycle;
            if (days < 2)
                return hour;
            return (GetCycleIndex(activeSeconds) % days) * BlocksPerCycle + hour;
        }

        /// <summary>The block before <paramref name="currentIdx"/>, wrapping like Schedule.GetPreviousBlockIdx.</summary>
        public static int PreviousBlockIdx(int currentIdx, int blockCount)
        {
            int prev = currentIdx - 1;
            return prev < 0 ? Math.Max(0, blockCount - 1) : prev;
        }

        /// <summary>
        /// One-time migration of a save from before per-planet phases: keep the planet's cycle number, take the global
        /// time of day (which every phase system used until now), so nothing jumps at the upgrade.
        /// </summary>
        public static double AlignPhaseOnce(double activeSeconds, double targetGlobalSeconds)
        {
            long cycles = (long)Math.Floor(Clean(activeSeconds) / SecondsPerCycle);
            double target = Clean(targetGlobalSeconds);
            double phase = target - Math.Floor(target / SecondsPerCycle) * SecondsPerCycle;
            return cycles * SecondsPerCycle + phase;
        }

        /// <summary>TimeOfDay.UpdateSunlightIntensity's curve: sin over the day part of the cycle, 0 at night or in an eclipse.</summary>
        public static float SunlightFactor(float cyclePct, bool isEclipse)
        {
            float norm = cyclePct / NightStartPct;
            if (norm >= 1f || norm < 0f || isEclipse)
                return 0f;
            return (float)Math.Sin(norm * Math.PI);
        }

        /// <summary>
        /// Client: the local prediction of a planet's active seconds after a host snapshot. <paramref name="hostNow"/> is
        /// the host value moved forward by the time since the host sampled it. Big errors and pause changes snap; small
        /// ones close a third of the gap per snapshot, so the clock face and the schedule line never jump.
        /// </summary>
        public static double BlendClient(double local, double hostNow, bool pauseChanged, double snapSeconds = 1.5)
        {
            if (pauseChanged || double.IsNaN(local) || double.IsInfinity(local))
                return hostNow;
            double err = hostNow - local;
            if (Math.Abs(err) > snapSeconds)
                return hostNow;
            return local + err / 3.0;
        }

        /// <summary>Boundary crossings between two samples of one planet's clock (for its own NewDay / Nighttime / NewBlock).</summary>
        public static void Crossings(double before, double after, out bool newDay, out bool nightStarted, out bool newBlock)
        {
            newDay = nightStarted = newBlock = false;
            if (!(after > before))
                return;
            newDay = GetCycleIndex(after) > GetCycleIndex(before);
            nightStarted = IsNight(after) && (!IsNight(before) || newDay);
            newBlock = newDay || GetBlock(after) != GetBlock(before);
        }
    }
}
