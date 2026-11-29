using System;
using System.Globalization;

namespace Shared.SharedUniverse
{
    public enum ClaimClientPhase
    {
        /// <summary>No universe info from the host yet (it is sent once the client reports Ready).</summary>
        WaitingForInfo,
        NotSharedUniverse,
        /// <summary>No home yet and at least one world is offered.</summary>
        Choosing,
        /// <summary>No home and nothing to claim (all taken or no printing pods).</summary>
        NothingOffered,
        /// <summary>A claim request is on its way; the host may hold it while other players are joining.</summary>
        Requested,
        HasHome,
    }

    /// <summary>
    /// Client side of the claim exchange (pure): universe info -&gt; choose -&gt; request -&gt; result.
    /// Requests carry a client sequence number; a result answers the pending request only when key and number match.
    /// Every info or result carries the full home list, so the phase is recomputed from the latest snapshot.
    /// </summary>
    public sealed class ClaimClientState
    {
        public const double DefaultTimeoutSeconds = 180;

        private readonly string? _localKey;
        private int _nextRequestId = 1;
        private double _pendingSince;

        public ClaimClientState(string? localKey)
        {
            _localKey = PlayerKey.TryNormalize(localKey, out string? key) ? key : null;
        }

        public ClaimClientPhase Phase { get; private set; } = ClaimClientPhase.WaitingForInfo;
        public UniverseInfo? Info { get; private set; }
        public int HomeWorldId { get; private set; } = -1;
        public int PendingRequestId { get; private set; }
        public int PendingWorldId { get; private set; } = -1;
        public ClaimOutcome? LastOutcome { get; private set; }
        public string LastMessage { get; private set; } = string.Empty;
        public double TimeoutSeconds { get; set; } = DefaultTimeoutSeconds;
        public string? LocalKey => _localKey;

        public void OnInfo(UniverseInfo info)
        {
            Info = info ?? throw new ArgumentNullException(nameof(info));
            Recompute();
        }

        /// <summary>
        /// Validates locally and moves to <see cref="ClaimClientPhase.Requested"/>; the caller sends the packet.
        /// <paramref name="skipLocalChecks"/> (TestHarness "claim ... force") still needs the info, a persistent key and no
        /// pending request, but sends what the host is expected to refuse (a second home, someone else's or an unknown world),
        /// so the host's own refusal and its answer can be tested; the phase is recomputed from the answer's snapshot.
        /// </summary>
        public bool TryBeginRequest(int worldId, double now, out int requestId, out string error, bool skipLocalChecks = false)
        {
            requestId = 0;
            error = string.Empty;
            switch (Phase)
            {
                case ClaimClientPhase.WaitingForInfo:
                    error = "no universe info from the host yet";
                    return false;
                case ClaimClientPhase.NotSharedUniverse:
                    error = "not a shared universe";
                    return false;
                case ClaimClientPhase.HasHome when !skipLocalChecks:
                    error = $"already own home w{HomeWorldId}";
                    return false;
                case ClaimClientPhase.Requested:
                    error = $"request #{PendingRequestId} for w{PendingWorldId} still pending";
                    return false;
            }
            if (_localKey == null || !PlayerKey.IsPersistent(_localKey))
            {
                error = "no persistent player key";
                return false;
            }

            var target = Info!.Find(worldId);
            if (target == null && !skipLocalChecks)
            {
                error = $"w{worldId} is not a home world";
                return false;
            }
            if (target != null && !target.IsOffered && !skipLocalChecks)
            {
                error = target.IsClaimed ? $"w{worldId} belongs to {target.OwnerName}" : $"w{worldId} has no printing pod";
                return false;
            }

            requestId = _nextRequestId++;
            PendingRequestId = requestId;
            PendingWorldId = worldId;
            _pendingSince = now;
            Phase = ClaimClientPhase.Requested;
            return true;
        }

        /// <summary>Applies a broadcast result. Returns true if it answered this client's pending request.</summary>
        public bool OnResult(ClaimResultData result)
        {
            if (result == null)
                throw new ArgumentNullException(nameof(result));
            if (result.Snapshot != null)
                Info = result.Snapshot;

            bool answersPending = Phase == ClaimClientPhase.Requested
                && _localKey != null
                && result.PlayerKey == _localKey
                && result.RequestId == PendingRequestId;
            if (answersPending)
            {
                LastOutcome = result.Outcome;
                LastMessage = result.Message;
                ClearPending();
            }
            Recompute();
            return answersPending;
        }

