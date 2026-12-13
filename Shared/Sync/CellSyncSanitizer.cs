#nullable enable

namespace Shared.Sync
{
    /// <summary>
    /// Shared cell temperature sanitization rules for <c>WorldUpdatePacket</c> and <c>ChunkData.Apply</c>.
    /// Preserves 0K for elements that legally exist at absolute zero (<c>Unobtanium</c>/Neutronium,
    /// <c>Vacuum</c>, <c>Void</c>) while sanitizing invalid/NaN/non-positive temperatures on ordinary mass cells.
    /// </summary>
    public static class CellSyncSanitizer
    {
        public const float MaxValidTemperatureK = 10000f;
        public const float FallbackTemperatureK = 293.15f;

        public static float SanitizeTemperature(
            bool isZeroTempAllowedElement,
            float mass,
            float temperature,
            float elementDefaultTemp = FallbackTemperatureK)
        {
            if (mass <= 0f)
                return 0f;

            if (isZeroTempAllowedElement)
            {
                if (float.IsNaN(temperature) || float.IsInfinity(temperature) || temperature < 0f || temperature > MaxValidTemperatureK)
                    return 0f;
                return temperature;
            }

            if (float.IsNaN(temperature) || float.IsInfinity(temperature) || temperature <= 0f || temperature > MaxValidTemperatureK)
            {
                if (!float.IsNaN(elementDefaultTemp)
                    && !float.IsInfinity(elementDefaultTemp)
                    && elementDefaultTemp > 0f
                    && elementDefaultTemp <= MaxValidTemperatureK)
                {
                    return elementDefaultTemp;
                }
                return FallbackTemperatureK;
            }

            return temperature;
        }

        /// <summary>
        /// ONI's <c>SimMessages.ModifyCell</c> logs a warning and overwrites temperature to
        /// <c>element.defaultValues.temperature</c> whenever <c>temperature == 0f &amp;&amp; mass &gt; 0f</c>
        /// (which happens for every 0K Neutronium / <c>Unobtanium</c> cell). Skip redundant writes when
        /// the client cell already holds the exact same 0K <c>Unobtanium</c> mass &amp; temperature.
        /// </summary>
        public static bool ShouldSkipUnchangedZeroKPositiveMassCell(
            bool isZeroTempAllowedElement,
            ushort currentElementIdx,
            ushort targetElementIdx,
            float currentMass,
            float targetMass,
            float currentTemperature,
            float targetTemperature)
        {
            return isZeroTempAllowedElement
                && targetMass > 0f
                && targetTemperature == 0f
                && currentElementIdx == targetElementIdx
                && currentTemperature == 0f
                && System.Math.Abs(currentMass - targetMass) <= 0.01f;
        }
    }
}
