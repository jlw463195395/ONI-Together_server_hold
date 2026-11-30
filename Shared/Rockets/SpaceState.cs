using System.Collections.Generic;
using System.IO;

namespace Shared.Rockets
{
    /// <summary>Starmap hex coordinates as one key (q in the high half, r in the low half).</summary>
    public static class Hex
    {
        public static long Key(int q, int r) => ((long)q << 32) | (uint)r;
        public static int Q(long key) => (int)(key >> 32);
        public static int R(long key) => (int)(key & 0xFFFFFFFFL);
    }

    public struct FogCell
    {
        public int Q, R;
        public float Points;
    }

    /// <summary>
    /// ClusterFogOfWarManager's reveal points (hex -> points) from the host: the whole table when a client becomes ready,
    /// then the hexes that changed. <see cref="DiscoveredWorlds"/> lists every world the host has discovered.
    /// </summary>
    public sealed class FogUpdate
    {
        public const byte FormatVersion = 1;
        public const int MaxCells = 16384;
        public const int MaxWorlds = 255;

        public bool Full;
        public List<FogCell> Cells = new List<FogCell>();
        public List<int> DiscoveredWorlds = new List<int>();

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(Full);
            int count = System.Math.Min(Cells.Count, MaxCells);
            writer.Write(count);
            for (int i = 0; i < count; i++)
            {
                writer.Write(Cells[i].Q);
                writer.Write(Cells[i].R);
                writer.Write(Cells[i].Points);
            }
            int worlds = System.Math.Min(DiscoveredWorlds.Count, MaxWorlds);
            writer.Write((byte)worlds);
            for (int i = 0; i < worlds; i++)
                writer.Write(DiscoveredWorlds[i]);
        }

