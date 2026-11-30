using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.Rockets
{
    /// <summary>One module of a craft: the building or construction site, where it stands and its NetId.</summary>
    public sealed class CraftModuleState
    {
        public int NetId;
        public int Cell = -1;
        public string Prefab = string.Empty;
        public bool Complete;
    }

    /// <summary>
    /// A Clustercraft as one machine sees it: identity (NetId, name), where it is (hex, status, pad), its modules bottom to
    /// top and its interior world. The host sends these to a client when it becomes ready and after every assembly change;
    /// the client takes the host's NetIds and reports what differs. Also what the TestHarness "rockets" command dumps.
    /// </summary>
    public sealed class CraftState
    {
        public const byte FormatVersion = 1;
        public const int MaxModules = 32;
        public const int MaxCrafts = 256;

        public int NetId;
        public string Name = string.Empty;
        public byte Status;
        public int Q;
        public int R;
        public int PadNetId;
        public List<CraftModuleState> Modules = new List<CraftModuleState>();
        public bool HasInterior;
        public InteriorWorldSpec Interior;

        public void Write(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write(Name ?? string.Empty);
            writer.Write(Status);
            writer.Write(Q);
            writer.Write(R);
            writer.Write(PadNetId);
            int count = System.Math.Min(Modules.Count, MaxModules);
            writer.Write((byte)count);
            for (int i = 0; i < count; i++)
            {
                var module = Modules[i];
                writer.Write(module.NetId);
                writer.Write(module.Cell);
                writer.Write(module.Prefab ?? string.Empty);
                writer.Write(module.Complete);
            }
            writer.Write(HasInterior);
            if (HasInterior)
                Interior.Write(writer);
        }

        public static CraftState Read(BinaryReader reader)
        {
            var state = new CraftState
            {
                NetId = reader.ReadInt32(),
                Name = reader.ReadString(),
                Status = reader.ReadByte(),
                Q = reader.ReadInt32(),
                R = reader.ReadInt32(),
                PadNetId = reader.ReadInt32(),
            };
            int count = reader.ReadByte();
            if (count > MaxModules)
                throw new InvalidDataException($"craft lists {count} modules (max {MaxModules})");
            for (int i = 0; i < count; i++)
            {
                state.Modules.Add(new CraftModuleState
                {
                    NetId = reader.ReadInt32(),
                    Cell = reader.ReadInt32(),
                    Prefab = reader.ReadString(),
                    Complete = reader.ReadBoolean(),
                });
            }
            state.HasInterior = reader.ReadBoolean();
            if (state.HasInterior)
                state.Interior = InteriorWorldSpec.Read(reader);
            return state;
        }

        public static void WriteList(BinaryWriter writer, IList<CraftState> crafts)
        {
            writer.Write(FormatVersion);
            int count = System.Math.Min(crafts.Count, MaxCrafts);
            writer.Write((ushort)count);
            for (int i = 0; i < count; i++)
                crafts[i].Write(writer);
        }

        /// <summary>Reads what <see cref="WriteList"/> wrote; throws <see cref="InvalidDataException"/> on a malformed list.</summary>
        public static List<CraftState> ReadList(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"craft state format {version}, expected {FormatVersion}");
            int count = reader.ReadUInt16();
            if (count > MaxCrafts)
                throw new InvalidDataException($"{count} crafts (max {MaxCrafts})");
            var list = new List<CraftState>(count);
            for (int i = 0; i < count; i++)
                list.Add(Read(reader));
            return list;
        }

        /// <summary>"c123:Name@0,1/Grounded m[A@100#7,B~@200#8] w16@30,280 32x32" ('~' = construction site).</summary>
        public string Describe(string statusName)
        {
            var line = new StringBuilder();
            line.Append('c').Append(NetId).Append(':').Append(Name).Append('@').Append(Q).Append(',').Append(R)
                .Append('/').Append(statusName).Append(" m[");
            for (int i = 0; i < Modules.Count; i++)
            {
                var module = Modules[i];
                if (i > 0) line.Append(',');
                line.Append(module.Prefab).Append(module.Complete ? string.Empty : "~").Append('@').Append(module.Cell).Append('#').Append(module.NetId);
            }
            line.Append(']');
            if (HasInterior)
                line.Append(" w").Append(Interior.WorldId).Append('@').Append(Interior.OffsetX).Append(',').Append(Interior.OffsetY)
                    .Append(' ').Append(Interior.Width).Append('x').Append(Interior.Height);
            return line.ToString();
        }
    }

    /// <summary>How a client's craft lines up with the host's: NetIds to take, modules only one side has, interior agreement.</summary>
    public sealed class CraftMatch
    {
        /// <summary>(index into the local modules, the host's NetId) for modules at the same cell with the same prefab.</summary>
        public readonly List<KeyValuePair<int, int>> NetIdChanges = new List<KeyValuePair<int, int>>();
        public readonly List<int> MissingHostModules = new List<int>();
        public readonly List<int> ExtraLocalModules = new List<int>();
        public bool CraftNetIdDiffers;
        public bool NameDiffers;
        public bool InteriorDiffers;

        public bool StructureMatches => MissingHostModules.Count == 0 && ExtraLocalModules.Count == 0 && !InteriorDiffers;

        public string Describe() =>
            $"netIds={NetIdChanges.Count}{(CraftNetIdDiffers ? "+craft" : string.Empty)} missing={MissingHostModules.Count} extra={ExtraLocalModules.Count}"
            + (NameDiffers ? " name" : string.Empty) + (InteriorDiffers ? " interior" : string.Empty);
    }

    public static class CraftMatcher
    {
        /// <summary>
        /// The local craft that is the host's: same NetId first, else the one sharing the most modules (cell and prefab);
        /// -1 when none shares anything. Crafts never share a module, so one common module identifies the craft.
        /// </summary>
        public static int FindLocal(CraftState host, IList<CraftState> locals)
        {
            if (host == null || locals == null)
                return -1;
            for (int i = 0; i < locals.Count; i++)
                if (locals[i] != null && host.NetId != 0 && locals[i].NetId == host.NetId)
                    return i;
            int best = -1, bestShared = 0;
            for (int i = 0; i < locals.Count; i++)
            {
                if (locals[i] == null)
                    continue;
                int shared = 0;
                foreach (var module in host.Modules)
                    if (IndexOf(locals[i].Modules, module.Cell, module.Prefab) >= 0)
                        shared++;
                if (shared > bestShared)
                {
                    best = i;
                    bestShared = shared;
                }
            }
            return best;
        }

        /// <summary>Lines the local craft's modules up with the host's by cell and prefab.</summary>
        public static CraftMatch Match(CraftState host, CraftState local)
        {
            var match = new CraftMatch();
            if (host == null || local == null)
                return match;
            match.CraftNetIdDiffers = host.NetId != local.NetId;
            match.NameDiffers = !string.Equals(host.Name, local.Name, System.StringComparison.Ordinal);
            var used = new bool[local.Modules.Count];
            // In flight every module sits at the same off-grid spot (RocketModule.MoveToSpace), so a module that already
            // has the host's NetId pairs first; the rest pair by cell and prefab.
            var paired = new int[host.Modules.Count];
            for (int h = 0; h < host.Modules.Count; h++)
            {
                paired[h] = host.Modules[h].NetId != 0 ? IndexOfNetId(local.Modules, host.Modules[h].NetId, host.Modules[h].Prefab, used) : -1;
                if (paired[h] >= 0)
                    used[paired[h]] = true;
            }
            for (int h = 0; h < host.Modules.Count; h++)
            {
                var module = host.Modules[h];
                if (paired[h] >= 0)
                    continue;
                int index = IndexOf(local.Modules, module.Cell, module.Prefab, used);
                if (index < 0)
                {
                    match.MissingHostModules.Add(h);
                    continue;
                }
                used[index] = true;
                if (local.Modules[index].NetId != module.NetId)
                    match.NetIdChanges.Add(new KeyValuePair<int, int>(index, module.NetId));
            }
            for (int i = 0; i < used.Length; i++)
                if (!used[i])
                    match.ExtraLocalModules.Add(i);
            match.InteriorDiffers = host.HasInterior != local.HasInterior
                || (host.HasInterior && !host.Interior.SameArea(local.Interior.WorldId, local.Interior.OffsetX, local.Interior.OffsetY, local.Interior.Width, local.Interior.Height));
            return match;
        }

        private static int IndexOf(List<CraftModuleState> modules, int cell, string prefab, bool[]? used = null)
        {
            for (int i = 0; i < modules.Count; i++)
                if ((used == null || !used[i]) && modules[i].Cell == cell && string.Equals(modules[i].Prefab, prefab, System.StringComparison.Ordinal))
                    return i;
            return -1;
        }

        private static int IndexOfNetId(List<CraftModuleState> modules, int netId, string prefab, bool[] used)
        {
            for (int i = 0; i < modules.Count; i++)
                if (!used[i] && modules[i].NetId == netId && string.Equals(modules[i].Prefab, prefab, System.StringComparison.Ordinal))
                    return i;
            return -1;
        }
    }
}
