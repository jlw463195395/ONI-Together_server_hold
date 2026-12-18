using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using ONI_Together.DebugTools;
using Shared.Perf;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Phase 1.8 latency probe (2026-12-18; off unless "latprobe on" / "synccfg latprobe=1"). Measures the cell path
    /// end to end without a wire change: the host stamps sampled cell updates when they are queued (with the native
    /// step they came from and the scan tier), the client when it hands them to SimMessages and when they reach its
    /// Grid, which is the second native call after that (native frames are double-buffered: Phase 0 gate G1). The stamps
    /// are raw QueryPerformanceCounter values (machine-wide; Mono's Stopwatch counts from process start, so a host and a
    /// client on one machine could not be compared with it), keyed by the mass code the wire carries.
    /// </summary>
    internal static class SyncLatencyProbe
    {
        public static bool Enabled;
        /// <summary>1 in 2^SampleShift cells (default 1/16).</summary>
        public static int SampleShift = 4;

        private const int Capacity = 32768;
        private static readonly LatencyRing HostRing = new LatencyRing(Capacity);
        private static readonly LatencyRing ClientRing = new LatencyRing(Capacity);
        // Applied, no native call yet / one native call since (the next one brings them into the Grid).
        private static LatencySample[] _stage0 = new LatencySample[4096], _stage1 = new LatencySample[4096];
        private static int _stage0Count, _stage1Count;
        public static long PendingOverflow;

        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceCounter(out long value);
        [System.Runtime.InteropServices.DllImport("kernel32.dll")]
        private static extern bool QueryPerformanceFrequency(out long value);
        private static int _qpc = -1; // -1 untested, 1 usable, 0 unavailable (not Windows)
        private static long _qpcFrequency;

        /// <summary>The probe clock: QPC where available (Windows), else Stopwatch (then only same-process deltas are valid).</summary>
        public static long Now()
        {
            if (_qpc != 0)
            {
                try
                {
                    if (QueryPerformanceCounter(out long value))
                    {
                        if (_qpc < 0 && QueryPerformanceFrequency(out long frequency) && frequency > 0)
                        {
                            _qpcFrequency = frequency;
                            _qpc = 1;
                        }
                        if (_qpc == 1) return value;
                    }
                }
                catch (Exception)
                {
                }
                _qpc = 0;
            }
            return Stopwatch.GetTimestamp();
        }

        private static long Frequency => _qpc == 1 ? _qpcFrequency : Stopwatch.Frequency;
        private static string ClockName => _qpc == 1 ? "qpc" : "stopwatch";

        public static void Reset()
        {
            HostRing.Clear();
            ClientRing.Clear();
            _stage0Count = _stage1Count = 0;
            PendingOverflow = 0;
            Now();
        }

        /// <summary>Host, CellDeltaSyncer.ScanChunk: an update for <paramref name="cell"/> was queued (tier 0 = viewport).</summary>
        public static void OnHostQueued(int cell, ushort element, float mass, byte tier)
        {
            if (!Enabled || !LatencyRing.Sampled(cell, SampleShift)) return;
            HostRing.Add(new LatencySample
            {
                Cell = cell,
                Element = element,
                MassCode = CellUpdateCodec.MassCode(mass),
                T0 = Now(),
                T1 = SimEdge.LastStepTimestamp,
                Step = SimEdge.HostStep,
                Tier = tier,
            });
        }

        /// <summary>Client, WorldUpdatePacket.OnDispatched: a host update was handed to SimMessages.</summary>
        public static void OnClientApplied(int cell, ushort element, float mass)
        {
            if (!Enabled || !LatencyRing.Sampled(cell, SampleShift)) return;
            if (_stage0Count >= _stage0.Length)
            {
                PendingOverflow++;
                return;
            }
            _stage0[_stage0Count++] = new LatencySample
            {
                Cell = cell,
                Element = element,
                MassCode = CellUpdateCodec.MassCode(mass),
                T0 = Now(),
                Tier = LatencySample.UnknownTier,
            };
        }

        /// <summary>Client: a native call ran. Cells one call old reach the Grid now; cells applied since are one call old.</summary>
        public static void OnClientNativeCall()
        {
            if (_stage1Count > 0)
            {
                long now = Now();
                for (int i = 0; i < _stage1Count; i++)
                {
                    var s = _stage1[i];
                    s.T1 = now;
                    ClientRing.Add(s);
                }
                _stage1Count = 0;
            }
            if (_stage0Count > 0)
            {
                var t = _stage1;
                _stage1 = _stage0;
                _stage0 = t;
                _stage1Count = _stage0Count;
                _stage0Count = 0;
            }
        }

        /// <summary>TestHarness "latprobe": on | off | reset | dump TAG | report HOST_FILE CLIENT_FILE NAME | (status).</summary>
        public static string Execute(string[] a, string dir)
        {
            string sub = a.Length > 1 ? a[1] : "";
            switch (sub)
            {
                case "on":
                    Reset();
                    Enabled = true;
                    return Status();
                case "off":
                    Enabled = false;
                    return Status();
                case "reset":
                    Reset();
                    return Status();
                case "dump":
                {
                    if (string.IsNullOrEmpty(dir)) return "no harness directory";
                    string tag = a.Length > 2 ? a[2] : "now";
                    bool host = MultiplayerSession.IsHost;
                    string path = Path.Combine(dir, $"latprobe_{(host ? "host" : "client")}_{tag}.txt");
                    using (var w = new StreamWriter(path, false))
                        (host ? HostRing : ClientRing).Write(w, host ? "host" : "client", Frequency, ClockName);
                    return Status() + " -> " + path;
                }
                case "report":
                {
                    if (a.Length < 5) return "usage: latprobe report HOST_FILE CLIENT_FILE NAME";
                    var host = Load(a[2], out long hostFreq, out string hostClock);
                    var client = Load(a[3], out long clientFreq, out string clientClock);
                    if (hostFreq != clientFreq || hostFreq <= 0 || hostClock != "qpc" || clientClock != "qpc")
                        return $"clock mismatch: host {hostClock} {hostFreq}, client {clientClock} {clientFreq} (both need qpc, on one machine)";
                    // All tiers, then the viewport tier alone (the acceptance number).
                    string text = "all: " + LatencyMatcher.Format(LatencyMatcher.Match(host, client, hostFreq))
                        + " || viewport: " + LatencyMatcher.Format(LatencyMatcher.Match(host, client, hostFreq, hostTier: 0));
                    if (!string.IsNullOrEmpty(dir))
                    {
                        string path = Path.Combine(dir, $"latprobe_report_{a[4]}.txt");
                        File.WriteAllText(path, text + Environment.NewLine);
                        return text + " -> " + path;
                    }
                    return text;
                }
                default:
                    return Status();
            }
        }

        private static System.Collections.Generic.List<LatencySample> Load(string path, out long frequency, out string clock)
        {
            using (var r = new StreamReader(path))
                return LatencyRing.Read(r, out _, out frequency, out clock);
        }

        public static string Status() => string.Format(CultureInfo.InvariantCulture,
            "latprobe on={0} clock={8} sample=1/{1} host={2} client={3} pending={4} overflow={5} hostOverwritten={6} clientOverwritten={7}",
            Enabled, 1 << SampleShift, HostRing.Count, ClientRing.Count, _stage0Count + _stage1Count, PendingOverflow, HostRing.Overwritten, ClientRing.Overwritten, ClockName);
    }
}
