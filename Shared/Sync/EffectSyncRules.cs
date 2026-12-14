using System;
using System.Globalization;

namespace Shared.Sync
{
    /// <summary>
    /// Pure rules for Klei.AI.Effects removal wire encoding/decoding and client-side
    /// cleanup of chore-gated duplicant monitors (BladderMonitor, MournMonitor) that
    /// cannot self-exit when ChoreDriver is disabled on multiplayer clients.
    /// </summary>
    public static class EffectSyncRules
    {
        public const float UrgentBladderThreshold = 100f;

        /// <summary>
        /// Formats a raw HashedString hash using Klei's HashedString.ToString() format ("0xXXXXXXXX")
        /// only as a fallback when no string Effect.Id can be resolved.
        /// </summary>
        public static string FormatRawHashToken(int hashValue)
        {
            return "0x" + hashValue.ToString("X", CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// Host: prefer the real string Effect.Id (e.g. "Mourning", "FullBladder") over
        /// HashedString.ToString() ("0xXXXXXXXX"), because clients converting "0xXXXXXXXX"
        /// back to HashedString would double-hash the hex text and never match the effect.
        /// </summary>
        public static string ResolveRemovalWireId(string resolvedEffectId, int hashValue)
        {
            if (!string.IsNullOrEmpty(resolvedEffectId))
                return resolvedEffectId;
            return FormatRawHashToken(hashValue);
        }

        /// <summary>
        /// Client: detects a legacy/fallback raw hex hash token ("0xXXXXXXXX") so it can be
        /// reconstructed via new HashedString(int) instead of double-hashing the hex string.
        /// </summary>
        public static bool TryParseRawHashToken(string wireId, out int hashValue)
        {
            hashValue = 0;
            if (string.IsNullOrEmpty(wireId) || wireId.Length < 3 || wireId.Length > 10)
                return false;
            if (wireId[0] != '0' || (wireId[1] != 'x' && wireId[1] != 'X'))
                return false;

            string hex = wireId.Substring(2);
            if (!uint.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out uint parsed))
                return false;

            hashValue = unchecked((int)parsed);
            return true;
        }

        /// <summary>
        /// Client: BladderMonitor's urgentwant/breakwant states only exit via BeginChore -> EndChore
        /// events, which never fire when ChoreDriver is disabled on clients. Reset back to satisfied
        /// once host-synced Bladder amount drops below the monitor's trigger condition.
        /// </summary>
        public static bool ShouldResetClientBladderMonitor(
            bool isInsideUrgentWant,
            bool isInsideBreakWant,
            bool needsToPee,
            bool wantsToPee)
        {
            if (isInsideUrgentWant && !needsToPee)
                return true;
            if (isInsideBreakWant && !wantsToPee)
                return true;
            return false;
        }

        /// <summary>
        /// Client: clears lingering FullBladder effect once authoritative host Bladder drops below 100%.
        /// </summary>
        public static bool ShouldClearClientFullBladderEffect(float bladderValue, bool hasFullBladderEffect)
        {
            if (!hasFullBladderEffect)
                return false;
            if (float.IsNaN(bladderValue) || float.IsInfinity(bladderValue))
                return false;
            return bladderValue < UrgentBladderThreshold;
        }

        /// <summary>
        /// Client: MournMonitor enters needsToMourn when the Mourning effect is present and only
        /// leaves when MournChore finishes (which never runs on clients). Reset to idle once the
        /// host removes the Mourning effect.
        /// </summary>
        public static bool ShouldResetClientMournMonitor(bool isInsideNeedsToMourn, bool hasMourningEffect)
        {
            return isInsideNeedsToMourn && !hasMourningEffect;
        }
    }
}
