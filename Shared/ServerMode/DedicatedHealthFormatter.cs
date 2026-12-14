#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.ServerMode
{
    public readonly struct DedicatedHealthPlayerSample
    {
        public readonly ulong PeerId;
        public readonly string Name;
        public readonly int RttMs;
        public readonly int ViewedWorldId;

        public DedicatedHealthPlayerSample(ulong peerId, string? name, int rttMs, int viewedWorldId)
        {
            PeerId = peerId;
            Name = name ?? string.Empty;
            RttMs = rttMs;
            ViewedWorldId = viewedWorldId;
        }
    }

    public sealed class DedicatedHealthSnapshot
    {
        public string State = "running";
        public int Cycle;
        public double Fps;
        public int TargetFps;
        public double FrameAvgMs;
        public double FrameP95Ms;
        public double FrameMaxMs;
        public double Sim200msMs;
        public long MemMB;
        public long GcHeapMB;
        public List<DedicatedHealthPlayerSample> Players = new List<DedicatedHealthPlayerSample>();
        public int ActiveWorlds;
        public int PausedWorlds;
        public double NetTxKBps;
        public double NetRxKBps;
        public int StorageBackoffs;
        public int StorageMismatches;
        public int EntityDiffs;
        public int OxyDirty;
        public int WiltingPlants;
    }

    /// <summary>
    /// Thread-safe, zero-per-frame-allocation window accumulator for 60-second <c>[DedicatedHealth]</c>
    /// frame time reporting (<c>avg / p95 / max</c>). Unlike WebBridge's short 120-frame 1 Hz ring,
    /// this retains exact <c>avg</c> and <c>max</c> across ALL frames in the window (including 2-60s stalls)
    /// and computes <c>p95</c> over up to <see cref="DefaultCapacity"/> recent frames (64s at 64 FPS).
    /// </summary>
    public sealed class HealthWindowFrameTracker
    {
        public const int DefaultCapacity = 4096;

        private readonly object _gate = new object();
        private readonly double[] _samples;
        private readonly double[] _scratch;
        private int _ringWriteIndex;
        private int _ringCount;
        private long _totalCount;
        private double _totalSumMs;
        private double _maxMs;

        public int Capacity => _samples.Length;

        public HealthWindowFrameTracker(int capacity = DefaultCapacity)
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
                _samples[_ringWriteIndex] = ms;
                _ringWriteIndex = (_ringWriteIndex + 1) % _samples.Length;
                if (_ringCount < _samples.Length)
                    _ringCount++;

                _totalCount++;
                _totalSumMs += ms;
                if (ms > _maxMs)
                    _maxMs = ms;
            }
        }

        public FrameTimeSnapshot ConsumeSnapshot()
        {
            lock (_gate)
            {
                if (_totalCount == 0 || _ringCount == 0)
                    return new FrameTimeSnapshot(0.0, 0.0, 0.0, 0);

                Array.Copy(_samples, 0, _scratch, 0, _ringCount);
                Array.Sort(_scratch, 0, _ringCount);

                int p95Idx = (int)Math.Ceiling(0.95 * _ringCount) - 1;
                if (p95Idx < 0) p95Idx = 0;
                if (p95Idx >= _ringCount) p95Idx = _ringCount - 1;

                double avg = _totalSumMs / _totalCount;
                double p95 = _scratch[p95Idx];
                double max = _maxMs;
                int reportedCount = _totalCount > int.MaxValue ? int.MaxValue : (int)_totalCount;

                _ringWriteIndex = 0;
                _ringCount = 0;
                _totalCount = 0;
                _totalSumMs = 0.0;
                _maxMs = 0.0;

                return new FrameTimeSnapshot(avg, p95, max, reportedCount);
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _ringWriteIndex = 0;
                _ringCount = 0;
                _totalCount = 0;
                _totalSumMs = 0.0;
                _maxMs = 0.0;
            }
        }
    }

    /// <summary>
    /// Stateful delta-to-KB/s tracker for periodic health logging (independent of WebBridge's 1 Hz tracker).
    /// Handles initialization, counter resets, clock rollbacks, and short-interval fallbacks safely.
    /// </summary>
    public sealed class NetRateDeltaTracker
    {
        private bool _initialized;
        private double _prevTimeSec;
        private long _prevTxBytes;
        private long _prevRxBytes;

        public void Reset()
        {
            _initialized = false;
            _prevTimeSec = 0.0;
            _prevTxBytes = 0L;
            _prevRxBytes = 0L;
        }

        public void Prime(double nowSec, long totalTxBytes, long totalRxBytes)
        {
            _initialized = true;
            _prevTimeSec = SanitizeTime(nowSec);
            _prevTxBytes = Math.Max(0L, totalTxBytes);
            _prevRxBytes = Math.Max(0L, totalRxBytes);
        }

        public void Sample(
            double nowSec,
            long totalTxBytes,
            long totalRxBytes,
            double fallbackTxBytesPerSec,
            double fallbackRxBytesPerSec,
            out double txKBps,
            out double rxKBps)
        {
            if (double.IsNaN(nowSec) || double.IsInfinity(nowSec))
            {
                txKBps = DedicatedHealthFormatter.ComputeKBps(SafeBytesPerSec(fallbackTxBytesPerSec), 1.0);
                rxKBps = DedicatedHealthFormatter.ComputeKBps(SafeBytesPerSec(fallbackRxBytesPerSec), 1.0);
                return;
            }

            long curTx = Math.Max(0L, totalTxBytes);
            long curRx = Math.Max(0L, totalRxBytes);

            if (!_initialized)
            {
                Prime(nowSec, curTx, curRx);
                txKBps = DedicatedHealthFormatter.ComputeKBps(SafeBytesPerSec(fallbackTxBytesPerSec), 1.0);
                rxKBps = DedicatedHealthFormatter.ComputeKBps(SafeBytesPerSec(fallbackRxBytesPerSec), 1.0);
                return;
            }

            double dt = nowSec - _prevTimeSec;
            if (dt < 0.5 || curTx < _prevTxBytes || curRx < _prevRxBytes)
            {
                // Counter reset (e.g. NetStats.Reset), clock rollback, or sub-0.5s sample: re-prime and use transport estimate.
                Prime(nowSec, curTx, curRx);
                txKBps = DedicatedHealthFormatter.ComputeKBps(SafeBytesPerSec(fallbackTxBytesPerSec), 1.0);
                rxKBps = DedicatedHealthFormatter.ComputeKBps(SafeBytesPerSec(fallbackRxBytesPerSec), 1.0);
                return;
            }

            long dTx = curTx - _prevTxBytes;
            long dRx = curRx - _prevRxBytes;
            Prime(nowSec, curTx, curRx);

            txKBps = DedicatedHealthFormatter.ComputeKBps(dTx, dt);
            rxKBps = DedicatedHealthFormatter.ComputeKBps(dRx, dt);
        }

        private static double SanitizeTime(double t)
        {
            return double.IsNaN(t) || double.IsInfinity(t) ? 0.0 : t;
        }

        private static double SafeBytesPerSec(double bps)
        {
            return double.IsNaN(bps) || double.IsInfinity(bps) || bps <= 0.0 ? 0.0 : bps;
        }
    }

    /// <summary>
    /// Pure, locale-invariant single-line formatter for the periodic 60-second <c>[DedicatedHealth]</c>
    /// diagnostic summary and inline troubleshooting tokens.
    /// </summary>
    public static class DedicatedHealthFormatter
    {
        public const int MaxPlayersListed = 32;
        private static readonly char[] PlayerTokenDisallowedChars = { '[', ']', '(', ')', ',' };

        public static string Format(DedicatedHealthSnapshot? snapshot)
        {
            var s = snapshot ?? new DedicatedHealthSnapshot();
            var sb = new StringBuilder(320);

            sb.Append("[DedicatedHealth]");
            string state = SanitizeInline(s.State, maxLength: 24, fallback: "unknown");
            sb.Append(" state=").Append(state);
            sb.Append(" cycle=").Append(Math.Max(0, s.Cycle).ToString(CultureInfo.InvariantCulture));

            sb.Append(" fps=")
              .Append(SafeNonNegative(s.Fps).ToString("F1", CultureInfo.InvariantCulture))
              .Append('/')
              .Append(Math.Max(0, s.TargetFps).ToString(CultureInfo.InvariantCulture));

            sb.Append(" frameMs=")
              .Append(SafeNonNegative(s.FrameAvgMs).ToString("F1", CultureInfo.InvariantCulture))
              .Append('/')
              .Append(SafeNonNegative(s.FrameP95Ms).ToString("F1", CultureInfo.InvariantCulture))
              .Append('/')
              .Append(SafeNonNegative(s.FrameMaxMs).ToString("F1", CultureInfo.InvariantCulture));

            sb.Append(" sim200msMs=")
              .Append(SafeNonNegative(s.Sim200msMs).ToString("F1", CultureInfo.InvariantCulture));

            sb.Append(" memMB=")
              .Append(Math.Max(0L, s.MemMB).ToString(CultureInfo.InvariantCulture))
              .Append(" gcHeapMB=")
              .Append(Math.Max(0L, s.GcHeapMB).ToString(CultureInfo.InvariantCulture));

            var players = s.Players;
            int playerCount = players != null ? players.Count : 0;
            sb.Append(" players=").Append(playerCount.ToString(CultureInfo.InvariantCulture)).Append('[');
            if (players != null && playerCount > 0)
            {
                int shown = Math.Min(playerCount, MaxPlayersListed);
                for (int i = 0; i < shown; i++)
                {
                    if (i > 0)
                        sb.Append(',');
                    var p = players[i];
                    string fallbackName = "p" + p.PeerId.ToString(CultureInfo.InvariantCulture);
                    string safeName = SanitizePlayerToken(p.Name, 32, fallbackName);
                    sb.Append(safeName).Append('(');
                    if (p.RttMs >= 0)
                        sb.Append(p.RttMs.ToString(CultureInfo.InvariantCulture)).Append("ms");
                    else
                        sb.Append("?ms");
                    sb.Append(',');
                    if (p.ViewedWorldId >= 0)
                        sb.Append('w').Append(p.ViewedWorldId.ToString(CultureInfo.InvariantCulture));
                    else
                        sb.Append("w?");
                    sb.Append(')');
                }
                if (playerCount > shown)
                    sb.Append(",+").Append((playerCount - shown).ToString(CultureInfo.InvariantCulture)).Append("more");
            }
            sb.Append(']');

            sb.Append(" worlds=active:")
              .Append(Math.Max(0, s.ActiveWorlds).ToString(CultureInfo.InvariantCulture))
              .Append("/paused:")
              .Append(Math.Max(0, s.PausedWorlds).ToString(CultureInfo.InvariantCulture));

            sb.Append(" net(tx/rx)=")
              .Append(SafeNonNegative(s.NetTxKBps).ToString("F1", CultureInfo.InvariantCulture))
              .Append('/')
              .Append(SafeNonNegative(s.NetRxKBps).ToString("F1", CultureInfo.InvariantCulture))
              .Append("KB/s");

            sb.Append(" sync(storageBackoffs=")
              .Append(Math.Max(0, s.StorageBackoffs).ToString(CultureInfo.InvariantCulture))
              .Append("/mismatches=")
              .Append(Math.Max(0, s.StorageMismatches).ToString(CultureInfo.InvariantCulture))
              .Append(",entityDiffs=")
              .Append(Math.Max(0, s.EntityDiffs).ToString(CultureInfo.InvariantCulture))
              .Append(",oxyDirty=")
              .Append(Math.Max(0, s.OxyDirty).ToString(CultureInfo.InvariantCulture))
              .Append(",wiltingPlants=")
              .Append(Math.Max(0, s.WiltingPlants).ToString(CultureInfo.InvariantCulture))
              .Append(')');

            return sb.ToString();
        }

        public static double ComputeKBps(double deltaBytes, double elapsedSeconds)
        {
            if (double.IsNaN(deltaBytes) || double.IsInfinity(deltaBytes) || deltaBytes <= 0.0)
                return 0.0;
            if (double.IsNaN(elapsedSeconds) || double.IsInfinity(elapsedSeconds) || elapsedSeconds <= 0.0)
                return 0.0;
            return (deltaBytes / 1024.0) / elapsedSeconds;
        }

        public static double ComputeMbps(double deltaBytes, double elapsedSeconds)
        {
            if (double.IsNaN(deltaBytes) || double.IsInfinity(deltaBytes) || deltaBytes <= 0.0)
                return 0.0;
            if (double.IsNaN(elapsedSeconds) || double.IsInfinity(elapsedSeconds) || elapsedSeconds <= 0.0)
                return 0.0;
            return (deltaBytes * 8.0 / 1_000_000.0) / elapsedSeconds;
        }

        /// <summary>
        /// Cleans arbitrary text for single-line structured logs: replaces control characters (including CR/LF/TAB)
        /// with spaces, collapses outer whitespace, and clips cleanly to <paramref name="maxLength"/>.
        /// </summary>
        public static string SanitizeInline(string? value, int maxLength = 80, string fallback = "")
        {
            if (string.IsNullOrWhiteSpace(value))
                return fallback;

            int cap = Math.Max(4, maxLength);
            var sb = new StringBuilder(Math.Min(value!.Length, cap));
            bool pendingSpace = false;
            bool truncated = false;

            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsControl(c) || char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0)
                        pendingSpace = true;
                    continue;
                }

                if (pendingSpace)
                {
                    if (sb.Length + 2 > cap)
                    {
                        truncated = true;
                        break;
                    }
                    sb.Append(' ');
                    pendingSpace = false;
                }

                if (sb.Length >= cap)
                {
                    truncated = true;
                    break;
                }
                sb.Append(c);
            }

            while (sb.Length > 0 && sb[sb.Length - 1] == ' ')
                sb.Length--;

            if (sb.Length == 0)
                return fallback;

            if (truncated)
            {
                int keep = Math.Max(1, cap - 3);
                if (sb.Length > keep)
                    sb.Length = keep;
                while (sb.Length > 0 && (sb[sb.Length - 1] == ' ' || char.IsHighSurrogate(sb[sb.Length - 1])))
                    sb.Length--;
                sb.Append("...");
            }

            return sb.ToString();
        }

        private static string SanitizePlayerToken(string? value, int maxLength, string fallback)
        {
            string cleaned = SanitizeInline(value, maxLength, fallback);
            if (cleaned.IndexOfAny(PlayerTokenDisallowedChars) < 0)
                return cleaned;

            var sb = new StringBuilder(cleaned.Length);
            for (int i = 0; i < cleaned.Length; i++)
            {
                char c = cleaned[i];
                if (c == '[' || c == ']' || c == '(' || c == ')' || c == ',')
                    sb.Append('_');
                else
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private static double SafeNonNegative(double value)
        {
            return double.IsNaN(value) || double.IsInfinity(value) || value < 0.0 ? 0.0 : value;
        }
    }
}
