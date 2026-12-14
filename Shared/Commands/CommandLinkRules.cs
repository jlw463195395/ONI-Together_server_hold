namespace Shared.Commands
{
    /// <summary>How a client found the local object of an applied command entry (the object the host's NetId goes to).</summary>
    public enum LinkTargetSource : byte
    {
        /// <summary>Nothing found.</summary>
        None = 0,

        /// <summary>
        /// By what the entry itself names: the request's own NetId in the client's registry, the entry's building
        /// (definition and layer) at the cell, or a typed lookup at the cell (dig / mop marker, the plant to uproot,
        /// the conduit to empty).
        /// </summary>
        Identified = 1,

        /// <summary>
        /// Whatever sits in the cell or on a layer of it, because the object the request named is not there any more.
        /// A guess: it is only the host's object when the host's NetId is this object's own deterministic one.
        /// </summary>
        CellGuess = 2,
    }

    /// <summary>What to do with one pending link.</summary>
    public enum LinkDecision : byte
    {
        /// <summary>Give the local object the host's NetId.</summary>
        Link = 0,

        /// <summary>The local object already carries the host's NetId.</summary>
        AlreadyLinked = 1,

        /// <summary>No local object, or the host named none.</summary>
        NoTarget = 2,

        /// <summary>The host has another kind of object there (construction site against finished building).</summary>
        KindMismatch = 3,

        /// <summary>The host's NetId already names another live local object: that one is the host's object.</summary>
        HostIdTaken = 4,

        /// <summary>The local object was only guessed from the cell and nothing shows it is the host's object.</summary>
        Unproven = 5,
    }

    /// <summary>
    /// Whether a client may give a local object the NetId the host reported for a command entry.
    /// <para>
    /// 2026-12-15 (188, protocol 33): a farm tile was deconstructed. The host's tile lives a few frames longer than the
    /// client's (SimCellOccupier.DestroySelf waits for the sim), the client's SingleEntityReceptacle.OnCleanUp sent a
    /// "cancel request" setting, the host answered with the dying tile's NetId, and the client - its own tile gone -
    /// fell back to "whatever is in the cell" and re-keyed the wire / liquid pipe running through the tile to the
    /// tile's NetId (cells 405585, 509477..509479). Those conduits were then unreachable under their real NetIds for
    /// the rest of the session. A NetId is therefore only moved onto an object the request itself identified, never
    /// onto another live object's NetId, and onto a cell guess only with the deterministic NetId as proof.
    /// </para>
    /// </summary>
    public static class CommandLinkRules
    {
        /// <param name="source">How the local object was found.</param>
        /// <param name="localNetId">The NetId the local object carries now.</param>
        /// <param name="hostNetId">The NetId the host reported for the entry.</param>
        /// <param name="localOwnNetId">The local object's own deterministic NetId (prefab, cell, layer); only read for a cell guess.</param>
        /// <param name="hostIdHeldByOther">The host's NetId is registered to another live local object.</param>
        /// <param name="kindMatches">The handler's kind check (site against finished building).</param>
        public static LinkDecision Decide(
            LinkTargetSource source,
            int localNetId,
            int hostNetId,
            int localOwnNetId,
            bool hostIdHeldByOther,
            bool kindMatches)
        {
            if (source == LinkTargetSource.None || hostNetId == 0 || localNetId == 0)
                return LinkDecision.NoTarget;
            if (localNetId == hostNetId)
                return LinkDecision.AlreadyLinked;
            if (!kindMatches)
                return LinkDecision.KindMismatch;
            if (hostIdHeldByOther)
                return LinkDecision.HostIdTaken;
            if (source == LinkTargetSource.CellGuess && localOwnNetId != hostNetId)
                return LinkDecision.Unproven;
            return LinkDecision.Link;
        }

        /// <summary>Short reason for the log.</summary>
        public static string Describe(LinkDecision decision)
        {
            switch (decision)
            {
                case LinkDecision.Link: return "linked";
                case LinkDecision.AlreadyLinked: return "already linked";
                case LinkDecision.NoTarget: return "the object of the request is gone";
                case LinkDecision.KindMismatch: return "the host has a different kind of object there";
                case LinkDecision.HostIdTaken: return "that NetId already belongs to another live object here";
                case LinkDecision.Unproven: return "the object of the request is gone and this one is not the host's (not its own NetId)";
                default: return decision.ToString();
            }
        }
    }
}
