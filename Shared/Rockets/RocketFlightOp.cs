using System.IO;

namespace Shared.Rockets
{
    /// <summary>The player actions of a rocket's flight; clients send them, the host runs the game's method.</summary>
    public enum FlightOpKind : byte
    {
        /// <summary>CraftModuleInterface.TriggerLaunch (Flag = force: the game's debug launch, test only).</summary>
        Launch = 1,
        /// <summary>CraftModuleInterface.CancelLaunch.</summary>
        CancelLaunch = 2,
        /// <summary>RocketClusterDestinationSelector.SetDestination(Q, R).</summary>
        SetDestination = 3,
        /// <summary>RocketClusterDestinationSelector.SetDestinationPad(pad PadNetId / PadCell).</summary>
        SetDestinationPad = 4,
        /// <summary>RocketClusterDestinationSelector.Repeat = Flag.</summary>
        SetRepeat = 5,
        /// <summary>PassengerRocketModule.RequestCrewBoard(Value: 0 Release, 1 Request).</summary>
        RequestCrew = 6,
        /// <summary>AssignmentGroupController.SetMember(duplicant Value (NetId), Flag = allowed) of the passenger module.</summary>
        SetCrewMember = 7,
    }

    /// <summary>
    /// One flight action on the wire, with the request / applied / refused semantics of <see cref="RocketModuleOp"/>:
    /// Request goes client -> host, the host answers the requester with Applied or Refused and sends the craft's flight
    /// state to every client right after. Shaped to become one payload of the acknowledged command pipeline
    /// (m3/commands) at merge time: RequestId is the requester's sequence, Applied/Refused map to Accepted/Rejected.
    /// </summary>
    public sealed class RocketFlightOp
    {
        public const byte FormatVersion = 1;
        public const int MaxReasonLength = 160;

        public FlightOpKind Kind;
        public RocketOpOutcome Outcome;
        public ulong RequesterId;
        public int RequestId;
        public int CraftNetId;
        public int Q, R;
        public int PadNetId;
        public int PadCell = -1;
        public bool Flag;
        public int Value;
        public string Reason = string.Empty;

        public static bool IsKnownKind(byte kind) => kind >= (byte)FlightOpKind.Launch && kind <= (byte)FlightOpKind.SetCrewMember;

        /// <summary>Null when the host may try the op, else why not.</summary>
        public string? Validate()
        {
            if (!IsKnownKind((byte)Kind))
                return $"unknown flight op {(byte)Kind}";
            if (CraftNetId == 0)
                return "no craft";
            if (Kind == FlightOpKind.SetDestinationPad && PadNetId == 0 && PadCell < 0)
                return "no pad";
            if (Kind == FlightOpKind.RequestCrew && (Value < 0 || Value > 1))
                return $"crew request {Value}";
            if (Kind == FlightOpKind.SetCrewMember && Value == 0)
                return "no duplicant";
            return null;
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write((byte)Kind);
            writer.Write((byte)Outcome);
            writer.Write(RequesterId);
            writer.Write(RequestId);
            writer.Write(CraftNetId);
            writer.Write(Q);
            writer.Write(R);
            writer.Write(PadNetId);
            writer.Write(PadCell);
            writer.Write(Flag);
            writer.Write(Value);
            string reason = Reason ?? string.Empty;
            writer.Write(reason.Length <= MaxReasonLength ? reason : reason.Substring(0, MaxReasonLength));
        }

        /// <summary>Reads what <see cref="Write"/> wrote; throws <see cref="InvalidDataException"/> on a malformed op.</summary>
        public static RocketFlightOp Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"flight op format {version}, expected {FormatVersion}");
            byte kind = reader.ReadByte();
            byte outcome = reader.ReadByte();
            if (!IsKnownKind(kind) || outcome > (byte)RocketOpOutcome.Refused)
                throw new InvalidDataException($"flight op kind {kind} outcome {outcome}");
            return new RocketFlightOp
            {
                Kind = (FlightOpKind)kind,
                Outcome = (RocketOpOutcome)outcome,
                RequesterId = reader.ReadUInt64(),
                RequestId = reader.ReadInt32(),
                CraftNetId = reader.ReadInt32(),
                Q = reader.ReadInt32(),
                R = reader.ReadInt32(),
                PadNetId = reader.ReadInt32(),
                PadCell = reader.ReadInt32(),
                Flag = reader.ReadBoolean(),
                Value = reader.ReadInt32(),
                Reason = reader.ReadString(),
            };
        }

        public RocketFlightOp Answer(RocketOpOutcome outcome, string reason) => new RocketFlightOp
        {
            Kind = Kind,
            Outcome = outcome,
            RequesterId = RequesterId,
            RequestId = RequestId,
            CraftNetId = CraftNetId,
            Q = Q,
            R = R,
            PadNetId = PadNetId,
            PadCell = PadCell,
            Flag = Flag,
            Value = Value,
            Reason = reason ?? string.Empty,
        };

        public string Describe()
        {
            string args;
            switch (Kind)
            {
                case FlightOpKind.Launch: args = Flag ? " force" : string.Empty; break;
                case FlightOpKind.SetDestination: args = $" {Q},{R}"; break;
                case FlightOpKind.SetDestinationPad: args = $" pad={PadNetId}@{PadCell}"; break;
                case FlightOpKind.SetRepeat: args = Flag ? " on" : " off"; break;
                case FlightOpKind.RequestCrew: args = Value == 1 ? " request" : " release"; break;
                case FlightOpKind.SetCrewMember: args = $" dupe={Value} {(Flag ? "in" : "out")}"; break;
                default: args = string.Empty; break;
            }
            return $"{Outcome} {Kind} #{RequestId} craft={CraftNetId}{args}" + (string.IsNullOrEmpty(Reason) ? string.Empty : $" reason={Reason}");
        }
    }
}
