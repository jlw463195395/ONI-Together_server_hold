using System.Collections.Generic;

namespace Shared.Sync
{
	/// <summary>
	/// Bit-packed 15-bit representation of ONI's <c>WiltCondition.Condition</c> (enum values 0..14).
	/// Bit <c>i</c> == 1 means condition <c>i</c> is healthy (<c>WiltConditions[i] == true</c>);
	/// bit <c>i</c> == 0 means condition <c>i</c> is actively failing/wilting (<c>WiltConditions[i] == false</c>).
	/// </summary>
	public static class WiltConditionMask
	{
		public const int ConditionCount = 15;
		public const int AllHealthyMask = (1 << ConditionCount) - 1; // 0x7FFF

		public static int Encode(IDictionary<int, bool>? conditions)
		{
			int mask = AllHealthyMask;
			if (conditions == null)
				return mask;

			foreach (var kv in conditions)
			{
				if (kv.Key < 0 || kv.Key >= ConditionCount)
					continue;
				if (!kv.Value)
					mask &= ~(1 << kv.Key);
			}
			return mask;
		}

		/// <summary>
		/// Applies a host-authoritative mask only to condition keys already registered on this plant,
		/// preserving plant-specific condition sets so hover tooltips list exact host wilt causes.
		/// Returns true if any registered condition value changed.
		/// </summary>
		public static bool ApplyToExisting(IDictionary<int, bool>? conditions, int mask, List<int>? keyScratch = null)
		{
			if (conditions == null || conditions.Count == 0)
				return false;

			var keys = keyScratch ?? new List<int>(conditions.Count);
			keys.Clear();
			foreach (var k in conditions.Keys)
				keys.Add(k);

			bool changed = false;
			for (int i = 0; i < keys.Count; i++)
			{
				int key = keys[i];
				if (key < 0 || key >= ConditionCount)
					continue;
				bool desired = (mask & (1 << key)) != 0;
				if (conditions[key] != desired)
				{
					conditions[key] = desired;
					changed = true;
				}
			}
			keys.Clear();
			return changed;
		}

		public static bool HasAnyWiltCause(int mask)
		{
			return (mask & AllHealthyMask) != AllHealthyMask;
		}

		/// <summary>
		/// True when a plant's wilt state must be sent in a hot-join snapshot:
		/// includes currently wilting plants, plants with any failing wilt condition bit,
		/// and plants that previously wilted during the session (so a client loading an older
		/// save snapshot where the plant was wilted receives its recovered healthy state).
		/// </summary>
		public static bool ShouldSendJoinSnapshot(bool isWilting, int mask, bool hasEverBeenWilted)
		{
			return isWilting || HasAnyWiltCause(mask) || hasEverBeenWilted;
		}

		/// <summary>
		/// Detects a plant whose <c>WiltCondition.wilting</c> flag is stuck true even though every registered
		/// condition is healthy and <c>goingToWilt</c> is false (e.g. if its recovery scheduler callback was
		/// orphaned while <c>recoverSchedulerHandler.IsValid</c> remained true).
		/// </summary>
		public static bool ShouldSelfHealStuckWilt(bool isWilting, int mask, bool goingToWilt, float healthyDurationSec, float recoveryDelaySec)
		{
			if (!isWilting || goingToWilt || HasAnyWiltCause(mask))
				return false;
			float threshold = (recoveryDelaySec > 5f ? recoveryDelaySec : 5f) + 5f;
			return healthyDurationSec >= threshold;
		}
	}
}