        public static FogUpdate Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"fog format {version}, expected {FormatVersion}");
            var update = new FogUpdate { Full = reader.ReadBoolean() };
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxCells)
                throw new InvalidDataException($"{count} fog cells (max {MaxCells})");
            for (int i = 0; i < count; i++)
            {
                var cell = new FogCell { Q = reader.ReadInt32(), R = reader.ReadInt32(), Points = reader.ReadSingle() };
                if (float.IsNaN(cell.Points) || float.IsInfinity(cell.Points) || cell.Points < 0f)
                    throw new InvalidDataException("bad reveal points");
                update.Cells.Add(cell);
            }
            int worlds = reader.ReadByte();
            for (int i = 0; i < worlds; i++)
                update.DiscoveredWorlds.Add(reader.ReadInt32());
            return update;
        }
    }

    public static class FogDiff
    {
        /// <summary>Host: hexes whose points differ from what clients last got (new ones included), in key order.</summary>
        public static List<FogCell> Changed(IDictionary<long, float> lastSent, IDictionary<long, float> current)
        {
            var keys = new List<long>();
            foreach (var entry in current)
                if (!lastSent.TryGetValue(entry.Key, out float before) || System.Math.Abs(before - entry.Value) > 0.0001f)
                    keys.Add(entry.Key);
            keys.Sort();
            var cells = new List<FogCell>(keys.Count);
            foreach (long key in keys)
                cells.Add(new FogCell { Q = Hex.Q(key), R = Hex.R(key), Points = current[key] });
            return cells;
        }

        /// <summary>Client: hexes only it has (a full table removes them).</summary>
        public static List<long> LocalOnly(IDictionary<long, float> local, ICollection<FogCell> host)
        {
            var hostKeys = new HashSet<long>();
            foreach (var cell in host)
                hostKeys.Add(Hex.Key(cell.Q, cell.R));
            var extra = new List<long>();
            foreach (var key in local.Keys)
                if (!hostKeys.Contains(key))
                    extra.Add(key);
            extra.Sort();
            return extra;
        }

        public static bool NewlyRevealed(float before, float after, float threshold) => before < threshold && after >= threshold;
    }

    public enum PoiKind : byte
    {
        Harvestable = 1,
        Artifact = 2,
    }

    /// <summary>A space POI's host state, keyed by its hex (POIs never move; one per hex).</summary>
    public sealed class PoiState
    {
        public int Q, R;
        public PoiKind Kind;
        /// <summary>Harvestable: HarvestablePOIStates poiCapacity (kg). Artifact: ArtifactPOIStates poiCharge (0..1).</summary>
        public float Value;
        public int Harvests;
        public string Artifact = string.Empty;

        public long Key => Hex.Key(Q, R);
    }

    public struct HexItem
    {
        public string Id;
        public float Mass;
        public byte State;
    }

    /// <summary>A StarmapHexCellInventory (items floating in a hex) as the host has it.</summary>
    public sealed class HexInventoryState
    {
        public const int MaxItems = 256;
        public int Q, R;
        public List<HexItem> Items = new List<HexItem>();

        public long Key => Hex.Key(Q, R);
    }

    /// <summary>Host -> clients: every space POI and every hex inventory (always the whole picture; it is small).</summary>
    public sealed class SpaceStateUpdate
    {
        public const byte FormatVersion = 1;
        public const int MaxPois = 1024;
        public const int MaxInventories = 1024;

        public List<PoiState> Pois = new List<PoiState>();
        public List<HexInventoryState> Inventories = new List<HexInventoryState>();

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            int pois = System.Math.Min(Pois.Count, MaxPois);
            writer.Write((ushort)pois);
            for (int i = 0; i < pois; i++)
            {
                var poi = Pois[i];
                writer.Write(poi.Q);
                writer.Write(poi.R);
                writer.Write((byte)poi.Kind);
                writer.Write(poi.Value);
                writer.Write(poi.Harvests);
                writer.Write(poi.Artifact ?? string.Empty);
            }
            int inventories = System.Math.Min(Inventories.Count, MaxInventories);
            writer.Write((ushort)inventories);
            for (int i = 0; i < inventories; i++)
            {
                var inventory = Inventories[i];
                writer.Write(inventory.Q);
                writer.Write(inventory.R);
                int items = System.Math.Min(inventory.Items.Count, HexInventoryState.MaxItems);
                writer.Write((ushort)items);
                for (int j = 0; j < items; j++)
                {
                    writer.Write(inventory.Items[j].Id ?? string.Empty);
                    writer.Write(inventory.Items[j].Mass);
                    writer.Write(inventory.Items[j].State);
                }
            }
        }

        public static SpaceStateUpdate Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"space state format {version}, expected {FormatVersion}");
            var update = new SpaceStateUpdate();
            int pois = reader.ReadUInt16();
            if (pois > MaxPois)
                throw new InvalidDataException($"{pois} POIs (max {MaxPois})");
            for (int i = 0; i < pois; i++)
            {
                var poi = new PoiState { Q = reader.ReadInt32(), R = reader.ReadInt32() };
                byte kind = reader.ReadByte();
                if (kind != (byte)PoiKind.Harvestable && kind != (byte)PoiKind.Artifact)
                    throw new InvalidDataException($"POI kind {kind}");
                poi.Kind = (PoiKind)kind;
                poi.Value = reader.ReadSingle();
                poi.Harvests = reader.ReadInt32();
                poi.Artifact = reader.ReadString();
                if (float.IsNaN(poi.Value) || float.IsInfinity(poi.Value))
                    throw new InvalidDataException("bad POI value");
                update.Pois.Add(poi);
            }
            int inventories = reader.ReadUInt16();
            if (inventories > MaxInventories)
                throw new InvalidDataException($"{inventories} hex inventories (max {MaxInventories})");
            for (int i = 0; i < inventories; i++)
            {
                var inventory = new HexInventoryState { Q = reader.ReadInt32(), R = reader.ReadInt32() };
                int items = reader.ReadUInt16();
                if (items > HexInventoryState.MaxItems)
                    throw new InvalidDataException($"{items} hex items (max {HexInventoryState.MaxItems})");
                for (int j = 0; j < items; j++)
                {
                    var item = new HexItem { Id = reader.ReadString(), Mass = reader.ReadSingle(), State = reader.ReadByte() };
                    if (float.IsNaN(item.Mass) || float.IsInfinity(item.Mass) || item.Mass < 0f)
                        throw new InvalidDataException("bad hex item mass");
                    inventory.Items.Add(item);
                }
                update.Inventories.Add(inventory);
            }
            return update;
        }

        /// <summary>Order-independent fingerprint (masses and capacities to 1 g, charge to 0.1 %); the host sends on change.</summary>
        public ulong Fingerprint()
        {
            ulong hash = 1469598103934665603UL;
            ulong sum = 0;
            foreach (var poi in Pois)
                sum += Mix(poi.Key, (ulong)poi.Kind, Quantize(poi.Value * 1000f), (ulong)poi.Harvests, Text(poi.Artifact));
            foreach (var inventory in Inventories)
            {
                ulong items = 0;
                foreach (var item in inventory.Items)
                    items += Mix(Text(item.Id), Quantize(item.Mass * 1000f), item.State);
                sum += Mix(inventory.Key, 7UL, items);
            }
            return (hash ^ sum) * 1099511628211UL;
        }

        private static ulong Quantize(float value) => (ulong)(long)System.Math.Round(value);

        private static ulong Text(string? text)
        {
            ulong hash = 1469598103934665603UL;
            if (!string.IsNullOrEmpty(text))
                foreach (char c in text)
                    hash = (hash ^ c) * 1099511628211UL;
            return hash;
        }

        private static ulong Mix(params ulong[] parts)
        {
            ulong hash = 1469598103934665603UL;
            foreach (ulong part in parts)
            {
                hash ^= part + 0x9E3779B97F4A7C15UL + (hash << 6) + (hash >> 2);
                hash *= 1099511628211UL;
            }
            return hash;
        }

        private static ulong Mix(long key, ulong a, ulong b) => Mix((ulong)key, a, b);
        private static ulong Mix(long key, ulong a, ulong b, ulong c, ulong d) => Mix((ulong)key, a, b, c, d);
    }

    /// <summary>How the client's space POIs line up with the host's (by hex).</summary>
    public sealed class PoiPlan
    {
        /// <summary>(host entry, local index) for POIs both have; the client takes the host's values.</summary>
        public readonly List<KeyValuePair<PoiState, int>> Update = new List<KeyValuePair<PoiState, int>>();
        /// <summary>Host POIs the client does not have.</summary>
        public readonly List<PoiState> Missing = new List<PoiState>();
        /// <summary>Local indices of POIs the host no longer has (spent artifact POIs destroy themselves).</summary>
        public readonly List<int> Extra = new List<int>();
    }

    public static class PoiPlanner
    {
        public static PoiPlan Plan(IList<PoiState> host, IList<PoiState> local)
        {
            var plan = new PoiPlan();
            var byKey = new Dictionary<long, int>();
            for (int i = 0; i < local.Count; i++)
                byKey[Hex.Key(local[i].Q, local[i].R) ^ ((long)local[i].Kind << 60)] = i;
            var used = new HashSet<int>();
            foreach (var poi in host)
            {
                if (byKey.TryGetValue(poi.Key ^ ((long)poi.Kind << 60), out int index) && used.Add(index))
                    plan.Update.Add(new KeyValuePair<PoiState, int>(poi, index));
                else
                    plan.Missing.Add(poi);
            }
            for (int i = 0; i < local.Count; i++)
                if (!used.Contains(i))
                    plan.Extra.Add(i);
            return plan;
        }
    }
}
