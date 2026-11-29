using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Persisted form of the universe state as parallel lists, which ONI's KSerialization stores natively
    /// (pure; the KMonoBehaviour <c>SharedUniverseState</c> copies these lists into its [Serialize] fields).
    /// Index i of <see cref="PlayerKeys"/>, <see cref="PlayerNames"/> and <see cref="HomeWorldIds"/> describe one player;
    /// a home of -1 means "no home".
    /// </summary>
    public sealed class UniverseSaveData
    {
        /// <summary>2: <see cref="FoundedWorldIds"/> (claim flow). Version 1 saves simply have none.</summary>
        public const int CurrentVersion = 2;

        public int Version = CurrentVersion;
        public List<string> PlayerKeys = new List<string>();
        public List<string> PlayerNames = new List<string>();
        public List<int> HomeWorldIds = new List<int>();
        public List<int> ClaimableWorldIds = new List<int>();
        /// <summary>True once the host has scanned the cluster for claimable homes (so an empty list means "none").</summary>
        public bool ClaimableResolved;
        /// <summary>Homes whose starting crew was printed by a claim (the start world counts as founded without being listed).</summary>
        public List<int> FoundedWorldIds = new List<int>();
    }

    /// <summary>Universe state of one save: known players plus home claims (pure).</summary>
    public sealed class UniverseState
    {
        private readonly SortedSet<int> _founded = new SortedSet<int>();

        public PlayerRegistry Players { get; } = new PlayerRegistry();
        public HomeWorldClaims Claims { get; private set; } = new HomeWorldClaims(new int[0]);
        public bool ClaimableResolved { get; private set; }

        /// <summary>
        /// A claim printed this home's starting crew. Later claims of a founded home take over the colony living there
        /// instead of printing another crew; duplicants merely visiting an unfounded home do not count.
        /// </summary>
        public bool MarkFounded(int worldId) => worldId >= 0 && _founded.Add(worldId);

        public bool IsFounded(int worldId) => _founded.Contains(worldId);

        public List<int> GetFoundedWorlds() => new List<int>(_founded);

        /// <summary>Sets the claimable homes once the cluster is known; claims on worlds that stay claimable are kept.</summary>
        public List<string> SetClaimableWorlds(IEnumerable<int> worldIds)
        {
            var previous = Claims.GetClaims();
            Claims = new HomeWorldClaims(worldIds);
            ClaimableResolved = true;
            var kept = new List<KeyValuePair<string, int>>(previous.Count);
            foreach (var claim in previous)
                kept.Add(new KeyValuePair<string, int>(claim.Value, claim.Key));
            return Claims.Import(kept);
        }

        public UniverseSaveData Capture()
        {
            var data = new UniverseSaveData
            {
                ClaimableWorldIds = Claims.GetClaimableWorlds(),
                ClaimableResolved = ClaimableResolved,
                FoundedWorldIds = GetFoundedWorlds(),
            };

            var listed = new HashSet<string>();
            foreach (var player in Players.Snapshot())
            {
                if (!PlayerKey.IsPersistent(player.Key))
                    continue; // conn: fallbacks are session-only
                listed.Add(player.Key);
                data.PlayerKeys.Add(player.Key);
                data.PlayerNames.Add(player.DisplayName);
                data.HomeWorldIds.Add(Claims.TryGetHome(player.Key, out int home) ? home : -1);
            }

            // A claim whose player was forgotten still has to survive the save.
            foreach (var claim in Claims.GetClaims())
            {
                if (listed.Contains(claim.Value))
                    continue;
                data.PlayerKeys.Add(claim.Value);
                data.PlayerNames.Add(PlayerRegistry.DefaultDisplayName);
                data.HomeWorldIds.Add(claim.Key);
            }

            return data;
        }

        /// <summary>
        /// Replaces this state with <paramref name="data"/>. Tolerates hand-edited or truncated lists:
        /// returns one warning per dropped entry instead of throwing.
        /// </summary>
        public List<string> Restore(UniverseSaveData data)
        {
            var warnings = new List<string>();
            Players.Clear();
            _founded.Clear();
            Claims = new HomeWorldClaims(data?.ClaimableWorldIds ?? new List<int>());
            ClaimableResolved = data != null && data.ClaimableResolved;
            if (data == null)
                return warnings;

            foreach (int id in data.FoundedWorldIds ?? new List<int>())
                if (!MarkFounded(id))
                    warnings.Add($"dropped founded world entry {id} (negative or repeated)");

            if (data.Version > UniverseSaveData.CurrentVersion)
                warnings.Add($"universe data version {data.Version} is newer than {UniverseSaveData.CurrentVersion}; reading known fields only");

            var keys = data.PlayerKeys ?? new List<string>();
            var names = data.PlayerNames ?? new List<string>();
            var homes = data.HomeWorldIds ?? new List<int>();
            if (names.Count != keys.Count || homes.Count != keys.Count)
                warnings.Add($"player lists differ in length (keys={keys.Count} names={names.Count} homes={homes.Count}); missing names/homes default");

            var claims = new List<KeyValuePair<string, int>>();
            for (int i = 0; i < keys.Count; i++)
            {
                string? name = i < names.Count ? names[i] : null;
                if (!Players.Remember(keys[i], name))
                {
                    warnings.Add($"dropped malformed player key #{i}");
                    continue;
                }

                int home = i < homes.Count ? homes[i] : -1;
                if (home >= 0)
                    claims.Add(new KeyValuePair<string, int>(keys[i], home));
            }

            warnings.AddRange(Claims.Import(claims));
            return warnings;
        }
    }
}
