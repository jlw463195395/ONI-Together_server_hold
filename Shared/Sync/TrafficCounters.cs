using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    public enum TrafficDirection : byte { Sent = 0, Received = 1 }

    /// <summary>Delivery class of a message; Unknown when the transport does not say (external transports).</summary>
    public enum TrafficChannel : byte { Unreliable = 0, Reliable = 1, Unknown = 2 }

    public sealed class TrafficTotals
    {
        public long Messages;
        public long Bytes;

        public void Add(int bytes)
        {
            Messages++;
            Bytes += bytes;
        }
    }

    /// <summary>
    /// Message and byte totals since the last reset, per packet type, direction and channel, and per peer.
    /// Pure (no Unity): the mod's NetStats feeds it from the transports and the harness turns totals into rates.
    /// Types are the packet registry ids; a bulk packet also carries the id of the packets it batches
    /// (<paramref name="innerId"/>, 0 otherwise) so batched traffic stays attributed. Chunk fragments are
    /// counted apart (<see cref="Fragments"/>): the per-type rows hold whole packets on both sides, the
    /// reassembled ones on the receiver, so sender and receiver rows line up.
    /// </summary>
    public sealed class TrafficCounters
    {
        private readonly Dictionary<(int Id, int Inner, TrafficDirection Dir, TrafficChannel Channel), TrafficTotals> _types =
            new Dictionary<(int, int, TrafficDirection, TrafficChannel), TrafficTotals>();
        private readonly Dictionary<(ulong Peer, TrafficDirection Dir, TrafficChannel Channel), TrafficTotals> _peers =
            new Dictionary<(ulong, TrafficDirection, TrafficChannel), TrafficTotals>();
        private readonly TrafficTotals[] _totals = { new TrafficTotals(), new TrafficTotals() };
        private readonly TrafficTotals[] _fragments = { new TrafficTotals(), new TrafficTotals() };

        public double StartedAt { get; private set; }

        public TrafficCounters(double now = 0) => StartedAt = now;

        public IEnumerable<KeyValuePair<(int Id, int Inner, TrafficDirection Dir, TrafficChannel Channel), TrafficTotals>> Types => _types;

        public IEnumerable<KeyValuePair<(ulong Peer, TrafficDirection Dir, TrafficChannel Channel), TrafficTotals>> Peers => _peers;

        public TrafficTotals Total(TrafficDirection dir) => _totals[(int)dir];

        public TrafficTotals Fragments(TrafficDirection dir) => _fragments[(int)dir];

        public int TypeRows => _types.Count;

        public void Record(int packetId, int innerId, TrafficDirection dir, TrafficChannel channel, ulong peer, int bytes)
        {
            if (bytes < 0) bytes = 0;
            var key = (packetId, innerId, dir, channel);
            if (!_types.TryGetValue(key, out var row))
                _types[key] = row = new TrafficTotals();
            row.Add(bytes);

            var peerKey = (peer, dir, channel);
            if (!_peers.TryGetValue(peerKey, out var peerRow))
                _peers[peerKey] = peerRow = new TrafficTotals();
            peerRow.Add(bytes);

            _totals[(int)dir].Add(bytes);
        }

        /// <summary>One wire fragment of a split packet (not in the per-type rows).</summary>
        public void RecordFragment(TrafficDirection dir, int bytes) => _fragments[(int)dir].Add(Math.Max(0, bytes));

        public void Reset(double now)
        {
            _types.Clear();
            _peers.Clear();
            foreach (var t in _totals) { t.Messages = 0; t.Bytes = 0; }
            foreach (var t in _fragments) { t.Messages = 0; t.Bytes = 0; }
            StartedAt = now;
        }

        public double Elapsed(double now) => Math.Max(0.0, now - StartedAt);

        /// <summary>Amount per second over <paramref name="seconds"/>; 0 for an empty window.</summary>
        public static double Rate(long amount, double seconds) => seconds > 1e-6 ? amount / seconds : 0.0;
    }

    /// <summary>
    /// Fixed-width latency histogram in milliseconds: count, mean, max and percentiles without keeping samples.
    /// Values past the last bucket land in it (the max is still exact); negative values (clock skew between
    /// two machines) count as 0.
    /// </summary>
    public sealed class LatencyHistogram
    {
        private readonly double _bucketMs;
        private readonly long[] _buckets;

        public long Count { get; private set; }
        public double Sum { get; private set; }
        public double Max { get; private set; }
        public long Negative { get; private set; }

        public LatencyHistogram(double bucketMs = 2.0, int buckets = 1000)
        {
            if (bucketMs <= 0 || double.IsNaN(bucketMs)) throw new ArgumentOutOfRangeException(nameof(bucketMs));
            if (buckets <= 0) throw new ArgumentOutOfRangeException(nameof(buckets));
            _bucketMs = bucketMs;
            _buckets = new long[buckets];
        }

        public double Mean => Count > 0 ? Sum / Count : 0.0;

        public void Record(double ms)
        {
            if (double.IsNaN(ms) || double.IsInfinity(ms)) return;
            if (ms < 0) { Negative++; ms = 0; }
            int index = (int)Math.Min(_buckets.Length - 1, Math.Floor(ms / _bucketMs));
            _buckets[index]++;
            Count++;
            Sum += ms;
            if (ms > Max) Max = ms;
        }

        /// <summary>Upper edge of the bucket that holds the p-quantile (0..1), capped at the exact maximum.</summary>
        public double Percentile(double p)
        {
            if (Count == 0) return 0.0;
            p = Math.Max(0.0, Math.Min(1.0, p));
            long rank = Math.Max(1, (long)Math.Ceiling(p * Count));
            long seen = 0;
            for (int i = 0; i < _buckets.Length; i++)
            {
                seen += _buckets[i];
                if (seen >= rank) return i == _buckets.Length - 1 ? Max : Math.Min(Max, (i + 1) * _bucketMs);
            }
            return Max;
        }

        public void Reset()
        {
            Array.Clear(_buckets, 0, _buckets.Length);
            Count = 0;
            Sum = 0;
            Max = 0;
            Negative = 0;
        }
    }

    /// <summary>Process-wide latency samples recorded by shared code (NetworkTransform) and read by the harness.</summary>
    public static class SyncLatency
    {
        /// <summary>Client: age of a duplicant/critter position update when it is applied (host send time to apply).</summary>
        public static readonly LatencyHistogram Positions = new LatencyHistogram(2.0, 1000);

        /// <summary>Test harness: frame time (unscaled delta) of this instance, 1 ms buckets.</summary>
        public static readonly LatencyHistogram Frames = new LatencyHistogram(1.0, 1000);
    }
}
