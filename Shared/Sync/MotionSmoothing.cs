using System;

namespace Shared.Sync
{
    /// <summary>
    /// Pure rules of the client's snapshot playback (perf audit 2026-12-14, A-F2 / A-F3 / A-F4 / A-F11), kept out of
    /// NetworkTransform so the Core tests can run them without Unity.
    /// </summary>
    public static class MotionSmoothing
    {
        /// <summary>Extrapolation never runs further than this past the newest sample (the old fixed limit).</summary>
        public const double MaxExtrapolationMs = 100.0;
        /// <summary>... and never further than this many measured sample intervals (a late sample, not a stop).</summary>
        public const double ExtrapolationIntervals = 1.5;
        /// <summary>Time constant of the error left by a discontinuity (resync, late sample after extrapolation).</summary>
        public const double ErrorDecaySeconds = 0.08;
        /// <summary>The playback delay follows its target at most this fast: the playback clock runs at 0.95-1.05x.</summary>
        public const double DelaySlewRate = 0.05;
        /// <summary>A local frame longer than this bunches the arrivals: its samples do not feed the jitter estimate.</summary>
        public const double LongFrameMs = 100.0;
        /// <summary>Weight of a new gap in the measured sample interval.</summary>
        public const double IntervalEmaWeight = 0.1;

        /// <summary>How far past the newest sample the position may be extrapolated, from the measured interval (ms).</summary>
        public static double ExtrapolationCapMs(double measuredIntervalMs)
        {
            if (!(measuredIntervalMs > 0.0)) return 0.0;
            return Math.Min(MaxExtrapolationMs, ExtrapolationIntervals * measuredIntervalMs);
        }

        /// <summary>
        /// Whether the last segment is regular enough to extrapolate: a real gap (5-250 ms) that is not more than twice
        /// the measured interval (an irregular stream is held, not guessed).
        /// </summary>
        public static bool CanExtrapolate(double lastGapMs, double measuredIntervalMs)
        {
            if (!(lastGapMs > 5.0) || lastGapMs > 250.0) return false;
            return !(measuredIntervalMs > 0.0) || lastGapMs <= 2.0 * measuredIntervalMs;
        }

        /// <summary>
        /// Distance travelled past the newest sample, in ms of its velocity, when the velocity decays linearly to zero
        /// over <paramref name="capMs"/>: grows like the time at first, flattens, and stops at capMs / 2.
        /// </summary>
        public static double ExtrapolationTravelMs(double extraMs, double capMs)
        {
            if (!(extraMs > 0.0) || !(capMs > 0.0)) return 0.0;
            double e = Math.Min(extraMs, capMs);
            return e - e * e / (2.0 * capMs);
        }

        /// <summary>Factor that scales a discontinuity error over one frame of <paramref name="dtSeconds"/>.</summary>
        public static double ErrorDecay(double dtSeconds, double tauSeconds = ErrorDecaySeconds)
        {
            if (!(dtSeconds > 0.0)) return 1.0;
            if (!(tauSeconds > 0.0)) return 0.0;
            return Math.Exp(-dtSeconds / tauSeconds);
        }

        /// <summary>Moves the playback delay toward its target by at most DelaySlewRate * frame time.</summary>
        public static double SlewDelay(double currentMs, double targetMs, double frameMs, double rate = DelaySlewRate)
        {
            if (double.IsNaN(currentMs) || currentMs < 0.0) return targetMs;
            double step = Math.Max(0.0, Math.Min(frameMs, LongFrameMs)) * rate;
            double diff = targetMs - currentMs;
            if (Math.Abs(diff) <= step) return targetMs;
            return currentMs + (diff > 0.0 ? step : -step);
        }

        /// <summary>Exponential average of the host-time gap between moving samples (ms); 0 = none yet.</summary>
        public static double UpdateIntervalEma(double emaMs, double gapMs)
        {
            if (!(gapMs > 0.0) || gapMs > 1000.0) return emaMs;
            if (!(emaMs > 0.0)) return gapMs;
            return emaMs + (gapMs - emaMs) * IntervalEmaWeight;
        }
    }

