using System;
using System.Text;

namespace Shared.Sync
{
    /// <summary>
    /// Motion and clock smoothness counters (perf audit 2026-12-14, A-F13 "motion" part): how often host-synced entities
    /// get position samples, run out of them, overshoot a stop, snap, are moved by local game code, and how far the client
    /// clock drifts. Counted per <see cref="EntitySyncCategory"/>, per event rather than per entity and frame (a normal stop
    /// is not an underrun). Main thread only, plain fields and fixed arrays: nothing allocates on the hot path. The mod writes
    /// one <c>[MotionStats]</c> line per window to Player.log (<see cref="Format"/>) and resets the window.
    /// </summary>
    public static class MotionStats
    {
        public const int Categories = 4;
        public const int GapBucketCount = 6;
        /// <summary>Upper edges (ms) of the arrival-gap histogram buckets; the last bucket is everything above.</summary>
        public static readonly int[] GapEdgesMs = { 20, 40, 80, 160, 320 };
        /// <summary>Upper edges (ms) of the visual-skew and frame-time histograms; the last bucket is everything above.</summary>
        public static readonly int[] SkewEdgesMs = { 5, 10, 25, 50, 100 };
        public static readonly int[] FrameEdgesMs = { 17, 33, 50, 100, 250 };

        // --- client, per category (index = (int)EntitySyncCategory) ---
        public static readonly int[] Entities = new int[Categories];
        public static readonly long[] Samples = new long[Categories];
        /// <summary>In-view samples whose position differs from the previous sample.</summary>
        public static readonly long[] RxMoving = new long[Categories];
        /// <summary>Entity-seconds an in-view entity's drawn position moved (rx = RxMoving / MovingSeconds).</summary>
        public static readonly double[] MovingSeconds = new double[Categories];
        /// <summary>Host-time gaps between consecutive moving samples, GapBucketCount buckets per category.</summary>
        public static readonly long[] Gaps = new long[Categories * GapBucketCount];
        public static readonly long[] GapsOver2x = new long[Categories];
        /// <summary>Playback ran past the newest sample of a moving entity and the stream then continued (a late sample).</summary>
        public static readonly long[] Underruns = new long[Categories];
        public static readonly double[] UnderrunWaitMs = new double[Categories];
        /// <summary>Underrun-or-stop events in which the position was extrapolated (once per event).</summary>
        public static readonly long[] Extrapolations = new long[Categories];
        /// <summary>Events in which playback waited longer than 100 ms for the next sample.</summary>
        public static readonly long[] HoldEvents = new long[Categories];
        /// <summary>A moving entity's stream ended at a resting position (stop sample, heartbeat or 1 s timeout).</summary>
        public static readonly long[] Stops = new long[Categories];
        /// <summary>Largest / summed distance (cells) the drawn body went past the resting position of a stop.</summary>
        public static readonly double[] OvershootMax = new double[Categories];
        public static readonly double[] OvershootSum = new double[Categories];
        public static readonly long[] Snaps = new long[Categories];
        public static readonly long[] Resyncs = new long[Categories];
        public static readonly long[] Teleports = new long[Categories];
        /// <summary>The transform was moved by something other than the sync between two of its frames (local game code).</summary>
        public static readonly long[] LocalWrites = new long[Categories];
        /// <summary>Client FallMonitor position writes that ran / that the client guard blocked.</summary>
        public static readonly long[] FallMonitorWrites = new long[Categories];
        public static readonly long[] FallMonitorBlocked = new long[Categories];

        // --- client, global ---
        /// <summary>Deferred visual events applied: lateness behind their due time plus the body's lag behind the samples.</summary>
        public static long SkewCount;
        public static double SkewSumMs, SkewMaxMs;
        public static readonly long[] SkewBuckets = new long[GapBucketCount];
        public static long BufferSumMs, BufferFrames, BufferMaxMs, BufferSteps;
        public static long Frames, LongFrames;
        public static double FrameMaxMs;
        public static readonly long[] FrameBuckets = new long[GapBucketCount];

        // --- client clock ---
        public static long ClockSamples, ClockRewinds, ClockSnaps, ClockHolds, ClockSlewFrames, ClockStallFrames;
        public static double ClockSlewSeconds, ClockLeadMax, ClockLeadMin, ClockLeadAbsSum;