        /// <summary>Gives up on a request the host never answered. Returns true when it timed out now.</summary>
        public bool Tick(double now)
        {
            if (Phase != ClaimClientPhase.Requested || now - _pendingSince < TimeoutSeconds)
                return false;
            LastOutcome = null;
            LastMessage = $"request #{PendingRequestId} for w{PendingWorldId} timed out";
            ClearPending();
            Recompute();
            return true;
        }

        public string Describe()
        {
            string last = LastOutcome.HasValue ? LastOutcome.Value.ToString() : "-";
            string pending = Phase == ClaimClientPhase.Requested ? $" pending=#{PendingRequestId}:w{PendingWorldId}" : string.Empty;
            return $"phase={Phase} home={HomeWorldId}{pending} last={last}"
                + (LastMessage.Length > 0 ? $" '{LastMessage}'" : string.Empty)
                + " info=" + (Info != null ? Info.Describe() : "none");
        }

        private void ClearPending()
        {
            PendingRequestId = 0;
            PendingWorldId = -1;
            if (Phase == ClaimClientPhase.Requested)
                Phase = ClaimClientPhase.Choosing;
        }

        private void Recompute()
        {
            if (Info == null)
            {
                Phase = ClaimClientPhase.WaitingForInfo;
                return;
            }
            if (!Info.IsSharedUniverse)
            {
                HomeWorldId = -1;
                PendingRequestId = 0;
                PendingWorldId = -1;
                Phase = ClaimClientPhase.NotSharedUniverse;
                return;
            }

            var home = Info.FindHomeOf(_localKey);
            if (home != null)
            {
                HomeWorldId = home.WorldId;
                PendingRequestId = 0;
                PendingWorldId = -1;
                Phase = ClaimClientPhase.HasHome;
                return;
            }

            HomeWorldId = -1;
            if (Phase == ClaimClientPhase.Requested)
                return; // our answer is still coming
            Phase = Info.GetOffered().Count > 0 ? ClaimClientPhase.Choosing : ClaimClientPhase.NothingOffered;
        }
    }

    /// <summary>
    /// Test switch for unattended clients (<c>ONI_TOGETHER_AUTO_CLAIM</c>): "first" (lowest offered home without a colony)
    /// or a world id, optionally followed by ",random" to let the host roll the crew.
    /// </summary>
    public readonly struct AutoClaimSpec
    {
        public const int First = -1;

        public AutoClaimSpec(int worldId, bool randomCrew)
        {
            WorldId = worldId;
            RandomCrew = randomCrew;
        }

        /// <summary><see cref="First"/> or a concrete world id.</summary>
        public int WorldId { get; }
        public bool RandomCrew { get; }

        public static bool TryParse(string? text, out AutoClaimSpec spec)
        {
            spec = default;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            var parts = text!.Split(new[] { ',', '|', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts.Length > 2)
                return false;

            bool random = false;
            if (parts.Length == 2)
            {
                if (!string.Equals(parts[1], "random", StringComparison.OrdinalIgnoreCase))
                    return false;
                random = true;
            }

            if (string.Equals(parts[0], "first", StringComparison.OrdinalIgnoreCase))
            {
                spec = new AutoClaimSpec(First, random);
                return true;
            }
            if (int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int id) && id >= 0)
            {
                spec = new AutoClaimSpec(id, random);
                return true;
            }
            return false;
        }

        /// <summary>The world to claim from <paramref name="info"/>, or -1 when nothing fits.</summary>
        public int ChooseTarget(UniverseInfo? info)
        {
            if (info == null)
                return -1;
            if (WorldId != First)
                return info.Find(WorldId) is HomeWorldInfo home && home.IsOffered ? WorldId : -1;
            return ChooseFirstFresh(info);
        }

        /// <summary>Lowest offered home nobody lives on yet (the start world already has the host's first crew).</summary>
        public static int ChooseFirstFresh(UniverseInfo? info)
        {
            int best = -1;
            if (info == null)
                return best;
            foreach (var home in info.GetOffered())
                if (!home.HasColony && (best < 0 || home.WorldId < best))
                    best = home.WorldId;
            return best;
        }

        public override string ToString() => (WorldId == First ? "first" : WorldId.ToString(CultureInfo.InvariantCulture)) + (RandomCrew ? ",random" : string.Empty);
    }
}
