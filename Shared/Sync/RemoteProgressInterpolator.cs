using System;

namespace Shared.Sync
{
	/// <summary>
	/// Pure-managed interpolation/extrapolation state and rules for remote client workable/fabricator progress bars.
	/// Handles smooth 60fps progression between host progress packets while freezing cleanly under both
	/// global pause and per-planet pause (<c>WorldTimelineService.IsWorldPaused</c>).
	/// </summary>
	public struct RemoteProgressSample
	{
		public float PercentComplete;
		public float PrevPercentComplete;
		public float UpdateTime;
		public float PrevUpdateTime;
		public bool ShowProgressBar;
		public float WorkTimeRemaining;
		public float PrevWorkTimeRemaining;
		public float WorkTimeTotal;
		public float ExpireAt;
	}

	public static class RemoteProgressInterpolator
	{
		public const float DefaultEntryTtl = 1.5f;
		public const float MaxExtrapolationWindow = 0.75f;
		public const float MinSampleDeltaTime = 0.01f;
		public const float ResetDropThreshold = -0.05f;
		public const float MinExtrapolationSpeed = 0.001f;
		public const float MaxExtrapolationSpeed = 5.0f;

		public static RemoteProgressSample RecordSample(
			bool hasExisting,
			RemoteProgressSample existing,
			float now,
			float percentComplete,
			bool showProgressBar,
			float workTimeRemaining,
			float workTimeTotal,
			float ttl = DefaultEntryTtl)
		{
			float clamped = Clamp01(percentComplete);
			if (hasExisting)
			{
				return new RemoteProgressSample
				{
					PercentComplete = clamped,
					PrevPercentComplete = existing.PercentComplete,
					UpdateTime = now,
					PrevUpdateTime = existing.UpdateTime,
					ShowProgressBar = showProgressBar,
					WorkTimeRemaining = workTimeRemaining,
					PrevWorkTimeRemaining = existing.WorkTimeRemaining,
					WorkTimeTotal = workTimeTotal,
					ExpireAt = now + ttl
				};
			}

			return new RemoteProgressSample
			{
				PercentComplete = clamped,
				PrevPercentComplete = clamped,
				UpdateTime = now,
				PrevUpdateTime = now,
				ShowProgressBar = showProgressBar,
				WorkTimeRemaining = workTimeRemaining,
				PrevWorkTimeRemaining = workTimeRemaining,
				WorkTimeTotal = workTimeTotal,
				ExpireAt = now + ttl
			};
		}

		/// <summary>
		/// Entries on a paused world must not expire while other worlds keep advancing <c>Time.time</c>.
		/// </summary>
		public static bool IsExpired(in RemoteProgressSample sample, float now, bool isGlobalPaused, bool isWorldPaused)
		{
			if (isGlobalPaused || isWorldPaused)
				return false;
			return now > sample.ExpireAt;
		}

		public static float EvaluatePercent(in RemoteProgressSample sample, float now, bool isGlobalPaused, bool isWorldPaused)
		{
			if (isGlobalPaused || isWorldPaused)
				return Clamp01(sample.PercentComplete);

			float elapsedSinceUpdate = now - sample.UpdateTime;
			if (elapsedSinceUpdate < 0f)
				elapsedSinceUpdate = 0f;

			float clampedElapsed = Math.Min(elapsedSinceUpdate, MaxExtrapolationWindow);

			float deltaTime = sample.UpdateTime - sample.PrevUpdateTime;
			if (deltaTime > MinSampleDeltaTime)
			{
				float deltaPercent = sample.PercentComplete - sample.PrevPercentComplete;
				if (deltaPercent < ResetDropThreshold)
					return Clamp01(sample.PercentComplete);
				if (deltaPercent < 0f)
					deltaPercent = 0f;

				float speed = deltaPercent / deltaTime;
				if (speed > MinExtrapolationSpeed)
				{
					speed = Math.Min(speed, MaxExtrapolationSpeed);
					return Clamp01(sample.PercentComplete + speed * clampedElapsed);
				}
			}

			if (sample.WorkTimeTotal > MinSampleDeltaTime && sample.WorkTimeRemaining >= 0f)
			{
				float interpolatedRemaining = Math.Max(0f, sample.WorkTimeRemaining - clampedElapsed);
				float pct = Clamp01(1f - interpolatedRemaining / sample.WorkTimeTotal);
				if (pct < sample.PercentComplete)
					pct = sample.PercentComplete;
				return Clamp01(pct);
			}

			return Clamp01(sample.PercentComplete);
		}

		private static float Clamp01(float value)
		{
			if (float.IsNaN(value) || value <= 0f) return 0f;
			if (value >= 1f) return 1f;
			return value;
		}
	}
}
