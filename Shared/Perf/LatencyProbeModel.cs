#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace Shared.Perf
{
    /// <summary>
    /// Phase 1.8 cell latency probe (2026-12-18). One sampled cell update, stamped with raw Stopwatch ticks
    /// (QueryPerformanceCounter is system-wide, so a host and a client on the same machine share the clock).
    /// Host: <see cref="T0"/> = queued for sending, <see cref="T1"/> = the native step edge before it, <see cref="Step"/> = that step.
    /// Client: <see cref="T0"/> = handed to SimMessages, <see cref="T1"/> = the first native call after it (in the Grid), 0 = not yet.
    /// The key (cell, element, mass code) is what the wire carries, so host and client entries match exactly.
    /// </summary>
    public struct LatencySample
    {
        public const byte UnknownTier = 255;

        public int Cell;
        public ushort Element;
        public ushort MassCode;
        public long T0;
        public long T1;
        public uint Step;
        /// <summary>Host: the scan tier of the cell's chunk for that client (0 = viewport); client: <see cref="UnknownTier"/>.</summary>
        public byte Tier;

        public long Key => ((long)Cell << 32) | ((long)Element << 16) | MassCode;
    }

    /// <summary>Fixed-capacity ring of samples (preallocated; overwriting the oldest), plus the text dump format.</summary>
    public sealed class LatencyRing
    {
        private readonly LatencySample[] _items;
        private int _next;
        private int _count;

        public LatencyRing(int capacity)
        {
            _items = new LatencySample[Math.Max(16, capacity)];
        }

        public int Capacity => _items.Length;
        public int Count => _count;
        public long Overwritten { get; private set; }

        /// <summary>1 in 2^<paramref name="shift"/> cells, spread over the grid by a multiplicative hash (shift 0 = every cell).</summary>
        public static bool Sampled(int cell, int shift)
        {
            if (shift <= 0) return true;
            if (shift >= 31) return false;
            return unchecked((uint)cell * 2654435761u) >> (32 - shift) == 0;
        }

        public void Add(in LatencySample sample)
        {
            _items[_next] = sample;
            _next = (_next + 1) % _items.Length;
            if (_count < _items.Length) _count++;
            else Overwritten++;
        }

        /// <summary>Oldest first.</summary>
        public LatencySample Get(int index)
        {
            int start = _count < _items.Length ? 0 : _next;
            return _items[(start + index) % _items.Length];
        }

        public void Clear()
        {
            _next = 0;
            _count = 0;
            Overwritten = 0;
        }

        public void Write(TextWriter w, string role, long frequency, string clock = "stopwatch")
        {
            w.WriteLine(string.Format(CultureInfo.InvariantCulture, "# latprobe role={0} freq={1} count={2} overwritten={3} clock={4}", role, frequency, _count, Overwritten, clock));
            for (int i = 0; i < _count; i++)
            {
                var s = Get(i);
                w.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3},{4},{5},{6}", s.Cell, s.Element, s.MassCode, s.T0, s.T1, s.Step, s.Tier));
            }
        }

        public static List<LatencySample> Read(TextReader r, out string role, out long frequency)
            => Read(r, out role, out frequency, out _);

        public static List<LatencySample> Read(TextReader r, out string role, out long frequency, out string clock)
        {
            role = "";
            frequency = 0;
            clock = "";
            var list = new List<LatencySample>();
            string? line;
            while ((line = r.ReadLine()) != null)
            {
                if (line.Length == 0) continue;
                if (line[0] == '#')
                {
                    foreach (var part in line.Split(' '))
                    {
                        if (part.StartsWith("role=", StringComparison.Ordinal)) role = part.Substring(5);
                        else if (part.StartsWith("freq=", StringComparison.Ordinal)) long.TryParse(part.Substring(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out frequency);
                        else if (part.StartsWith("clock=", StringComparison.Ordinal)) clock = part.Substring(6);
                    }
                    continue;
                }
                var f = line.Split(',');
                if (f.Length < 6) continue;
                list.Add(new LatencySample
                {
                    Cell = int.Parse(f[0], CultureInfo.InvariantCulture),
                    Element = ushort.Parse(f[1], CultureInfo.InvariantCulture),
                    MassCode = ushort.Parse(f[2], CultureInfo.InvariantCulture),
                    T0 = long.Parse(f[3], CultureInfo.InvariantCulture),
                    T1 = long.Parse(f[4], CultureInfo.InvariantCulture),
                    Step = uint.Parse(f[5], CultureInfo.InvariantCulture),
                    Tier = f.Length > 6 ? byte.Parse(f[6], CultureInfo.InvariantCulture) : LatencySample.UnknownTier,
                });
            }
            return list;
        }
    }

    /// <summary>Matches host and client samples on their key and reports latency percentiles in milliseconds.</summary>
    public static class LatencyMatcher
    {
        public sealed class Stat
        {
            public int Count;
            public double P50, P95, P99, Max;
        }

        public sealed class Report
        {
            public int HostSamples, ClientSamples, Matched, NegativeSkipped;
            /// <summary>Native step edge to queued on the host (detection).</summary>
            public Stat Detect = new Stat();
            /// <summary>Queued on the host to handed to SimMessages on the client (serialize, transport, receive, dispatch).</summary>
            public Stat Transit = new Stat();
            /// <summary>Handed to SimMessages to in the client Grid (next native call).</summary>
            public Stat Visible = new Stat();
            /// <summary>Host step edge to the client Grid.</summary>
            public Stat Total = new Stat();
        }

        /// <summary>Pairs every host sample (of <paramref name="hostTier"/> only, when not negative) with the first unused client
        /// sample of the same key applied after it, within <paramref name="maxSeconds"/>.</summary>
        public static Report Match(IReadOnlyList<LatencySample> host, IReadOnlyList<LatencySample> client, long frequency, double maxSeconds = 5.0, int hostTier = -1)
        {
            if (hostTier >= 0)
            {
                var filtered = new List<LatencySample>(host.Count);
                for (int i = 0; i < host.Count; i++)
                    if (host[i].Tier == hostTier) filtered.Add(host[i]);
                host = filtered;
            }
            var report = new Report { HostSamples = host.Count, ClientSamples = client.Count };
            if (frequency <= 0) return report;
            double toMs = 1000.0 / frequency;
            long window = (long)(maxSeconds * frequency);

            var byKey = new Dictionary<long, List<int>>();
            for (int i = 0; i < client.Count; i++)
            {
                long key = client[i].Key;
                if (!byKey.TryGetValue(key, out var list)) byKey[key] = list = new List<int>();
                list.Add(i);
            }
            foreach (var list in byKey.Values)
                list.Sort((a, b) => client[a].T0.CompareTo(client[b].T0));
            var used = new bool[client.Count];

            var detect = new List<double>();
            var transit = new List<double>();
            var visible = new List<double>();
            var total = new List<double>();
            for (int h = 0; h < host.Count; h++)
            {
                var hs = host[h];
                if (hs.T1 > 0 && hs.T0 >= hs.T1) detect.Add((hs.T0 - hs.T1) * toMs);
                if (!byKey.TryGetValue(hs.Key, out var candidates)) continue;
                int match = -1;
                for (int k = 0; k < candidates.Count; k++)
                {
                    int c = candidates[k];
                    if (used[c]) continue;
                    long dt = client[c].T0 - hs.T0;
                    if (dt < 0) continue;
                    if (dt > window) break;
                    match = c;
                    break;
                }
                if (match < 0) continue;
                used[match] = true;
                report.Matched++;
                var cs = client[match];
                transit.Add((cs.T0 - hs.T0) * toMs);
                if (cs.T1 > 0)
                {
                    if (cs.T1 >= cs.T0) visible.Add((cs.T1 - cs.T0) * toMs);
                    else report.NegativeSkipped++;
                    if (hs.T1 > 0 && cs.T1 >= hs.T1) total.Add((cs.T1 - hs.T1) * toMs);
                }
            }
            report.Detect = Summarize(detect);
            report.Transit = Summarize(transit);
            report.Visible = Summarize(visible);
            report.Total = Summarize(total);
            return report;
        }

        public static Stat Summarize(List<double> values)
        {
            var stat = new Stat { Count = values.Count };
            if (values.Count == 0) return stat;
            values.Sort();
            stat.P50 = Percentile(values, 0.50);
            stat.P95 = Percentile(values, 0.95);
            stat.P99 = Percentile(values, 0.99);
            stat.Max = values[values.Count - 1];
            return stat;
        }

        /// <summary>Nearest-rank percentile of an ascending list.</summary>
        public static double Percentile(List<double> sorted, double p)
        {
            if (sorted.Count == 0) return 0.0;
            int rank = (int)Math.Ceiling(p * sorted.Count) - 1;
            if (rank < 0) rank = 0;
            if (rank >= sorted.Count) rank = sorted.Count - 1;
            return sorted[rank];
        }

        public static string Format(Report r)
        {
            string S(string name, Stat s) => string.Format(CultureInfo.InvariantCulture,
                "{0} n={1} p50={2:F1} p95={3:F1} p99={4:F1} max={5:F1}", name, s.Count, s.P50, s.P95, s.P99, s.Max);
            return string.Format(CultureInfo.InvariantCulture, "host={0} client={1} matched={2} | ", r.HostSamples, r.ClientSamples, r.Matched)
                + S("detect", r.Detect) + " | " + S("transit", r.Transit) + " | " + S("visible", r.Visible) + " | " + S("total", r.Total);
        }
    }
}
