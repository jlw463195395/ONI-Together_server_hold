#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace Shared.ServerMode
{
    /// <summary>
    /// Pure, framework-free helpers shared between <c>DedicatedWebBridge</c> and core unit tests:
    /// auth token checking, port/query parsing, Unity rich-text stripping, packet classification,
    /// and Klei reversed-Base36 coordinate encoding/decoding.
    /// </summary>
    public static class DedicatedBridgeHelpers
    {
        public const string BridgePortEnv = "ONI_TOGETHER_WEB_BRIDGE_PORT";
        public const string BridgeTokenEnv = "ONI_TOGETHER_WEB_BRIDGE_TOKEN";
        public const string BridgeTokenHeader = "X-Bridge-Token";

        private const string KleiBase36Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";

        private static readonly Regex RichTextTagRegex = new Regex(
            @"</?(?:color|style|link|size|alpha|b|i|u|s|sup|sub|mark|mspace|indent|line-height|align|pos|voffset|cspace|font|material|sprite|smallcaps|allcaps|lowercase|uppercase|nobr)\b[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static readonly Regex CoordRegex = new Regex(
            @"^([A-Za-z0-9_]+(?:-(?!\d+(?:-|$))[A-Za-z0-9_]+)*)-(\d+)-([0-9A-Za-z]+)(?:-([0-9A-Za-z]+))?(?:-([0-9A-Za-z]+))?$",
            RegexOptions.Compiled);

        public static bool IsNoSweatGameMode(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            string s = raw!.Trim();
            return string.Equals(s, "NoSweat", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "no_sweat", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "no-sweat", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// Normalizes story trait level aliases (including Web Panel's <c>"Off"</c>) to Klei's
        /// canonical <c>"Guaranteed"</c> or <c>"Disabled"</c>.
        /// </summary>
        public static bool TryNormalizeStoryLevel(string? raw, out string normalized)
        {
            normalized = string.Empty;
            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string s = raw!.Trim();
            if (string.Equals(s, "Guaranteed", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "On", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "Enabled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "1", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "Guaranteed";
                return true;
            }

            if (string.Equals(s, "Disabled", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "Off", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "None", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "Forbidden", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)
                || string.Equals(s, "0", StringComparison.OrdinalIgnoreCase))
            {
                normalized = "Disabled";
                return true;
            }

            return false;
        }

        /// <summary>
        /// Normalizes common mixing level spelling aliases to Klei's literal IDs (Klei spells
        /// <c>WorldMixingSettingConfig.GuaranteeMixingLevelId</c> as <c>"GuranteeMixing"</c>).
        /// </summary>
        public static string NormalizeMixingLevelAlias(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;
            string s = raw!.Trim();
            if (string.Equals(s, "GuaranteeMixing", StringComparison.OrdinalIgnoreCase))
                return "GuranteeMixing";
            return s;
        }

        /// <summary>
        /// Parses an ONI settings coordinate (<c>&lt;prefix&gt;-&lt;seed&gt;-&lt;quality&gt;[-&lt;story&gt;[-&lt;mixing&gt;]]</c>),
        /// strictly validating that <paramref name="seed"/> is a non-negative integer and defaulting
        /// omitted story/mixing segments to <c>"0"</c>.
        /// </summary>
        public static bool TryParseCoordinateParts(
            string? raw,
            out string prefix,
            out int seed,
            out string qualityCode,
            out string storyCode,
            out string mixingCode,
            out bool hasStorySegment,
            out bool hasMixingSegment)
        {
            prefix = string.Empty;
            seed = 0;
            qualityCode = "0";
            storyCode = "0";
            mixingCode = "0";
            hasStorySegment = false;
            hasMixingSegment = false;

            if (string.IsNullOrWhiteSpace(raw))
                return false;

            string trimmed = raw!.Trim();
            Match m = CoordRegex.Match(trimmed);
            if (!m.Success)
                return false;

            string rawPrefix = m.Groups[1].Value;
            string rawSeed = m.Groups[2].Value;
            string rawQuality = m.Groups[3].Value;
            if (!int.TryParse(rawSeed, NumberStyles.None, CultureInfo.InvariantCulture, out seed) || seed < 0)
                return false;

            prefix = rawPrefix;
            qualityCode = rawQuality;
            hasStorySegment = m.Groups[4].Success;
            hasMixingSegment = m.Groups[5].Success;
            if (hasStorySegment)
                storyCode = m.Groups[4].Value;
            if (hasMixingSegment)
                mixingCode = m.Groups[5].Value;
            return true;
        }

        public static bool TryParseBridgePort(string? raw, out int port)
        {
            port = 0;
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            return int.TryParse(raw!.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port)
                && port >= 1
                && port <= 65535;
        }

        /// <summary>
        /// Constant-time token verification. Empty/null configured token disables token enforcement.
        /// </summary>
        public static bool ValidateBridgeToken(string? configuredToken, string? providedHeader)
        {
            if (string.IsNullOrEmpty(configuredToken))
                return true;
            if (string.IsNullOrEmpty(providedHeader))
                return false;

            string expected = configuredToken!;
            string actual = providedHeader!;
            int diff = expected.Length ^ actual.Length;
            int minLen = Math.Min(expected.Length, actual.Length);
            for (int i = 0; i < minLen; i++)
                diff |= expected[i] ^ actual[i];
            return diff == 0;
        }

        /// <summary>Parses <c>sinceSeq</c> and <c>limit</c> from a raw query string (with or without leading '?').</summary>
        public static void ParseLogsQuery(string? rawQuery, out long sinceSeq, out int limit, int defaultLimit = 500, int maxLimit = DedicatedLogRingBuffer.DefaultCapacity)
        {
            sinceSeq = 0;
            limit = defaultLimit;
            if (string.IsNullOrWhiteSpace(rawQuery))
                return;

            string q = rawQuery!.Trim();
            if (q.Length > 0 && q[0] == '?')
                q = q.Substring(1);

            string[] pairs = q.Split('&');
            for (int i = 0; i < pairs.Length; i++)
            {
                string pair = pairs[i];
                if (string.IsNullOrEmpty(pair))
                    continue;
                int eq = pair.IndexOf('=');
                if (eq <= 0)
                    continue;
                string key = Uri.UnescapeDataString(pair.Substring(0, eq)).Trim();
                string val = eq + 1 < pair.Length ? Uri.UnescapeDataString(pair.Substring(eq + 1)).Trim() : string.Empty;

                if (string.Equals(key, "sinceSeq", StringComparison.OrdinalIgnoreCase))
                {
                    if (long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedSeq) && parsedSeq >= 0)
                        sinceSeq = parsedSeq;
                }
                else if (string.Equals(key, "limit", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedLimit))
                    {
                        if (parsedLimit < 1) parsedLimit = 1;
                        if (parsedLimit > maxLimit) parsedLimit = maxLimit;
                        limit = parsedLimit;
                    }
                }
            }
        }

        /// <summary>Strips Unity/TMP rich-text markup while keeping readable plain text.</summary>
        public static string StripRichText(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            string cleaned = RichTextTagRegex.Replace(text!, string.Empty);
            return cleaned.Trim();
        }

        /// <summary>Groups ONI Together packet type names into telemetry traffic categories.</summary>
        public static string ClassifyPacketCategory(string? packetTypeName)
        {
            if (string.IsNullOrWhiteSpace(packetTypeName))
                return "Other";

            string n = packetTypeName!;
            if (n.IndexOf("WorldUpdate", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Cell", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Cells";
            if (n.IndexOf("Conduit", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Conduits";
            if (n.IndexOf("Storage", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Pickup", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Receptacle", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Storage";
            if (n.IndexOf("Logic", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Logic";
            if (n.IndexOf("Rocket", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("ClusterFog", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("SpaceState", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Rockets";
            if (n.IndexOf("Duplicant", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Minion", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Chore", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Navigator", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Anim", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Duplicants";
            if (n.IndexOf("Entity", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("SyncVar", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Rpc", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Transform", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Plant", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Critter", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Entities";
            if (n.IndexOf("Build", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Deconstruct", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Command", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Tool", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Dig", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Buildings";
            if (n.IndexOf("Save", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Chunk", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("HardSync", StringComparison.OrdinalIgnoreCase) >= 0)
                return "SaveTransfer";
            if (n.IndexOf("Chat", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Notice", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Notification", StringComparison.OrdinalIgnoreCase) >= 0
                || n.IndexOf("Diagnostic", StringComparison.OrdinalIgnoreCase) >= 0)
                return "Social";
            return "System";
        }

        /// <summary>
        /// Exact Klei <c>CustomGameSettings.BinarytoBase36</c> implementation (least-significant digit first).
        /// </summary>
        public static string KleiBinaryToBase36(BigInteger value)
        {
            if (value <= 0)
                return "0";

            var sb = new StringBuilder();
            BigInteger n = value;
            while (n > 0)
            {
                int rem = (int)(n % 36);
                sb.Append(KleiBase36Alphabet[rem]);
                n /= 36;
            }
            return sb.ToString();
        }

        /// <summary>
        /// Exact Klei <c>CustomGameSettings.Base36toBinary</c> implementation (reads right-to-left).
        /// Returns false if the string contains an invalid character.
        /// </summary>
        public static bool TryKleiBase36ToBinary(string? input, out BigInteger value)
        {
            value = BigInteger.Zero;
            if (string.IsNullOrWhiteSpace(input))
                return false;

            string s = input!.Trim().ToUpperInvariant();
            if (s == "0")
                return true;

            BigInteger acc = BigInteger.Zero;
            for (int i = s.Length - 1; i >= 0; i--)
            {
                int digit = KleiBase36Alphabet.IndexOf(s[i]);
                if (digit < 0)
                {
                    value = BigInteger.Zero;
                    return false;
                }
                acc = acc * 36 + digit;
            }
            value = acc;
            return true;
        }
    }
}