        // --- loose items (no position component) moved by the reconciler ---
        public static long ScatterGlides, ScatterSnaps;

        // --- host ---
        public static long StopSamplesSent, HeartbeatsSent, ViewEnterSends, ThrottledSends;

        /// <summary>Session totals of the counters that must stay at zero after the fixes (for the snapshot header).</summary>
        public static long TotalLocalWrites, TotalFallMonitorWrites, TotalSnaps, TotalResyncs, TotalClockRewinds;

        public static string LastLine { get; private set; } = string.Empty;

        public static int Bucket(double value, int[] edges)
        {
            for (int i = 0; i < edges.Length; i++)
                if (value <= edges[i]) return i;
            return edges.Length;
        }

        public static void RecordGap(int category, double gapMs, double expectedIntervalMs)
        {
            if ((uint)category >= Categories) category = Categories - 1;
            Gaps[category * GapBucketCount + Bucket(gapMs, GapEdgesMs)]++;
            if (expectedIntervalMs > 0.0 && gapMs > 2.0 * expectedIntervalMs) GapsOver2x[category]++;
        }

        public static void RecordStop(int category, double overshootCells)
        {
            if ((uint)category >= Categories) category = Categories - 1;
            Stops[category]++;
            if (!(overshootCells > 0.0)) return;
            OvershootSum[category] += overshootCells;
            if (overshootCells > OvershootMax[category]) OvershootMax[category] = overshootCells;
        }

        public static void RecordSkew(double skewMs)
        {
            if (double.IsNaN(skewMs) || skewMs < 0.0) skewMs = 0.0;
            SkewCount++;
            SkewSumMs += skewMs;
            if (skewMs > SkewMaxMs) SkewMaxMs = skewMs;
            SkewBuckets[Bucket(skewMs, SkewEdgesMs)]++;
        }

        public static void RecordFrame(double frameMs)
        {
            if (double.IsNaN(frameMs) || frameMs < 0.0) return;
            Frames++;
            if (frameMs > 100.0) LongFrames++;
            if (frameMs > FrameMaxMs) FrameMaxMs = frameMs;
            FrameBuckets[Bucket(frameMs, FrameEdgesMs)]++;
        }

        public static void RecordBuffer(long bufferMs)
        {
            BufferSumMs += bufferMs;
            BufferFrames++;
            if (bufferMs > BufferMaxMs) BufferMaxMs = bufferMs;
        }

        public static void RecordClockLead(double leadSeconds)
        {
            if (double.IsNaN(leadSeconds)) return;
            if (ClockSamples == 0 || leadSeconds > ClockLeadMax) ClockLeadMax = leadSeconds;
            if (ClockSamples == 0 || leadSeconds < ClockLeadMin) ClockLeadMin = leadSeconds;
            ClockSamples++;
            ClockLeadAbsSum += Math.Abs(leadSeconds);
        }

        /// <summary>The upper edge of the bucket holding the given percentile (0..1), or the overflow marker -1.</summary>
        public static int PercentileEdge(long[] buckets, int offset, int count, int[] edges, double percentile)
        {
            long total = 0;
            for (int i = 0; i < count; i++) total += buckets[offset + i];
            if (total == 0) return 0;
            long rank = (long)Math.Ceiling(total * percentile);
            long seen = 0;
            for (int i = 0; i < count; i++)
            {
                seen += buckets[offset + i];
                if (seen >= rank) return i < edges.Length ? edges[i] : -1;
            }
            return -1;
        }

