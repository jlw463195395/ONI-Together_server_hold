using System;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Persistent player keys (pure). A key survives reconnects and restarts, unlike transport
    /// connection ids (LAN ids are <c>peer.Id + 2</c> and change on reconnect).
    /// <list type="bullet">
    /// <item><c>steam:&lt;SteamID64&gt;</c> - Steam transport.</item>
    /// <item><c>guid:&lt;32 hex&gt;</c> - LAN/custom transports; created once per player and stored in the mod's config folder.</item>
    /// <item><c>conn:&lt;id&gt;</c> - fallback for a peer that sent no key; valid for the session only, never owns a home.</item>
    /// </list>
    /// Keys identify players for routing and gameplay state; they are not a security boundary.
    /// </summary>
    public static class PlayerKey
    {
        public const string SteamScheme = "steam:";
        public const string GuidScheme = "guid:";
        public const string ConnectionScheme = "conn:";
        public const int MaxLength = 64;

        public static string FromSteamId(ulong steamId)
        {
            if (steamId == 0)
                throw new ArgumentOutOfRangeException(nameof(steamId), "SteamID must be non-zero");
            return SteamScheme + steamId.ToString(CultureInfo.InvariantCulture);
        }

        public static string FromGuid(Guid guid)
        {
            if (guid == Guid.Empty)
                throw new ArgumentOutOfRangeException(nameof(guid), "GUID must be non-empty");
            return GuidScheme + guid.ToString("N");
        }

        public static string NewGuidKey() => FromGuid(Guid.NewGuid());

        public static string ForConnection(ulong connectionId)
        {
            return ConnectionScheme + connectionId.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>Trims, lower-cases and validates a key. Returns false for anything that is not a well-formed key.</summary>
        public static bool TryNormalize(string? raw, [NotNullWhen(true)] out string? key)
        {
            key = null;
            if (raw == null)
                return false;

            string s = raw.Trim().ToLowerInvariant();
            if (s.Length == 0 || s.Length > MaxLength)
                return false;

            if (s.StartsWith(SteamScheme, StringComparison.Ordinal))
            {
                if (!TryParseId(s.Substring(SteamScheme.Length), out ulong id) || id == 0)
                    return false;
                key = SteamScheme + id.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            if (s.StartsWith(GuidScheme, StringComparison.Ordinal))
            {
                string body = s.Substring(GuidScheme.Length);
                if (body.Length != 32 || !IsHex(body) || !Guid.TryParseExact(body, "N", out Guid guid) || guid == Guid.Empty)
                    return false;
                key = GuidScheme + body;
                return true;
            }

            if (s.StartsWith(ConnectionScheme, StringComparison.Ordinal))
            {
                if (!TryParseId(s.Substring(ConnectionScheme.Length), out ulong id))
                    return false;
                key = ConnectionScheme + id.ToString(CultureInfo.InvariantCulture);
                return true;
            }

            return false;
        }

        public static bool IsValid(string? key) => TryNormalize(key, out string? normalized) && normalized == key;

        /// <summary>Steam and GUID keys persist across sessions; connection fallbacks do not.</summary>
        public static bool IsPersistent(string? key)
        {
            return IsValid(key)
                && (key!.StartsWith(SteamScheme, StringComparison.Ordinal) || key.StartsWith(GuidScheme, StringComparison.Ordinal));
        }

        public static bool TryGetSteamId(string? key, out ulong steamId)
        {
            steamId = 0;
            return IsValid(key)
                && key!.StartsWith(SteamScheme, StringComparison.Ordinal)
                && TryParseId(key.Substring(SteamScheme.Length), out steamId);
        }

        /// <summary>Short form for logs ("guid:1a2b3c4d...", "steam:...6789").</summary>
        public static string Abbreviate(string? key)
        {
            if (string.IsNullOrEmpty(key))
                return "(none)";
            if (key!.StartsWith(GuidScheme, StringComparison.Ordinal) && key.Length > GuidScheme.Length + 8)
                return key.Substring(0, GuidScheme.Length + 8) + "...";
            if (key.StartsWith(SteamScheme, StringComparison.Ordinal) && key.Length > SteamScheme.Length + 4)
                return SteamScheme + "..." + key.Substring(key.Length - 4);
            return key;
        }

        private static bool TryParseId(string digits, out ulong id)
        {
            id = 0;
            if (digits.Length == 0 || digits.Length > 20)
                return false;
            foreach (char c in digits)
                if (c < '0' || c > '9')
                    return false;
            // Reject leading zeros so every id has exactly one spelling.
            if (digits.Length > 1 && digits[0] == '0')
                return false;
            return ulong.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out id);
        }

        private static bool IsHex(string s)
        {
            foreach (char c in s)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                    return false;
            return true;
        }
    }
}
