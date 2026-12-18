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
    /// step they came from), the client when it hands them to SimMessages and when the next native call puts them in
    /// its Grid. Both sides use raw Stopwatch ticks, which a host and a client on one machine (188) share, and the
    /// same mass code the wire carries, so "latprobe report" can match them exactly.
    /// </summary>
    internal static class SyncLatencyProbe
    {
        public static bool Enabled;
        /// <summary>1 in 2^SampleShift cells (default 1/16).</summary>
        public static int SampleShift = 4;

        private const int Capacity = 32768;
        private static readonly LatencyRing HostRing = new LatencyRing(Capacity);
        private static readonly LatencyRing ClientRing = new LatencyRing(Capacity);
        private static readonly LatencySample[] Pending = new LatencySample[4096];
        private static int _pendingCount;
        public static long PendingOverflow;

        public static void Reset()
        {
            HostRing.Clear();
            ClientRing.Clear();
            _pendingCount = 0;
            PendingOverflow = 0;
        }

        /// <summary>Host, CellDeltaSyncer.ScanChunk: an update for <paramref name="cell"/> was queued.</summary>
        public static void OnHostQueued(int cell, ushort element, float mass)
        {
            if (!Enabled || !LatencyRing.Sampled(cell, SampleShift)) return;
            HostRing.Add(new LatencySample
            {
                Cell = cell,
                Element = element,
                MassCode = CellUpdateCodec.MassCode(mass),
                T0 = Stopwatch.GetTimestamp(),
                T1 = SimEdge.LastStepTimestamp,
                Step = SimEdge.HostStep,
            });
        }

        /// <summary>Client, WorldUpdatePacket.OnDispatched: a host update was handed to SimMessages.</summary>
        public static void OnClientApplied(int cell, ushort element, float mass)
        {
            if (!Enabled || !LatencyRing.Sampled(cell, SampleShift)) return;
            if (_pendingCount >= Pending.Length)
            {
                PendingOverflow++;
                return;
            }
            Pending[_pendingCount++] = new LatencySample
            {
                Cell = cell,
                Element = element,
                MassCode = CellUpdateCodec.MassCode(mass),
                T0 = Stopwatch.GetTimestamp(),
            };
        }

        /// <summary>Client: a native call ran, so everything handed to SimMessages before it is in the Grid now.</summary>
        public static void OnClientNativeCall(long timestamp)
        {
            if (_pendingCount == 0) return;
            for (int i = 0; i < _pendingCount; i++)
            {
                var s = Pending[i];
                s.T1 = timestamp;
                ClientRing.Add(s);
            }
            _pendingCount = 0;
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
                        (host ? HostRing : ClientRing).Write(w, host ? "host" : "client", Stopwatch.Frequency);
                    return Status() + " -> " + path;
                }
                case "report":
                {
                    if (a.Length < 5) return "usage: latprobe report HOST_FILE CLIENT_FILE NAME";
                    var host = Load(a[2], out long hostFreq);
                    var client = Load(a[3], out long clientFreq);
                    if (hostFreq != clientFreq || hostFreq <= 0) return $"clock mismatch: host freq {hostFreq}, client freq {clientFreq} (run both on one machine)";
                    var report = LatencyMatcher.Match(host, client, hostFreq);
                    string text = LatencyMatcher.Format(report);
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

        private static System.Collections.Generic.List<LatencySample> Load(string path, out long frequency)
        {
            using (var r = new StreamReader(path))
                return LatencyRing.Read(r, out _, out frequency);
        }

        public static string Status() => string.Format(CultureInfo.InvariantCulture,
            "latprobe on={0} sample=1/{1} host={2} client={3} pending={4} overflow={5} hostOverwritten={6} clientOverwritten={7}",
            Enabled, 1 << SampleShift, HostRing.Count, ClientRing.Count, _pendingCount, PendingOverflow, HostRing.Overwritten, ClientRing.Overwritten);
    }
}
