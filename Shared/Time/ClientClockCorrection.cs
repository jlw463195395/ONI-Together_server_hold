using System;

namespace Shared.Time
{
    public enum ClockCorrectionKind
    {
        /// <summary>Within the dead band: nothing to do.</summary>
        None,

        /// <summary>Slightly behind: move halfway to the host (GameClock.SetTime, forward only).</summary>
        Nudge,

        /// <summary>Clearly behind (or an older cycle): jump to the host time (GameClock.SetTime, forward only).</summary>
        SnapForward,

        /// <summary>Clearly ahead: set the cycle and the time of day back to the host's at once (no events replayed).</summary>
        Rewind,

        /// <summary>Slightly ahead: let the local clock stand still for <see cref="ClockCorrection.HoldSeconds"/>.</summary>
        Hold,
    }

    public readonly struct ClockCorrection
    {
        public readonly ClockCorrectionKind Kind;

        /// <summary>Nudge / SnapForward: the total time (cycle * 600 + time of day) to move forward to.</summary>
        public readonly double TargetTime;

        /// <summary>Rewind: the host's cycle and time of day.</summary>
        public readonly int TargetCycle;
        public readonly float TargetCycleTime;

        /// <summary>Hold: how far the client is ahead (game seconds its clock has to give back).</summary>
        public readonly float HoldSeconds;

        public ClockCorrection(ClockCorrectionKind kind, double targetTime, int targetCycle, float targetCycleTime, float holdSeconds)
        {
            Kind = kind;
            TargetTime = targetTime;
            TargetCycle = targetCycle;
            TargetCycleTime = targetCycleTime;
            HoldSeconds = holdSeconds;
        }

        public override string ToString() => Kind + " target=" + TargetTime.ToString("0.###") + " cycle=" + TargetCycle + "/" + TargetCycleTime.ToString("0.###") + " hold=" + HoldSeconds.ToString("0.###");
    }

    /// <summary>
    /// How a client brings its GameClock to the host's (cycle, time of day) samples.
    /// <para>
    /// ONI's <c>GameClock.SetTime</c> only moves forward (<c>dt = Max(new - now, 0)</c>), so the old correction never
    /// pulled an ahead client back: every lead it picked up (a pause or speed change arriving one latency late, a host
    /// frame clamped by Unity's maximum delta time, a local hitch) was kept, and the leads added up. Snapshot c366
    /// (cycle 366, all three paused): host 219689.5 s, the LAN client 125.0 s ahead, the public client 161.7 s ahead,
    /// although both held the host's last sample (cycle 366, 89.383 s). An ahead client is now pulled back: rewound at
    /// once past <see cref="RewindSeconds"/> within the host's cycle (or past <see cref="CrossCycleRewindSeconds"/>
    /// across cycles), otherwise held still until the host has caught up.
    /// </para>
    /// </summary>
    public static class ClientClockCorrection
    {
        public const double CycleSeconds = 600.0;

        /// <summary>Behind by more than this: jump forward (the old threshold).</summary>
        public const double SnapForwardSeconds = 1.0;

        /// <summary>Within this either way: leave the clock alone (the old dead band).</summary>
        public const double DeadbandSeconds = 0.05;

        /// <summary>Ahead by more than this within the host's cycle: rewind the time of day at once.</summary>
        public const double RewindSeconds = 2.0;

        /// <summary>
        /// Ahead into a later cycle by more than this: rewind the cycle too. Below it the clock holds still instead,
        /// so the new-cycle event a client already fired is not fired again for a lead of a few seconds.
        /// </summary>
        public const double CrossCycleRewindSeconds = 30.0;

        public static double Total(int cycle, float timeOfDay) => cycle * CycleSeconds + timeOfDay;

