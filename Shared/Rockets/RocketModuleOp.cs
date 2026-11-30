using System.Collections.Generic;
using System.IO;

namespace Shared.Rockets
{
    /// <summary>The rocket-assembly calls of the game's module side screens, one per kind.</summary>
    public enum RocketOpKind : byte
    {
        /// <summary>LaunchPad.AddBaseModule (creates the Clustercraft).</summary>
        AddBase = 1,
        /// <summary>ReorderableBuilding.AddModule (above, or below for engines).</summary>
        Add = 2,
        /// <summary>ReorderableBuilding.ConvertModule.</summary>
        Convert = 3,
        /// <summary>ReorderableBuilding.RemoveModule.</summary>
        Remove = 4,
        /// <summary>ReorderableBuilding.SwapWithAbove.</summary>
        SwapUp = 5,
        /// <summary>ReorderableBuilding.SwapWithBelow.</summary>
        SwapDown = 6,
    }

    public enum RocketOpOutcome : byte
    {
        /// <summary>Client -> host: please do this.</summary>
        Request = 0,
        /// <summary>Host -> all clients: the host did this; replay it (the requester too).</summary>
        Applied = 1,
        /// <summary>Host -> the requester: the host did not do it (<see cref="RocketModuleOp.Reason"/>).</summary>
        Refused = 2,
    }

    /// <summary>
    /// One rocket-assembly operation on the wire. Clients never assemble rockets themselves: their side-screen calls become
    /// requests, the host runs the game's own method and every client replays what the host did (with the host's instant-build
    /// choice), then takes the host's NetIds for the craft and the new module.
    /// </summary>
    public sealed class RocketModuleOp
    {
        public const byte FormatVersion = 1;
        public const int MaxMaterials = 8;
        public const int MaxNameLength = 128;

        public RocketOpKind Kind;
        public RocketOpOutcome Outcome;
        public ulong RequesterId;
        public int RequestId;

        /// <summary>The launch pad (AddBase) or the module the call is made on: NetId, and its cell as a fallback.</summary>
        public int TargetNetId;
        public int TargetCell = -1;

        /// <summary>The module to build (AddBase, Add, Convert) and its materials, as tag names.</summary>
        public string Prefab = string.Empty;
        public List<string> Materials = new List<string>();

        /// <summary>Applied: the host built the module complete (debug instant build or sandbox) instead of a construction site.</summary>
        public bool Instant;

        /// <summary>Applied: the craft after the call (for AddBase the new one), its NetId and name on the host.</summary>
        public int CraftNetId;
        public string CraftName = string.Empty;

        /// <summary>Applied: the module the call created (site or building), NetId and cell; 0 / -1 when none.</summary>
        public int ResultNetId;
        public int ResultCell = -1;

        public string Reason = string.Empty;

        public static bool NeedsPrefab(RocketOpKind kind) =>
            kind == RocketOpKind.AddBase || kind == RocketOpKind.Add || kind == RocketOpKind.Convert;

        public static bool IsKnownKind(byte kind) => kind >= (byte)RocketOpKind.AddBase && kind <= (byte)RocketOpKind.SwapDown;

        /// <summary>Null when the op can be executed, else why not (checked by the host before it touches the game).</summary>
        public string Validate()
        {
            if (!IsKnownKind((byte)Kind))
                return $"unknown op {(byte)Kind}";
            if (TargetNetId == 0 && TargetCell < 0)
                return "no target";
            if (NeedsPrefab(Kind) && string.IsNullOrEmpty(Prefab))
                return "no module prefab";
            if (Materials != null && Materials.Count > MaxMaterials)
                return $"{Materials.Count} materials (max {MaxMaterials})";
            return null;
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write((byte)Kind);
            writer.Write((byte)Outcome);
            writer.Write(RequesterId);
            writer.Write(RequestId);
            writer.Write(TargetNetId);
            writer.Write(TargetCell);
            writer.Write(Clip(Prefab));
            int count = Materials == null ? 0 : System.Math.Min(Materials.Count, MaxMaterials);
            writer.Write((byte)count);
            for (int i = 0; i < count; i++)
                writer.Write(Clip(Materials[i]));
            writer.Write(Instant);
            writer.Write(CraftNetId);
            writer.Write(Clip(CraftName));
            writer.Write(ResultNetId);
            writer.Write(ResultCell);
            writer.Write(Clip(Reason));
        }

        /// <summary>Reads what <see cref="Write"/> wrote; throws <see cref="InvalidDataException"/> on a malformed op.</summary>
        public static RocketModuleOp Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"rocket op format {version}, expected {FormatVersion}");
            byte kind = reader.ReadByte();
            byte outcome = reader.ReadByte();
            if (!IsKnownKind(kind) || outcome > (byte)RocketOpOutcome.Refused)
                throw new InvalidDataException($"rocket op kind {kind} outcome {outcome}");
            var op = new RocketModuleOp
            {
                Kind = (RocketOpKind)kind,
                Outcome = (RocketOpOutcome)outcome,
                RequesterId = reader.ReadUInt64(),
                RequestId = reader.ReadInt32(),
                TargetNetId = reader.ReadInt32(),
                TargetCell = reader.ReadInt32(),
                Prefab = reader.ReadString(),
            };
            int count = reader.ReadByte();
            if (count > MaxMaterials)
                throw new InvalidDataException($"rocket op lists {count} materials (max {MaxMaterials})");
            op.Materials = new List<string>(count);
            for (int i = 0; i < count; i++)
                op.Materials.Add(reader.ReadString());
            op.Instant = reader.ReadBoolean();
            op.CraftNetId = reader.ReadInt32();
            op.CraftName = reader.ReadString();
            op.ResultNetId = reader.ReadInt32();
            op.ResultCell = reader.ReadInt32();
            op.Reason = reader.ReadString();
            return op;
        }

        public string Describe() =>
            $"{Outcome} {Kind} #{RequestId} target={TargetNetId}@{TargetCell}" + (NeedsPrefab(Kind) ? $" {Prefab}[{string.Join(",", Materials ?? new List<string>())}]" : string.Empty)
            + (Outcome == RocketOpOutcome.Applied ? $" instant={Instant} craft={CraftNetId}'{CraftName}' result={ResultNetId}@{ResultCell}" : string.Empty)
            + (string.IsNullOrEmpty(Reason) ? string.Empty : $" reason={Reason}");

        private static string Clip(string value)
        {
            if (string.IsNullOrEmpty(value))
                return string.Empty;
            return value.Length <= MaxNameLength ? value : value.Substring(0, MaxNameLength);
        }
    }
}
