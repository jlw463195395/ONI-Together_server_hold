using ONI_Together.DebugTools;
using ONI_Together.Patches.GamePatches;
using Shared.Time;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// Client: applies the host's clock samples (GameTimeSyncer SyncVars and WorldCyclePacket) to the local GameClock,
	/// in both directions (see <see cref="ClientClockCorrection"/>; ONI's own SetTime only moves forward).
	/// </summary>
	internal static class ClientClockSync
	{
		internal static readonly ClockHoldBudget Hold = new ClockHoldBudget();
		private static readonly HostClockSampleFilter Filter = new HostClockSampleFilter();

		internal static int Rewinds, Holds, Snaps;
		internal static double LastLeadSeconds;

		internal static string Describe() => $"rewinds={Rewinds} holds={Holds} snaps={Snaps} dropped={Filter.Rejected} lastLead={LastLeadSeconds:0.###}s holdLeft={Hold.Remaining:0.###}s";

		/// <summary>A new GameClock (save loaded, rejoin after a host rollback): forget the previous session's samples.</summary>
		internal static void Reset()
		{
			Hold.Clear();
			Filter.Reset();
			Rewinds = Holds = Snaps = 0;
			LastLeadSeconds = 0;
		}

		internal static void ApplyHostTime(int hostCycle, float hostCycleTime)
		{
			var clock = GameClock.Instance;
			if (clock == null || MultiplayerSession.IsHost)
				return;
			if (!Filter.Accept(hostCycle, hostCycleTime, Shared.Time.MonotonicClock.Seconds))
				return;

			var correction = ClientClockCorrection.Decide(hostCycle, hostCycleTime, clock.GetCycle(), clock.GetTimeSinceStartOfCycle());
			LastLeadSeconds = ClientClockCorrection.Total(clock.GetCycle(), clock.GetTimeSinceStartOfCycle()) - ClientClockCorrection.Total(hostCycle, hostCycleTime);
			Shared.Sync.MotionStats.RecordClockLead(LastLeadSeconds);
			Hold.Apply(correction);
			switch (correction.Kind)
			{
				case ClockCorrectionKind.SnapForward:
				case ClockCorrectionKind.Nudge:
					if (correction.Kind == ClockCorrectionKind.SnapForward) { Snaps++; Shared.Sync.MotionStats.ClockSnaps++; }
					GameClockPatch.allowAddTimeForSetTime = true;
					try { clock.SetTime((float)correction.TargetTime); }
					finally { GameClockPatch.allowAddTimeForSetTime = false; }
					break;
				case ClockCorrectionKind.Rewind:
					Rewind(clock, correction.TargetCycle, correction.TargetCycleTime);
					break;
				case ClockCorrectionKind.Hold:
					Holds++;
					Shared.Sync.MotionStats.ClockHolds++;
					break;
			}
		}

		/// <summary>
		/// Sets the cycle and time of day straight back to the host's. No new-cycle or schedule-block events are fired
		/// (they already fired when the client passed that time); the night flag follows the new time of day.
		/// </summary>
		private static void Rewind(GameClock clock, int cycle, float timeOfDay)
		{
			Rewinds++;
			Shared.Sync.MotionStats.ClockRewinds++;
			if (Rewinds <= 5 || Rewinds % 100 == 0)
				DebugConsole.LogWarning($"[ClientClockSync] Clock {LastLeadSeconds:0.##}s ahead of the host: rewound to cycle {cycle} at {timeOfDay:0.##}s (rewinds={Rewinds})");
			clock.cycle = cycle;
			clock.timeSinceStartOfCycle = timeOfDay;
			clock.isNight = clock.IsNighttime();
		}

		/// <summary>GameClock.AddTime prefix on clients: the part of <paramref name="dt"/> the clock may advance by.</summary>
		internal static float Spend(float dt) => Hold.Consume(dt);
	}
}
