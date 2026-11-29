using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Shared.SharedUniverse
{
    public enum ClaimResult
    {
        Claimed,
        /// <summary>The player already owns exactly this world; nothing changed.</summary>
        AlreadyYours,
        /// <summary>Malformed or session-only (conn:) key.</summary>
        InvalidPlayer,
        /// <summary>The world is not one of the universe's claimable homes.</summary>
        NotClaimable,
        TakenByOther,
        /// <summary>One home per player: release or transfer the current home first.</summary>
        AlreadyHasHome,
    }

    public enum TransferResult
    {
        Transferred,
        InvalidPlayer,
        NoHome,
        TargetHasHome,
        SamePlayer,
    }

    /// <summary>
    /// Home-asteroid ownership for the shared universe (pure).
    /// Rules: one home per persistent player key; only configured claimable worlds; only unclaimed ones;
    /// the owner may release (the world and its colony become claimable again) or transfer to a player
    /// without a home; the host may release any world. Ownership is gameplay state, not a permission system.
    /// </summary>
    public sealed class HomeWorldClaims
    {
        private readonly SortedSet<int> _claimable;
        private readonly Dictionary<int, string> _ownerByWorld = new Dictionary<int, string>();
        private readonly Dictionary<string, int> _homeByKey = new Dictionary<string, int>(StringComparer.Ordinal);

        public HomeWorldClaims(IEnumerable<int> claimableWorldIds)
        {
            _claimable = new SortedSet<int>();
            if (claimableWorldIds == null)
                return;
            foreach (int id in claimableWorldIds)
                if (id >= 0)
                    _claimable.Add(id);
        }

        public int ClaimableCount => _claimable.Count;
        public int ClaimedCount => _ownerByWorld.Count;

        public List<int> GetClaimableWorlds() => new List<int>(_claimable);

        public bool IsClaimable(int worldId) => _claimable.Contains(worldId);

        public bool IsClaimed(int worldId) => _ownerByWorld.ContainsKey(worldId);

        /// <summary>Claimable worlds nobody owns, ascending.</summary>
        public List<int> GetUnclaimedWorlds()
        {
            var list = new List<int>();
            foreach (int id in _claimable)
                if (!_ownerByWorld.ContainsKey(id))
                    list.Add(id);
            return list;
        }

        public ClaimResult TryClaim(string? rawKey, int worldId)
        {
            ClaimResult result = Evaluate(rawKey, worldId, out string? key);
            if (result != ClaimResult.Claimed)
                return result;

            _ownerByWorld[worldId] = key!;
            _homeByKey[key!] = worldId;
            return ClaimResult.Claimed;
        }

        /// <summary>What <see cref="TryClaim"/> would return right now, without changing anything.</summary>
        public ClaimResult CheckClaim(string? rawKey, int worldId) => Evaluate(rawKey, worldId, out _);

        private ClaimResult Evaluate(string? rawKey, int worldId, out string? key)
        {
            if (!TryNormalizePersistent(rawKey, out key))
                return ClaimResult.InvalidPlayer;
            if (!_claimable.Contains(worldId))
                return ClaimResult.NotClaimable;

            if (_ownerByWorld.TryGetValue(worldId, out string? owner))
                return owner == key ? ClaimResult.AlreadyYours : ClaimResult.TakenByOther;
            if (_homeByKey.ContainsKey(key))
                return ClaimResult.AlreadyHasHome;
            return ClaimResult.Claimed;
        }

        /// <summary>The player's home world; <paramref name="worldId"/> is -1 when there is none (world 0 is a real world).</summary>
        public bool TryGetHome(string? rawKey, out int worldId)
        {
            // Dictionary.TryGetValue writes default(int) = 0 on a miss, so reset after it.
            if (PlayerKey.TryNormalize(rawKey, out string? key) && _homeByKey.TryGetValue(key, out worldId))
                return true;
            worldId = -1;
            return false;
        }

        public bool TryGetOwner(int worldId, [NotNullWhen(true)] out string? key)
        {
            return _ownerByWorld.TryGetValue(worldId, out key);
        }

        /// <summary>The player gives up their home; the world becomes claimable again (its colony stays).</summary>
        public bool Release(string? rawKey, out int releasedWorldId)
        {
            if (!PlayerKey.TryNormalize(rawKey, out string? key) || !_homeByKey.TryGetValue(key, out releasedWorldId))
            {
                releasedWorldId = -1;
                return false;
            }

            _homeByKey.Remove(key);
            _ownerByWorld.Remove(releasedWorldId);
            return true;
        }

        /// <summary>Host/admin release of a world regardless of owner.</summary>
        public bool ReleaseWorld(int worldId, [NotNullWhen(true)] out string? previousOwner)
        {
            if (!_ownerByWorld.TryGetValue(worldId, out previousOwner))
                return false;

            _ownerByWorld.Remove(worldId);
            _homeByKey.Remove(previousOwner);
            return true;
        }

        /// <summary>Moves the owner's home to <paramref name="toRawKey"/>, who must not have a home yet.</summary>
        public TransferResult Transfer(string? fromRawKey, string? toRawKey)
        {
            if (!PlayerKey.TryNormalize(fromRawKey, out string? from) || !TryNormalizePersistent(toRawKey, out string? to))
                return TransferResult.InvalidPlayer;
            if (from == to)
                return TransferResult.SamePlayer;
            if (!_homeByKey.TryGetValue(from, out int worldId))
                return TransferResult.NoHome;
            if (_homeByKey.ContainsKey(to))
                return TransferResult.TargetHasHome;

            _homeByKey.Remove(from);
            _homeByKey[to] = worldId;
            _ownerByWorld[worldId] = to;
            return TransferResult.Transferred;
        }

        /// <summary>All claims, ascending by world id.</summary>
        public List<KeyValuePair<int, string>> GetClaims()
        {
            var list = new List<KeyValuePair<int, string>>(_ownerByWorld);
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            return list;
        }

        /// <summary>
        /// Restores claims (save load) through the same rules as <see cref="TryClaim"/>; returns the rejected ones
        /// (malformed key, not claimable, duplicate world or second home) so the caller can log them.
        /// </summary>
        public List<string> Import(IEnumerable<KeyValuePair<string, int>> claims)
        {
            var rejected = new List<string>();
            if (claims == null)
                return rejected;
            foreach (var claim in claims)
            {
                var result = TryClaim(claim.Key, claim.Value);
                if (result != ClaimResult.Claimed && result != ClaimResult.AlreadyYours)
                    rejected.Add($"{PlayerKey.Abbreviate(claim.Key)} -> world {claim.Value}: {result}");
            }
            return rejected;
        }

        private static bool TryNormalizePersistent(string? rawKey, [NotNullWhen(true)] out string? key)
        {
            if (PlayerKey.TryNormalize(rawKey, out key) && PlayerKey.IsPersistent(key))
                return true;
            key = null;
            return false;
        }
    }
}
