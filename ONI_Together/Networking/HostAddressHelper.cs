using System.Collections.Generic;
using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ONI_Together.DebugTools;
using Shared.Networking;

namespace ONI_Together.Networking
{
    /// <summary>
    /// Runtime adapter over <see cref="HostAddressDetector"/>: reads local interfaces safely (never throws) to pick
    /// Tailscale (100.64.0.0/10) first, then LAN IPv4, then 127.0.0.1.
    /// </summary>
    internal static class HostAddressHelper
    {
        public static DetectedHostAddress Detect()
        {
            try
            {
                var candidates = new List<AddressCandidate>();
                foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni == null)
                        continue;
                    bool isUp = ni.OperationalStatus == OperationalStatus.Up;
                    bool isLoopback = ni.NetworkInterfaceType == NetworkInterfaceType.Loopback;
                    string label = $"{ni.Name} {ni.Description}";
                    IPInterfaceProperties props;
                    try { props = ni.GetIPProperties(); }
                    catch { continue; }
                    if (props == null)
                        continue;
                    foreach (var uni in props.UnicastAddresses)
                    {
                        if (uni?.Address == null || uni.Address.AddressFamily != AddressFamily.InterNetwork)
                            continue;
                        candidates.Add(new AddressCandidate(uni.Address.ToString(), label, isUp, isLoopback));
                    }
                }
                return HostAddressDetector.SelectBest(candidates);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[HostAddressHelper] Interface scan failed: {ex.Message}");
                return new DetectedHostAddress("127.0.0.1", HostAddressKind.Loopback);
            }
        }

        /// <summary>Shareable IP:Port for the running host (uses detected Tailscale/LAN if saved IP is loopback/blank).</summary>
        public static string ShareableEndpoint(string savedIp, int port, out DetectedHostAddress detected)
        {
            detected = Detect();
            string ip = (savedIp ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(ip) || ip == "127.0.0.1" || ip == "0.0.0.0")
                ip = detected.Ip;
            return $"{ip}:{port.ToString(CultureInfo.InvariantCulture)}";
        }

        public static string KindLabel(HostAddressKind kind)
        {
            switch (kind)
            {
                case HostAddressKind.Tailscale: return STRINGS.UI.SHARED_UNIVERSE.HOST.ADDR_KIND_TAILSCALE;
                case HostAddressKind.Lan: return STRINGS.UI.SHARED_UNIVERSE.HOST.ADDR_KIND_LAN;
                default: return STRINGS.UI.SHARED_UNIVERSE.HOST.ADDR_KIND_LOCAL;
            }
        }

        public static string DescribeDetected(int port)
        {
            var d = Detect();
            return $"{d.Ip}:{port.ToString(CultureInfo.InvariantCulture)} ({KindLabel(d.Kind)})";
        }
    }
}
