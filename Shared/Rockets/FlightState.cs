using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.Rockets
{
    /// <summary>Clustercraft.CraftStatus values (the game's enum order).</summary>
    public static class CraftStatusCode
    {
        public const byte Grounded = 0;
        public const byte Launching = 1;
        public const byte InFlight = 2;
        public const byte Landing = 3;

        public static bool IsKnown(byte status) => status <= Landing;
    }

    /// <summary>One entry of RocketClusterDestinationSelector's per-world landing pads (world id -> pad).</summary>
    public struct PadChoice
    {
        public int WorldId;
        public int PadNetId;
        public int PadCell;
    }

    /// <summary>
    /// A Clustercraft's flight as the host runs it: status, launch request, hex and progress inside it, destination and
    /// per-world landing pads, round trip, harvesting, the pad it stands on, speed with the inputs that make it, the crew
    /// request and the crew (duplicant NetIds). Clients never fly rockets themselves; they mirror this.
    /// </summary>
    public sealed class CraftFlightState
    {
        public const int MaxPads = 32;
        public const int MaxCrew = 64;
        /// <summary>ClusterTraveler's move potential per hex.</summary>
        public const float HexDistance = 600f;

        public int NetId;
        public byte Status;
        public bool LaunchRequested;
        public int Q, R;
        public float MovePotential;
        public int DestQ, DestR;
        public bool Repeat;
        public bool Harvesting;
        public int PrevDestQ, PrevDestR;
        public int PrevPadNetId, PrevPadCell = -1;
        /// <summary>The pad under the rocket (Grounded, Launching, Landing); 0 / -1 in flight.</summary>
        public int PadNetId, PadCell = -1;
        public float Speed;
        public float AutoPilot = 1f, PilotSkill = 1f, ControlBuff;
        /// <summary>PassengerRocketModule.RequestCrewState (0 Release, 1 Request); 255 without a passenger module.</summary>
        public byte CrewRequest = 255;
        public List<PadChoice> Pads = new List<PadChoice>();
        /// <summary>Duplicant NetIds in the passenger module's assignment group, ascending.</summary>
        public List<int> Crew = new List<int>();

        public bool Traveling => DestQ != Q || DestR != R;

        public void Write(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write(Status);
            writer.Write(LaunchRequested);
            writer.Write(Q);
            writer.Write(R);
            writer.Write(MovePotential);
            writer.Write(DestQ);
            writer.Write(DestR);
            writer.Write(Repeat);
            writer.Write(Harvesting);
            writer.Write(PrevDestQ);
            writer.Write(PrevDestR);
            writer.Write(PrevPadNetId);
            writer.Write(PrevPadCell);
            writer.Write(PadNetId);
            writer.Write(PadCell);
            writer.Write(Speed);
            writer.Write(AutoPilot);
            writer.Write(PilotSkill);
            writer.Write(ControlBuff);
            writer.Write(CrewRequest);
            int pads = System.Math.Min(Pads.Count, MaxPads);
            writer.Write((byte)pads);
            for (int i = 0; i < pads; i++)
            {
                writer.Write(Pads[i].WorldId);
                writer.Write(Pads[i].PadNetId);
                writer.Write(Pads[i].PadCell);
            }
            int crew = System.Math.Min(Crew.Count, MaxCrew);
            writer.Write((byte)crew);
            for (int i = 0; i < crew; i++)
                writer.Write(Crew[i]);
        }

        public static CraftFlightState Read(BinaryReader reader)
        {
            var state = new CraftFlightState
            {
                NetId = reader.ReadInt32(),
                Status = reader.ReadByte(),
                LaunchRequested = reader.ReadBoolean(),
                Q = reader.ReadInt32(),
                R = reader.ReadInt32(),
                MovePotential = reader.ReadSingle(),
                DestQ = reader.ReadInt32(),
                DestR = reader.ReadInt32(),
                Repeat = reader.ReadBoolean(),
                Harvesting = reader.ReadBoolean(),
                PrevDestQ = reader.ReadInt32(),
                PrevDestR = reader.ReadInt32(),
                PrevPadNetId = reader.ReadInt32(),
                PrevPadCell = reader.ReadInt32(),
                PadNetId = reader.ReadInt32(),
                PadCell = reader.ReadInt32(),
                Speed = reader.ReadSingle(),
                AutoPilot = reader.ReadSingle(),
                PilotSkill = reader.ReadSingle(),
                ControlBuff = reader.ReadSingle(),
                CrewRequest = reader.ReadByte(),
            };
            if (!CraftStatusCode.IsKnown(state.Status))
                throw new InvalidDataException($"craft status {state.Status}");
            if (!Finite(state.MovePotential) || !Finite(state.Speed) || !Finite(state.AutoPilot) || !Finite(state.PilotSkill) || !Finite(state.ControlBuff))
                throw new InvalidDataException("non-finite flight value");
            int pads = reader.ReadByte();
            if (pads > MaxPads)
                throw new InvalidDataException($"{pads} landing pads (max {MaxPads})");
            for (int i = 0; i < pads; i++)
                state.Pads.Add(new PadChoice { WorldId = reader.ReadInt32(), PadNetId = reader.ReadInt32(), PadCell = reader.ReadInt32() });
            int crew = reader.ReadByte();
            if (crew > MaxCrew)
                throw new InvalidDataException($"{crew} crew (max {MaxCrew})");
            for (int i = 0; i < crew; i++)
                state.Crew.Add(reader.ReadInt32());
            return state;
        }

        /// <summary>Everything but the progress inside the hex (and the speed that drives it) is the same.</summary>
        public bool SameExceptProgress(CraftFlightState other)
        {
            if (other == null)
                return false;
            if (NetId != other.NetId || Status != other.Status || LaunchRequested != other.LaunchRequested || Q != other.Q || R != other.R
                || DestQ != other.DestQ || DestR != other.DestR || Repeat != other.Repeat || Harvesting != other.Harvesting
                || PrevDestQ != other.PrevDestQ || PrevDestR != other.PrevDestR || PrevPadNetId != other.PrevPadNetId || PrevPadCell != other.PrevPadCell
                || PadNetId != other.PadNetId || PadCell != other.PadCell || CrewRequest != other.CrewRequest)
                return false;
            if (Pads.Count != other.Pads.Count || Crew.Count != other.Crew.Count)
                return false;
            for (int i = 0; i < Pads.Count; i++)
                if (Pads[i].WorldId != other.Pads[i].WorldId || Pads[i].PadNetId != other.Pads[i].PadNetId || Pads[i].PadCell != other.Pads[i].PadCell)
                    return false;
            for (int i = 0; i < Crew.Count; i++)
                if (Crew[i] != other.Crew[i])
                    return false;
            return true;
        }

        /// <summary>Speed inputs moved enough to change the ETA a client shows.</summary>
        public bool SpeedDiffers(CraftFlightState other) =>
            other == null || System.Math.Abs(Speed - other.Speed) > 0.001f || System.Math.Abs(AutoPilot - other.AutoPilot) > 0.001f
            || System.Math.Abs(PilotSkill - other.PilotSkill) > 0.001f || (ControlBuff > 0f) != (other.ControlBuff > 0f);

        /// <summary>"c12 InFlight@3,-2>5,-4 p=0.42 v=12.5 req=0 crew=2 pads=1 rt" (TestHarness, logs).</summary>
        public string Describe()
        {
            var line = new StringBuilder();
            line.Append('c').Append(NetId).Append(' ').Append(StatusName(Status)).Append('@').Append(Q).Append(',').Append(R)
                .Append('>').Append(DestQ).Append(',').Append(DestR)
                .Append(" p=").Append((MovePotential / HexDistance).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" v=").Append(Speed.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture))
                .Append(" pad=").Append(PadNetId)
                .Append(" launch=").Append(LaunchRequested ? 1 : 0)
                .Append(" crewReq=").Append(CrewRequest == 255 ? "-" : CrewRequest.ToString(System.Globalization.CultureInfo.InvariantCulture))
                .Append(" crew=").Append(string.Join("+", Crew))
                .Append(" pads=").Append(Pads.Count);
            if (Repeat)
                line.Append(" roundtrip");
            if (Harvesting)
                line.Append(" harvesting");
            return line.ToString();
        }

        public static string StatusName(byte status)
        {
            switch (status)
            {
                case CraftStatusCode.Grounded: return "Grounded";
                case CraftStatusCode.Launching: return "Launching";
                case CraftStatusCode.InFlight: return "InFlight";
                case CraftStatusCode.Landing: return "Landing";
                default: return "Status" + status;
            }
        }

        private static bool Finite(float value) => !float.IsNaN(value) && !float.IsInfinity(value);
    }

    public static class CraftFlightStateList
    {
        public const byte FormatVersion = 1;
        public const int MaxCrafts = 256;

        public static void Write(BinaryWriter writer, bool roster, IList<CraftFlightState> crafts)
        {
            writer.Write(FormatVersion);
            writer.Write(roster);
            int count = System.Math.Min(crafts.Count, MaxCrafts);
            writer.Write((ushort)count);
            for (int i = 0; i < count; i++)
                crafts[i].Write(writer);
        }

        /// <summary>Reads what <see cref="Write"/> wrote; throws <see cref="InvalidDataException"/> on a malformed list.</summary>
        public static List<CraftFlightState> Read(BinaryReader reader, out bool roster)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"flight state format {version}, expected {FormatVersion}");
            roster = reader.ReadBoolean();
            int count = reader.ReadUInt16();
            if (count > MaxCrafts)
                throw new InvalidDataException($"{count} crafts (max {MaxCrafts})");
            var list = new List<CraftFlightState>(count);
            for (int i = 0; i < count; i++)
                list.Add(CraftFlightState.Read(reader));
            return list;
        }
    }

    /// <summary>What a client does when its craft's status is not the host's.</summary>
    public enum FlightAction : byte
    {
        None = 0,
        /// <summary>Wait: the local launch / landing animation is on its way to the host's status.</summary>
        Wait = 1,
        /// <summary>Play the launch (status Launching + CraftModuleInterface.DoLaunch, no fuel, no world damage).</summary>
        MirrorLaunch = 2,
        /// <summary>Play the landing on the host's pad (status Landing + CraftModuleInterface.DoLand).</summary>
        MirrorLand = 3,
        /// <summary>The local launch animation never finished: finalize the launch (modules to space, InFlight).</summary>
        ForceInFlight = 4,
        /// <summary>The local landing animation never finished: finalize the landing (Grounded).</summary>
        ForceGrounded = 5,
        /// <summary>The two cannot be reconciled by the game's own transitions (counted, nothing done).</summary>
        Conflict = 6,
    }

    public static class FlightPlanner
    {
        /// <summary>How long a client's launch / landing animation may lag the host's status before it is finalized.</summary>
        public const float StuckSeconds = 30f;

        /// <summary>
        /// The client's move from its own status towards the host's. Launch and landing run the game's own state machine on
        /// the client (only its fuel burn and world damage are off), so a status the animation reaches by itself is waited
        /// for; <paramref name="mismatchSeconds"/> is how long the two have differed.
        /// </summary>
        public static FlightAction Plan(byte host, byte local, float mismatchSeconds)
        {
            if (!CraftStatusCode.IsKnown(host) || !CraftStatusCode.IsKnown(local))
                return FlightAction.Conflict;
            if (host == local)
                return FlightAction.None;
            switch (host)
            {
                case CraftStatusCode.Grounded:
                    if (local == CraftStatusCode.InFlight)
                        return FlightAction.MirrorLand;
                    if (local == CraftStatusCode.Landing)
                        return mismatchSeconds >= StuckSeconds ? FlightAction.ForceGrounded : FlightAction.Wait;
                    return FlightAction.Conflict; // launching while the host is grounded: launches cannot be undone
                case CraftStatusCode.Launching:
                    if (local == CraftStatusCode.Grounded)
                        return FlightAction.MirrorLaunch;
                    if (local == CraftStatusCode.InFlight)
                        return FlightAction.None; // the local animation finished first; the host follows
                    return FlightAction.Conflict;
                case CraftStatusCode.InFlight:
                    if (local == CraftStatusCode.Grounded)
                        return FlightAction.MirrorLaunch;
                    if (local == CraftStatusCode.Launching)
                        return mismatchSeconds >= StuckSeconds ? FlightAction.ForceInFlight : FlightAction.Wait;
                    return FlightAction.Conflict; // landing while the host flies
                case CraftStatusCode.Landing:
                    if (local == CraftStatusCode.InFlight)
                        return FlightAction.MirrorLand;
                    if (local == CraftStatusCode.Grounded)
                        return FlightAction.None; // the local landing finished first
                    return FlightAction.Conflict;
                default:
                    return FlightAction.Conflict;
            }
        }

        /// <summary>
        /// Client interpolation of the progress inside the current hex between host updates: the host's speed times the
        /// game time since, never reaching the next hex (only the host moves the craft to another hex).
        /// </summary>
        public static float Advance(float movePotential, float speed, float dt)
        {
            if (speed <= 0f || dt <= 0f || float.IsNaN(movePotential))
                return movePotential;
            float limit = CraftFlightState.HexDistance - 0.01f;
            float next = movePotential + speed * dt;
            return next > limit ? System.Math.Max(movePotential, limit) : next;
        }
    }

    /// <summary>Host: when the flight states go out (transitions and hex steps at once, progress every few seconds in flight).</summary>
    public static class FlightSendPolicy
    {
        public const float ProgressSeconds = 2f;

        public static bool SendNow(CraftFlightState current, CraftFlightState? lastSent, float secondsSinceSent)
        {
            if (lastSent == null || !current.SameExceptProgress(lastSent))
                return true;
            if (current.SpeedDiffers(lastSent))
                return secondsSinceSent >= 0.5f;
            bool moving = current.Status != CraftStatusCode.Grounded && current.Traveling;
            return moving && secondsSinceSent >= ProgressSeconds;
        }
    }
}
