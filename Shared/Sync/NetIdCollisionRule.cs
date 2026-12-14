using System;

namespace Shared.Sync
{
    public enum NetIdCollisionFix
    {
        /// <summary>Nothing can be fixed (no deterministic ids, both claim it by right, or the free id is taken).</summary>
        None,

        /// <summary>The object that kept the slot moves to its own deterministic id; the other one takes the slot.</summary>
        MoveHolder,

        /// <summary>The object left out moves to its own deterministic id.</summary>
        MoveOther,
    }

    /// <summary>
    /// Two buildings that carry one NetId (a save written by a host that once took a client's NetId in the
    /// BuildingConfigPacket cell fallback: LiquidConduit + GasConduit in one cell). Decides by the buildings' own
    /// deterministic ids, never by which one was found first, so the host's registry rebuild and every client's load
    /// agree (snapshot c366: the host kept GasConduit, both clients LiquidConduit, and the other conduit of each pair
    /// was unreachable for packets on that side).
    /// </summary>
    public static class NetIdCollisionRule
    {
        /// <param name="sharedId">The NetId both carry.</param>
        /// <param name="holderOwnId">Deterministic id of the object that holds the slot now (0: none).</param>
        /// <param name="otherOwnId">Deterministic id of the object left out (0: none).</param>
        /// <param name="isTaken">Whether a NetId is already held by some live object.</param>
        public static NetIdCollisionFix Decide(int sharedId, int holderOwnId, int otherOwnId, Func<int, bool> isTaken)
        {
            if (sharedId == 0 || isTaken == null) return NetIdCollisionFix.None;
            bool holderOwns = holderOwnId == sharedId;
            bool otherOwns = otherOwnId == sharedId;
            if (holderOwns == otherOwns) return NetIdCollisionFix.None; // both by right (in-place replacement) or neither
            if (holderOwns)
                return otherOwnId != 0 && !isTaken(otherOwnId) ? NetIdCollisionFix.MoveOther : NetIdCollisionFix.None;
            return holderOwnId != 0 && !isTaken(holderOwnId) ? NetIdCollisionFix.MoveHolder : NetIdCollisionFix.None;
        }
    }
}
