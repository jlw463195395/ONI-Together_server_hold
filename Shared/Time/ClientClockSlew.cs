using System;

namespace Shared.Time
{
    public enum ClockStepKind
    {
        /// <summary>Small error: the slew in <see cref="ClientClockSlew.Adjust"/> closes it.</summary>
        None,
        /// <summary>Far behind (a load, a long local stall): jump forward to the host (GameClock.SetTime).</summary>
        SnapForward,
        /// <summary>Far ahead (a host rollback, a rejoin): set the cycle and time of day back at once.</summary>
        Rewind,
    }

    /// <summary>
    /// Client GameClock against the host's (cycle, time of day) samples, without steps (perf audit 2026-12-14, A-F8).
    /// <para>
    /// The old correction rewound the clock when it was more than 2 s ahead and froze it for smaller leads. Every host
    /// stall of H seconds (a QuickCheckpoint save on the main thread) let the free-running client clock gain ~3H game
    /// seconds at 3x before the next sample; H > 0.73 s meant a rewind, ~18 per hour, each one able to fire a schedule
    /// block event twice. Now:
    /// </para>
    /// <list type="bullet">
    /// <item>The client never runs more than <see cref="StallAfterSeconds"/> of real time past the last sample: when the
    /// samples stop, the host has stopped, and so does the client clock (it follows the host, it is not a correction).</item>
    /// <item>Otherwise each GameClock.AddTime is scaled by clamp(1 + error / <see cref="SlewSeconds"/>, 0.5, 1.5), error =
    /// estimated host time - client time: a lead or lag of a few seconds closes smoothly in a few seconds.</item>
    /// <item>Only <see cref="SnapForwardSeconds"/> behind or <see cref="RewindSeconds"/> ahead still step.</item>
    /// </list>
    /// Only the GameClock and what hangs off it (time of day, schedule blocks, the cycle) is affected; sim dt and anims
    /// are not. Pure (no Unity): the mod passes the real time and the local game speed.
    /// </summary>
    public sealed class ClientClockSlew
    {
        public const double SlewSeconds = 2.0;
        public const double MinFactor = 0.5;
        public const double MaxFactor = 1.5;
        public const double DeadbandSeconds = 0.02;
        public const double SnapForwardSeconds = 5.0;
        public const double RewindSeconds = 30.0;
        /// <summary>Real seconds past the last sample after which the host counts as stalled (at least, see below).</summary>
        public const double MinStallSeconds = 0.35;
        public const double MaxStallSeconds = 3.0;

        private bool _has;
        private double _hostTotal;
        private double _sampleReal;
        private double _spacingEma;

        public bool HasSample => _has;
        public double LastHostTotal => _hostTotal;

        /// <summary>
        /// Real seconds the client may run past the last sample: twice the measured sample spacing, at least 0.35 s
        /// (dedicated 3x: a sample every ~67 ms; a listen host at 1x samples once per game second, ~1 s).
        /// </summary>
        public double StallAfterSeconds => Math.Max(MinStallSeconds, Math.Min(MaxStallSeconds, 2.0 * _spacingEma));

        public void Reset()
        {
            _has = false;
            _hostTotal = 0.0;
            _sampleReal = 0.0;
            _spacingEma = 0.0;
        }

        /// <summary>
        /// An accepted host sample (<paramref name="hostTotal"/> = cycle * 600 + time of day) taken at real time
        /// <paramref name="sampleRealSeconds"/> (arrival minus the one-way trip). Returns the step to apply for a large
        /// error; small errors are left to <see cref="Adjust"/>.
        /// </summary>
        public ClockStepKind OnSample(double hostTotal, double sampleRealSeconds, double clientTotal)
        {
            // The same host time again (it comes by two streams): keep the first arrival as the anchor, so the estimate
            // does not fall back by the gap between the two.
            if (_has && hostTotal <= _hostTotal)
                return Step(hostTotal, clientTotal);
            if (_has)
            {
                double spacing = sampleRealSeconds - _sampleReal;
                if (spacing > 0.005 && spacing < 10.0)
                    _spacingEma = _spacingEma > 0.0 ? _spacingEma + (spacing - _spacingEma) * 0.2 : spacing;
            }
            _has = true;
            _hostTotal = hostTotal;
            _sampleReal = sampleRealSeconds;
            return Step(hostTotal, clientTotal);
        }

        private static ClockStepKind Step(double hostTotal, double clientTotal)
        {
            double behind = hostTotal - clientTotal;
            if (behind > SnapForwardSeconds) return ClockStepKind.SnapForward;
            if (-behind > RewindSeconds) return ClockStepKind.Rewind;
            return ClockStepKind.None;
        }

        /// <summary>The host's time now as far as the samples tell: the last one plus the time since, up to the stall limit.</summary>
        public double EstimateHost(double nowRealSeconds, double localRate)
        {
            double elapsed = Math.Max(0.0, nowRealSeconds - _sampleReal);
            return _hostTotal + Math.Min(elapsed, StallAfterSeconds) * Math.Max(0.0, localRate);
        }

        /// <summary>
        /// GameClock.AddTime on the client: the dt the clock advances by instead of <paramref name="dt"/>.
        /// <paramref name="localRate"/> = game seconds per real second (the game speed). <paramref name="stalled"/> =
        /// the host sent nothing for longer than StallAfterSeconds and the clock is held at the estimate.
        /// </summary>
        public float Adjust(float dt, double nowRealSeconds, double clientTotal, double localRate, out bool stalled)
        {
            stalled = false;
            if (!_has || !(dt > 0f)) return dt;
            double hostEstimate = EstimateHost(nowRealSeconds, localRate);
            double error = hostEstimate - clientTotal;
            double factor = Math.Abs(error) <= DeadbandSeconds ? 1.0 : Factor(error);
            double next = dt * factor;
            if (nowRealSeconds - _sampleReal > StallAfterSeconds && clientTotal + next > hostEstimate)
            {
                stalled = true;
                next = Math.Max(0.0, hostEstimate - clientTotal);
            }
            return (float)next;
        }

        public static double Factor(double errorSeconds) =>
            Math.Max(MinFactor, Math.Min(MaxFactor, 1.0 + errorSeconds / SlewSeconds));
    }
}
