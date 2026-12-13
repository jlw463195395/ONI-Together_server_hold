using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace Shared.Networking
{
    public readonly struct ParsedEndpoint : IEquatable<ParsedEndpoint>
    {
        public ParsedEndpoint(string host, int port)
        {
            Host = host ?? string.Empty;
            Port = port;
        }

        public string Host { get; }
        public int Port { get; }

        public bool Equals(ParsedEndpoint other) =>
            Port == other.Port && string.Equals(Host, other.Host, StringComparison.OrdinalIgnoreCase);

        public override bool Equals(object? obj) => obj is ParsedEndpoint other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = Host != null ? StringComparer.OrdinalIgnoreCase.GetHashCode(Host) : 0;
                return (h * 397) ^ Port;
            }
        }

        public override string ToString() =>
            Host.IndexOf(':') >= 0 ? $"[{Host}]:{Port}" : $"{Host}:{Port}";
    }

    /// <summary>
    /// Parses single or multi-endpoint direct-connect strings separated by <c>;</c> or <c>,</c>
    /// (e.g. <c>"192.168.0.188:7777;100.64.0.5:7777;home.example.com:7777"</c>).
    /// Rejects malformed tokens, invalid ports, invalid IPv4 octets, and duplicate entries.
    /// </summary>
    public static class EndpointListParser
    {
        public const int DefaultPort = 7777;

        private static readonly char[] Separators = { ';', ',' };

        public static IReadOnlyList<ParsedEndpoint> Parse(string? input, int defaultPort = DefaultPort)
        {
            var results = new List<ParsedEndpoint>();
            if (string.IsNullOrWhiteSpace(input))
                return results;

            int resolvedDefaultPort = defaultPort >= 1 && defaultPort <= ushort.MaxValue
                ? defaultPort
                : DefaultPort;

            string[] tokens = input!.Split(Separators, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < tokens.Length; i++)
            {
                if (!TryParseSingle(tokens[i], resolvedDefaultPort, out var ep))
                    continue;

                bool duplicate = false;
                for (int j = 0; j < results.Count; j++)
                {
                    if (results[j].Equals(ep))
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate)
                    results.Add(ep);
            }

            return results;
        }

        public static bool TryParseSingle(string? rawToken, int defaultPort, out ParsedEndpoint endpoint)
        {
            endpoint = default;
            if (string.IsNullOrWhiteSpace(rawToken))
                return false;

            int resolvedDefaultPort = defaultPort >= 1 && defaultPort <= ushort.MaxValue
                ? defaultPort
                : DefaultPort;

            string token = rawToken!.Trim();
            if (token.Length == 0 || ContainsWhitespace(token))
                return false;

            // Reject URL schemes or path/query/userinfo characters.
            if (token.IndexOf("://", StringComparison.Ordinal) >= 0
                || token.IndexOf('/') >= 0
                || token.IndexOf('\\') >= 0
                || token.IndexOf('@') >= 0
                || token.IndexOf('?') >= 0
                || token.IndexOf('#') >= 0)
            {
                return false;
            }

            string host;
            int port = resolvedDefaultPort;

            if (token[0] == '[')
            {
                int closeBracket = token.IndexOf(']');
                if (closeBracket <= 1)
                    return false;

                host = token.Substring(1, closeBracket - 1);
                if (!IPAddress.TryParse(host, out var v6) || v6.AddressFamily != AddressFamily.InterNetworkV6)
                    return false;

                int after = closeBracket + 1;
                if (after < token.Length)
                {
                    if (token[after] != ':' || after + 1 >= token.Length)
                        return false;
                    if (!TryParsePort(token.Substring(after + 1), out port))
                        return false;
                }

                endpoint = new ParsedEndpoint(host, port);
                return true;
            }

            if (token.IndexOf('[') >= 0 || token.IndexOf(']') >= 0)
                return false;

            int firstColon = token.IndexOf(':');
            int lastColon = token.LastIndexOf(':');
            if (firstColon >= 0)
            {
                // Unbracketed IPv6 literal (multiple colons) without port.
                if (firstColon != lastColon)
                {
                    if (!IPAddress.TryParse(token, out var bareV6) || bareV6.AddressFamily != AddressFamily.InterNetworkV6)
                        return false;
                    endpoint = new ParsedEndpoint(token, resolvedDefaultPort);
                    return true;
                }

                host = token.Substring(0, firstColon);
                string portPart = token.Substring(firstColon + 1);
                if (!TryParsePort(portPart, out port))
                    return false;
            }
            else
            {
                host = token;
            }

            if (!IsValidIpv4OrHostname(host))
                return false;

            endpoint = new ParsedEndpoint(host, port);
            return true;
        }

        private static bool TryParsePort(string text, out int port)
        {
            port = 0;
            if (string.IsNullOrEmpty(text))
                return false;
            for (int i = 0; i < text.Length; i++)
            {
                if (text[i] < '0' || text[i] > '9')
                    return false;
            }
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int parsed))
                return false;
            if (parsed < 1 || parsed > ushort.MaxValue)
                return false;
            port = parsed;
            return true;
        }

        private static bool ContainsWhitespace(string text)
        {
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsWhiteSpace(text[i]))
                    return true;
            }
            return false;
        }

        private static bool IsValidIpv4OrHostname(string host)
        {
            if (string.IsNullOrEmpty(host) || host.Length > 253)
                return false;

            bool allDigitsAndDots = true;
            for (int i = 0; i < host.Length; i++)
            {
                char c = host[i];
                if ((c < '0' || c > '9') && c != '.')
                {
                    allDigitsAndDots = false;
                    break;
                }
            }

            if (allDigitsAndDots)
            {
                // Enforce strict 4-octet dotted-quad IPv4 (rejects "999.999.999.999" and shorthand "1.2.3").
                string[] parts = host.Split('.');
                if (parts.Length != 4)
                    return false;
                for (int i = 0; i < 4; i++)
                {
                    if (parts[i].Length == 0 || parts[i].Length > 3)
                        return false;
                    if (parts[i].Length > 1 && parts[i][0] == '0')
                        return false;
                    if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int octet)
                        || octet < 0 || octet > 255)
                        return false;
                }
                return true;
            }

            // RFC 1123 hostname validation (allows localhost, FQDNs, subdomains, hyphens inside labels).
            if (host[0] == '.' || host[host.Length - 1] == '.')
                return false;

            string[] labels = host.Split('.');
            for (int i = 0; i < labels.Length; i++)
            {
                string label = labels[i];
                if (label.Length == 0 || label.Length > 63)
                    return false;
                if (label[0] == '-' || label[label.Length - 1] == '-')
                    return false;
                for (int j = 0; j < label.Length; j++)
                {
                    char c = label[j];
                    bool ok = (c >= 'a' && c <= 'z')
                        || (c >= 'A' && c <= 'Z')
                        || (c >= '0' && c <= '9')
                        || c == '-';
                    if (!ok)
                        return false;
                }
            }

            return true;
        }

        /// <summary>
        /// P1-11: Preserves the full configured multi-endpoint spec (LAN + Tailscale + Public IP) across
        /// scene reloads and reconnects instead of letting a single winning IP overwrite it.
        /// </summary>
        public static void ResolveReconnectTarget(
            string? configuredEndpointSpec,
            int configuredDefaultPort,
            string? fallbackHost,
            int fallbackPort,
            out string endpointSpec,
            out int defaultPort)
        {
            if (!string.IsNullOrWhiteSpace(configuredEndpointSpec))
            {
                endpointSpec = configuredEndpointSpec!.Trim();
                defaultPort = configuredDefaultPort > 0 && configuredDefaultPort <= ushort.MaxValue
                    ? configuredDefaultPort
                    : (fallbackPort > 0 && fallbackPort <= ushort.MaxValue ? fallbackPort : DefaultPort);
                return;
            }

            endpointSpec = fallbackHost?.Trim() ?? string.Empty;
            defaultPort = fallbackPort > 0 && fallbackPort <= ushort.MaxValue ? fallbackPort : DefaultPort;
        }
    }
}
