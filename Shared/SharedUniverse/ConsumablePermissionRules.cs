namespace Shared.SharedUniverse
{
    /// <summary>What a duplicant-row edit in ConsumablesTableScreen does in a session.</summary>
    public enum ConsumableEdit : byte
    {
        /// <summary>Nothing to tell anyone: no session, a header or default row, or a packet being applied.</summary>
        NotSynced = 0,
        /// <summary>Apply it here and send it on (a client sends it to the host, the host to every client).</summary>
        Send = 1,
        /// <summary>The host changes its own duplicant that has no NetId yet: kept here, joining clients get it from the save.</summary>
        HostOnly = 2,
        /// <summary>A client's duplicant without a NetId: the host could never apply it, so the client must not change it either.</summary>
        Refuse = 3,
    }

    /// <summary>
    /// Who decides a duplicant's own food and medicine permissions (ConsumablesTableScreen Minion and StoredMinon rows).
    /// The host's ConsumableConsumer.forbiddenTagSet is what the save keeps and what every client loads when it joins,
    /// so a client's edit only counts once the host has applied it. The per-player Default row (PlayerDefaultsState)
    /// only seeds new duplicants and never touches these.
    /// </summary>
    public static class ConsumablePermissionRules
    {
        /// <summary>
        /// NetworkIdentity.NetId 0 means "not registered yet". Every other value is a real NetId, negative ones too:
        /// a duplicant's NetId is a Guid hash code, so about half of all duplicants have a negative one. A client that
        /// took <c>id &lt;= 0</c> for "no NetId" never told the host about those (2026-12-15: 3 of 10, whose permissions
        /// came back as "everything allowed" after every server restart or rejoin).
        /// </summary>
        public const int UnassignedNetId = 0;

        public static bool IsAssignedNetId(int netId) => netId != UnassignedNetId;

        public static ConsumableEdit ClassifyEdit(bool inSession, bool isHost, bool applyingRemote, bool duplicantRow, int netId)
        {
            if (!inSession || applyingRemote || !duplicantRow)
                return ConsumableEdit.NotSynced;
            if (IsAssignedNetId(netId))
                return ConsumableEdit.Send;
            return isHost ? ConsumableEdit.HostOnly : ConsumableEdit.Refuse;
        }

        /// <summary>
        /// Host, after applying a client's request: whether to send every client the value it ended up with. It does when
        /// that differs from the request (a diet restriction, for one) and always for a stored duplicant, which the game
        /// does not change on the client that asked.
        /// </summary>
        public static bool ShouldEchoHostResult(bool storedRow, bool requestedPermitted, bool hostPermitted) =>
            storedRow || requestedPermitted != hostPermitted;
    }
}
