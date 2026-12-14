#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.Perf
{
    /// <summary>
    /// Message / byte totals per key inside one reporting window (perf/net M1). Main thread only, no allocation
    /// once a row exists. A row is labelled once when it is created (the caller resolves the readable name only
    /// then), so a hot path pays one dictionary lookup per record. Past <see cref="MaxRows"/> distinct keys new
    /// keys fold into one overflow row, so a runaway key space cannot grow the table without bound.
    /// </summary>
    public sealed class KeyedRates<TKey> where TKey : notnull
    {
        public sealed class Row
        {
            public string Label = string.Empty;
            public long Msgs;
            public long Bytes;
        }

        public const int MaxRows = 2048;
        private readonly Dictionary<TKey, Row> _rows;
        private readonly Row _overflow = new Row { Label = "(other)" };

        public KeyedRates(IEqualityComparer<TKey>? comparer = null)
        {
            _rows = new Dictionary<TKey, Row>(comparer ?? EqualityComparer<TKey>.Default);
        }

        public int Count => _rows.Count;
        public long TotalMsgs { get; private set; }
        public long TotalBytes { get; private set; }

        /// <summary>Adds to the key's row; <paramref name="isNew"/> tells the caller to set <see cref="Row.Label"/>.</summary>
        public Row Add(TKey key, long msgs, long bytes, out bool isNew)
        {
            isNew = false;
            if (!_rows.TryGetValue(key, out var row))
            {
                if (_rows.Count >= MaxRows)
                {
                    row = _overflow;
                }
                else
                {
                    row = new Row();
                    _rows[key] = row;
                    isNew = true;
                }
            }
            row.Msgs += msgs;
            row.Bytes += bytes;
            TotalMsgs += msgs;
            TotalBytes += bytes;
            return row;
        }

        public bool TryGet(TKey key, out Row row) => _rows.TryGetValue(key, out row!);

        /// <summary>The heaviest rows (bytes, then messages), overflow included when non-empty.</summary>
        public List<Row> Top(int n, bool byBytes = true)
        {
            var list = new List<Row>(_rows.Count + 1);
            foreach (var kv in _rows)
                list.Add(kv.Value);
            if (_overflow.Msgs > 0 || _overflow.Bytes > 0)
                list.Add(_overflow);
            list.Sort((a, b) =>
            {
                int c = byBytes ? b.Bytes.CompareTo(a.Bytes) : b.Msgs.CompareTo(a.Msgs);
                if (c != 0) return c;
                c = byBytes ? b.Msgs.CompareTo(a.Msgs) : b.Bytes.CompareTo(a.Bytes);
                return c != 0 ? c : string.CompareOrdinal(a.Label, b.Label);
            });
            if (list.Count > n)
                list.RemoveRange(n, list.Count - n);
            return list;
        }

        public void Clear()
        {
            _rows.Clear();
            _overflow.Msgs = 0;
            _overflow.Bytes = 0;
            TotalMsgs = 0;
            TotalBytes = 0;
        }
    }

    /// <summary>A fixed reporting window: due once <see cref="IntervalSeconds"/> passed since it (re)started.</summary>
    public sealed class PerfWindow
    {
        public double IntervalSeconds { get; }
        public double StartedAt { get; private set; } = double.NaN;

        public PerfWindow(double intervalSeconds)
        {
            if (intervalSeconds <= 0 || double.IsNaN(intervalSeconds)) throw new ArgumentOutOfRangeException(nameof(intervalSeconds));
            IntervalSeconds = intervalSeconds;
        }

        /// <summary>First call starts the window and is never due; a clock that went backwards restarts it.</summary>
        public bool IsDue(double now)
        {
            if (double.IsNaN(StartedAt) || now < StartedAt)
            {
                StartedAt = now;
                return false;
            }
            return now - StartedAt >= IntervalSeconds;
        }

        public double Elapsed(double now) => double.IsNaN(StartedAt) ? 0.0 : Math.Max(0.0, now - StartedAt);

        public void Restart(double now) => StartedAt = now;
    }

    /// <summary>Compact, culture-invariant number formatting for the 30 s <c>[NetStats]</c> log line.</summary>
    public static class NetPerfFormat
    {
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public static double PerSecond(long amount, double seconds) => seconds > 1e-6 ? amount / seconds : 0.0;

        /// <summary>Bytes per second as B/s, KB/s or MB/s (10^3 units, like the audit).</summary>
        public static string ByteRate(long bytes, double seconds)
        {
            double r = PerSecond(bytes, seconds);
            if (r >= 1e6) return (r / 1e6).ToString("0.00", Inv) + "MB/s";
            if (r >= 1e3) return (r / 1e3).ToString("0.0", Inv) + "KB/s";
            return r.ToString("0", Inv) + "B/s";
        }

        /// <summary>Messages per second with one decimal below 10/s, whole numbers above.</summary>
        public static string MsgRate(long msgs, double seconds)
        {
            double r = PerSecond(msgs, seconds);
            return (r < 10 ? r.ToString("0.0", Inv) : r.ToString("0", Inv)) + "/s";
        }

        public static string Ms(double ms) => ms.ToString(ms < 10 ? "0.00" : "0.0", Inv);

        /// <summary>"label rate msgs; ..." for the given rows.</summary>
        public static string Rows<TKey>(IEnumerable<KeyedRates<TKey>.Row> rows, double seconds) where TKey : notnull
        {
            var sb = new StringBuilder();
            foreach (var row in rows)
            {
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(row.Label).Append(' ').Append(ByteRate(row.Bytes, seconds)).Append(' ').Append(MsgRate(row.Msgs, seconds));
            }
            return sb.Length == 0 ? "-" : sb.ToString();
        }

        /// <summary>Share of <paramref name="part"/> in <paramref name="whole"/> as a whole percentage.</summary>
        public static int Percent(long part, long whole) => whole > 0 ? (int)Math.Round(100.0 * part / whole) : 0;
    }
}
