using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;

namespace Shared.Networking
{
    /// <summary>One IPv4 candidate observed on a local network interface (pure, unit-tested).</summary>
    public readonly struct AddressCandidate
    {
        public AddressCandidate(string ip, string? interfaceName, bool isUp, bool isLoopback)
        {
            Ip = ip ?? string.Empty;
            InterfaceName = interfaceName ?? string.Empty;
            IsUp = isUp;
            IsLoopback = isLoopback;
        }

        public string Ip { get; }
        public string InterfaceName { get; }
        public bool IsUp { get; }
        public bool IsLoopback { get; }
    }

    public enum HostAddressKind : byte
    {
        Loopback = 0,
        Lan = 1,
        Tailscale = 2,
    }

    public readonly struct DetectedHostAddress
    {
        public DetectedHostAddress(string ip, HostAddressKind kind, string? interfaceName = null)
        {
            Ip = string.IsNullOrWhiteSpace(ip) ? "127.0.0.1" : ip.Trim();
            Kind = kind;
            InterfaceName = interfaceName ?? string.Empty;
        }

        public string Ip { get; }
        public HostAddressKind Kind { get; }
        public string InterfaceName { get; }
        public bool IsTailscale => Kind == HostAddressKind.Tailscale;
        public bool IsLan => Kind == HostAddressKind.Lan;
    }

    /// <summary>
    /// Picks the best shareable IPv4 address for LiteNetLib hosting:
    /// 1. Tailscale CGNAT IPv4 (100.64.0.0/10, preferring interfaces named Tailscale);
    /// 2. Private LAN IPv4 (192.168/16, 10/8, 172.16/12, preferring non-virtual adapters);
    /// 3. Fallback 127.0.0.1.
    /// </summary>
    public static class HostAddressDetector
    {
        private static readonly string[] VirtualKeywords =
        {
            "vethernet", "wsl", "docker", "hyper-v", "vmware", "virtualbox", "vbox", "loopback", "zerotier", "radmin",
        };

        public static bool IsTailscaleIpv4(string? ip)
        {
            if (!TryParseIpv4(ip, out byte b0, out byte b1, out _, out _))
                return false;
            return b0 == 100 && (b1 & 0xC0) == 64; // 100.64.0.0/10
        }

        public static bool IsPrivateLanIpv4(string? ip)
        {
            if (!TryParseIpv4(ip, out byte b0, out byte b1, out _, out _))
                return false;
            if (b0 == 192 && b1 == 168) return true;
            if (b0 == 10) return true;
            if (b0 == 172 && b1 >= 16 && b1 <= 31) return true;
            return false;
        }

        public static bool IsLinkLocalOrLoopback(string? ip)
        {
            if (!TryParseIpv4(ip, out byte b0, out byte b1, out _, out _))
                return true;
            return b0 == 127 || b0 == 0 || (b0 == 169 && b1 == 254);
        }

        public static DetectedHostAddress SelectBest(IEnumerable<AddressCandidate>? candidates)
        {
            if (candidates == null)
                return new DetectedHostAddress("127.0.0.1", HostAddressKind.Loopback);

            DetectedHostAddress? namedTailscale = null;
            DetectedHostAddress? anyTailscale = null;
            DetectedHostAddress? physicalLan = null;
            DetectedHostAddress? anyLan = null;

            foreach (var c in candidates)
            {
                if (!c.IsUp || c.IsLoopback)
                    continue;
                string ip = (c.Ip ?? string.Empty).Trim();
                if (IsLinkLocalOrLoopback(ip))
                    continue;

                if (IsTailscaleIpv4(ip))
                {
                    var found = new DetectedHostAddress(ip, HostAddressKind.Tailscale, c.InterfaceName);
                    if (ContainsIgnoreCase(c.InterfaceName, "tailscale"))
                    {
                        namedTailscale ??= found;
                    }
                    else
                    {
                        anyTailscale ??= found;
                    }
                    continue;
                }

                if (IsPrivateLanIpv4(ip))
                {
                    var found = new DetectedHostAddress(ip, HostAddressKind.Lan, c.InterfaceName);
                    if (!IsVirtualInterface(c.InterfaceName))
                        physicalLan ??= found;
                    anyLan ??= found;
                }
            }

            if (namedTailscale.HasValue) return namedTailscale.Value;
            if (anyTailscale.HasValue) return anyTailscale.Value;
            if (physicalLan.HasValue) return physicalLan.Value;
            if (anyLan.HasValue) return anyLan.Value;
            return new DetectedHostAddress("127.0.0.1", HostAddressKind.Loopback);
        }

        private static bool IsVirtualInterface(string? name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;
            foreach (string kw in VirtualKeywords)
                if (ContainsIgnoreCase(name!, kw))
                    return true;
            return false;
        }

        private static bool ContainsIgnoreCase(string text, string value) =>
            text.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;

        private static bool TryParseIpv4(string? text, out byte b0, out byte b1, out byte b2, out byte b3)
        {
            b0 = b1 = b2 = b3 = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            if (!IPAddress.TryParse(text!.Trim(), out var addr) || addr.AddressFamily != AddressFamily.InterNetwork)
                return false;
            byte[] bytes = addr.GetAddressBytes();
            if (bytes.Length != 4)
                return false;
            b0 = bytes[0];
            b1 = bytes[1];
            b2 = bytes[2];
            b3 = bytes[3];
            return true;
        }
    }
}
