#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.ServerMode
{
    public readonly struct SpeedVoter
    {
        public readonly string PlayerKey;
        public readonly string PlayerName;
        public readonly bool HasRunningOwnedHome;
        public readonly bool HasAnyOwnedHome;

        public SpeedVoter(string playerKey, string playerName, bool hasRunningOwnedHome, bool hasAnyOwnedHome)
        {
            PlayerKey = playerKey ?? string.Empty;
            PlayerName = string.IsNullOrWhiteSpace(playerName) ? (playerKey ?? string.Empty) : playerName.Trim();
            HasRunningOwnedHome = hasRunningOwnedHome;
            HasAnyOwnedHome = hasAnyOwnedHome;
        }
    }

    public readonly struct SpeedGovernanceDecision
    {
        public readonly int EffectiveSpeed;
        public readonly string? LimitingPlayerKey;
        public readonly string? LimitingPlayerName;
        public readonly bool WasClamped;
        public readonly bool IsOpOverride;
        public readonly int ActiveVoterCount;
        public readonly DedicatedSpeedPolicy Policy;

        public SpeedGovernanceDecision(
            int effectiveSpeed,
            string? limitingPlayerKey,
            string? limitingPlayerName,
            bool wasClamped,
            bool isOpOverride,
            int activeVoterCount,
            DedicatedSpeedPolicy policy)
        {
            EffectiveSpeed = effectiveSpeed;
            LimitingPlayerKey = limitingPlayerKey;
            LimitingPlayerName = limitingPlayerName;
            WasClamped = wasClamped;
            IsOpOverride = isOpOverride;
            ActiveVoterCount = activeVoterCount;
            Policy = policy;
        }
    }

    /// <summary>
    /// Pure, deterministic A4 multi-player global speed governor.
    /// ONI SpeedControlScreen values: 0 = 1x, 1 = 2x, 2 = 3x.
    /// </summary>
    public sealed class SpeedGovernanceModel
    {
        public const int MinSpeed = 0; // 1x
        public const int MaxSpeed = 2; // 3x

        private readonly Dictionary<string, int> _desiredSpeedByPlayer = new Dictionary<string, int>(StringComparer.Ordinal);
        private int _lockedSpeed;
        private int _lastFreeSpeed;
        private int _defaultDesiredSpeed;

        public DedicatedSpeedPolicy Policy { get; set; } = DedicatedSpeedPolicy.MinActiveRunning;

        public int LockedSpeed
        {
            get => _lockedSpeed;
            set => _lockedSpeed = ClampSpeed(value);
        }

        public int DefaultDesiredSpeed
        {
            get => _defaultDesiredSpeed;
            set => _defaultDesiredSpeed = ClampSpeed(value);
        }

        public int? OpOverrideSpeed { get; private set; }

        public int LastFreeSpeed => _lastFreeSpeed;

        public static int ClampSpeed(int speed)
        {
            if (speed < MinSpeed) return MinSpeed;
            if (speed > MaxSpeed) return MaxSpeed;
            return speed;
        }

        public void SetPlayerDesiredSpeed(string? playerKey, int speed)
        {
            int clamped = ClampSpeed(speed);
            _lastFreeSpeed = clamped;
            if (string.IsNullOrWhiteSpace(playerKey))
                return;
            _desiredSpeedByPlayer[playerKey!.Trim()] = clamped;
        }

        /// <summary>
        /// Seeds a newly ready player's desired speed ONLY when they have not explicitly voted yet,
        /// so joining or reconnecting onto a 2x/3x running server never drags teammates down to 1x
        /// before the newcomer touches any speed control.
        /// </summary>
        public void SeedDesiredSpeedIfUnset(string? playerKey, int speed)
        {
            if (string.IsNullOrWhiteSpace(playerKey))
                return;
            string trimmed = playerKey!.Trim();
            if (!_desiredSpeedByPlayer.ContainsKey(trimmed))
                _desiredSpeedByPlayer[trimmed] = ClampSpeed(speed);
        }

        public bool TryGetPlayerDesiredSpeed(string? playerKey, out int speed)
        {
            speed = _defaultDesiredSpeed;
            if (string.IsNullOrWhiteSpace(playerKey))
                return false;
            return _desiredSpeedByPlayer.TryGetValue(playerKey!.Trim(), out speed);
        }

        public void RemovePlayer(string? playerKey)
        {
            if (string.IsNullOrWhiteSpace(playerKey))
                return;
            _desiredSpeedByPlayer.Remove(playerKey!.Trim());
        }

        public void SetOpOverride(int? speed)
        {
            OpOverrideSpeed = speed.HasValue ? ClampSpeed(speed.Value) : (int?)null;
        }

        public void Reset()
        {
            _desiredSpeedByPlayer.Clear();
            OpOverrideSpeed = null;
            _lastFreeSpeed = _defaultDesiredSpeed;
        }

        public SpeedGovernanceDecision Evaluate(IReadOnlyList<SpeedVoter>? onlineVoters)
        {
            var activeVoters = CollectActiveVoters(onlineVoters);

            if (OpOverrideSpeed.HasValue)
            {
                int forced = OpOverrideSpeed.Value;
                bool clamped = AnyVoterDesiresHigher(activeVoters, forced);
                return new SpeedGovernanceDecision(
                    effectiveSpeed: forced,
                    limitingPlayerKey: null,
                    limitingPlayerName: null,
                    wasClamped: clamped,
                    isOpOverride: true,
                    activeVoterCount: activeVoters.Count,
                    policy: Policy);
            }

            if (Policy == DedicatedSpeedPolicy.Locked)
            {
                bool clamped = AnyVoterDesiresHigher(activeVoters, _lockedSpeed);
                return new SpeedGovernanceDecision(
                    effectiveSpeed: _lockedSpeed,
                    limitingPlayerKey: null,
                    limitingPlayerName: null,
                    wasClamped: clamped,
                    isOpOverride: false,
                    activeVoterCount: activeVoters.Count,
                    policy: Policy);
            }

            if (Policy == DedicatedSpeedPolicy.Free)
            {
                return new SpeedGovernanceDecision(
                    effectiveSpeed: _lastFreeSpeed,
                    limitingPlayerKey: null,
                    limitingPlayerName: null,
                    wasClamped: false,
                    isOpOverride: false,
                    activeVoterCount: activeVoters.Count,
                    policy: Policy);
            }

            // Policy == DedicatedSpeedPolicy.MinActiveRunning
            if (activeVoters.Count == 0)
            {
                return new SpeedGovernanceDecision(
                    effectiveSpeed: _lastFreeSpeed,
                    limitingPlayerKey: null,
                    limitingPlayerName: null,
                    wasClamped: false,
                    isOpOverride: false,
                    activeVoterCount: 0,
                    policy: Policy);
            }

            if (activeVoters.Count == 1)
            {
                int desired = GetDesiredOrDefault(activeVoters[0].PlayerKey);
                return new SpeedGovernanceDecision(
                    effectiveSpeed: desired,
                    limitingPlayerKey: null,
                    limitingPlayerName: null,
                    wasClamped: false,
                    isOpOverride: false,
                    activeVoterCount: 1,
                    policy: Policy);
            }

            int minSpeed = MaxSpeed;
            int maxSpeed = MinSpeed;
            SpeedVoter limiter = activeVoters[0];

            for (int i = 0; i < activeVoters.Count; i++)
            {
                var voter = activeVoters[i];
                int desired = GetDesiredOrDefault(voter.PlayerKey);
                if (desired < minSpeed)
                {
                    minSpeed = desired;
                    limiter = voter;
                }
                else if (i == 0)
                {
                    minSpeed = desired;
                    limiter = voter;
                }

                if (desired > maxSpeed)
                    maxSpeed = desired;
            }

            bool wasClamped = maxSpeed > minSpeed;
            return new SpeedGovernanceDecision(
                effectiveSpeed: minSpeed,
                limitingPlayerKey: wasClamped ? limiter.PlayerKey : null,
                limitingPlayerName: wasClamped ? limiter.PlayerName : null,
                wasClamped: wasClamped,
                isOpOverride: false,
                activeVoterCount: activeVoters.Count,
                policy: Policy);
        }

        private List<SpeedVoter> CollectActiveVoters(IReadOnlyList<SpeedVoter>? onlineVoters)
        {
            var result = new List<SpeedVoter>();
            if (onlineVoters == null || onlineVoters.Count == 0)
                return result;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < onlineVoters.Count; i++)
            {
                var v = onlineVoters[i];
                if (string.IsNullOrWhiteSpace(v.PlayerKey))
                    continue;
                if (v.HasRunningOwnedHome && seen.Add(v.PlayerKey))
                    result.Add(v);
            }

            if (result.Count > 0)
                return result;

            // Fallback: if no claimed home is running, include online players who do not own a claimed home yet.
            for (int i = 0; i < onlineVoters.Count; i++)
            {
                var v = onlineVoters[i];
                if (string.IsNullOrWhiteSpace(v.PlayerKey))
                    continue;
                if (!v.HasAnyOwnedHome && seen.Add(v.PlayerKey))
                    result.Add(v);
            }

            return result;
        }

        private int GetDesiredOrDefault(string playerKey)
        {
            return _desiredSpeedByPlayer.TryGetValue(playerKey, out int desired) ? desired : _defaultDesiredSpeed;
        }

        private bool AnyVoterDesiresHigher(List<SpeedVoter> voters, int cap)
        {
            for (int i = 0; i < voters.Count; i++)
            {
                if (GetDesiredOrDefault(voters[i].PlayerKey) > cap)
                    return true;
            }
            return false;
        }
    }
}
