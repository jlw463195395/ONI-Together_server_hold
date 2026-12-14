#nullable enable
using System;

namespace Shared.ServerMode
{
    public readonly struct FrameTimeSnapshot
    {
        public readonly double AvgMs;
        public readonly double P95Ms;
        public readonly double MaxMs;
        public readonly int SampleCount;

        public FrameTimeSnapshot(double avgMs, double p95Ms, double maxMs, int sampleCount)
        {
            AvgMs = avgMs;
            P95Ms = p95Ms;
            MaxMs = maxMs;
            SampleCount = sampleCount;
        }
    }

    /// <summary>
    /// Pure, thread-safe fixed-size ring buffer tracking recent frame times (avg / p95 / max in ms)
    /// and recent <c>Sim200ms</c> execution time (ms).
    /// </summary>
    public sealed class FrameTimeStats
    {
        public const int DefaultCapacity = 120;

        private readonly object _gate = new object();
        private readonly double[] _samples;
        private readonly double[] _scratch;
        private int _nextIndex;
        private int _count;
        private double _sim200msSmoothedMs;
        private double _sim200msLastMs;
        private bool _hasSim200ms;

        public int Capacity => _samples.Length;

        public FrameTimeStats(int capacity = DefaultCapacity)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "capacity must be positive");
            _samples = new double[capacity];
            _scratch = new double[capacity];
        }

        public void RecordFrameMs(double ms)
        {
            if (double.IsNaN(ms) || double.IsInfinity(ms) || ms <= 0.0 || ms > 60000.0)
                return;

            lock (_gate)
            {
                _samples[_nextIndex] = ms;
                _nextIndex = (_nextIndex + 1) % _samples.Length;
                if (_count < _samples.Length)
                    _count++;
            }
        }

        public void RecordSim200ms(double ms)
        {
            if (double.IsNaN(ms) || double.IsInfinity(ms) || ms < 0.0 || ms > 60000.0)
                return;

            lock (_gate)
            {
                _sim200msLastMs = ms;
                _sim200msSmoothedMs = _hasSim200ms ? (_sim200msSmoothedMs * 0.8 + ms * 0.2) : ms;
                _hasSim200ms = true;
            }
        }

        public double Sim200msMs
        {
            get { lock (_gate) return _hasSim200ms ? _sim200msSmoothedMs : 0.0; }
        }

        public double LastSim200msMs
        {
            get { lock (_gate) return _hasSim200ms ? _sim200msLastMs : 0.0; }
        }

        public FrameTimeSnapshot GetSnapshot()
        {
            lock (_gate)
            {
                if (_count == 0)
                    return new FrameTimeSnapshot(0.0, 0.0, 0.0, 0);

                double sum = 0.0;
                for (int i = 0; i < _count; i++)
                {
                    double v = _samples[i];
                    _scratch[i] = v;
                    sum += v;
                }

                Array.Sort(_scratch, 0, _count);
                double avg = sum / _count;
                int p95Idx = (int)Math.Ceiling(0.95 * _count) - 1;
                if (p95Idx < 0) p95Idx = 0;
                if (p95Idx >= _count) p95Idx = _count - 1;
                double p95 = _scratch[p95Idx];
                double max = _scratch[_count - 1];
                return new FrameTimeSnapshot(avg, p95, max, _count);
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                Array.Clear(_samples, 0, _samples.Length);
                _nextIndex = 0;
                _count = 0;
                _sim200msSmoothedMs = 0.0;
                _sim200msLastMs = 0.0;
                _hasSim200ms = false;
            }
        }
    }
}
