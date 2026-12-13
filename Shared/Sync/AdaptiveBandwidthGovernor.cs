using System;

namespace Shared.Sync
{
    /// <summary>
    /// Pure per-peer AIMD bandwidth governor for cell-delta / world streaming.
    /// Enforces a total server upload cap (default 500 KiB/s ~ 4 Mbps, safely inside a 5 Mbps uplink)
    /// across active remote players and smoothly backs off / recovers on peer RTT or reliable-queue congestion.
    /// </summary>
    public sealed class AdaptiveBandwidthGovernor
    {
        public const int MinPerPeerBytesPerSecond = 24 * 1024;
        public const int DefaultBaseBudgetBytesPerSecond = 192 * 1024;
        public const int DefaultServerUploadCapBytesPerSecond = 500 * 1024;

        private const int ModerateQueueThreshold = 16;
        private const int SevereQueueThreshold = 32;
        private const int ModerateRttMs = 150;
        private const int SevereRttMs = 250;
        private const double RttBloatThresholdMs = 80.0;
        private const double MinStepSeconds = 0.25;
        private const double RecoveryScalePerSecond = 0.08;
        private const double ModerateBackoffFactor = 0.85;
        private const double SevereBackoffFactor = 0.65;

        private double _scale = 1.0;
        private double _lastStepTime = double.NegativeInfinity;
        private double _baselineRttMs;
        private bool _hasBaselineRtt;

        public double CurrentScale => _scale;
        public int LastComputedBudget { get; private set; }

        public void Reset()
        {
            _scale = 1.0;
            _lastStepTime = double.NegativeInfinity;
            _baselineRttMs = 0.0;
            _hasBaselineRtt = false;
            LastComputedBudget = 0;
        }

        /// <summary>
        /// Computes the steady-state per-peer ceiling before congestion backoff, ensuring
        /// <c>activeRemotePlayers * fairShare &lt;= totalServerUploadCapBytesPerSec</c> (subject to the floor).
        /// </summary>
        public static int ComputeFairShareCap(int baseBudgetBytesPerSec, int activeRemotePlayers, int totalServerUploadCapBytesPerSec)
        {
            int safeBase = Math.Max(1024, baseBudgetBytesPerSec);
            int players = Math.Max(1, activeRemotePlayers);
            int capPerPlayer = totalServerUploadCapBytesPerSec > 0
                ? totalServerUploadCapBytesPerSec / players
                : safeBase;
            int ceiling = Math.Min(safeBase, capPerPlayer);
            int floor = Math.Min(MinPerPeerBytesPerSecond, safeBase);
            return Math.Max(floor, ceiling);
        }

        /// <summary>
        /// Updates AIMD congestion control for a peer and returns its dynamic byte budget in
        /// <c>[min(24 KiB/s, baseBudget), baseBudget]</c>.
        /// </summary>
        public int ComputeBudget(
            int baseBudgetBytesPerSec,
            int activeRemotePlayers,
            int totalServerUploadCapBytesPerSec,
            int peerRttMs,
            int reliableQueueDepth,
            double nowSeconds)
        {
            int safeBase = Math.Max(1024, baseBudgetBytesPerSec);
            int floor = Math.Min(MinPerPeerBytesPerSecond, safeBase);
            int fairShare = ComputeFairShareCap(safeBase, activeRemotePlayers, totalServerUploadCapBytesPerSec);
            double minScale = (double)floor / fairShare;

            int safeRtt = peerRttMs > 0 ? peerRttMs : 0;
            int safeQueue = reliableQueueDepth > 0 ? reliableQueueDepth : 0;

            // Track minimum-envelope RTT baseline so latency bloat (bufferbloat on uplink) is detected
            // even on links with low nominal ping.
            if (safeRtt > 0)
            {
                if (!_hasBaselineRtt)
                {
                    _baselineRttMs = safeRtt;
                    _hasBaselineRtt = true;
                }
                else if (safeRtt < _baselineRttMs)
                {
                    _baselineRttMs = _baselineRttMs * 0.7 + safeRtt * 0.3;
                }
                else
                {
                    _baselineRttMs = _baselineRttMs * 0.995 + safeRtt * 0.005;
                }
            }

            double rttBloat = _hasBaselineRtt && safeRtt > 0 ? safeRtt - _baselineRttMs : 0.0;
            bool severe = safeQueue >= SevereQueueThreshold
                || safeRtt >= SevereRttMs
                || rttBloat >= RttBloatThresholdMs * 1.5;
            bool moderate = !severe && (safeQueue >= ModerateQueueThreshold
                || safeRtt >= ModerateRttMs
                || rttBloat >= RttBloatThresholdMs);

            if (double.IsNaN(nowSeconds) || double.IsInfinity(nowSeconds))
                nowSeconds = double.IsNegativeInfinity(_lastStepTime) ? 0.0 : _lastStepTime;

            bool firstCall = double.IsNegativeInfinity(_lastStepTime);
            double dt = firstCall ? 1.0 : nowSeconds - _lastStepTime;
            if (dt < 0.0)
            {
                _lastStepTime = nowSeconds;
                dt = 0.0;
            }

            if (firstCall || dt >= MinStepSeconds)
            {
                _lastStepTime = nowSeconds;
                if (severe)
                {
                    _scale = Math.Max(minScale, _scale * SevereBackoffFactor);
                }
                else if (moderate)
                {
                    _scale = Math.Max(minScale, _scale * ModerateBackoffFactor);
                }
                else if (!firstCall && safeQueue < ModerateQueueThreshold / 2)
                {
                    double cappedDt = Math.Min(dt, 5.0);
                    _scale = Math.Min(1.0, _scale + RecoveryScalePerSecond * cappedDt);
                }
            }

            int dynamicBudget = (int)Math.Round(fairShare * _scale);
            if (dynamicBudget < floor) dynamicBudget = floor;
            if (dynamicBudget > fairShare) dynamicBudget = fairShare;
            if (dynamicBudget > safeBase) dynamicBudget = safeBase;

            LastComputedBudget = dynamicBudget;
            return dynamicBudget;
        }
    }
}
