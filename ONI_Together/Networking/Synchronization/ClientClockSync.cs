using ONI_Together.DebugTools;
using ONI_Together.Patches.GamePatches;
using Shared.Sync;
using Shared.Time;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// Client: applies the host's clock samples (GameTimeSyncer SyncVars and WorldCyclePacket) to the local GameClock.
	/// Since perf/motion (A-F8) by <see cref="ClientClockSlew"/>: the clock runs at most a short while past the last sample
	/// and closes small errors by running 0.5-1.5x, instead of rewinding past a 2 s lead and freezing below it; only a far
	/// lag (5 s) jumps forward and a far lead (30 s, a host rollback) is set back.
	/// </summary>
	internal static class ClientClockSync
	{
		/// <summary>Kept for the old freeze rule's tests; no longer fed (the slew replaced it).</summary>
		internal static readonly ClockHoldBudget Hold = new ClockHoldBudget();
		internal static readonly ClientClockSlew Slew = new ClientClockSlew();
		private static readonly HostClockSampleFilter Filter = new HostClockSampleFilter();

		internal static int Rewinds, Holds, Snaps;
		internal static long SlewFrames, StallFrames;
		internal static double LastLeadSeconds, MaxAbsLeadSeconds;
		private static double _lastRewindLog = double.NegativeInfinity;
		private static int _rewindsSinceLog;

		internal static string Describe() =>
			$"rewinds={Rewinds} holds={Holds} snaps={Snaps} slewFrames={SlewFrames} stallFrames={StallFrames} dropped={Filter.Rejected} lastLead={LastLeadSeconds:0.###}s maxLead={MaxAbsLeadSeconds:0.###}s stallAfter={Slew.StallAfterSeconds:0.###}s";

		/// <summary>A new GameClock (save loaded, rejoin after a host rollback): forget the previous session's samples.</summary>
		internal static void Reset()
		{
			Hold.Clear();
			Slew.Reset();
			Filter.Reset();
			Rewinds = Holds = Snaps = 0;
			SlewFrames = StallFrames = 0;
			LastLeadSeconds = MaxAbsLeadSeconds = 0;
			_lastRewindLog = double.NegativeInfinity;
			_rewindsSinceLog = 0;
		}

		/// <summary>Real time the sample was taken on the host: its arrival minus half the round trip.</summary>
		private static double SampleRealSeconds() =>
			MonotonicClock.Seconds - EntitySyncCounters.RttHalfMs / 1000.0;

		internal static void ApplyHostTime(int hostCycle, float hostCycleTime)
		{
			var clock = GameClock.Instance;
			if (clock == null || MultiplayerSession.IsHost)
				return;
			if (!Filter.Accept(hostCycle, hostCycleTime, MonotonicClock.Seconds))
				return;

			double host = ClientClockCorrection.Total(hostCycle, hostCycleTime);
			double client = ClientClockCorrection.Total(clock.GetCycle(), clock.GetTimeSinceStartOfCycle());
			LastLeadSeconds = client - host;
			if (System.Math.Abs(LastLeadSeconds) > MaxAbsLeadSeconds) MaxAbsLeadSeconds = System.Math.Abs(LastLeadSeconds);
			MotionStats.RecordClockLead(LastLeadSeconds);

			switch (Slew.OnSample(host, SampleRealSeconds(), client))
			{
				case ClockStepKind.SnapForward:
					Snaps++;
					MotionStats.ClockSnaps++;
					GameClockPatch.allowAddTimeForSetTime = true;
					try { clock.SetTime((float)host); }
					finally { GameClockPatch.allowAddTimeForSetTime = false; }
					break;
				case ClockStepKind.Rewind:
					Rewind(clock, hostCycle, System.Math.Max(0f, hostCycleTime));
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
			MotionStats.ClockRewinds++;
			_rewindsSinceLog++;
			double now = MonotonicClock.Seconds;
			if (now - _lastRewindLog >= 60.0)
			{
				DebugConsole.LogWarning($"[ClientClockSync] Clock {LastLeadSeconds:0.##}s ahead of the host: rewound to cycle {cycle} at {timeOfDay:0.##}s (rewinds={Rewinds}, {_rewindsSinceLog} since the last line)");
				_lastRewindLog = now;
				_rewindsSinceLog = 0;
			}
			clock.cycle = cycle;
			clock.timeSinceStartOfCycle = timeOfDay;
			clock.isNight = clock.IsNighttime();
		}

		/// <summary>GameClock.AddTime prefix on clients: the dt the clock advances by (slewed, held while the host stalls).</summary>
		internal static float Spend(GameClock clock, float dt)
		{
			if (clock == null || !Slew.HasSample)
				return dt;
			double client = ClientClockCorrection.Total(clock.GetCycle(), clock.GetTimeSinceStartOfCycle());
			float next = Slew.Adjust(dt, MonotonicClock.Seconds, client, UnityEngine.Time.timeScale, out bool stalled);
			if (stalled)
			{
				StallFrames++;
				MotionStats.ClockStallFrames++;
			}
			else if (next != dt)
			{
				SlewFrames++;
				MotionStats.ClockSlewFrames++;
				MotionStats.ClockSlewSeconds += System.Math.Abs(next - dt);
			}
			return next;
		}
	}
}
