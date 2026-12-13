#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.ServerMode
{
    public enum JoinReplayInvalidReason
    {
        None = 0,
        Overflow = 1,
        Expired = 2,
        WorldTransition = 3,
        Closed = 4,
    }

    public readonly struct JoinReplayPacketEntry
    {
        public readonly byte[] Payload;
        public readonly int PacketId;
        public readonly bool IsPriority;
        public readonly double RecordedAtSeconds;

        public JoinReplayPacketEntry(byte[] payload, int packetId, bool isPriority, double recordedAtSeconds)
        {
            Payload = payload;
            PacketId = packetId;
            IsPriority = isPriority;
            RecordedAtSeconds = recordedAtSeconds;
        }
    }

    /// <summary>
    /// Pure bounded FIFO queue of serialized reliable packet payloads captured for a hot-joining client
    /// between snapshot serialization and the client reaching Ready state.
    /// </summary>
    public sealed class JoinReplayBuffer
    {
        private readonly Queue<JoinReplayPacketEntry> _entries = new Queue<JoinReplayPacketEntry>();

        public int MaxBytes { get; }
        public double MaxAgeSeconds { get; }
        public double CreatedAtSeconds { get; }
        public int TotalBytes { get; private set; }
        public int Count => _entries.Count;
        public bool IsInvalidated { get; private set; }
        public JoinReplayInvalidReason InvalidReason { get; private set; }
        public string InvalidDetail { get; private set; } = string.Empty;

        public JoinReplayBuffer(int maxBytes, double maxAgeSeconds, double createdAtSeconds)
        {
            if (maxBytes <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (maxAgeSeconds <= 0.0 || double.IsNaN(maxAgeSeconds) || double.IsInfinity(maxAgeSeconds))
                throw new ArgumentOutOfRangeException(nameof(maxAgeSeconds));

            MaxBytes = maxBytes;
            MaxAgeSeconds = maxAgeSeconds;
            CreatedAtSeconds = createdAtSeconds;
        }

        public bool CheckExpiry(double nowSeconds)
        {
            if (IsInvalidated)
                return true;

            if (nowSeconds - CreatedAtSeconds > MaxAgeSeconds)
            {
                Invalidate(JoinReplayInvalidReason.Expired, $"age {nowSeconds - CreatedAtSeconds:F1}s > {MaxAgeSeconds:F1}s");
                return true;
            }
            return false;
        }

        public bool TryEnqueue(byte[]? payload, int packetId, bool isPriority, double nowSeconds)
        {
            if (CheckExpiry(nowSeconds))
                return false;

            if (payload == null || payload.Length == 0)
                return true;

            long nextBytes = (long)TotalBytes + payload.Length;
            if (nextBytes > MaxBytes)
            {
                Invalidate(JoinReplayInvalidReason.Overflow, $"bytes {nextBytes} > {MaxBytes}");
                return false;
            }

            _entries.Enqueue(new JoinReplayPacketEntry(payload, packetId, isPriority, nowSeconds));
            TotalBytes = (int)nextBytes;
            return true;
        }

        public void Invalidate(JoinReplayInvalidReason reason, string? detail = null)
        {
            if (IsInvalidated)
                return;

            IsInvalidated = true;
            InvalidReason = reason == JoinReplayInvalidReason.None ? JoinReplayInvalidReason.Closed : reason;
            InvalidDetail = detail ?? string.Empty;
            _entries.Clear();
            TotalBytes = 0;
        }

        /// <summary>
        /// Drains all buffered packets in exact FIFO order and closes the buffer.
        /// Returns false if the buffer was invalidated or expired before draining.
        /// </summary>
        public bool TryDrainAll(double nowSeconds, out List<JoinReplayPacketEntry> drained)
        {
            drained = new List<JoinReplayPacketEntry>();
            if (CheckExpiry(nowSeconds))
                return false;

            drained.Capacity = _entries.Count;
            while (_entries.Count > 0)
                drained.Add(_entries.Dequeue());

            TotalBytes = 0;
            IsInvalidated = true;
            InvalidReason = JoinReplayInvalidReason.Closed;
            InvalidDetail = "drained";
            return true;
        }

        /// <summary>
        /// Creates a shallow payload-sharing clone of a valid active buffer for coalesced concurrent joiners
        /// sharing the exact same captured world snapshot.
        /// </summary>
        public JoinReplayBuffer? TryClone(double nowSeconds)
        {
            if (CheckExpiry(nowSeconds))
                return null;

            var clone = new JoinReplayBuffer(MaxBytes, MaxAgeSeconds, CreatedAtSeconds);
            foreach (var entry in _entries)
            {
                clone._entries.Enqueue(entry);
                clone.TotalBytes += entry.Payload.Length;
            }
            return clone;
        }

        public void Close()
        {
            Invalidate(JoinReplayInvalidReason.Closed, "closed");
        }
    }
}
