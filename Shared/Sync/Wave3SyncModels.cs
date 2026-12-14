using System;
using System.Collections.Generic;

namespace Shared.Sync
{
	[Flags]
	public enum SuitTankFields : byte
	{
		None = 0,
		Oxygen = 1 << 0,
		JetFuel = 1 << 1,
		LeadBattery = 1 << 2,
		Durability = 1 << 3,
		/// <summary>Protocol 31: the packet carries where the host keeps the suit (see <see cref="SuitLocation"/>).</summary>
		Location = 1 << 4,
	}

	public struct SuitTankSnapshot
	{
		public SuitTankFields Fields;
		public float OxygenMass;
		public float JetFuel;
		public float LeadBattery;
		/// <summary>Protocol 31: the raw stored durability (Durability.durability), not GetDurability().</summary>
		public float Durability;
		public float TimeEquipped;
		public SuitLocation Location;
		public int FacadeHash;
	}

	public static class SuitTankDeltaPolicy
	{
		public const float OxygenEpsilonKg = 0.25f;
		public const float JetFuelEpsilonKg = 0.25f;
		public const float LeadBatteryEpsilon = 0.01f;
		public const float DurabilityEpsilon = 0.005f;

		public static float ClampNonNegative(float value)
		{
			if (float.IsNaN(value) || float.IsInfinity(value) || value < 0f)
				return 0f;
			return value;
		}

		public static float ClampUnit(float value)
		{
			if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0f)
				return 0f;
			return value >= 1f ? 1f : value;
		}

		public static bool ShouldSend(in SuitTankSnapshot prev, in SuitTankSnapshot next)
		{
			if (prev.Fields != next.Fields)
				return true;

			if ((next.Fields & SuitTankFields.Oxygen) != 0 && BoundaryOrDelta(prev.OxygenMass, next.OxygenMass, OxygenEpsilonKg))
				return true;
			if ((next.Fields & SuitTankFields.JetFuel) != 0 && BoundaryOrDelta(prev.JetFuel, next.JetFuel, JetFuelEpsilonKg))
				return true;
			if ((next.Fields & SuitTankFields.LeadBattery) != 0 && BoundaryOrDelta(prev.LeadBattery, next.LeadBattery, LeadBatteryEpsilon))
				return true;
			if ((next.Fields & SuitTankFields.Durability) != 0 && BoundaryOrDelta(prev.Durability, next.Durability, DurabilityEpsilon))
				return true;

			return false;
		}

		private static bool BoundaryOrDelta(float prev, float next, float epsilon)
		{
			if ((prev <= 0f) != (next <= 0f))
				return true;
			if ((prev >= 1f) != (next >= 1f) && epsilon <= 0.02f)
				return true;
			return Math.Abs(prev - next) >= epsilon;
		}
	}

	public static class AttributeLevelDeltaPolicy
	{
		public const float ExperienceEpsilon = 5f;
		public const float MinIntervalSeconds = 1.0f;

		public static int ClampLevel(int level) => level < 0 ? 0 : level;

		public static float ClampExperience(float exp)
		{
			if (float.IsNaN(exp) || float.IsInfinity(exp) || exp < 0f)
				return 0f;
			return exp;
		}

		public static bool ShouldBroadcast(
			bool hasPrevious,
			int prevLevel,
			float prevExp,
			float lastSendTime,
			int nextLevel,
			float nextExp,
			float nowSeconds)
		{
			if (!hasPrevious)
				return true;
			if (prevLevel != nextLevel)
				return true;
			if (nowSeconds - lastSendTime < MinIntervalSeconds)
				return false;
			return Math.Abs(nextExp - prevExp) >= ExperienceEpsilon;
		}

		public static bool ShouldQueueTrailingFlush(
			bool hasPrevious,
			int prevLevel,
			float prevExp,
			float lastSendTime,
			int nextLevel,
			float nextExp,
			float nowSeconds)
		{
			if (!hasPrevious || prevLevel != nextLevel)
				return false;
			if (nowSeconds - lastSendTime >= MinIntervalSeconds)
				return false;
			return Math.Abs(nextExp - prevExp) >= ExperienceEpsilon;
		}
	}

	public static class BuildingVisualDeltaPolicy
	{
		public const float DefaultEpsilon = 0.01f;

		public static float Clamp01(float value)
		{
			if (float.IsNaN(value) || float.IsInfinity(value) || value <= 0f)
				return 0f;
			return value >= 1f ? 1f : value;
		}

		public static bool ShouldSend(bool hasPrevious, float prevValue, float nextValue, float epsilon = DefaultEpsilon)
		{
			if (!hasPrevious)
				return true;
			if ((prevValue <= 0f) != (nextValue <= 0f))
				return true;
			if ((prevValue >= 1f) != (nextValue >= 1f))
				return true;
			return Math.Abs(nextValue - prevValue) >= epsilon;
		}
	}

	public sealed class FogRevealDeduper
	{
		private readonly Dictionary<long, int> _maxRadiusByKey = new Dictionary<long, int>();

		public int Count => _maxRadiusByKey.Count;

		public void Clear() => _maxRadiusByKey.Clear();

		public bool ShouldBroadcast(int baseX, int baseY, int radius)
		{
			if (radius < 0)
				return false;

			long key = ((long)baseX << 32) | (uint)baseY;
			if (_maxRadiusByKey.TryGetValue(key, out int prevRadius) && prevRadius >= radius)
				return false;

			_maxRadiusByKey[key] = radius;
			return true;
		}
	}

	/// <summary>
	/// Classifies <c>Switch</c> subclasses so clients block automated logic-sensor state writes
	/// while preserving manual player-toggleable switches (<c>Switch</c>, <c>LogicSwitch</c>,
	/// <c>CircuitSwitch</c>, <c>Gantry</c>, <c>ObjectDispenser</c>).
	/// </summary>
	public static class LogicSwitchFilterPolicy
	{
		public static bool IsAutoLogicSensorTypeName(string typeName)
		{
			if (string.IsNullOrEmpty(typeName))
				return false;

			switch (typeName)
			{
				case "Switch":
				case "LogicSwitch":
				case "CircuitSwitch":
				case "Gantry":
				case "ObjectDispenser":
					return false;
				default:
					return true;
			}
		}
	}
}
