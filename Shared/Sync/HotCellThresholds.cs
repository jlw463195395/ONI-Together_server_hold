using System;

namespace Shared.Sync
{
    /// <summary>
    /// Slice 3a hot-cell classes, ascending precision (the higher class wins when a cell has two). Normal: the cell scan's
    /// own thresholds (<see cref="CellDeltaThresholds"/>: max(10 g, 2 %) / 2 K by default).
    /// </summary>
    public enum HotClass : byte { Normal = 0, Hot = 1, Fine = 2, Critical = 3 }

    /// <summary>Where a host promotion came from (netstats counters).</summary>
    public enum HotSource : byte { Door = 0, Command = 1, Pump = 2, Vent = 3, ElementJump = 4, FallingWater = 5, Sensor = 6, FineState = 7, Test = 8 }

    /// <summary>
    /// Slice 3a: the delta thresholds of each hot-cell class and the state-based Fine test, pure so the core tests pin them.
    /// <list type="bullet">
    /// <item>Critical (door cells and their ring): any mass change (above float noise) or 0.2 K.</item>
    /// <item>Hot (accepted dig / build / deconstruct / mop targets, running pumps and vents, element jumps, falling-water
    /// landings): max(1 g, 1 %) or 0.5 K.</item>
    /// <item>Fine (thin liquids under 1 kg, thin gases under 0.1 kg, cells within 3 K of their element's phase change,
    /// sensor sample cells): max(1 g, 0.5 %) or 0.2 K.</item>
    /// </list>
    /// A class is never looser than the normal thresholds it refines (a stricter synccfg setting keeps applying).
    /// </summary>
    public static class HotCellThresholds
    {
        public const float CriticalMassKg = 1e-6f;
        public const float CriticalTemperatureK = 0.2f;
        public const float HotMassKg = 0.001f;
        public const float HotMassRelative = 0.01f;
        public const float HotTemperatureK = 0.5f;
        public const float FineMassKg = 0.001f;
        public const float FineMassRelative = 0.005f;
        public const float FineTemperatureK = 0.2f;
        /// <summary>A cell this close (K) to its element's low or high transition temperature is Fine.</summary>
        public const float NearPhaseChangeK = 3f;
        /// <summary>The hot lane's hard cap per client: this share of the client's cell budget.</summary>
        public const double LaneBudgetShare = 0.25;

        // Durations in host native steps (5 per game second at any speed).
        public const uint CriticalSteps = 10;
        public const uint HotSteps = 10;
        public const uint FallingWaterSteps = 5;
        /// <summary>Promotions renewed every game second (pumps, vents) or every 0.2 s (sensors) outlive one renewal period.</summary>
        public const uint RenewedSteps = 7;

        public static HotClass Max(HotClass a, HotClass b) => a >= b ? a : b;

        /// <summary>The thresholds of <paramref name="cls"/> refining <paramref name="normal"/> (germ thresholds unchanged).</summary>
        public static CellDeltaThresholds For(HotClass cls, in CellDeltaThresholds normal)
        {
            var t = normal;
            switch (cls)
            {
                case HotClass.Critical:
                    t.MassKg = Math.Min(normal.MassKg, CriticalMassKg);
                    t.MassRelative = 0f;
                    t.TemperatureK = Stricter(normal.TemperatureK, CriticalTemperatureK);
                    break;
                case HotClass.Fine:
                    t.MassKg = Math.Min(normal.MassKg, FineMassKg);
                    t.MassRelative = Math.Min(normal.MassRelative, FineMassRelative);
                    t.TemperatureK = Stricter(normal.TemperatureK, FineTemperatureK);
                    break;
                case HotClass.Hot:
                    t.MassKg = Math.Min(normal.MassKg, HotMassKg);
                    t.MassRelative = Math.Min(normal.MassRelative, HotMassRelative);
                    t.TemperatureK = Stricter(normal.TemperatureK, HotTemperatureK);
                    break;
            }
            return t;
        }

        /// <summary>The four classes' thresholds at once (index = (int)HotClass), filled into <paramref name="into"/>.</summary>
        public static void FillAll(in CellDeltaThresholds normal, CellDeltaThresholds[] into)
        {
            if (into == null || into.Length < 4) throw new ArgumentException("four slots", nameof(into));
            into[0] = normal;
            into[1] = For(HotClass.Hot, normal);
            into[2] = For(HotClass.Fine, normal);
            into[3] = For(HotClass.Critical, normal);
        }

        /// <summary>0 = temperature alone never sent: a class then still sends its own temperature threshold.</summary>
        private static float Stricter(float normal, float own) => normal > 0f ? Math.Min(normal, own) : own;

        /// <summary>
        /// State-based Fine: thin liquid (the larger of new and last-sent mass under <paramref name="fineLiquidBelowKg"/>), thin
        /// gas (under <paramref name="fineGasBelowKg"/>), or a non-empty cell within <see cref="NearPhaseChangeK"/> of its
        /// element's transitions (<paramref name="lowTemp"/> / <paramref name="highTemp"/>; infinity = no transition).
        /// </summary>
        public static HotClass StateClass(CellPhase phase, float mass, float shadowMass, float temperature, float lowTemp, float highTemp,
            float fineLiquidBelowKg = CellDeltaThresholds.DefaultFineLiquidBelowKg, float fineGasBelowKg = CellDeltaThresholds.DefaultFineGasBelowKg)
        {
            if (phase == CellPhase.Vacuum || mass <= 0f)
                return HotClass.Normal;
            float larger = Math.Max(mass, shadowMass);
            if (phase == CellPhase.Liquid && larger < fineLiquidBelowKg) return HotClass.Fine;
            if (phase == CellPhase.Gas && larger < fineGasBelowKg) return HotClass.Fine;
            if (temperature > highTemp - NearPhaseChangeK || temperature < lowTemp + NearPhaseChangeK) return HotClass.Fine;
            return HotClass.Normal;
        }
    }

    /// <summary>
    /// Slice 3a: the hot lane's own token bucket per client, refilled at <see cref="HotCellThresholds.LaneBudgetShare"/> of the
    /// client's (governed) cell budget. The lane spends from it and from the cell budget, so hot cells go first but never take
    /// more than a quarter of the cell bytes; the normal viewport scan always keeps the rest.
    /// </summary>
    public sealed class HotLaneBudget
    {
        private readonly ByteBudget _bucket;
        private readonly double _burstSeconds;

        public HotLaneBudget(double cellRatePerSecond, double burstSeconds, double now)
        {
            _burstSeconds = burstSeconds;
            _bucket = new ByteBudget(Math.Max(1.0, cellRatePerSecond * HotCellThresholds.LaneBudgetShare), burstSeconds, now);
        }

        public double RatePerSecond => _bucket.RatePerSecond;
        public double Available => _bucket.Available;
        public long Spent => _bucket.Spent;

        /// <summary>Follows the cell budget's current rate and refills up to now.</summary>
        public void Sync(double cellRatePerSecond, double now)
        {
            double rate = Math.Max(1.0, cellRatePerSecond * HotCellThresholds.LaneBudgetShare);
            if (Math.Abs(rate - _bucket.RatePerSecond) > 0.5)
                _bucket.SetRate(rate, _burstSeconds);
            _bucket.Refill(now);
        }

        public bool CanSpend => _bucket.CanSpend;

        public void Spend(int bytes) => _bucket.Spend(bytes);
    }
}
