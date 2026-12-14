using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>
    /// Client: what a spawn does with a removal of the same NetId that arrived before it.
    /// Reliable packets share one ordered channel, so a removal can only precede the spawn of the same object
    /// when the spawn was parked (DeferredDrops holds a drop up to 3 s while its cell is still solid here).
    /// Deterministic NetIds come back for the next object in the same cell (an ore pile, a pump's gas chunk, a
    /// meteor's debris), so a removal queued for an object this client never had used to destroy that next,
    /// unrelated object (or keep it out of its storage) when it spawned (2026-12-14: 401 of 578 queued removals
    /// "consumed by a late spawn").
    /// </summary>
    public static class PendingRemovalRules
    {
        public enum SpawnOutcome
        {
            /// <summary>No removal is queued: spawn normally.</summary>
            Spawn,
            /// <summary>A removal arrived while this spawn was parked: it is this object's, discard it.</summary>
            DiscardRemoved,
            /// <summary>The queued removal belongs to an older object with this NetId: drop it and spawn.</summary>
            SupersedeAndSpawn,
            /// <summary>Another parked spawn of this NetId owns the queued removal: leave it for that one and spawn.</summary>
            SpawnKeepPending,
        }

        public static SpawnOutcome Decide(bool replayingParkedSpawn, bool hasPendingRemoval, bool anotherSpawnParkedWithSameId)
        {
            if (!hasPendingRemoval)
                return SpawnOutcome.Spawn;
            if (replayingParkedSpawn)
                return SpawnOutcome.DiscardRemoved;
            return anotherSpawnParkedWithSameId ? SpawnOutcome.SpawnKeepPending : SpawnOutcome.SupersedeAndSpawn;
        }
    }

    /// <summary>
    /// Client: linking the local object of a build command to the host's NetId. The host answers with the NetId of what
    /// it has in the cell (state byte 1 = construction site, 2 = finished building). When this client has the other
    /// kind there (a replacement site the client did not place, a finished conduit under the host's site), the link
    /// gave the finished building the site's NetId: the host's construction work then addressed it ("Could not find
    /// workable of type Storage / Constructable on 运输轨道") and every packet for the real building (anim, settings)
    /// failed until the next load (2026-12-14, seven solid conduits).
    /// </summary>
    public static class BuildLinkRules
    {
        public const byte Site = 1;
        public const byte Finished = 2;

        public static bool KindMatches(byte hostState, bool localIsSite)
        {
            if (hostState == Site)
                return localIsSite;
            if (hostState == Finished)
                return !localIsSite;
            return true;
        }
    }

    /// <summary>
    /// A BuildingConfigPacket whose NetId resolved nowhere falls back to the building in its cell and used to give that
    /// building the packet's NetId. On the host that NetId is a client's: two conduits in one cell ended up sharing
    /// one NetId in the host's save (LiquidConduit + GasConduit at (157,225), GasConduit + InsulatedLiquidConduit at
    /// (147,204), cycle 313), so every client lost one of them. The host keeps its own NetIds; a client takes the
    /// host's only for a building that has none or whose own deterministic NetId it is.
    /// </summary>
    public static class ConfigRekeyRules
    {
        public static bool ShouldRekey(bool isHost, bool isCandidatesDeterministicId, bool candidateHasNetId)
        {
            if (isHost)
                return false;
            return isCandidatesDeterministicId || !candidateHasNetId;
        }
    }

    /// <summary>Host: which removals of a loose-item NetId are worth a GroundItemPickedUpPacket.</summary>
    public static class RemovalBroadcastRules
    {
        /// <summary>
        /// The contents of equipment (an atmo suit's oxygen and exhaled CO2 chunks, which sit at cell 0 with the
        /// worn suit) are mirrored on clients by the suit tank sync without NetIds, so a removal for them never finds
        /// anything and only fills the pending table (GroundItemPickedUpPacket 1875115219..1875115230 = CO2 in suits).
        /// Items in a duplicant's storage still need it: a client keeps the hidden object it took out of a building
        /// storage (food from a fridge) until the host destroys it.
        /// </summary>
        public static bool ShouldBroadcastGroundRemoval(bool announced, bool alreadySent, bool inStorage, bool holderIsEquipment)
        {
            if (!announced || alreadySent)
                return false;
            if (inStorage && holderIsEquipment)
                return false;
            return true;
        }
    }

    /// <summary>
    /// Host: status items of an item inside a storage are not visible anywhere on clients, and stored chunks are
    /// created and merged at every pump / purifier / distillery tick, so their SyncVars mostly addressed chunks the
    /// client had already merged or consumed (about 100 failed SyncVarPackets per 30 s).
    /// </summary>
    public static class StoredItemSyncRules
    {
        public static bool SuppressStatusSync(bool isStatusSyncer, bool inStorage, bool isLivingCritter)
            => isStatusSyncer && inStorage && !isLivingCritter;
    }

    /// <summary>
    /// Client: a cluster-map hazard (meteor shower, impactor) created while nobody was connected has no NetId in the
    /// save the client loads; the host gives it one at the join snapshot. The client then created a second copy next
    /// to its own, which never moved again. Adopt the local copy instead: same prefab, same destination, no NetId.
    /// </summary>
    public static class ClusterHazardAdoption
    {
        public static int AxialDistance(int q1, int r1, int q2, int r2)
        {
            int dq = q1 - q2;
            int dr = r1 - r2;
            return (Math.Abs(dq) + Math.Abs(dr) + Math.Abs(dq + dr)) / 2;
        }

        /// <summary>Index of the candidate to adopt (closest hex, then first), or -1.</summary>
        public static int Pick(IList<(bool SamePrefab, bool SameDestination, bool HasNetId, int Q, int R)> candidates, int q, int r)
        {
            int best = -1, bestDistance = int.MaxValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                var c = candidates[i];
                if (!c.SamePrefab || !c.SameDestination || c.HasNetId)
                    continue;
                int d = AxialDistance(c.Q, c.R, q, r);
                if (d < bestDistance)
                {
                    best = i;
                    bestDistance = d;
                }
            }
            return best;
        }
    }

    /// <summary>
    /// Registry slots for NetIds two live objects carry at once. A building replaced in place (a conduit or tile in
    /// another material) spawns its successor, which derives the same deterministic NetId, before the old one is
    /// destroyed; the successor could not take the slot, and the old one's cleanup then emptied it, so the new
    /// building resolved nowhere until the save was loaded again (AnimSyncPacket / BuildingConfigPacket lookups
    /// for live conduits). The shadowed object takes the slot when its holder leaves.
    /// </summary>
    public sealed class IdentityShadowTable<T> where T : class
    {
        private readonly Dictionary<int, List<T>> _shadows = new Dictionary<int, List<T>>();

        public int Count
        {
            get
            {
                int n = 0;
                foreach (var list in _shadows.Values)
                    n += list.Count;
                return n;
            }
        }

        public void Add(int id, T item)
        {
            if (item == null)
                return;
            if (!_shadows.TryGetValue(id, out var list))
                _shadows[id] = list = new List<T>(1);
            if (!list.Contains(item))
                list.Add(item);
        }

        public bool Remove(int id, T item)
        {
            if (item == null || !_shadows.TryGetValue(id, out var list))
                return false;
            bool removed = list.Remove(item);
            if (list.Count == 0)
                _shadows.Remove(id);
            return removed;
        }

        /// <summary>Takes the newest shadow of <paramref name="id"/> that is still alive; dead ones are dropped.</summary>
        public T TakeLive(int id, Func<T, bool> isAlive)
        {
            if (!_shadows.TryGetValue(id, out var list))
                return null;
            T found = null;
            for (int i = list.Count - 1; i >= 0; i--)
            {
                var candidate = list[i];
                list.RemoveAt(i);
                if (candidate != null && (isAlive == null || isAlive(candidate)))
                {
                    found = candidate;
                    break;
                }
            }
            if (list.Count == 0)
                _shadows.Remove(id);
            return found;
        }

        public void Clear() => _shadows.Clear();
    }
}
