#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.SharedUniverse
{
    public readonly struct SwappedConduitCell
    {
        public readonly int Cell;
        public readonly int ElementHash;
        public readonly float Mass;
        public readonly float Temperature;
        public readonly int DiseaseHash;
        public readonly int DiseaseCount;

        public SwappedConduitCell(int cell, int elementHash, float mass, float temperature, int diseaseHash, int diseaseCount)
        {
            Cell = cell;
            ElementHash = elementHash;
            Mass = mass;
            Temperature = temperature;
            DiseaseHash = diseaseHash;
            DiseaseCount = diseaseCount;
        }
    }

    public readonly struct SwappedEntombedItem
    {
        public readonly int Cell;
        public readonly int ElementId;
        public readonly float Mass;
        public readonly float Temperature;
        public readonly int DiseaseHash;
        public readonly int DiseaseCount;

        public SwappedEntombedItem(int cell, int elementId, float mass, float temperature, int diseaseHash, int diseaseCount)
        {
            Cell = cell;
            ElementId = elementId;
            Mass = mass;
            Temperature = temperature;
            DiseaseHash = diseaseHash;
            DiseaseCount = diseaseCount;
        }
    }

    public readonly struct SwappedFallingWaterParticle
    {
        public readonly float PosX;
        public readonly float PosY;
        public readonly float VelX;
        public readonly float VelY;
        public readonly int WorldIdx;
        public readonly int ElementHash;
        public readonly int DiseaseHash;
        public readonly float Mass;
        public readonly float Temperature;
        public readonly int DiseaseCount;

        public SwappedFallingWaterParticle(
            float posX, float posY, float velX, float velY, int worldIdx,
            int elementHash, int diseaseHash, float mass, float temperature, int diseaseCount)
        {
            PosX = posX;
            PosY = posY;
            VelX = velX;
            VelY = velY;
            WorldIdx = worldIdx;
            ElementHash = elementHash;
            DiseaseHash = diseaseHash;
            Mass = mass;
            Temperature = temperature;
            DiseaseCount = diseaseCount;
        }
    }

    public readonly struct SwappedUnstableGround
    {
        public readonly float PosX;
        public readonly float PosY;
        public readonly float PosZ;
        public readonly int ElementHash;
        public readonly float Mass;
        public readonly float Temperature;
        public readonly int DiseaseHash;
        public readonly int DiseaseCount;

        public SwappedUnstableGround(
            float posX, float posY, float posZ, int elementHash,
            float mass, float temperature, int diseaseHash, int diseaseCount)
        {
            PosX = posX;
            PosY = posY;
            PosZ = posZ;
            ElementHash = elementHash;
            Mass = mass;
            Temperature = temperature;
            DiseaseHash = diseaseHash;
            DiseaseCount = diseaseCount;
        }
    }

    public readonly struct SwappedScheduleBinding
    {
        public readonly int DupeInstanceId;
        public readonly string ScheduleName;
        public readonly int ScheduleIndex;

        public SwappedScheduleBinding(int dupeInstanceId, string scheduleName, int scheduleIndex)
        {
            DupeInstanceId = dupeInstanceId;
            ScheduleName = scheduleName ?? string.Empty;
            ScheduleIndex = scheduleIndex;
        }
    }

    /// <summary>
    /// Pure eligibility &amp; deterministic NetId allocation rules for zero-disruption live in-place
    /// single-home-planet rollback.
    /// </summary>
    public static class LiveWorldSwapRules
    {
        public const int MaxWireCompressedBytes = 32 * 1024 * 1024;
        public const int DefaultChunkBytes = 32 * 1024;

        /// <summary>
        /// Determines whether a single-world rollback can run live in-place without reloading the whole server.
        /// Scoped strictly to Home Planets with zero cross-world conflicts; non-home or conflicting worlds
        /// cleanly fall back to the battle-tested <c>ReloadSplicedCheckpoint</c> full reload.
        /// </summary>
        public static bool CanUseLiveSwap(
            bool isHomeWorld,
            bool isModuleInterior,
            bool hasCrossWorldConflicts,
            bool liveSwapEnabled,
            bool hasActiveReloadOrSwap,
            out string fallbackReason)
        {
            fallbackReason = string.Empty;
            if (!liveSwapEnabled)
            {
                fallbackReason = "live-swap-disabled";
                return false;
            }
            if (hasActiveReloadOrSwap)
            {
                fallbackReason = "operation-in-progress";
                return false;
            }
            if (isModuleInterior)
            {
                fallbackReason = "rocket-interior";
                return false;
            }
            if (!isHomeWorld)
            {
                fallbackReason = "not-home-world";
                return false;
            }
            if (hasCrossWorldConflicts)
            {
                fallbackReason = "cross-world-conflict";
                return false;
            }
            return true;
        }

        /// <summary>
        /// Deterministically allocates a non-zero NetId not present in <paramref name="usedNetIds"/> and adds it.
        /// Uses xorshift32 over a deterministic seed so Host and Clients remain 100% deterministic.
        /// </summary>
        public static int AllocateUniqueNetId(ref int seedState, HashSet<int> usedNetIds)
        {
            uint x = unchecked((uint)seedState);
            if (x == 0)
                x = 0x9E3779B9u;

            for (int guard = 0; guard < 1_000_000; guard++)
            {
                x ^= x << 13;
                x ^= x >> 17;
                x ^= x << 5;
                int candidate = unchecked((int)x);
                if (candidate != 0 && usedNetIds.Add(candidate))
                {
                    seedState = unchecked((int)x);
                    return candidate;
                }
            }

            // Monotonic linear fallback (practically unreachable).
            for (int c = 1; c < int.MaxValue; c++)
            {
                if (usedNetIds.Add(c))
                {
                    seedState = c;
                    return c;
                }
            }
            throw new InvalidOperationException("Exhausted NetId space during live world swap.");
        }

        /// <summary>
        /// Plans fresh, collision-free KPrefabID.InstanceIDs for already-live client entities (e.g. TargetLocator or
        /// post-join W_other spawns) whose IDs overlap an incoming LiveWorldSwapPayload. Relocating the live client
        /// entities (whose in-memory Ref&lt;T&gt; objects already cache direct references) instead of mutating the
        /// serialized payload keeps every opaque serialized Ref&lt;T&gt; (Geyser, StateMachine, Studyable, etc.) in the
        /// historical world 100% intact.
        /// </summary>
        public static Dictionary<int, int> PlanClientKPrefabIdRelocations(
            IEnumerable<int> incomingPayloadIds,
            ISet<int> occupiedLiveIds,
            ref int nextUniqueId)
        {
            var plan = new Dictionary<int, int>();
            if (incomingPayloadIds == null || occupiedLiveIds == null || occupiedLiveIds.Count == 0)
                return plan;

            int floor = nextUniqueId;
            foreach (int oid in occupiedLiveIds)
            {
                if (oid >= floor)
                    floor = oid + 1;
            }
            var collisions = new List<int>();
            foreach (int pid in incomingPayloadIds)
            {
                if (pid >= floor)
                    floor = pid + 1;
                if (pid != 0 && pid != -1 && occupiedLiveIds.Contains(pid))
                    collisions.Add(pid);
            }
            if (collisions.Count == 0)
            {
                if (floor > nextUniqueId)
                    nextUniqueId = floor;
                return plan;
            }

            collisions.Sort();
            nextUniqueId = Math.Max(nextUniqueId, floor + 256);
            for (int i = 0; i < collisions.Count; i++)
            {
                int oldId = collisions[i];
                if (!plan.ContainsKey(oldId))
                    plan[oldId] = nextUniqueId++;
            }
            return plan;
        }
    }

    /// <summary>
    /// Compact, self-contained binary snapshot of ONE Home Planet's historical state T0 prepared for
    /// live in-place hot-swap at live global time T1 on Host and every connected Client.
    /// Zero Unity/Klei runtime dependencies so round-trip serialization is unit-tested in Core Tests.
    /// </summary>
    public sealed class LiveWorldSwapPayload
    {
        public const int FormatVersion = 1;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("ONISWAP1");

        public int SwapId;
        public int WorldId;
        public WorldRect Rect;
        public int GridWidth;
        public int GridHeight;
        public double GlobalTimeAtSwap;
        public double TimeDeltaT1MinusT0;
        public double TargetActiveSeconds;
        public double TargetTotalPausedSeconds;
        public int OutputMaxInstanceId;
        public string WorldName = string.Empty;
        public string CheckpointLabel = string.Empty;
        public string RequesterName = string.Empty;

        public byte[] MergedKSerializationDirectory = Array.Empty<byte>();
        public byte[] SimMainRect = Array.Empty<byte>();
        public byte[] SimDiseaseRect = Array.Empty<byte>();
        public byte[] SimBackwallRect = Array.Empty<byte>();
        public byte[] GridVisibleRect = Array.Empty<byte>();
        public byte[] GridSpawnableRect = Array.Empty<byte>();
        public byte[] GridDamageRect = Array.Empty<byte>();

        public List<KsavPrefabGroup> EntityGroups = new List<KsavPrefabGroup>();
        public byte[] SolidConduitEntriesForW = Array.Empty<byte>();
        public List<SwappedConduitCell> GasConduitsForW = new List<SwappedConduitCell>();
        public List<SwappedConduitCell> LiquidConduitsForW = new List<SwappedConduitCell>();
        public List<SwappedEntombedItem> EntombedItemsForW = new List<SwappedEntombedItem>();
        public byte[] WorldGenSpawnersForW = Array.Empty<byte>();
        public List<SwappedFallingWaterParticle> FallingWaterForW = new List<SwappedFallingWaterParticle>();
        public byte[] BubbleManagerForW = Array.Empty<byte>();
        public List<SwappedUnstableGround> UnstableGroundForW = new List<SwappedUnstableGround>();
        public byte[] SpaceScannerForW = Array.Empty<byte>();
        public List<SwappedScheduleBinding> ScheduleBindingsForW = new List<SwappedScheduleBinding>();

        public bool HasImmigrationData;
        public float ImmigrationTimeRemaining;
        public int ImmigrationSpawnIdx;
        public bool ImmigrationAvailable;

        public byte[] ToCompressedBytes()
        {
            byte[] raw = SerializeRaw();
            return SingleWorldSaveSplicer.ZlibCompress(raw);
        }

        public static LiveWorldSwapPayload FromCompressedBytes(byte[] compressed)
        {
            if (compressed == null || compressed.Length < 6)
                throw new InvalidDataException("Compressed live world swap payload is too short.");
            byte[] raw = SingleWorldSaveSplicer.ZlibDecompress(compressed, 0, compressed.Length);
            return DeserializeRaw(raw);
        }

        public byte[] SerializeRaw()
        {
            using var ms = new MemoryStream(256 * 1024);
            using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            w.Write(Magic);
            w.Write(FormatVersion);
            w.Write(SwapId);
            w.Write(WorldId);
            w.Write(Rect.OffsetX);
            w.Write(Rect.OffsetY);
            w.Write(Rect.Width);
            w.Write(Rect.Height);
            w.Write(GridWidth);
            w.Write(GridHeight);
            w.Write(GlobalTimeAtSwap);
            w.Write(TimeDeltaT1MinusT0);
            w.Write(TargetActiveSeconds);
            w.Write(TargetTotalPausedSeconds);
            w.Write(OutputMaxInstanceId);
            w.Write(WorldName ?? string.Empty);
            w.Write(CheckpointLabel ?? string.Empty);
            w.Write(RequesterName ?? string.Empty);

            WriteBytes(w, MergedKSerializationDirectory);
            WriteBytes(w, SimMainRect);
            WriteBytes(w, SimDiseaseRect);
            WriteBytes(w, SimBackwallRect);
            WriteBytes(w, GridVisibleRect);
            WriteBytes(w, GridSpawnableRect);
            WriteBytes(w, GridDamageRect);

            w.Write(EntityGroups.Count);
            for (int g = 0; g < EntityGroups.Count; g++)
            {
                var grp = EntityGroups[g];
                SingleWorldSaveSplicer.WriteKleiString(w, grp.PrefabTag);
                w.Write(grp.Records.Count);
                for (int i = 0; i < grp.Records.Count; i++)
                    SingleWorldSaveSplicer.WriteSaveLoadRoot(w, grp.Records[i]);
            }

            WriteBytes(w, SolidConduitEntriesForW);

            WriteConduits(w, GasConduitsForW);
            WriteConduits(w, LiquidConduitsForW);

            w.Write(EntombedItemsForW.Count);
            for (int i = 0; i < EntombedItemsForW.Count; i++)
            {
                var e = EntombedItemsForW[i];
                w.Write(e.Cell);
                w.Write(e.ElementId);
                w.Write(e.Mass);
                w.Write(e.Temperature);
                w.Write(e.DiseaseHash);
                w.Write(e.DiseaseCount);
            }

            WriteBytes(w, WorldGenSpawnersForW);

            w.Write(FallingWaterForW.Count);
            for (int i = 0; i < FallingWaterForW.Count; i++)
            {
                var f = FallingWaterForW[i];
                w.Write(f.PosX);
                w.Write(f.PosY);
                w.Write(f.VelX);
                w.Write(f.VelY);
                w.Write(f.WorldIdx);
                w.Write(f.ElementHash);
                w.Write(f.DiseaseHash);
                w.Write(f.Mass);
                w.Write(f.Temperature);
                w.Write(f.DiseaseCount);
            }

            WriteBytes(w, BubbleManagerForW);

            w.Write(UnstableGroundForW.Count);
            for (int i = 0; i < UnstableGroundForW.Count; i++)
            {
                var u = UnstableGroundForW[i];
                w.Write(u.PosX);
                w.Write(u.PosY);
                w.Write(u.PosZ);
                w.Write(u.ElementHash);
                w.Write(u.Mass);
                w.Write(u.Temperature);
                w.Write(u.DiseaseHash);
                w.Write(u.DiseaseCount);
            }

            WriteBytes(w, SpaceScannerForW);

            w.Write(ScheduleBindingsForW.Count);
            for (int i = 0; i < ScheduleBindingsForW.Count; i++)
            {
                var sb = ScheduleBindingsForW[i];
                w.Write(sb.DupeInstanceId);
                w.Write(sb.ScheduleName ?? string.Empty);
                w.Write(sb.ScheduleIndex);
            }

            w.Write(HasImmigrationData);
            if (HasImmigrationData)
            {
                w.Write(ImmigrationTimeRemaining);
                w.Write(ImmigrationSpawnIdx);
                w.Write(ImmigrationAvailable);
            }

            w.Flush();
            return ms.ToArray();
        }

        public static LiveWorldSwapPayload DeserializeRaw(byte[] raw)
        {
            if (raw == null || raw.Length < Magic.Length + 8)
                throw new InvalidDataException("Live world swap payload is too short.");

            using var ms = new MemoryStream(raw, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            byte[] magic = r.ReadBytes(Magic.Length);
            for (int i = 0; i < Magic.Length; i++)
            {
                if (magic[i] != Magic[i])
                    throw new InvalidDataException("Invalid live world swap magic.");
            }

            int version = r.ReadInt32();
            if (version != FormatVersion)
                throw new InvalidDataException($"Unsupported live world swap format version {version}.");

            var p = new LiveWorldSwapPayload
            {
                SwapId = r.ReadInt32(),
                WorldId = r.ReadInt32(),
            };
            int ox = r.ReadInt32();
            int oy = r.ReadInt32();
            int rw = r.ReadInt32();
            int rh = r.ReadInt32();
            p.Rect = new WorldRect(p.WorldId, ox, oy, rw, rh);
            p.GridWidth = r.ReadInt32();
            p.GridHeight = r.ReadInt32();
            p.GlobalTimeAtSwap = r.ReadDouble();
            p.TimeDeltaT1MinusT0 = r.ReadDouble();
            p.TargetActiveSeconds = r.ReadDouble();
            p.TargetTotalPausedSeconds = r.ReadDouble();
            p.OutputMaxInstanceId = r.ReadInt32();
            p.WorldName = r.ReadString();
            p.CheckpointLabel = r.ReadString();
            p.RequesterName = r.ReadString();

            p.MergedKSerializationDirectory = ReadBytes(r, 8 * 1024 * 1024);
            p.SimMainRect = ReadBytes(r, 64 * 1024 * 1024);
            p.SimDiseaseRect = ReadBytes(r, 32 * 1024 * 1024);
            p.SimBackwallRect = ReadBytes(r, 48 * 1024 * 1024);
            p.GridVisibleRect = ReadBytes(r, 8 * 1024 * 1024);
            p.GridSpawnableRect = ReadBytes(r, 8 * 1024 * 1024);
            p.GridDamageRect = ReadBytes(r, 16 * 1024 * 1024);

            int groupCount = r.ReadInt32();
            if (groupCount < 0 || groupCount > 100000)
                throw new InvalidDataException($"Invalid entity group count {groupCount}.");
            p.EntityGroups = new List<KsavPrefabGroup>(groupCount);
            for (int g = 0; g < groupCount; g++)
            {
                string tag = SingleWorldSaveSplicer.ReadKleiString(r) ?? string.Empty;
                int recCount = r.ReadInt32();
                if (recCount < 0 || recCount > 500000)
                    throw new InvalidDataException($"Invalid entity record count {recCount} for '{tag}'.");
                var grp = new KsavPrefabGroup
                {
                    PrefabTag = tag,
                    Records = new List<SaveLoadRootRecord>(recCount),
                };
                for (int i = 0; i < recCount; i++)
                    grp.Records.Add(SingleWorldSaveSplicer.ReadSaveLoadRoot(r, tag));
                p.EntityGroups.Add(grp);
            }

            p.SolidConduitEntriesForW = ReadBytes(r, 32 * 1024 * 1024);
            p.GasConduitsForW = ReadConduits(r);
            p.LiquidConduitsForW = ReadConduits(r);

            int entombedCount = r.ReadInt32();
            if (entombedCount < 0 || entombedCount > 200000)
                throw new InvalidDataException($"Invalid entombed count {entombedCount}.");
            p.EntombedItemsForW = new List<SwappedEntombedItem>(entombedCount);
            for (int i = 0; i < entombedCount; i++)
            {
                p.EntombedItemsForW.Add(new SwappedEntombedItem(
                    r.ReadInt32(), r.ReadInt32(), r.ReadSingle(), r.ReadSingle(), r.ReadInt32(), r.ReadInt32()));
            }

            p.WorldGenSpawnersForW = ReadBytes(r, 16 * 1024 * 1024);

            int fwCount = r.ReadInt32();
            if (fwCount < 0 || fwCount > 200000)
                throw new InvalidDataException($"Invalid falling water count {fwCount}.");
            p.FallingWaterForW = new List<SwappedFallingWaterParticle>(fwCount);
            for (int i = 0; i < fwCount; i++)
            {
                p.FallingWaterForW.Add(new SwappedFallingWaterParticle(
                    r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadInt32(),
                    r.ReadInt32(), r.ReadInt32(), r.ReadSingle(), r.ReadSingle(), r.ReadInt32()));
            }

            p.BubbleManagerForW = ReadBytes(r, 16 * 1024 * 1024);

            int ugCount = r.ReadInt32();
            if (ugCount < 0 || ugCount > 200000)
                throw new InvalidDataException($"Invalid unstable ground count {ugCount}.");
            p.UnstableGroundForW = new List<SwappedUnstableGround>(ugCount);
            for (int i = 0; i < ugCount; i++)
            {
                p.UnstableGroundForW.Add(new SwappedUnstableGround(
                    r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadInt32(),
                    r.ReadSingle(), r.ReadSingle(), r.ReadInt32(), r.ReadInt32()));
            }

            p.SpaceScannerForW = ReadBytes(r, 4 * 1024 * 1024);

            int sbCount = r.ReadInt32();
            if (sbCount < 0 || sbCount > 10000)
                throw new InvalidDataException($"Invalid schedule binding count {sbCount}.");
            p.ScheduleBindingsForW = new List<SwappedScheduleBinding>(sbCount);
            for (int i = 0; i < sbCount; i++)
                p.ScheduleBindingsForW.Add(new SwappedScheduleBinding(r.ReadInt32(), r.ReadString(), r.ReadInt32()));

            p.HasImmigrationData = r.ReadBoolean();
            if (p.HasImmigrationData)
            {
                p.ImmigrationTimeRemaining = r.ReadSingle();
                p.ImmigrationSpawnIdx = r.ReadInt32();
                p.ImmigrationAvailable = r.ReadBoolean();
            }

            return p;
        }

        private static void WriteBytes(BinaryWriter w, byte[]? data)
        {
            if (data == null || data.Length == 0)
            {
                w.Write(0);
                return;
            }
            w.Write(data.Length);
            w.Write(data);
        }

        private static byte[] ReadBytes(BinaryReader r, int maxLen)
        {
            int len = r.ReadInt32();
            if (len < 0 || len > maxLen)
                throw new InvalidDataException($"Invalid swap byte slice length {len} (max {maxLen}).");
            if (len == 0)
                return Array.Empty<byte>();
            byte[] buf = r.ReadBytes(len);
            if (buf.Length != len)
                throw new EndOfStreamException($"Truncated swap byte slice: expected {len}, got {buf.Length}.");
            return buf;
        }

        private static void WriteConduits(BinaryWriter w, List<SwappedConduitCell> list)
        {
            w.Write(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                var c = list[i];
                w.Write(c.Cell);
                w.Write(c.ElementHash);
                w.Write(c.Mass);
                w.Write(c.Temperature);
                w.Write(c.DiseaseHash);
                w.Write(c.DiseaseCount);
            }
        }

        private static List<SwappedConduitCell> ReadConduits(BinaryReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > 500000)
                throw new InvalidDataException($"Invalid conduit count {count}.");
            var list = new List<SwappedConduitCell>(count);
            for (int i = 0; i < count; i++)
            {
                list.Add(new SwappedConduitCell(
                    r.ReadInt32(), r.ReadInt32(), r.ReadSingle(), r.ReadSingle(), r.ReadInt32(), r.ReadInt32()));
            }
            return list;
        }
    }
}
