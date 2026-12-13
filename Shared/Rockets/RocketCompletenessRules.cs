using System;
using System.Collections.Generic;

namespace Shared.Rockets
{
	public readonly struct EscapePodEntry
	{
		public readonly int MinionNetId;
		public readonly int PodNetId;
		public readonly int DestR;
		public readonly int DestQ;

		public EscapePodEntry(int minionNetId, int podNetId, int destR, int destQ)
		{
			MinionNetId = minionNetId;
			PodNetId = podNetId;
			DestR = destR;
			DestQ = destQ;
		}
	}

	public static class EscapePodBatchCodec
	{
		public const int IntsPerPod = 4;
		public const int MaxPodsPerBatch = 64;

		public static int[] Pack(IReadOnlyList<EscapePodEntry> entries)
		{
			if (entries == null || entries.Count == 0)
				return Array.Empty<int>();

			int count = Math.Min(entries.Count, MaxPodsPerBatch);
			var packed = new int[count * IntsPerPod];
			for (int i = 0; i < count; i++)
			{
				var e = entries[i];
				int o = i * IntsPerPod;
				packed[o] = e.MinionNetId;
				packed[o + 1] = e.PodNetId;
				packed[o + 2] = e.DestR;
				packed[o + 3] = e.DestQ;
			}
			return packed;
		}

		public static List<EscapePodEntry> Unpack(int[] packed)
		{
			var list = new List<EscapePodEntry>();
			if (packed == null || packed.Length < IntsPerPod)
				return list;

			int count = Math.Min(packed.Length / IntsPerPod, MaxPodsPerBatch);
			for (int i = 0; i < count; i++)
			{
				int o = i * IntsPerPod;
				int minionNetId = packed[o];
				int podNetId = packed[o + 1];
				if (minionNetId == 0 || podNetId == 0)
					continue;
				list.Add(new EscapePodEntry(minionNetId, podNetId, packed[o + 2], packed[o + 3]));
			}
			return list;
		}
	}

	public static class SpacecraftClockRules
	{
		public const float ClockStepSeconds = 6f;

		// Mirrors Spacecraft.MissionState: Grounded=0, Launching=1, Underway=2, WaitingToLand=3, Landing=4, Destroyed=5
		public static bool IsAirborne(int missionState) => missionState == 1 || missionState == 2;

		public static bool ShouldClientLaunch(int hostMissionState, int localMissionState)
			=> IsAirborne(hostMissionState) && !IsAirborne(localMissionState) && localMissionState == 0;

		public static bool ShouldClientComplete(int hostMissionState, int localMissionState)
			=> !IsAirborne(hostMissionState) && IsAirborne(localMissionState);

		public static float QuantizeBoostSeconds(float secondsRemaining)
		{
			if (float.IsNaN(secondsRemaining) || float.IsInfinity(secondsRemaining) || secondsRemaining <= 0f)
				return 0f;
			return (float)(Math.Ceiling(secondsRemaining / ClockStepSeconds) * ClockStepSeconds);
		}
	}

	public static class PayloadRouteRules
	{
		public const int NoHex = int.MinValue;
		public const float LandXSnapTolerance = 0.01f;

		public static bool HasValidHex(int r, int q) => r != NoHex && q != NoHex;

		public static float SanitizeTakeoffVelocity(float velocity)
		{
			if (float.IsNaN(velocity) || float.IsInfinity(velocity) || velocity < 0f)
				return 0f;
			return velocity;
		}

		public static bool ShouldSnapLandX(float currentX, float hostLandX)
		{
			if (hostLandX < 0f || float.IsNaN(hostLandX) || float.IsInfinity(hostLandX))
				return false;
			return Math.Abs(currentX - hostLandX) > LandXSnapTolerance;
		}

		/// <summary>
		/// True when a grounded client payload should begin an active host-directed launch/travel route.
		/// Works identically for live-spawned and save-loaded payloads while ignoring already-landed payloads.
		/// </summary>
		public static bool ShouldClientStartRoute(bool routeTaken, int toR, int toQ, float hostLandX, bool isGrounded)
		{
			return !routeTaken
				&& isGrounded
				&& HasValidHex(toR, toQ)
				&& (hostLandX < 0f || float.IsNaN(hostLandX));
		}
	}
}
