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
        public const float MinPositiveMassTemperatureK = 1f;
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
                if (float.IsNaN(temperature) || float.IsInfinity(temperature) || temperature < 0f)
                    return 0f;
                return temperature;
            }

            if (float.IsNaN(temperature) || float.IsInfinity(temperature) || temperature <= MinPositiveMassTemperatureK)
            {
                if (!float.IsNaN(elementDefaultTemp)
                    && !float.IsInfinity(elementDefaultTemp)
                    && elementDefaultTemp > MinPositiveMassTemperatureK)
                {
                    return elementDefaultTemp;
                }
                return FallbackTemperatureK;
            }

            return temperature;
        }
    }
}