        public static void Reset()
        {
            Array.Clear(Samples, 0, Categories); Array.Clear(RxMoving, 0, Categories); Array.Clear(MovingSeconds, 0, Categories);
            Array.Clear(Gaps, 0, Gaps.Length); Array.Clear(GapsOver2x, 0, Categories);
            Array.Clear(Underruns, 0, Categories); Array.Clear(UnderrunWaitMs, 0, Categories);
            Array.Clear(Extrapolations, 0, Categories); Array.Clear(HoldEvents, 0, Categories); Array.Clear(Stops, 0, Categories);
            Array.Clear(OvershootMax, 0, Categories); Array.Clear(OvershootSum, 0, Categories);
            Array.Clear(Snaps, 0, Categories); Array.Clear(Resyncs, 0, Categories); Array.Clear(Teleports, 0, Categories);
            Array.Clear(LocalWrites, 0, Categories); Array.Clear(FallMonitorWrites, 0, Categories); Array.Clear(FallMonitorBlocked, 0, Categories);
            SkewCount = 0; SkewSumMs = SkewMaxMs = 0.0; Array.Clear(SkewBuckets, 0, SkewBuckets.Length);
            BufferSumMs = BufferFrames = BufferMaxMs = BufferSteps = 0;
            Frames = LongFrames = 0; FrameMaxMs = 0.0; Array.Clear(FrameBuckets, 0, FrameBuckets.Length);
            ClockSamples = ClockRewinds = ClockSnaps = ClockHolds = ClockSlewFrames = ClockStallFrames = 0;
            ClockSlewSeconds = ClockLeadMax = ClockLeadMin = ClockLeadAbsSum = 0.0;
            ScatterGlides = ScatterSnaps = 0;
            StopSamplesSent = HeartbeatsSent = ViewEnterSends = ThrottledSends = 0;
        }

        private static readonly string[] CategoryNames = { "dup", "crit", "pick", "oth" };

        /// <summary>
        /// Ends a window: folds the sentinel counters into the session totals, formats the window as one line
        /// (<see cref="LastLine"/>, without the <c>[MotionStats]</c> tag) and resets the window counters.
        /// </summary>
        public static string CloseWindow(StringBuilder sb, double windowSeconds, bool host)
        {
            for (int c = 0; c < Categories; c++)
            {
                TotalLocalWrites += LocalWrites[c];
                TotalFallMonitorWrites += FallMonitorWrites[c];
                TotalSnaps += Snaps[c];
                TotalResyncs += Resyncs[c];
            }
            TotalClockRewinds += ClockRewinds;
            sb.Length = 0;
            Format(sb, windowSeconds, host);
            LastLine = sb.ToString();
            Reset();
            return LastLine;
        }

        public static void Format(StringBuilder sb, double windowSeconds, bool host)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            sb.Append(Math.Round(windowSeconds)).Append("s ");
            if (host)
            {
                sb.Append("host stopSamples=").Append(StopSamplesSent).Append(" heartbeats=").Append(HeartbeatsSent)
                  .Append(" viewEnter=").Append(ViewEnterSends).Append(" throttled=").Append(ThrottledSends);
                return;
            }
            sb.Append("frame n=").Append(Frames).Append(" p95=").Append(PercentileEdge(FrameBuckets, 0, GapBucketCount, FrameEdgesMs, 0.95))
              .Append("ms long=").Append(LongFrames).Append(" max=").Append(Math.Round(FrameMaxMs)).Append("ms");
            for (int c = 0; c < Categories; c++)
            {
                if (Entities[c] == 0 && Samples[c] == 0) continue;
                double rx = MovingSeconds[c] > 0.0 ? RxMoving[c] / MovingSeconds[c] : 0.0;
                double gap2x = RxMoving[c] > 0 ? 100.0 * GapsOver2x[c] / RxMoving[c] : 0.0;
                double under = RxMoving[c] > 0 ? 100.0 * Underruns[c] / RxMoving[c] : 0.0;
                double overMean = Stops[c] > 0 ? OvershootSum[c] / Stops[c] : 0.0;
                sb.Append(" | ").Append(CategoryNames[c]).Append(" n=").Append(Entities[c])
                  .Append(" rx=").Append(rx.ToString("0.0", inv)).Append("Hz mov=").Append(MovingSeconds[c].ToString("0.0", inv))
                  .Append("s gap=");
                for (int b = 0; b < GapBucketCount; b++)
                {
                    if (b > 0) sb.Append('/');
                    sb.Append(Gaps[c * GapBucketCount + b]);
                }
                sb.Append(" gap>2x=").Append(gap2x.ToString("0.0", inv)).Append("% under=").Append(Underruns[c])
                  .Append(" (").Append(under.ToString("0.00", inv)).Append("%, ")
                  .Append(Underruns[c] > 0 ? Math.Round(UnderrunWaitMs[c] / Underruns[c]) : 0).Append("ms) ext=").Append(Extrapolations[c])
                  .Append(" hold=").Append(HoldEvents[c]).Append(" stop=").Append(Stops[c])
                  .Append(" over=").Append(overMean.ToString("0.000", inv)).Append('/').Append(OvershootMax[c].ToString("0.000", inv))
                  .Append("c snap=").Append(Snaps[c]).Append(" resync=").Append(Resyncs[c]).Append(" tele=").Append(Teleports[c])
                  .Append(" lw=").Append(LocalWrites[c]).Append(" fm=").Append(FallMonitorWrites[c]).Append(" fmBlk=").Append(FallMonitorBlocked[c]);
            }
            double skewMean = SkewCount > 0 ? SkewSumMs / SkewCount : 0.0;
            sb.Append(" | skew n=").Append(SkewCount).Append(" avg=").Append(skewMean.ToString("0.0", inv))
              .Append(" p95=").Append(PercentileEdge(SkewBuckets, 0, GapBucketCount, SkewEdgesMs, 0.95))
              .Append(" max=").Append(Math.Round(SkewMaxMs)).Append("ms")
              .Append(" | buf avg=").Append(BufferFrames > 0 ? BufferSumMs / BufferFrames : 0).Append(" max=").Append(BufferMaxMs)
              .Append(" step=").Append(BufferSteps)
              .Append(" | clock n=").Append(ClockSamples).Append(" rew=").Append(ClockRewinds).Append(" snap=").Append(ClockSnaps)
              .Append(" hold=").Append(ClockHolds).Append(" slew=").Append(ClockSlewSeconds.ToString("0.00", inv))
              .Append("s stall=").Append(ClockStallFrames)
              .Append(" lead=").Append(ClockLeadMin.ToString("+0.00;-0.00", inv)).Append("..").Append(ClockLeadMax.ToString("+0.00;-0.00", inv))
              .Append("s |lead|avg=").Append((ClockSamples > 0 ? ClockLeadAbsSum / ClockSamples : 0.0).ToString("0.000", inv))
              .Append(" | scatter glide=").Append(ScatterGlides).Append(" snap=").Append(ScatterSnaps)
              .Append(" | total lw=").Append(TotalLocalWrites).Append(" fm=").Append(TotalFallMonitorWrites)
              .Append(" snap=").Append(TotalSnaps).Append(" resync=").Append(TotalResyncs).Append(" rew=").Append(TotalClockRewinds);
        }

