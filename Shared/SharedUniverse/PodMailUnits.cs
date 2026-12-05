using System;
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>Display unit mode for printing-pod mail capacity and status, inferred from checked filter items.</summary>
    public enum PodMailUnitKind
    {
        MassKg,
        Units,
        Kcal,
    }

    /// <summary>Characteristics of one selected item prefab for unit inference.</summary>
    public readonly struct PodMailItemSpec
    {
        public readonly bool IsFood;
        public readonly float KcalPerKg;
        public readonly bool IsUnitItem;
        public readonly float MassPerUnit;

        public PodMailItemSpec(bool isFood, float kcalPerKg, bool isUnitItem, float massPerUnit)
        {
            IsFood = isFood;
            KcalPerKg = kcalPerKg;
            IsUnitItem = isUnitItem;
            MassPerUnit = massPerUnit;
        }
    }

    /// <summary>Resolved unit mode and kg <-> display conversion parameters.</summary>
    public readonly struct PodMailUnitMode
    {
        public readonly PodMailUnitKind Kind;
        /// <summary>Kilograms represented by 1 display unit (e.g. 1 for kg, 200 for atmo suit, 1/4000 for 4000-kcal/kg food).</summary>
        public readonly float KgPerDisplayUnit;
        public readonly bool WholeValues;

        public PodMailUnitMode(PodMailUnitKind kind, float kgPerDisplayUnit, bool wholeValues)
        {
            Kind = kind;
            KgPerDisplayUnit = kgPerDisplayUnit > 0f && !float.IsNaN(kgPerDisplayUnit) ? kgPerDisplayUnit : 1f;
            WholeValues = wholeValues;
        }

        public static readonly PodMailUnitMode DefaultMass = new PodMailUnitMode(PodMailUnitKind.MassKg, 1f, false);

        public float KgToDisplay(float kg)
        {
            if (float.IsNaN(kg) || kg <= 0f)
                return 0f;
            float val = kg / KgPerDisplayUnit;
            return WholeValues ? (float)Math.Round(val) : (float)Math.Round(val, 1);
        }

        public float DisplayToKg(float display, float maxKg)
        {
            if (float.IsNaN(display) || display <= 0f)
                return 0f;
            float kg = display * KgPerDisplayUnit;
            return Math.Max(0f, Math.Min(kg, maxKg));
        }

        /// <summary>
        /// Friendly slider upper bound in display units so players can pick small unit counts (e.g. 5 seeds,
        /// 2 suits, 10,000 kcal) smoothly without fighting a 20,000 kg range, while never clipping an existing higher value.
        /// </summary>
        public float SliderMaxDisplay(float currentKg, float maxKg)
        {
            float hardMax = maxKg / KgPerDisplayUnit;
            if (Kind == PodMailUnitKind.Units)
            {
                float currentDisp = (float)Math.Ceiling(Math.Max(0f, currentKg) / KgPerDisplayUnit);
                float softMax = Math.Max(200f, currentDisp);
                return Math.Max(1f, (float)Math.Floor(Math.Min(hardMax, softMax)));
            }
            if (Kind == PodMailUnitKind.Kcal)
            {
                float currentDisp = (float)Math.Ceiling(Math.Max(0f, currentKg) / KgPerDisplayUnit);
                float softMax = Math.Max(100000f, currentDisp);
                return Math.Max(1000f, (float)Math.Floor(Math.Min(hardMax, softMax)));
            }
            return maxKg;
        }
    }

    public static class PodMailUnits
    {
        private const float RatioTolerance = 0.001f;

        /// <summary>
        /// Resolves the best display unit from the currently selected item specs:
        /// - All food with matching kcal/kg -> Kcal;
        /// - All unit-counted items (seeds/eggs/suits/medicine/artifacts) with matching mass/unit -> Units;
        /// - Empty, bulk elements, or heterogeneous mixes -> MassKg.
        /// </summary>
        public static PodMailUnitMode Resolve(IReadOnlyList<PodMailItemSpec>? specs)
        {
            if (specs == null || specs.Count == 0)
                return PodMailUnitMode.DefaultMass;

            bool allFood = true;
            float firstKcal = 0f;
            bool allUnit = true;
            float firstMassPerUnit = 0f;

            for (int i = 0; i < specs.Count; i++)
            {
                var s = specs[i];
                if (allFood)
                {
                    if (!s.IsFood || s.KcalPerKg <= 0f || float.IsNaN(s.KcalPerKg))
                    {
                        allFood = false;
                    }
                    else if (firstKcal == 0f)
                    {
                        firstKcal = s.KcalPerKg;
                    }
                    else if (Math.Abs(s.KcalPerKg - firstKcal) / Math.Max(firstKcal, 1f) > RatioTolerance)
                    {
                        allFood = false;
                    }
                }

                if (allUnit)
                {
                    if (!s.IsUnitItem || s.MassPerUnit <= 0f || float.IsNaN(s.MassPerUnit))
                    {
                        allUnit = false;
                    }
                    else if (firstMassPerUnit == 0f)
                    {
                        firstMassPerUnit = s.MassPerUnit;
                    }
                    else if (Math.Abs(s.MassPerUnit - firstMassPerUnit) / Math.Max(firstMassPerUnit, 0.0001f) > RatioTolerance)
                    {
                        allUnit = false;
                    }
                }

                if (!allFood && !allUnit)
                    return PodMailUnitMode.DefaultMass;
            }

            if (allFood && firstKcal > 0f)
                return new PodMailUnitMode(PodMailUnitKind.Kcal, 1f / firstKcal, true);

            if (allUnit && firstMassPerUnit > 0f)
                return new PodMailUnitMode(PodMailUnitKind.Units, firstMassPerUnit, true);

            return PodMailUnitMode.DefaultMass;
        }
    }
}
