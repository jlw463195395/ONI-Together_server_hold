#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;

namespace Shared.ServerMode
{
    public sealed class DedicatedLogEntry
    {
        public long Seq;
        public string TimestampUtc = string.Empty;
        public string Level = "info";
        public string Tag = "General";
        public string Message = string.Empty;
    }

    /// <summary>
    /// Pure, thread-safe fixed-capacity circular buffer of structured dedicated server log entries
    /// with automatic leading <c>[SubsystemTag]</c> extraction.
    /// </summary>
    public sealed class DedicatedLogRingBuffer
    {
        public const int DefaultCapacity = 4000;
        public const int MaxTagLength = 48;

        private readonly object _gate = new object();
        private readonly DedicatedLogEntry[] _ring;
        private int _head;
        private int _count;
        private long _nextSeq;

        public int Capacity => _ring.Length;

        public DedicatedLogRingBuffer(int capacity = DefaultCapacity)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "capacity must be positive");
            _ring = new DedicatedLogEntry[capacity];
        }

        public long LatestSeq
        {
            get { lock (_gate) return _nextSeq; }
        }

        public int Count
        {
            get { lock (_gate) return _count; }
        }

        /// <summary>
        /// Parses the leading subsystem tag from a log line, skipping outer wrappers such as
        /// <c>-[ERROR]</c> or <c>[ONI_Together]</c> when an inner <c>[SubsystemTag]</c> follows.
        /// </summary>
        public static string ParseTag(string? rawMessage, string fallbackTag = "General")
        {
            string fallback = string.IsNullOrWhiteSpace(fallbackTag) ? "General" : fallbackTag.Trim();
            if (string.IsNullOrWhiteSpace(rawMessage))
                return fallback;

            string text = rawMessage!.TrimStart();
            if (text.StartsWith("-[ERROR]", StringComparison.OrdinalIgnoreCase))
                text = text.Substring("-[ERROR]".Length).TrimStart();

            if (!TryReadLeadingBracketToken(text, out string firstTag, out string rest))
                return fallback;

            // Unwrap outer "[ONI_Together]" if a more specific subsystem tag follows (e.g. "[ONI_Together] [WorldTimeline] ...").
            if (string.Equals(firstTag, "ONI_Together", StringComparison.OrdinalIgnoreCase)
                && TryReadLeadingBracketToken(rest, out string innerTag, out _))
            {
                return innerTag;
            }

            return firstTag;
        }

        private static bool TryReadLeadingBracketToken(string text, out string tag, out string remainder)
        {
            tag = string.Empty;
            remainder = text;
            if (string.IsNullOrEmpty(text) || text[0] != '[')
                return false;

            int close = text.IndexOf(']', 1);
            if (close <= 1 || close - 1 > MaxTagLength)
                return false;

            string candidate = text.Substring(1, close - 1);
            for (int i = 0; i < candidate.Length; i++)
            {
                char c = candidate[i];
                if (char.IsControl(c) || c == '[')
                    return false;
            }

            candidate = candidate.Trim();
            if (candidate.Length == 0)
                return false;

            tag = candidate;
            remainder = close + 1 < text.Length ? text.Substring(close + 1).TrimStart() : string.Empty;
            return true;
        }

        public DedicatedLogEntry Append(string? level, string? message, string? defaultTag = null, string? timestampUtc = null)
        {
            string cleanMsg = (message ?? string.Empty).TrimEnd('\r', '\n');
            string normalizedLevel = NormalizeLevel(level);
            string tag = ParseTag(cleanMsg, defaultTag ?? "General");
            string ts = string.IsNullOrEmpty(timestampUtc)
                ? System.DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture)
                : timestampUtc!;

            lock (_gate)
            {
                long seq = ++_nextSeq;
                var entry = new DedicatedLogEntry
                {
                    Seq = seq,
                    TimestampUtc = ts,
                    Level = normalizedLevel,
                    Tag = tag,
                    Message = cleanMsg,
                };

                if (_count < _ring.Length)
                {
                    _ring[(_head + _count) % _ring.Length] = entry;
                    _count++;
                }
                else
                {
                    _ring[_head] = entry;
                    _head = (_head + 1) % _ring.Length;
                }

                return entry;
            }
        }

        /// <summary>
        /// Returns up to <paramref name="limit"/> newest entries with <c>Seq &gt; sinceSeq</c> in ascending sequence order.
        /// </summary>
        public List<DedicatedLogEntry> ReadSince(long sinceSeq, int limit, out long latestSeq)
        {
            int clampedLimit = limit <= 0 ? 500 : (limit > _ring.Length ? _ring.Length : limit);
            lock (_gate)
            {
                latestSeq = _nextSeq;
                if (_count == 0 || sinceSeq >= _nextSeq)
                    return new List<DedicatedLogEntry>(0);

                // Find first index in ring with Seq > sinceSeq.
                int firstMatchOffset = -1;
                for (int i = 0; i < _count; i++)
                {
                    var e = _ring[(_head + i) % _ring.Length];
                    if (e != null && e.Seq > sinceSeq)
                    {
                        firstMatchOffset = i;
                        break;
                    }
                }

                if (firstMatchOffset < 0)
                    return new List<DedicatedLogEntry>(0);

                int available = _count - firstMatchOffset;
                int skip = available > clampedLimit ? (available - clampedLimit) : 0;
                int startOffset = firstMatchOffset + skip;
                int take = _count - startOffset;

                var result = new List<DedicatedLogEntry>(take);
                for (int i = startOffset; i < _count; i++)
                {
                    var e = _ring[(_head + i) % _ring.Length];
                    if (e != null)
                        result.Add(e);
                }
                return result;
            }
        }

        public void Clear()
        {
            lock (_gate)
            {
                Array.Clear(_ring, 0, _ring.Length);
                _head = 0;
                _count = 0;
            }
        }

        public static string NormalizeLevel(string? level)
        {
            if (string.IsNullOrWhiteSpace(level))
                return "info";
            switch (level!.Trim().ToLowerInvariant())
            {
                case "warn":
                case "warning":
                    return "warn";
                case "err":
                case "error":
                    return "error";
                case "exception":
                case "fatal":
                    return "exception";
                case "debug":
                case "verbose":
                    return "debug";
                default:
                    return "info";
            }
        }
    }
}