        /// <summary>Sync HUD (client): the open window so far, two short lines.</summary>
        public static void FormatHud(StringBuilder sb)
        {
            var inv = System.Globalization.CultureInfo.InvariantCulture;
            sb.Append("motion");
            for (int c = 0; c < Categories; c++)
            {
                if (Entities[c] == 0) continue;
                double rx = MovingSeconds[c] > 0.0 ? RxMoving[c] / MovingSeconds[c] : 0.0;
                sb.Append(c == 0 ? " " : " | ").Append(CategoryNames[c]).Append(' ').Append(rx.ToString("0", inv)).Append("Hz u")
                  .Append(Underruns[c]).Append(" s").Append(Stops[c]).Append(" o").Append(OvershootMax[c].ToString("0.00", inv))
                  .Append(" sn").Append(Snaps[c]).Append(" lw").Append(LocalWrites[c]).Append(" fm").Append(FallMonitorWrites[c]);
            }
            sb.Append('\n');
            double skewMean = SkewCount > 0 ? SkewSumMs / SkewCount : 0.0;
            sb.Append("skew ").Append(skewMean.ToString("0", inv)).Append("ms buf ").Append(BufferFrames > 0 ? BufferSumMs / BufferFrames : 0)
              .Append("ms step ").Append(BufferSteps).Append(" | clock rew ").Append(ClockRewinds + TotalClockRewinds)
              .Append(" lead ").Append(ClockLeadMin.ToString("+0.00;-0.00", inv)).Append("..").Append(ClockLeadMax.ToString("+0.00;-0.00", inv))
              .Append("s slew ").Append(ClockSlewSeconds.ToString("0.0", inv)).Append("s\n");
        }

        /// <summary>Session start: the window and the session totals.</summary>
        public static void ResetSession()
        {
            Reset();
            TotalLocalWrites = TotalFallMonitorWrites = TotalSnaps = TotalResyncs = TotalClockRewinds = 0;
            LastLine = string.Empty;
        }
    }
}