    /// <summary>
    /// Client (A-F4): the arrival jitter of one entity's samples as the 90th percentile of their lateness (ms past the
    /// fastest arrival) over the last <see cref="WindowMs"/>, instead of an EMA that a single burst after a local hitch
    /// blew up. Fixed ring, recomputed every <see cref="RecomputeEvery"/> samples into a shared scratch array.
    /// </summary>
    public sealed class JitterWindow
    {
        public const int Capacity = 64;
        public const long WindowMs = 2000;
        public const int RecomputeEvery = 8;

        private readonly float[] _values = new float[Capacity];
        private readonly long[] _times = new long[Capacity];
        private int _head, _count, _sinceRecompute;
        private static readonly float[] Scratch = new float[Capacity]; // main thread only

        public double P90 { get; private set; }

        public void Clear()
        {
            _head = _count = _sinceRecompute = 0;
            P90 = 0.0;
        }

        public void Add(double latenessMs, long nowMs)
        {
            if (double.IsNaN(latenessMs)) return;
            _values[_head] = (float)Math.Max(0.0, Math.Min(latenessMs, 10000.0));
            _times[_head] = nowMs;
            _head = (_head + 1) % Capacity;
            if (_count < Capacity) _count++;
            if (++_sinceRecompute >= RecomputeEvery || _count <= RecomputeEvery)
            {
                _sinceRecompute = 0;
                P90 = Percentile(nowMs, 0.9);
            }
        }

        /// <summary>The percentile (0..1) of the samples younger than WindowMs at <paramref name="nowMs"/>.</summary>
        public double Percentile(long nowMs, double percentile)
        {
            var scratch = Scratch;
            int n = 0;
            for (int i = 0; i < _count; i++)
            {
                if (nowMs - _times[i] <= WindowMs)
                    scratch[n++] = _values[i];
            }
            if (n == 0) return 0.0;
            for (int i = 1; i < n; i++)
            {
                float v = scratch[i];
                int j = i - 1;
                while (j >= 0 && scratch[j] > v)
                {
                    scratch[j + 1] = scratch[j];
                    j--;
                }
                scratch[j + 1] = v;
            }
            int rank = (int)Math.Ceiling(n * percentile) - 1;
            if (rank < 0) rank = 0;
            if (rank >= n) rank = n - 1;
            return scratch[rank];
        }
    }

    /// <summary>
    /// Host (A-F2): a moving entity that stopped gets one more position sample, so clients see the stream end at its
    /// resting place instead of taking the silence for a late packet and running past it. Still for
    /// <see cref="StillFramesRequired"/> frames in a row counts as a stop (a single frame without a sim sub-tick does not).
    /// </summary>
    public struct StopSampleDetector
    {
        public const int StillFramesRequired = 2;
        private int _still;
        private bool _movedSinceStop;

        /// <summary>Per sampled frame; true once per stop (the frame the stop sample is due).</summary>
        public bool Update(bool movedThisFrame)
        {
            if (movedThisFrame)
            {
                _still = 0;
                _movedSinceStop = true;
                return false;
            }
            if (_still < int.MaxValue) _still++;
            if (_movedSinceStop && _still >= StillFramesRequired)
            {
                _movedSinceStop = false;
                return true;
            }
            return false;
        }
    }
}

namespace Shared.Sync
{
    /// <summary>
    /// Host (A-F11): how far around a client's reported camera rect an entity still counts as "in view" for the full
    /// position rate. Two cells left the edge of the screen at 10 Hz / 3 Hz while panning or zooming (the rect is
    /// reported at 30 Hz and a frame late); now max(6 cells, 20 % of the rect) per axis.
    /// </summary>
    public static class ViewportRules
    {
        public const int MinMarginCells = 6;
        /// <summary>The margin is this fraction of the rect (computed as ceil(extent / 5)).</summary>
        public const double MarginFraction = 0.2;

        public static int MarginCells(int extentCells) =>
            Math.Max(MinMarginCells, (Math.Max(0, extentCells) + 4) / 5); // ceil(20 %), in integers

        /// <summary>Cell (x, y) inside [xMin, xMax) x [yMin, yMax) widened by the margin of each axis.</summary>
        public static bool Contains(int x, int y, int xMin, int yMin, int xMax, int yMax)
        {
            int mx = MarginCells(xMax - xMin);
            int my = MarginCells(yMax - yMin);
            return x >= xMin - mx && x < xMax + mx && y >= yMin - my && y < yMax + my;
        }
    }
}
