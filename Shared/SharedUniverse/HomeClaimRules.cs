using System;
using System.Collections.Generic;
using System.IO;

namespace Shared.SharedUniverse
{
    /// <summary>Answer to a claim request. Values are on the wire (<see cref="ClaimResultData"/>); only append.</summary>
    public enum ClaimOutcome : byte
    {
        /// <summary>Home claimed and its starting crew printed at the world's printing pod.</summary>
        Claimed = 0,
        /// <summary>Home claimed; it was founded before and duplicants still live there, so the claimer took over that colony (no new crew).</summary>
        ClaimedExistingColony = 1,
        AlreadyYours = 2,
        InvalidPlayer = 3,
        NotClaimable = 4,
        TakenByOther = 5,
        AlreadyHasHome = 6,
        NotSharedUniverse = 7,
        /// <summary>The host has no persistent key for the sender's connection (handshake missing).</summary>
        UnknownPlayer = 8,
        NoPrintingPod = 9,
        /// <summary>Neither "random" nor 1..<see cref="HomeClaimRules.MaxStartingCrew"/> chosen duplicants.</summary>
        InvalidCrew = 10,
        /// <summary>Printing the crew failed; the claim was rolled back.</summary>
        SpawnFailed = 11,
        /// <summary>The request waited too long while other players were joining and was dropped.</summary>
        Expired = 12,
    }

    public static class ClaimOutcomes
    {
        /// <summary>The claimer owns the world afterwards.</summary>
        public static bool IsAccepted(ClaimOutcome outcome)
        {
            return outcome == ClaimOutcome.Claimed || outcome == ClaimOutcome.ClaimedExistingColony || outcome == ClaimOutcome.AlreadyYours;
        }

        public static bool IsDefined(byte value) => value <= (byte)ClaimOutcome.Expired;

        public static ClaimOutcome FromClaimResult(ClaimResult result)
        {
            switch (result)
            {
                case ClaimResult.Claimed: return ClaimOutcome.Claimed;
                case ClaimResult.AlreadyYours: return ClaimOutcome.AlreadyYours;
                case ClaimResult.InvalidPlayer: return ClaimOutcome.InvalidPlayer;
                case ClaimResult.NotClaimable: return ClaimOutcome.NotClaimable;
                case ClaimResult.TakenByOther: return ClaimOutcome.TakenByOther;
                case ClaimResult.AlreadyHasHome: return ClaimOutcome.AlreadyHasHome;
                default: throw new ArgumentOutOfRangeException(nameof(result), result, null);
            }
        }

        public static string Describe(ClaimOutcome outcome)
        {
            switch (outcome)
            {
                case ClaimOutcome.Claimed: return "claimed, starting crew printed";
                case ClaimOutcome.ClaimedExistingColony: return "claimed, took over the colony living there";
                case ClaimOutcome.AlreadyYours: return "already your home";
                case ClaimOutcome.InvalidPlayer: return "this player cannot own a home (no persistent player key)";
                case ClaimOutcome.NotClaimable: return "not one of the universe's home worlds";
                case ClaimOutcome.TakenByOther: return "another player owns this world";
                case ClaimOutcome.AlreadyHasHome: return "you already have a home";
                case ClaimOutcome.NotSharedUniverse: return "this save is not a shared universe";
                case ClaimOutcome.UnknownPlayer: return "the host does not know this connection yet";
                case ClaimOutcome.NoPrintingPod: return "the world has no printing pod";
                case ClaimOutcome.InvalidCrew: return "send 'random' or 1-" + HomeClaimRules.MaxStartingCrew + " duplicants";
                case ClaimOutcome.SpawnFailed: return "printing the crew failed";
                case ClaimOutcome.Expired: return "the request expired while players were joining";
                default: return outcome.ToString();
            }
        }
    }

