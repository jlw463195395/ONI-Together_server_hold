#nullable enable
using System;
using System.Net;
using System.Net.Sockets;

namespace Shared.Networking
{
    /// <summary>
    /// Pure chunk-sizing and bandwidth pacing math for <c>TcpFileTransferServer</c>, keeping
    /// dedicated-server hot-join save transfers from saturating home uplinks or spiking online players' RTT.
    /// </summary>
    public static class TcpTransferPacer
    {
        public const int UnlimitedChunkBytes = 64 * 1024;
        public const int MinPacedChunkBytes = 4 * 1024;
        public const int MaxPacedChunkBytes = 32 * 1024;
        public const int MaxSleepStepMs = 500;

        public const int MinPerClientCapBytesPerSecond = 32 * 1024;

        /// <summary>
        /// Divides the server-wide TCP transfer cap across concurrent downloads so coalesced
        /// multi-player hot-joins never multiply aggregate uplink bandwidth past the configured cap.
        /// </summary>
        public static int ComputePerClientCap(int serverMaxBytesPerSecond, int activeDownloadCount)
        {
            if (serverMaxBytesPerSecond <= 0)
                return 0;
            int count = activeDownloadCount > 1 ? activeDownloadCount : 1;
            int share = serverMaxBytesPerSecond / count;
            return share < MinPerClientCapBytesPerSecond ? MinPerClientCapBytesPerSecond : share;
        }

        public static int ComputeChunkSize(int maxBytesPerSecond, int remainingBytes)
        {
            if (remainingBytes <= 0)
                return 0;

            if (maxBytesPerSecond <= 0)
                return Math.Min(UnlimitedChunkBytes, remainingBytes);

            // Target ~16 write slices per second for smooth pacing without bursty uplink queueing.
            int targetChunk = maxBytesPerSecond / 16;
            if (targetChunk < MinPacedChunkBytes)
                targetChunk = MinPacedChunkBytes;
            else if (targetChunk > MaxPacedChunkBytes)
                targetChunk = MaxPacedChunkBytes;

            return Math.Min(targetChunk, remainingBytes);
        }

        public static int ComputeSleepMilliseconds(long totalBytesSent, double elapsedSeconds, int maxBytesPerSecond)
        {
            if (maxBytesPerSecond <= 0 || totalBytesSent <= 0)
                return 0;

            double safeElapsed = elapsedSeconds > 0.0 ? elapsedSeconds : 0.0;
            double targetElapsed = (double)totalBytesSent / maxBytesPerSecond;
            double aheadSeconds = targetElapsed - safeElapsed;
            if (aheadSeconds <= 0.001)
                return 0;

            int sleepMs = (int)Math.Ceiling(aheadSeconds * 1000.0);
            if (sleepMs > MaxSleepStepMs)
                return MaxSleepStepMs;
            return sleepMs;
        }

        /// <summary>
        /// Returns true for local LAN and loopback addresses (RFC1918 IPv4, link-local, loopback, IPv6 ULA/link-local)
        /// that should bypass WAN save-transfer throttling. Intentionally excludes CGNAT (100.64.0.0/10, e.g. Tailscale)
        /// since overlay tunnels may traverse limited home WAN uplinks.
        /// </summary>
        public static bool IsPrivateOrLoopbackAddress(IPAddress? address)
        {
            if (address == null)
                return false;

            if (address.IsIPv4MappedToIPv6)
                address = address.MapToIPv4();

            if (IPAddress.IsLoopback(address))
                return true;

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                byte[] b = address.GetAddressBytes();
                if (b.Length != 4)
                    return false;
                if (b[0] == 10 || b[0] == 127)
                    return true;
                if (b[0] == 192 && b[1] == 168)
                    return true;
                if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
                    return true;
                if (b[0] == 169 && b[1] == 254)
                    return true;
                return false;
            }

            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal)
                    return true;
                byte[] b = address.GetAddressBytes();
                return b.Length == 16 && (b[0] & 0xFE) == 0xFC; // fc00::/7 ULA
            }

            return false;
        }
    }
}