        public static ClockCorrection Decide(int hostCycle, float hostCycleTime, int clientCycle, float clientCycleTime)
        {
            double host = Total(hostCycle, hostCycleTime);
            double client = Total(clientCycle, clientCycleTime);
            double behind = host - client;

            if (behind > SnapForwardSeconds || (clientCycle < hostCycle && behind > 0))
                return new ClockCorrection(ClockCorrectionKind.SnapForward, host, hostCycle, hostCycleTime, 0f);
            if (behind > DeadbandSeconds)
                return new ClockCorrection(ClockCorrectionKind.Nudge, client + behind * 0.5, hostCycle, hostCycleTime, 0f);
            if (behind >= -DeadbandSeconds)
                return new ClockCorrection(ClockCorrectionKind.None, client, clientCycle, clientCycleTime, 0f);

            double lead = -behind;
            bool sameCycle = clientCycle == hostCycle;
            if ((sameCycle && lead > RewindSeconds) || (!sameCycle && lead > CrossCycleRewindSeconds))
                return new ClockCorrection(ClockCorrectionKind.Rewind, host, hostCycle, Math.Max(0f, hostCycleTime), 0f);
            return new ClockCorrection(ClockCorrectionKind.Hold, client, clientCycle, clientCycleTime, (float)lead);
        }
    }

    /// <summary>
    /// Drops host clock samples that cannot be current, now that a sample can also move the client clock back.
    /// <para>
    /// Two streams carry samples (GameTimeSyncer SyncVars every 0.2-0.5 s, WorldCyclePacket every 0.2-1 s), mostly
    /// unreliable, so an older sample can arrive after a newer one; and the SyncVar pair arrives as two packets
    /// (the cycle reliable, the time of day unreliable), so right at a new cycle one sample may pair the new cycle with
    /// the old time of day (600 s ahead) or the other way round (600 s behind). A sample behind the newest accepted
    /// one, or further ahead than the host can have run since (<see cref="MaxGameSecondsPerRealSecond"/> plus
    /// <see cref="SlackSeconds"/>), is dropped; <see cref="AcceptAfterRejections"/> rejections in a row are taken as a
    /// real change (a host that went back without the client reloading).
    /// </para>
    /// </summary>
    public sealed class HostClockSampleFilter
    {
        public const double MaxGameSecondsPerRealSecond = 10.0;
        public const double SlackSeconds = 30.0;
        public const int AcceptAfterRejections = 5;

        private bool _has;
        private double _lastTotal;
        private double _lastReal;
        private int _rejected;

        public int Rejected { get; private set; }

        public void Reset()
        {
            _has = false;
            _rejected = 0;
        }

        public bool Accept(int cycle, float timeOfDay, double realSeconds)
        {
            if (cycle < 0 || float.IsNaN(timeOfDay) || timeOfDay < 0f || timeOfDay > ClientClockCorrection.CycleSeconds + 1.0)
            {
                Rejected++;
                return false;
            }

            double total = ClientClockCorrection.Total(cycle, timeOfDay);
            if (_has && _rejected < AcceptAfterRejections - 1)
            {
                double delta = total - _lastTotal;
                double elapsed = Math.Max(0.0, realSeconds - _lastReal);
                if (delta < 0.0 || delta > elapsed * MaxGameSecondsPerRealSecond + SlackSeconds)
                {
                    _rejected++;
                    Rejected++;
                    return false;
                }
            }

            _has = true;
            _rejected = 0;
            _lastTotal = total;
            _lastReal = realSeconds;
            return true;
        }
    }

    /// <summary>
    /// Game seconds the client clock still owes the host (a <see cref="ClockCorrectionKind.Hold"/>): GameClock.AddTime
    /// spends them before the clock moves on. Each host sample replaces the debt (it is a fresh measurement), and
    /// anything but a hold clears it.
    /// </summary>
    public sealed class ClockHoldBudget
    {
        /// <summary>A hold never freezes the clock longer than this (a larger lead is rewound instead).</summary>
        public const float MaxHoldSeconds = 60f;

        public float Remaining { get; private set; }

        public void Apply(in ClockCorrection correction)
        {
            Remaining = correction.Kind == ClockCorrectionKind.Hold ? Math.Min(MaxHoldSeconds, Math.Max(0f, correction.HoldSeconds)) : 0f;
        }

        public void Clear() => Remaining = 0f;

        /// <summary>The part of <paramref name="dt"/> the clock may still advance by.</summary>
        public float Consume(float dt)
        {
            if (Remaining <= 0f || !(dt > 0f))
                return dt;
            float take = Math.Min(dt, Remaining);
            Remaining -= take;
            return dt - take;
        }
    }
}