    public readonly struct ClaimDecision
    {
        public ClaimDecision(ClaimOutcome outcome, string? key)
        {
            Outcome = outcome;
            Key = key;
        }

        public ClaimOutcome Outcome { get; }
        /// <summary>The normalized key the claim is for (null when the key itself was unusable).</summary>
        public string? Key { get; }
        /// <summary>Commit with <see cref="HomeWorldClaims.TryClaim"/>.</summary>
        public bool Commit => Outcome == ClaimOutcome.Claimed || Outcome == ClaimOutcome.ClaimedExistingColony;
        /// <summary>Print the starting crew after committing.</summary>
        public bool SpawnCrew => Outcome == ClaimOutcome.Claimed;
    }

    /// <summary>Host-side validation of a claim request (pure; does not change the claims).</summary>
    public static class HomeClaimRules
    {
        /// <summary>Vanilla starts with three duplicants (<c>CharacterSelectionController.numberOfDuplicantOptions</c>).</summary>
        public const int MaxStartingCrew = 3;
        /// <summary>Upper bound a packet may announce, so a garbled count cannot allocate much.</summary>
        public const int MaxCrewOnWire = 8;

        /// <param name="world">Game facts for <paramref name="worldId"/>, null when the world does not exist.</param>
        /// <param name="chosenCrewCount">Duplicants the claimer picked; ignored when <paramref name="randomCrew"/>.</param>
        public static ClaimDecision Evaluate(bool isSharedUniverse, HomeWorldClaims? claims, string? playerKey, int worldId,
            HomeWorldFacts? world, bool randomCrew, int chosenCrewCount)
        {
            if (!isSharedUniverse || claims == null)
                return new ClaimDecision(ClaimOutcome.NotSharedUniverse, null);
            if (string.IsNullOrWhiteSpace(playerKey))
                return new ClaimDecision(ClaimOutcome.UnknownPlayer, null);
            if (!PlayerKey.TryNormalize(playerKey, out string? key) || !PlayerKey.IsPersistent(key))
                return new ClaimDecision(ClaimOutcome.InvalidPlayer, null);

            ClaimResult check = claims.CheckClaim(key, worldId);
            if (check != ClaimResult.Claimed)
                return new ClaimDecision(ClaimOutcomes.FromClaimResult(check), key);
            if (world == null || !world.Value.HasPrintingPod)
                return new ClaimDecision(ClaimOutcome.NoPrintingPod, key);
            if (world.Value.HasColony)
                return new ClaimDecision(ClaimOutcome.ClaimedExistingColony, key);
            if (!randomCrew && (chosenCrewCount < 1 || chosenCrewCount > MaxStartingCrew))
                return new ClaimDecision(ClaimOutcome.InvalidCrew, key);
            return new ClaimDecision(ClaimOutcome.Claimed, key);
        }
    }

    /// <summary>A chosen duplicant as far as the crew rules care.</summary>
    public readonly struct CrewCandidate
    {
        public CrewCandidate(string? personalityId, bool personalityKnown, bool isBionic)
        {
            PersonalityId = personalityId ?? string.Empty;
            PersonalityKnown = personalityKnown;
            IsBionic = isBionic;
        }

        public string PersonalityId { get; }
        public bool PersonalityKnown { get; }
        public bool IsBionic { get; }
    }

    /// <summary>The validity rules of the vanilla starting-duplicant picker (<c>CharacterContainer.IsCharacterInvalid</c>), pure.</summary>
    public static class StartingCrewRules
    {
        /// <summary>
        /// Indices of chosen duplicants the host re-rolls: unknown personality, a personality repeated within the crew,
        /// or a non-bionic personality already alive somewhere in the universe (vanilla never prints a second one).
        /// </summary>
        public static List<int> FindRerolls(IReadOnlyList<CrewCandidate> crew, ICollection<string>? livePersonalityIds)
        {
            var rerolls = new List<int>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < crew.Count; i++)
            {
                var c = crew[i];
                bool bad = !c.PersonalityKnown
                    || c.PersonalityId.Length == 0
                    || !seen.Add(c.PersonalityId)
                    || (!c.IsBionic && IsAlive(livePersonalityIds, c.PersonalityId));
                if (bad)
                    rerolls.Add(i);
            }
            return rerolls;
        }

