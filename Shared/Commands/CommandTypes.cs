using System;

namespace Shared.Commands
{
    /// <summary>
    /// What a player command does. The numbers are on the wire (<see cref="CommandEnvelope.Kind"/>): never renumber.
    /// Not to be confused with the TestHarness commands of the shared universe (ONI_Together.SharedUniverse.SharedUniverseCommands).
    /// </summary>
    public enum PlayerCommandKind : ushort
    {
        None = 0,
        Dig = 1,
        Mop = 2,
        Build = 3,
        UtilityBuild = 4,
        Deconstruct = 5,
        Cancel = 6,
        Prioritize = 7,
        Harvest = 8,
        /// <summary>Menu / single-click deconstruct, cancel deconstruct and cancel construction of one object (by NetId).</summary>
        BuildingAction = 9,
        /// <summary>A side-screen setting change (the payload is a BuildingConfigPacket).</summary>
        Setting = 32,
    }

    /// <summary>Outcome of a whole command.</summary>
    public enum CommandStatus : byte
    {
        Accepted = 0,
        Partial = 1,
        Rejected = 2,
    }

    /// <summary>Why the host refused a command or a cell of it. On the wire: never renumber.</summary>
    public enum CommandReason : byte
    {
        None = 0,
        Malformed = 1,
        UnknownKind = 2,
        /// <summary>The sequence number never arrived and the host moved on; later copies are refused.</summary>
        Lost = 3,
        /// <summary>The command belongs to an earlier session of this player.</summary>
        Stale = 4,
        TargetMissing = 5,
        InvalidLocation = 6,
        /// <summary>Something else occupies the place on the host.</summary>
        Blocked = 7,
        /// <summary>The host's state does not allow it (not solid, nothing to mark, ...).</summary>
        HostState = 8,
        Unsupported = 9,
        /// <summary>A host-only test obstacle (TestHarness "commands obstacle").</summary>
        Obstacle = 10,
        Failed = 11,
        /// <summary>The host's buffer of out-of-order commands for this player was full.</summary>
        Overflow = 12,
    }

    /// <summary>Per-entry result of a command on the host, as far as the issuing client has to act on it.</summary>
    public enum CellResult : byte
    {
        /// <summary>The host state is what the client predicted; only listed to carry the host NetId to link to.</summary>
        Matched = 0,
        /// <summary>The host refused the entry: the client reverts its prediction to the host state.</summary>
        Rejected = 1,
        /// <summary>The host applied the entry but its state differs from the prediction: the client converges.</summary>
        Diverged = 2,
    }

    /// <summary>
    /// The parts of a cell's state a command kind changes. A client only defers the correction of a cell to a newer
    /// pending command of its own when that command changes an overlapping part (a pending dig says nothing about the
    /// construction site another player placed in the same cell).
    /// </summary>
    [Flags]
    public enum CommandAspects : byte
    {
        None = 0,
        Markers = 1,
        Sites = 2,
        Marks = 4,
        Priority = 8,
        Harvest = 16,
        Setting = 32,
    }

    public static class CommandAspectMap
    {
        public static CommandAspects Of(PlayerCommandKind kind)
        {
            switch (kind)
            {
                case PlayerCommandKind.Dig:
                case PlayerCommandKind.Mop:
                    return CommandAspects.Markers;
                case PlayerCommandKind.Build:
                case PlayerCommandKind.UtilityBuild:
                    return CommandAspects.Sites;
                case PlayerCommandKind.Deconstruct:
                    return CommandAspects.Marks;
                case PlayerCommandKind.Cancel:
                    return CommandAspects.Markers | CommandAspects.Sites | CommandAspects.Marks;
                case PlayerCommandKind.Prioritize:
                    return CommandAspects.Priority;
                case PlayerCommandKind.Harvest:
                    return CommandAspects.Harvest;
                case PlayerCommandKind.BuildingAction:
                    return CommandAspects.Sites | CommandAspects.Marks;
                case PlayerCommandKind.Setting:
                    return CommandAspects.Setting;
                default:
                    return CommandAspects.None;
            }
        }

        public static bool Overlap(PlayerCommandKind a, PlayerCommandKind b) => (Of(a) & Of(b)) != 0;
    }

    public static class CommandText
    {
        /// <summary>A short English reason for the player (shown as a pop-up over the cell).</summary>
        public static string Describe(CommandReason reason)
        {
            switch (reason)
            {
                case CommandReason.None: return "ok";
                case CommandReason.Malformed: return "unreadable command";
                case CommandReason.UnknownKind: return "unknown command";
                case CommandReason.Lost: return "command lost in transit";
                case CommandReason.Stale: return "from an earlier session";
                case CommandReason.TargetMissing: return "not found on the host";
                case CommandReason.InvalidLocation: return "invalid location";
                case CommandReason.Blocked: return "something is in the way";
                case CommandReason.HostState: return "not possible on the host";
                case CommandReason.Unsupported: return "setting not supported";
                case CommandReason.Obstacle: return "blocked on the host";
                case CommandReason.Failed: return "failed on the host";
                case CommandReason.Overflow: return "host busy";
                default: return "refused";
            }
        }

        public static string Describe(PlayerCommandKind kind)
        {
            return kind.ToString().ToLowerInvariant();
        }

        public static bool IsKnown(PlayerCommandKind kind)
        {
            return Enum.IsDefined(typeof(PlayerCommandKind), kind) && kind != PlayerCommandKind.None;
        }
    }
}
