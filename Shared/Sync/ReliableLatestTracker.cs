#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>
    /// Slice 2 (protocol 39), host, one per client: "reliable latest" for the unreliable cell stream. Every cell packet
    /// gets a 16-bit sequence number; a tracked (unreliable) packet keeps its cell list in a 256-slot ring backed by a
    /// preallocated 64K-int cell pool, and each cell remembers the last packet that carried it. The client acknowledges
    /// with its newest sequence plus a 64-bit history (<see cref="CellAckState"/>, piggybacked on PlayerCursorPacket). A
    /// tracked packet not acknowledged within the RTO is lost: only its cells whose newest send was still that packet are
    /// reported, and the host sends their current value at once. A cell sent again in a later packet is not resent
    /// (the newer value supersedes the lost one), so a loss never costs more than the cells that are really missing.
    /// <para>
    /// The RTO is max(2 RTT, 100 ms, SRTT + 4 RTTVAR): the transport RTT does not see the acknowledgement's own delays
    /// (the client's next frame, the next 30 Hz cursor packet, the host's next frame), which are 80-150 ms at 60 fps
    /// (2026-12-18, owner's PC: with the 100 ms floor alone 88 % of the packets were declared lost and resent). SRTT and
    /// RTTVAR follow RFC 6298 over the measured send-to-acknowledgement times, late acknowledgements included.
    /// </para>
    /// </summary>
    public sealed class ReliableLatestTracker
    {
        public const int Slots = 256;
        public const int PoolSize = 65536;
        /// <summary>Cells one packet can record: with 256 slots the pool never overwrites a live slot's cells.</summary>
        public const int MaxCellsPerPacket = PoolSize / Slots;
        public const double MinRtoSeconds = 0.1;
        /// <summary>RTO before the first acknowledgement was measured.</summary>
        public const double InitialRtoSeconds = 0.3;
        public const double MaxRtoSeconds = 2.0;
        /// <summary>Latency samples kept for the recovery percentiles (loss detected -> resend acknowledged).</summary>
        public const int RecoverySamples = 256;

        private struct Slot
        {
            public ushort Seq;
            public bool InUse;
            public double SentAt;
            public int Start;
            public int Count;
            /// <summary>Loss detection time of the oldest resend this packet carries (NaN: no resend).</summary>
            public double RecoveryFrom;
            /// <summary>Declared lost; an acknowledgement still arriving measures the delay and counts as spurious.</summary>
            public bool Expired;
        }

        private readonly Slot[] _slots = new Slot[Slots];
        private readonly int[] _pool = new int[PoolSize];
        private int _poolHead;
        private ushort[] _lastSentSeq;
        private ushort _nextSeq;
        private readonly Dictionary<int, double> _awaitingResend = new Dictionary<int, double>();
        private readonly double[] _recovery = new double[RecoverySamples];
        private int _recoveryNext, _recoveryCount;
        private double _lossEwma;
        private double _srtt, _rttvar;
        private bool _hasRtt;

        public long Sent, TrackedSent, Acked, Lost, LostCells, ResentCells, SupersededCells, ReusedUnacked, StaleAcks, SpuriousLosses, AcksReceived;
        private double _latestAgeEwma = double.NaN;

        /// <summary>Smoothed age of the newest acknowledged packet when its acknowledgement arrived (seconds): the
        /// acknowledgement path itself (client frame, cursor interval, host frame), without waiting packets.</summary>
        public double AckLatestAgeSeconds => _latestAgeEwma;

        public ReliableLatestTracker(int cellCount, ushort initialSeq = 0)
        {
            _nextSeq = initialSeq;
            _lastSentSeq = new ushort[Math.Max(0, cellCount)];
            for (int i = 0; i < Slots; i++)
                _slots[i].RecoveryFrom = double.NaN;
        }

        public int CellCount => _lastSentSeq.Length;

        /// <summary>Zeroes the counters and the recovery samples (a netstats window); the stream state stays.</summary>
        public void ResetCounters()
        {
            Sent = TrackedSent = Acked = Lost = LostCells = ResentCells = SupersededCells = ReusedUnacked = StaleAcks = SpuriousLosses = AcksReceived = 0;
            _recoveryNext = _recoveryCount = 0;
        }

        /// <summary>The sequence number the next packet must carry (<see cref="OnSent"/> advances it).</summary>
        public ushort NextSeq => _nextSeq;

        /// <summary>Packets sent but neither acknowledged nor declared lost yet.</summary>
        public int InFlight
        {
            get
            {
                int n = 0;
                for (int i = 0; i < Slots; i++)
                    if (_slots[i].InUse) n++;
                return n;
            }
        }

        /// <summary>Lost / (lost + acknowledged) of tracked packets, smoothed (about the last 50 packets).</summary>
        public double LossRate => _lossEwma;

        /// <summary>The review's floor: max(2 RTT, 100 ms) of the transport RTT.</summary>
        public static double BaseRto(double rttSeconds) => Math.Max(2.0 * Math.Max(0.0, rttSeconds), MinRtoSeconds);

        /// <summary>Smoothed send-to-acknowledgement time (seconds; NaN before the first sample).</summary>
        public double AckRttSeconds => _hasRtt ? _srtt : double.NaN;

        /// <summary>RTO in effect: max(<see cref="BaseRto"/>, SRTT + 4 RTTVAR), at most <see cref="MaxRtoSeconds"/>.</summary>
        public double Rto(double transportRttSeconds)
        {
            double measured = _hasRtt ? _srtt + 4.0 * _rttvar : InitialRtoSeconds;
            return Math.Min(MaxRtoSeconds, Math.Max(BaseRto(transportRttSeconds), measured));
        }

        private void OnAckDelay(double sample)
        {
            if (sample < 0.0 || double.IsNaN(sample)) return;
            if (!_hasRtt)
            {
                _srtt = sample;
                _rttvar = sample / 2.0;
                _hasRtt = true;
                return;
            }
            _rttvar = 0.75 * _rttvar + 0.25 * Math.Abs(_srtt - sample);
            _srtt = 0.875 * _srtt + 0.125 * sample;
        }

        /// <summary>
        /// Records packet <paramref name="seq"/> (must be <see cref="NextSeq"/>) with the cells it carries. Untracked
        /// packets (sent on a reliable lane) only advance the sequence and each cell's newest send. A tracked packet
        /// keeps at most <see cref="MaxCellsPerPacket"/> cells; the caller splits larger ones.
        /// </summary>
        public void OnSent(ushort seq, int[] cells, int count, bool tracked, double now, List<int>? lostOnReuse = null)
        {
            if (seq != _nextSeq)
                throw new ArgumentException($"expected seq {_nextSeq}, got {seq}");
            if (count > MaxCellsPerPacket && tracked)
                throw new ArgumentOutOfRangeException(nameof(count), $"at most {MaxCellsPerPacket} cells per tracked packet");
            _nextSeq++;
            Sent++;
            double recoveryFrom = double.NaN;
            for (int i = 0; i < count; i++)
            {
                int cell = cells[i];
                if ((uint)cell >= (uint)_lastSentSeq.Length)
                    continue;
                _lastSentSeq[cell] = seq;
                if (_awaitingResend.Count > 0 && _awaitingResend.TryGetValue(cell, out double lostAt))
                {
                    _awaitingResend.Remove(cell);
                    ResentCells++;
                    if (double.IsNaN(recoveryFrom) || lostAt < recoveryFrom)
                        recoveryFrom = lostAt;
                }
            }
            ref var slot = ref _slots[seq & (Slots - 1)];
            slot.Expired = false;
            if (slot.InUse)
            {
                // 256 packets later and still unacknowledged: lost, whatever the RTO says.
                ReusedUnacked++;
                Expire(ref slot, now, lostOnReuse);
            }
            if (!tracked)
                return;
            TrackedSent++;
            slot.Seq = seq;
            slot.InUse = true;
            slot.SentAt = now;
            slot.Start = _poolHead;
            slot.Count = count;
            slot.RecoveryFrom = recoveryFrom;
            for (int i = 0; i < count; i++)
            {
                _pool[_poolHead] = cells[i];
                _poolHead = (_poolHead + 1) & (PoolSize - 1);
            }
        }

        /// <summary>
        /// The client's acknowledgement: <paramref name="latest"/> was received, and bit i of <paramref name="bits"/> set
        /// means latest - 1 - i was. Returns the packets newly acknowledged.
        /// </summary>
        public int OnAck(ushort latest, ulong bits, double now)
        {
            AcksReceived++;
            ref var newest = ref _slots[latest & (Slots - 1)];
            if (newest.Seq == latest && (newest.InUse || newest.Expired))
            {
                double age = now - newest.SentAt;
                _latestAgeEwma = double.IsNaN(_latestAgeEwma) ? age : _latestAgeEwma + (age - _latestAgeEwma) * 0.1;
            }
            int n = AckOne(latest, now);
            for (int i = 0; i < 64; i++)
                if (((bits >> i) & 1UL) != 0)
                    n += AckOne((ushort)(latest - 1 - i), now);
            return n;
        }

        private int AckOne(ushort seq, double now)
        {
            ref var slot = ref _slots[seq & (Slots - 1)];
            if (slot.Seq != seq || (!slot.InUse && !slot.Expired))
            {
                StaleAcks++;
                return 0;
            }
            if (!slot.InUse)
            {
                // Declared lost but it did arrive: the RTO was too short. Its delay still teaches the estimator.
                slot.Expired = false;
                SpuriousLosses++;
                OnAckDelay(now - slot.SentAt);
                return 0;
            }
            slot.InUse = false;
            Acked++;
            OnAckDelay(now - slot.SentAt);
            _lossEwma += (0.0 - _lossEwma) * 0.02;
            if (!double.IsNaN(slot.RecoveryFrom))
            {
                _recovery[_recoveryNext] = now - slot.RecoveryFrom;
                _recoveryNext = (_recoveryNext + 1) % RecoverySamples;
                if (_recoveryCount < RecoverySamples) _recoveryCount++;
                slot.RecoveryFrom = double.NaN;
            }
            return 1;
        }

        /// <summary>
        /// Declares every tracked packet older than <paramref name="rto"/> lost and appends the cells whose newest send
        /// was such a packet to <paramref name="lostCells"/> (the host resends their current value right away; the
        /// resend counts as recovered when its own packet is acknowledged). Returns the packets declared lost.
        /// </summary>
        public int CollectLost(double now, double rto, List<int> lostCells)
        {
            int lost = 0;
            for (int i = 0; i < Slots; i++)
            {
                ref var slot = ref _slots[i];
                if (!slot.InUse || now - slot.SentAt < rto)
                    continue;
                Expire(ref slot, now, lostCells);
                lost++;
            }
            return lost;
        }

        private void Expire(ref Slot slot, double now, List<int>? lostCells)
        {
            slot.InUse = false;
            slot.Expired = true;
            slot.RecoveryFrom = double.NaN;
            Lost++;
            _lossEwma += (1.0 - _lossEwma) * 0.02;
            int p = slot.Start;
            for (int k = 0; k < slot.Count; k++)
            {
                int cell = _pool[p];
                p = (p + 1) & (PoolSize - 1);
                LostCells++;
                if ((uint)cell >= (uint)_lastSentSeq.Length || _lastSentSeq[cell] != slot.Seq)
                {
                    SupersededCells++; // a later packet carries a newer value: nothing to resend
                    continue;
                }
                if (lostCells == null)
                    continue;
                lostCells.Add(cell);
                _awaitingResend[cell] = now;
            }
        }

        /// <summary>Loss detected -> resend acknowledged, in seconds, for the last <see cref="RecoverySamples"/> recoveries.</summary>
        public double RecoveryPercentile(double p)
        {
            if (_recoveryCount == 0) return double.NaN;
            var copy = new double[_recoveryCount];
            Array.Copy(_recovery, copy, _recoveryCount);
            Array.Sort(copy);
            int index = (int)Math.Ceiling(p * _recoveryCount) - 1;
            return copy[Math.Max(0, Math.Min(_recoveryCount - 1, index))];
        }

        public int RecoveryCount => _recoveryCount;

        /// <summary>Cells declared lost whose resend has not gone out yet.</summary>
        public int AwaitingResend => _awaitingResend.Count;
    }

    /// <summary>
    /// Slice 2 (protocol 39), client: which cell packets arrived, as the newest sequence number plus a 64-bit history
    /// (bit i = newest - 1 - i). Sent back with every PlayerCursorPacket (30 Hz), so a lost acknowledgement is repaired
    /// by the next one. A jump far behind the newest means a new host stream (the host recreated this client's state).
    /// </summary>
    public sealed class CellAckState
    {
        public const int NewStreamDistance = 1024;
        private ushort _latest;
        private ulong _bits;
        private bool _any;

        public long Received, Duplicates, NewStreams;

        public void Reset()
        {
            _any = false;
            _latest = 0;
            _bits = 0;
        }

        public void OnReceived(ushort seq)
        {
            Received++;
            if (!_any)
            {
                _any = true;
                _latest = seq;
                _bits = 0;
                return;
            }
            int d = (short)(ushort)(seq - _latest);
            if (d > 0)
            {
                _bits = d >= 64 ? 0UL : (_bits << d) | (1UL << (d - 1));
                _latest = seq;
            }
            else if (d < 0)
            {
                if (-d > NewStreamDistance)
                {
                    NewStreams++;
                    _latest = seq;
                    _bits = 0;
                    return;
                }
                int k = -d - 1;
                if (k < 64)
                {
                    ulong mask = 1UL << k;
                    if ((_bits & mask) != 0) Duplicates++;
                    _bits |= mask;
                }
            }
            else
            {
                Duplicates++;
            }
        }

        public bool TryGet(out ushort latest, out ulong bits)
        {
            latest = _latest;
            bits = _bits;
            return _any;
        }
    }
}