        /// <summary>Whether a freshly rolled duplicant may join a crew that already uses <paramref name="taken"/>.</summary>
        public static bool AcceptsRoll(CrewCandidate roll, ICollection<string> taken, ICollection<string>? livePersonalityIds)
        {
            if (!roll.PersonalityKnown || roll.PersonalityId.Length == 0)
                return false;
            foreach (string id in taken)
                if (string.Equals(id, roll.PersonalityId, StringComparison.OrdinalIgnoreCase))
                    return false;
            return roll.IsBionic || !IsAlive(livePersonalityIds, roll.PersonalityId);
        }

        /// <summary>Vanilla gives every non-bionic starter on an aquatic start world the swimming skill (<c>MinionSelectScreen.EnsureSwimmingSkill</c>).</summary>
        public static bool NeedsSwimming(IEnumerable<string>? worldTags, bool isBionic)
        {
            if (isBionic || worldTags == null)
                return false;
            foreach (string tag in worldTags)
                if (string.Equals(tag, "Aquatic", StringComparison.Ordinal))
                    return true;
            return false;
        }

        private static bool IsAlive(ICollection<string>? live, string id)
        {
            if (live == null)
                return false;
            foreach (string l in live)
                if (string.Equals(l, id, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    /// <summary>Host -&gt; everyone: the answer to one claim request plus the universe as it is afterwards.</summary>
    public sealed class ClaimResultData
    {
        public int RequestId;
        public string PlayerKey = string.Empty;
        public string PlayerName = string.Empty;
        public int WorldId = -1;
        public ClaimOutcome Outcome;
        public int CrewSpawned;
        /// <summary>Chosen duplicants the host re-rolled (unknown or duplicate personality).</summary>
        public int CrewReplaced;
        public string Message = string.Empty;
        public UniverseInfo Snapshot = new UniverseInfo();

        public void Write(BinaryWriter writer)
        {
            writer.Write(RequestId);
            writer.Write(PlayerKey ?? string.Empty);
            writer.Write(UniverseInfo.Clip(PlayerName));
            writer.Write(WorldId);
            writer.Write((byte)Outcome);
            writer.Write(CrewSpawned);
            writer.Write(CrewReplaced);
            writer.Write(UniverseInfo.Clip(Message));
            (Snapshot ?? new UniverseInfo()).Write(writer);
        }

        public static ClaimResultData Read(BinaryReader reader)
        {
            var data = new ClaimResultData
            {
                RequestId = reader.ReadInt32(),
            };
            string key = reader.ReadString();
            data.PlayerKey = Shared.SharedUniverse.PlayerKey.TryNormalize(key, out string? normalized) ? normalized : string.Empty;
            data.PlayerName = UniverseInfo.Clip(reader.ReadString());
            data.WorldId = reader.ReadInt32();
            byte outcome = reader.ReadByte();
            if (!ClaimOutcomes.IsDefined(outcome))
                throw new InvalidDataException($"unknown claim outcome {outcome}");
            data.Outcome = (ClaimOutcome)outcome;
            data.CrewSpawned = Math.Max(0, reader.ReadInt32());
            data.CrewReplaced = Math.Max(0, reader.ReadInt32());
            data.Message = UniverseInfo.Clip(reader.ReadString());
            data.Snapshot = UniverseInfo.Read(reader);
            return data;
        }

        public string Describe()
        {
            return $"#{RequestId} {Shared.SharedUniverse.PlayerKey.Abbreviate(PlayerKey)}({PlayerName}) w{WorldId} {Outcome} crew={CrewSpawned} replaced={CrewReplaced}"
                + (Message.Length > 0 ? $" '{Message}'" : string.Empty);
        }
    }
}
