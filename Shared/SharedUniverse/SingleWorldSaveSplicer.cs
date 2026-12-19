using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Rectangular tile bounds of a single ONI <c>WorldContainer</c> inside the flat global grid.
    /// </summary>
    public readonly struct WorldRect
    {
        public readonly int WorldId;
        public readonly int OffsetX;
        public readonly int OffsetY;
        public readonly int Width;
        public readonly int Height;

        public WorldRect(int worldId, int offsetX, int offsetY, int width, int height)
        {
            WorldId = worldId;
            OffsetX = offsetX;
            OffsetY = offsetY;
            Width = width;
            Height = height;
        }

        public int MaxXExclusive => OffsetX + Width;
        public int MaxYExclusive => OffsetY + Height;

        public bool ContainsTile(int x, int y)
        {
            return x >= OffsetX && x < OffsetX + Width && y >= OffsetY && y < OffsetY + Height;
        }

        public bool ContainsPosition(float x, float y)
        {
            int tx = (int)Math.Floor(x);
            int ty = (int)Math.Floor(y);
            return ContainsTile(tx, ty);
        }

        public bool ContainsCell(int cell, int gridWidth)
        {
            if (cell < 0 || gridWidth <= 0)
                return false;
            int x = cell % gridWidth;
            int y = cell / gridWidth;
            return ContainsTile(x, y);
        }

        /// <summary>
        /// True if any tile of the global chunk (16x16 square aligned to cell 0) overlaps this world's rectangle.
        /// Used by LiveWorldSwap broadcast/reconciler guards to hold W-overlapping chunks without stalling other worlds.
        /// </summary>
        public bool IntersectsChunk(int chunk, int gridWidth, int chunkSize = 16)
        {
            if (chunk < 0 || gridWidth <= 0 || chunkSize <= 0 || Width <= 0 || Height <= 0)
                return false;
            int perRow = Math.Max(1, (gridWidth + chunkSize - 1) / chunkSize);
            int cx = chunk % perRow;
            int cy = chunk / perRow;
            int cMinX = cx * chunkSize;
            int cMaxX = cMinX + chunkSize;
            int cMinY = cy * chunkSize;
            int cMaxY = cMinY + chunkSize;
            return cMinX < MaxXExclusive && cMaxX > OffsetX && cMinY < MaxYExclusive && cMaxY > OffsetY;
        }
    }

    public sealed class KSerializationTemplateEntry
    {
        public string TypeName = string.Empty;
        public byte[] RawBytes = Array.Empty<byte>();
    }

    public sealed class SaveComponentBlob
    {
        public string TypeName = string.Empty;
        public byte[] RawBytes = Array.Empty<byte>();
    }

    public sealed class SaveLoadRootRecord
    {
        public string PrefabTag = string.Empty;
        public float PosX, PosY, PosZ;
        public float RotX, RotY, RotZ, RotW;
        public float ScaleX, ScaleY, ScaleZ;
        public byte Flags;
        public List<SaveComponentBlob> Components = new List<SaveComponentBlob>();

        public SaveComponentBlob? FindComponent(string typeName)
        {
            for (int i = 0; i < Components.Count; i++)
            {
                if (string.Equals(Components[i].TypeName, typeName, StringComparison.Ordinal))
                    return Components[i];
            }
            return null;
        }

        public bool TryReadKPrefabInstanceId(out int instanceId)
        {
            instanceId = 0;
            var blob = FindComponent("KPrefabID");
            if (blob == null || blob.RawBytes.Length < 4)
                return false;
            // KPrefabID's serialized fields: InstanceID (Int32) is at offset 0 (first serialized field in KPrefabID).
            // Verify dynamically via template layout when available; default offset 0 matches U60 KPrefabID.
            instanceId = BitConverter.ToInt32(blob.RawBytes, 0);
            return true;
        }

        public bool TryWriteKPrefabInstanceId(int newInstanceId)
        {
            var blob = FindComponent("KPrefabID");
            if (blob == null || blob.RawBytes.Length < 4)
                return false;
            byte[] copy = (byte[])blob.RawBytes.Clone();
            byte[] idBytes = BitConverter.GetBytes(newInstanceId);
            Buffer.BlockCopy(idBytes, 0, copy, 0, 4);
            blob.RawBytes = copy;
            return true;
        }

        public bool TryReadMinionProxyTargetId(out int targetInstanceId)
        {
            targetInstanceId = 0;
            var blob = FindComponent("MinionAssignablesProxy");
            if (blob == null || blob.RawBytes.Length < 4)
                return false;
            targetInstanceId = BitConverter.ToInt32(blob.RawBytes, 0);
            return true;
        }

        public bool TryWriteMinionProxyTargetId(int newTargetId)
        {
            var blob = FindComponent("MinionAssignablesProxy");
            if (blob == null || blob.RawBytes.Length < 4)
                return false;
            byte[] copy = (byte[])blob.RawBytes.Clone();
            byte[] idBytes = BitConverter.GetBytes(newTargetId);
            Buffer.BlockCopy(idBytes, 0, copy, 0, 4);
            blob.RawBytes = copy;
            return true;
        }

        public bool TryReadClustercraftExteriorDoorTargetWorldId(out int targetWorldId)
        {
            targetWorldId = -1;
            var blob = FindComponent("ClustercraftExteriorDoor");
            if (blob == null || blob.RawBytes.Length < 4)
                return false;
            targetWorldId = BitConverter.ToInt32(blob.RawBytes, 0);
            return targetWorldId >= 0;
        }

        public bool TryReadEquippableAssigneeId(int assigneeRefOffset, out int assigneeId)
        {
            assigneeId = -1;
            var blob = FindComponent("Equippable");
            if (blob == null || assigneeRefOffset < 0 || blob.RawBytes.Length < assigneeRefOffset + 4)
                return false;
            int refLen = BitConverter.ToInt32(blob.RawBytes, assigneeRefOffset);
            if (refLen < 4 || blob.RawBytes.Length < assigneeRefOffset + 8)
                return false;
            assigneeId = BitConverter.ToInt32(blob.RawBytes, assigneeRefOffset + 4);
            return true;
        }

        public bool TryWriteEquippableAssigneeId(int assigneeRefOffset, int newAssigneeId)
        {
            var blob = FindComponent("Equippable");
            return blob != null && TryWriteRefFieldId(blob, assigneeRefOffset, newAssigneeId);
        }

        public static bool TryReadRefFieldId(SaveComponentBlob? blob, int refOffset, out int id)
        {
            id = -1;
            if (blob == null || refOffset < 0 || blob.RawBytes.Length < refOffset + 4)
                return false;
            int refLen = BitConverter.ToInt32(blob.RawBytes, refOffset);
            if (refLen < 4 || blob.RawBytes.Length < refOffset + 8)
                return false;
            id = BitConverter.ToInt32(blob.RawBytes, refOffset + 4);
            return true;
        }

        public static bool TryWriteRefFieldId(SaveComponentBlob? blob, int refOffset, int newId)
        {
            if (blob == null || refOffset < 0 || blob.RawBytes.Length < refOffset + 8)
                return false;
            int refLen = BitConverter.ToInt32(blob.RawBytes, refOffset);
            if (refLen < 4)
                return false;
            byte[] copy = (byte[])blob.RawBytes.Clone();
            byte[] idBytes = BitConverter.GetBytes(newId);
            Buffer.BlockCopy(idBytes, 0, copy, refOffset + 4, 4);
            blob.RawBytes = copy;
            return true;
        }

        public const string NetworkIdentityTypeName = "ONI_Together.Networking.Components.NetworkIdentity";

        public bool TryReadNetworkIdentityNetId(out int netId)
        {
            netId = 0;
            var blob = FindComponent(NetworkIdentityTypeName);
            if (blob == null || blob.RawBytes.Length < 4)
                return false;
            netId = BitConverter.ToInt32(blob.RawBytes, 0);
            return true;
        }

        public bool TryWriteNetworkIdentityNetId(int newNetId)
        {
            var blob = FindComponent(NetworkIdentityTypeName);
            if (blob == null || blob.RawBytes.Length < 4)
                return false;
            byte[] copy = (byte[])blob.RawBytes.Clone();
            byte[] idBytes = BitConverter.GetBytes(newNetId);
            Buffer.BlockCopy(idBytes, 0, copy, 0, 4);
            blob.RawBytes = copy;
            return true;
        }
    }

    public sealed class KsavPrefabGroup
    {
        public string PrefabTag = string.Empty;
        public List<SaveLoadRootRecord> Records = new List<SaveLoadRootRecord>();
    }

    public sealed class KsavSection
    {
        public int MajorVersion;
        public int MinorVersion;
        public List<KsavPrefabGroup> Groups = new List<KsavPrefabGroup>();
    }

    public sealed class SimSaveSection
    {
        public const int ExpectedVersion = 15;
        public const int HeaderSize = 29;
        public const int BytesPerCellMain = 16;     // int32 elemHash, float temp, float mass, float radiation
        public const int BytesPerCellDisease = 8;   // int32 diseaseHash, int32 diseaseCount
        public const int BytesPerCellBackwall = 12; // int32 backwallElemHash, float mass, float temp

        public int Version;
        public int SimWidth;  // Grid.WidthInCells + 2
        public int SimHeight; // Grid.HeightInCells + 2
        public int XOffset;
        public int YOffset;
        public byte Flags;
        public byte[] RawBytes = Array.Empty<byte>();

        public int GridWidth => SimWidth - 2;
        public int GridHeight => SimHeight - 2;
    }

    public sealed class SaveFileDocument
    {
        public uint BuildVersion;
        public uint HeaderVersion;
        public int IsCompressed;
        public byte[] HeaderJsonBytes = Array.Empty<byte>();
        public List<KSerializationTemplateEntry> DirectoryTemplates = new List<KSerializationTemplateEntry>();
        public byte[] DirectoryRawBytes = Array.Empty<byte>();

        /// <summary>Raw bytes of decompressed body before SIMSAVE ("world" + SaveFileRoot + Game.SaveSettings).</summary>
        public byte[] PrefixSection = Array.Empty<byte>();
        public SimSaveSection SimSave = new SimSaveSection();
        public KsavSection Ksav = new KsavSection();
        /// <summary>Raw bytes of decompressed body after KSAV ("Game+GameSaveData").</summary>
        public byte[] GameSaveDataSection = Array.Empty<byte>();
    }

    public sealed class CrossWorldConflictReport
    {
        public bool HasConflict => Conflicts.Count > 0;
        public List<string> Conflicts { get; } = new List<string>();
        public List<int> HistoricalWorldDupeIds { get; } = new List<int>();
        public List<int> LiveWorldDupeIds { get; } = new List<int>();
        public List<int> HistoricalWorldRocketIds { get; } = new List<int>();
        public List<int> LiveWorldRocketIds { get; } = new List<int>();
    }

    public sealed class SingleWorldSpliceOptions
    {
        public WorldRect TargetWorld;
        /// <summary>Optional KPrefabID InstanceID offset inside KPrefabID component blob (default 0).</summary>
        public int KPrefabInstanceIdOffset = 0;
        /// <summary>Optional delegate to splice SaveFileRoot + Game.SaveSettings prefix bytes (args: liveDir, histDir, livePrefix, histPrefix, minNextUniqueId).</summary>
        public Func<byte[], byte[], byte[], byte[], int, byte[]>? SplicePrefixSectionWithMinUniqueId;
        /// <summary>Legacy 4-arg prefix splicer delegate kept for compatibility.</summary>
        public Func<byte[], byte[], byte[], byte[], byte[]>? SplicePrefixSection;
        /// <summary>Optional delegate to splice Game+GameSaveData bytes (args: liveDir, histDir, liveGsd, histGsd).</summary>
        public Func<byte[], byte[], byte[], byte[], byte[]>? SpliceGameSaveDataSection;
        /// <summary>Optional delegate to splice individual SaveGame (group 0) component blobs (args: liveDir, histDir, compName, liveComp, histComp).</summary>
        public Func<byte[], byte[], string, byte[]?, byte[]?, byte[]?>? SpliceSaveGameComponent;
        /// <summary>Optional delegate called AFTER all section splicers run to capture any newly registered KSerialization templates from runtime Serializer.Serialize calls.</summary>
        public Func<byte[]>? GetExtraDirectoryBytes;
        /// <summary>Optional runtime predicate identifying prefabs that carry SimCellOccupier ([SkipSaveFileSerialization] so not present in KSAV blobs).</summary>
        public Func<string, bool>? IsSimCellOccupierPrefab;
        /// <summary>Optional runtime predicate identifying prefabs that carry ClusterGridEntity (starmap entities at (0,0,0)).</summary>
        public Func<string, bool>? IsClusterGridEntityPrefab;
        /// <summary>Optional runtime reader extracting StoredMinionIdentity KPrefabID InstanceIDs from a MinionStorage component blob (args: dirBytes, compRawBytes).</summary>
        public Func<byte[], byte[], List<int>>? ReadMinionStorageTargetIds;
        /// <summary>Optional cross-world PodMail safety validator (args: liveDir, histDir, livePodMailBlob, histPodMailBlob, targetWorldId) -> conflict message or null.</summary>
        public Func<byte[], byte[], byte[]?, byte[]?, int, string?>? ValidatePodMailConflict;
        /// <summary>Optional world-id lookup for docked rocket interiors (rocket worldId -> parent worldId) in Live and Historical.</summary>
        public Dictionary<int, int>? LiveInteriorParentByWorld;
        public Dictionary<int, int>? HistoricalInteriorParentByWorld;
    }

    public sealed class SingleWorldSpliceResult
    {
        public bool Success;
        public string Error = string.Empty;
        public CrossWorldConflictReport ConflictReport = new CrossWorldConflictReport();
        public byte[] OutputSaveBytes = Array.Empty<byte>();
        public int SplicedSimCells;
        public int ReplacedEntityCount;
        public int KeptOtherWorldEntityCount;
        public int DeduplicatedInstanceIds;
        public int MergedTemplateCount;
        public int OutputMaxInstanceId;
    }

    public sealed class TargetWorldLiveSwapExtract
    {
        public List<KsavPrefabGroup> EntityGroups = new List<KsavPrefabGroup>();
        public byte[] SolidConduitEntriesForTarget = Array.Empty<byte>();
        public Dictionary<int, int> RemappedInstanceIds = new Dictionary<int, int>();
        public HashSet<int> TargetHistoricalDupeOriginalIds = new HashSet<int>();
        public int ReplacedEntityCount;
        public int DeduplicatedInstanceIds;
        public int DeduplicatedNetIds;
        public int OutputMaxInstanceId;
    }

    /// <summary>
    /// Pure deterministic ONI <c>.sav</c> container parser, cross-world migration safety validator,
    /// and single-world binary splicer (SIMSAVE v15 + KSAV + KSerialization directory union + zlib framing).
    /// Zero Unity/Klei dependencies so every byte operation is unit-tested directly in <c>ONI_Together.Core.Tests</c>.
    /// </summary>
    public static class SingleWorldSaveSplicer
    {
        private static readonly byte[] SimSaveMagic = Encoding.ASCII.GetBytes("SIMSAVE\0");
        private static readonly byte[] KsavMagic = Encoding.ASCII.GetBytes("KSAV");

        public static SaveFileDocument Parse(byte[] saveBytes)
        {
            if (saveBytes == null || saveBytes.Length < 20)
                throw new InvalidDataException("Save buffer is too short.");

            using var ms = new MemoryStream(saveBytes, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            var doc = new SaveFileDocument
            {
                BuildVersion = r.ReadUInt32(),
            };
            int headerSize = r.ReadInt32();
            if (headerSize < 0 || headerSize > 16 * 1024 * 1024)
                throw new InvalidDataException($"Invalid save header size: {headerSize}");
            doc.HeaderVersion = r.ReadUInt32();
            doc.IsCompressed = r.ReadInt32();
            doc.HeaderJsonBytes = r.ReadBytes(headerSize);
            if (doc.HeaderJsonBytes.Length != headerSize)
                throw new InvalidDataException("Truncated save header JSON.");

            long dirStart = ms.Position;
            doc.DirectoryTemplates = ReadKSerializationDirectory(r);
            long dirEnd = ms.Position;
            doc.DirectoryRawBytes = new byte[dirEnd - dirStart];
            Buffer.BlockCopy(saveBytes, (int)dirStart, doc.DirectoryRawBytes, 0, doc.DirectoryRawBytes.Length);

            int bodyCompressedLen = (int)(saveBytes.Length - dirEnd);
            byte[] bodyBytes;
            if (doc.IsCompressed != 0)
            {
                bodyBytes = ZlibDecompress(saveBytes, (int)dirEnd, bodyCompressedLen);
            }
            else
            {
                bodyBytes = new byte[bodyCompressedLen];
                Buffer.BlockCopy(saveBytes, (int)dirEnd, bodyBytes, 0, bodyCompressedLen);
            }

            ParseBody(bodyBytes, doc);
            return doc;
        }

        public static byte[] Write(SaveFileDocument doc)
        {
            if (doc == null)
                throw new ArgumentNullException(nameof(doc));

            byte[] bodyBytes = WriteBody(doc);
            byte[] dirBytes = WriteKSerializationDirectory(doc.DirectoryTemplates);

            using var ms = new MemoryStream(bodyBytes.Length / 4 + dirBytes.Length + 512);
            using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            w.Write(doc.BuildVersion);
            w.Write(doc.HeaderJsonBytes.Length);
            w.Write(doc.HeaderVersion);
            w.Write(doc.IsCompressed);
            w.Write(doc.HeaderJsonBytes);
            w.Write(dirBytes);
            w.Flush();

            if (doc.IsCompressed != 0)
            {
                byte[] compressed = ZlibCompress(bodyBytes);
                ms.Write(compressed, 0, compressed.Length);
            }
            else
            {
                ms.Write(bodyBytes, 0, bodyBytes.Length);
            }

            return ms.ToArray();
        }

        public static List<KSerializationTemplateEntry> MergeDirectories(
            IReadOnlyList<KSerializationTemplateEntry> liveTemplates,
            IReadOnlyList<KSerializationTemplateEntry> historicalTemplates,
            bool strictSchemaCheck = true)
        {
            var merged = new List<KSerializationTemplateEntry>(liveTemplates.Count + 16);
            var byName = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            for (int i = 0; i < liveTemplates.Count; i++)
            {
                var t = liveTemplates[i];
                if (!byName.ContainsKey(t.TypeName))
                {
                    byName[t.TypeName] = t.RawBytes;
                    merged.Add(t);
                }
            }
            for (int i = 0; i < historicalTemplates.Count; i++)
            {
                var t = historicalTemplates[i];
                if (byName.TryGetValue(t.TypeName, out byte[]? existingBytes))
                {
                    if (strictSchemaCheck && !BytesEqual(existingBytes, t.RawBytes))
                    {
                        throw new InvalidDataException($"KSerialization 模板 '{t.TypeName}' 结构在当前存档与历史检查点间不一致（可能经历过游戏版本或 Mod 变更），已中止单星拼接以防坏档。");
                    }
                    continue;
                }
                byName[t.TypeName] = t.RawBytes;
                merged.Add(t);
            }
            return merged;
        }

        private static bool BytesEqual(byte[]? a, byte[]? b)
        {
            if (ReferenceEquals(a, b))
                return true;
            if (a == null || b == null || a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                    return false;
            }
            return true;
        }

        /// <summary>
        /// Validates whether any duplicant (living or stored in MinionStorage), rocket interior/module,
        /// or PodMail shipment crossed <paramref name="targetWorld"/>'s boundary between T0 and T1.
        /// </summary>
        public static CrossWorldConflictReport ValidateCrossWorldSafety(
            SaveFileDocument live,
            SaveFileDocument historical,
            WorldRect targetWorld,
            Dictionary<int, int>? liveInteriorParents = null,
            Dictionary<int, int>? histInteriorParents = null,
            Func<byte[], byte[], List<int>>? readMinionStorageTargetIds = null)
        {
            var report = new CrossWorldConflictReport();

            var histStoredInTarget = CollectStoredMinionIdsInWorld(historical.Ksav, historical.DirectoryRawBytes, targetWorld, readMinionStorageTargetIds);
            var liveStoredInTarget = CollectStoredMinionIdsInWorld(live.Ksav, live.DirectoryRawBytes, targetWorld, readMinionStorageTargetIds);

            var histDupesInTarget = new Dictionary<int, string>();
            var histDupesOutside = new Dictionary<int, string>();
            CollectDuplicants(historical.Ksav, targetWorld, histStoredInTarget, histDupesInTarget, histDupesOutside);

            var liveDupesInTarget = new Dictionary<int, string>();
            var liveDupesOutside = new Dictionary<int, string>();
            CollectDuplicants(live.Ksav, targetWorld, liveStoredInTarget, liveDupesInTarget, liveDupesOutside);

            report.HistoricalWorldDupeIds.AddRange(histDupesInTarget.Keys);
            report.LiveWorldDupeIds.AddRange(liveDupesInTarget.Keys);

            // Case 1: Duplicant was on target world at T0, but is now alive on ANOTHER world at T1 -> rollback would CLONE them!
            foreach (var kv in histDupesInTarget)
            {
                if (liveDupesOutside.ContainsKey(kv.Key))
                    report.Conflicts.Add($"复制人 {kv.Value} (ID={kv.Key}) 在该存档点之后已迁移至其他星球，单独回档会导致复制人重复。");
            }

            // Case 2: Duplicant was on ANOTHER world at T0, but migrated INTO target world by T1 -> rollback would DELETE them!
            foreach (var kv in liveDupesInTarget)
            {
                if (histDupesOutside.ContainsKey(kv.Key))
                    report.Conflicts.Add($"复制人 {kv.Value} (ID={kv.Key}) 在该存档点之后从其他星球迁入本星，单独回档会导致该复制人消失。");
            }

            // Case 3: Rocket interior worldIds AND rocket modules on targetWorld compared in SEPARATE sets (never mixing worldId & InstanceID!).
            CollectRocketsOnWorld(historical.Ksav, targetWorld, histInteriorParents, out var histInteriorWorlds, out var histRocketModules);
            CollectRocketsOnWorld(live.Ksav, targetWorld, liveInteriorParents, out var liveInteriorWorlds, out var liveRocketModules);

            report.HistoricalWorldRocketIds.AddRange(histInteriorWorlds);
            report.HistoricalWorldRocketIds.AddRange(histRocketModules);
            report.LiveWorldRocketIds.AddRange(liveInteriorWorlds);
            report.LiveWorldRocketIds.AddRange(liveRocketModules);

            foreach (int intWid in histInteriorWorlds)
            {
                if (!liveInteriorWorlds.Contains(intWid))
                    report.Conflicts.Add($"火箭内舱 (w{intWid}) 在该存档点之后离开或拆离了本星，无法安全单星回档。");
            }
            foreach (int intWid in liveInteriorWorlds)
            {
                if (!histInteriorWorlds.Contains(intWid))
                    report.Conflicts.Add($"火箭内舱 (w{intWid}) 在该存档点之后降落或新建于本星，无法安全单星回档。");
            }
            foreach (int modId in histRocketModules)
            {
                if (!liveRocketModules.Contains(modId))
                    report.Conflicts.Add($"火箭模块 (ID={modId}) 在该存档点之后起飞、拆离或改装，无法安全单星回档。");
            }
            foreach (int modId in liveRocketModules)
            {
                if (!histRocketModules.Contains(modId))
                    report.Conflicts.Add($"火箭模块 (ID={modId}) 在该存档点之后降落、新建或改装于本星，无法安全单星回档。");
            }

            return report;
        }

        /// <summary>
        /// Performs a complete deterministic single-world splice: takes <paramref name="liveBytes"/> (T1) as the base,
        /// replaces ONLY <paramref name="options"/>.<see cref="SingleWorldSpliceOptions.TargetWorld"/> from
        /// <paramref name="historicalBytes"/> (T0), validates cross-world dupe/rocket invariants, merges KSerialization
        /// directories, splices SIMSAVE v15 cells + KSAV entities + paired MinionAssignablesProxies, and deduplicates IDs.
        /// </summary>
        public static SingleWorldSpliceResult Splice(
            byte[] liveBytes,
            byte[] historicalBytes,
            SingleWorldSpliceOptions options)
        {
            var result = new SingleWorldSpliceResult();
            if (options == null)
            {
                result.Error = "missing splice options";
                return result;
            }

            SaveFileDocument live;
            SaveFileDocument hist;
            try
            {
                live = Parse(liveBytes);
                hist = Parse(historicalBytes);
            }
            catch (Exception ex)
            {
                result.Error = $"存档解析失败: {ex.Message}";
                return result;
            }

            if (live.SimSave.SimWidth != hist.SimSave.SimWidth || live.SimSave.SimHeight != hist.SimSave.SimHeight)
            {
                result.Error = $"存档网格尺寸不一致 (Live={live.SimSave.GridWidth}x{live.SimSave.GridHeight}, Hist={hist.SimSave.GridWidth}x{hist.SimSave.GridHeight})";
                return result;
            }

            var conflict = ValidateCrossWorldSafety(
                live, hist, options.TargetWorld,
                options.LiveInteriorParentByWorld,
                options.HistoricalInteriorParentByWorld,
                options.ReadMinionStorageTargetIds);

            if (options.ValidatePodMailConflict != null)
            {
                var liveSg = FindSaveGameRecord(live.Ksav);
                var histSg = FindSaveGameRecord(hist.Ksav);
                var liveMail = FindPodMailBlob(liveSg);
                var histMail = FindPodMailBlob(histSg);
                string? mailErr = options.ValidatePodMailConflict(live.DirectoryRawBytes, hist.DirectoryRawBytes, liveMail, histMail, options.TargetWorld.WorldId);
                if (!string.IsNullOrEmpty(mailErr))
                    conflict.Conflicts.Add(mailErr!);
            }

            result.ConflictReport = conflict;
            if (conflict.HasConflict)
            {
                result.Error = string.Join("\n", conflict.Conflicts);
                return result;
            }

            // 1. Merge KSerialization directories with strict schema check (rejects mismatched template byte layouts).
            List<KSerializationTemplateEntry> mergedTemplates;
            try
            {
                mergedTemplates = MergeDirectories(live.DirectoryTemplates, hist.DirectoryTemplates, strictSchemaCheck: true);
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                return result;
            }
            result.MergedTemplateCount = mergedTemplates.Count;

            // 2. Splice SIMSAVE v15 native cell rectangle.
            byte[] splicedSim;
            int copiedCells;
            try
            {
                splicedSim = SpliceSimSaveRect(live.SimSave, hist.SimSave, options.TargetWorld, out copiedCells);
            }
            catch (Exception ex)
            {
                result.Error = ex.Message;
                return result;
            }
            result.SplicedSimCells = copiedCells;

            // 3. Splice KSAV entities (SaveGame group 0 + 2-pass SimCellOccupier ordering + inline Storage/SolidConduit ID dedup + Equippable/StoredMinion pairing).
            Func<string, byte[]?, byte[]?, byte[]?>? boundCompSplicer = options.SpliceSaveGameComponent != null
                ? (name, lc, hc) => options.SpliceSaveGameComponent(live.DirectoryRawBytes, hist.DirectoryRawBytes, name, lc, hc)
                : null;
            KsavSection splicedKsav;
            int replacedCount, keptCount, dedupCount, outputMaxInstanceId;
            try
            {
                splicedKsav = SpliceKsav(
                    live,
                    hist,
                    options,
                    boundCompSplicer,
                    out replacedCount,
                    out keptCount,
                    out dedupCount,
                    out outputMaxInstanceId);
            }
            catch (Exception ex)
            {
                result.Error = $"KSAV 实体拼接失败: {ex.Message}";
                return result;
            }
            result.ReplacedEntityCount = replacedCount;
            result.KeptOtherWorldEntityCount = keptCount;
            result.DeduplicatedInstanceIds = dedupCount;
            result.OutputMaxInstanceId = outputMaxInstanceId;

            // 4. Splice Prefix (SaveFileRoot + Game.SaveSettings with aligned nextUniqueID) & GameSaveData via host callbacks.
            byte[] splicedPrefix;
            byte[] splicedGameSaveData;
            try
            {
                if (options.SplicePrefixSectionWithMinUniqueId != null)
                    splicedPrefix = options.SplicePrefixSectionWithMinUniqueId(live.DirectoryRawBytes, hist.DirectoryRawBytes, live.PrefixSection, hist.PrefixSection, outputMaxInstanceId);
                else if (options.SplicePrefixSection != null)
                    splicedPrefix = options.SplicePrefixSection(live.DirectoryRawBytes, hist.DirectoryRawBytes, live.PrefixSection, hist.PrefixSection);
                else
                    splicedPrefix = live.PrefixSection;

                splicedGameSaveData = options.SpliceGameSaveDataSection != null
                    ? options.SpliceGameSaveDataSection(live.DirectoryRawBytes, hist.DirectoryRawBytes, live.GameSaveDataSection, hist.GameSaveDataSection)
                    : live.GameSaveDataSection;
            }
            catch (Exception ex)
            {
                result.Error = $"存档附加段拼接失败: {ex.Message}";
                return result;
            }

            // 5. Merge any additional KSerialization templates registered during host Serializer.Serialize calls.
            if (options.GetExtraDirectoryBytes != null)
            {
                byte[] extraDir = options.GetExtraDirectoryBytes();
                if (extraDir != null && extraDir.Length >= 4)
                {
                    using var ems = new MemoryStream(extraDir, writable: false);
                    using var er = new BinaryReader(ems, Encoding.UTF8, leaveOpen: true);
                    var extraTemplates = ReadKSerializationDirectory(er);
                    mergedTemplates = MergeDirectories(mergedTemplates, extraTemplates, strictSchemaCheck: false);
                    result.MergedTemplateCount = mergedTemplates.Count;
                }
            }

            var outputDoc = new SaveFileDocument
            {
                BuildVersion = live.BuildVersion,
                HeaderVersion = live.HeaderVersion,
                IsCompressed = live.IsCompressed,
                HeaderJsonBytes = live.HeaderJsonBytes,
                DirectoryTemplates = mergedTemplates,
                PrefixSection = splicedPrefix,
                SimSave = new SimSaveSection
                {
                    Version = live.SimSave.Version,
                    SimWidth = live.SimSave.SimWidth,
                    SimHeight = live.SimSave.SimHeight,
                    XOffset = live.SimSave.XOffset,
                    YOffset = live.SimSave.YOffset,
                    Flags = live.SimSave.Flags,
                    RawBytes = splicedSim,
                },
                Ksav = splicedKsav,
                GameSaveDataSection = splicedGameSaveData,
            };

            result.OutputSaveBytes = Write(outputDoc);
            result.Success = true;
            return result;
        }

        /// <summary>
        /// Deterministic byte-level rectangle copy across all 3 arrays of ONI SIMSAVE v15:
        /// Main cells (16B/cell), Disease (8B/cell), and Backwall (12B/cell).
        /// Game tile (x, y) maps to simCell = (y + 1) * simWidth + (x + 1).
        /// </summary>
        public static byte[] SpliceSimSaveRect(
            SimSaveSection live,
            SimSaveSection historical,
            WorldRect targetWorld,
            out int copiedCells)
        {
            if (live.Version != SimSaveSection.ExpectedVersion || historical.Version != SimSaveSection.ExpectedVersion)
                throw new InvalidDataException($"不兼容的 SIMSAVE 网格版本（当前={live.Version}，历史={historical.Version}，仅支持 v{SimSaveSection.ExpectedVersion}），游戏大版本升级后无法跨版本单星拼接。");

            int sw = live.SimWidth;
            int sh = live.SimHeight;
            int simCellCount = sw * sh;
            int expectedLen = SimSaveSection.HeaderSize
                + simCellCount * (SimSaveSection.BytesPerCellMain + SimSaveSection.BytesPerCellDisease + SimSaveSection.BytesPerCellBackwall);
            if (live.RawBytes.Length != expectedLen || historical.RawBytes.Length != expectedLen)
                throw new InvalidDataException($"Unexpected SIMSAVE byte length (live={live.RawBytes.Length}, hist={historical.RawBytes.Length}, expected={expectedLen})");

            byte[] output = (byte[])live.RawBytes.Clone();

            int mainBase = SimSaveSection.HeaderSize;
            int diseaseBase = mainBase + simCellCount * SimSaveSection.BytesPerCellMain;
            int backwallBase = diseaseBase + simCellCount * SimSaveSection.BytesPerCellDisease;

            int minX = Math.Max(0, targetWorld.OffsetX);
            int maxX = Math.Min(live.GridWidth, targetWorld.MaxXExclusive);
            int minY = Math.Max(0, targetWorld.OffsetY);
            int maxY = Math.Min(live.GridHeight, targetWorld.MaxYExclusive);
            int rowCells = Math.Max(0, maxX - minX);
            copiedCells = 0;

            if (rowCells <= 0 || maxY <= minY)
                return output;

            for (int y = minY; y < maxY; y++)
            {
                int rowSimStart = (y + 1) * sw + (minX + 1);
                Buffer.BlockCopy(
                    historical.RawBytes, mainBase + rowSimStart * SimSaveSection.BytesPerCellMain,
                    output, mainBase + rowSimStart * SimSaveSection.BytesPerCellMain,
                    rowCells * SimSaveSection.BytesPerCellMain);

                Buffer.BlockCopy(
                    historical.RawBytes, diseaseBase + rowSimStart * SimSaveSection.BytesPerCellDisease,
                    output, diseaseBase + rowSimStart * SimSaveSection.BytesPerCellDisease,
                    rowCells * SimSaveSection.BytesPerCellDisease);

                Buffer.BlockCopy(
                    historical.RawBytes, backwallBase + rowSimStart * SimSaveSection.BytesPerCellBackwall,
                    output, backwallBase + rowSimStart * SimSaveSection.BytesPerCellBackwall,
                    rowCells * SimSaveSection.BytesPerCellBackwall);

                copiedCells += rowCells;
            }

            return output;
        }

        /// <summary>
        /// Extracts ONLY <paramref name="targetWorld"/>'s compact rectangular SIMSAVE v15 slices:
        /// Main (16 B/cell), Disease (8 B/cell), and Backwall (12 B/cell), row-major from (OffsetX, OffsetY).
        /// </summary>
        public static void ExtractSimSaveRect(
            SimSaveSection sim,
            WorldRect targetWorld,
            out byte[] mainRect,
            out byte[] diseaseRect,
            out byte[] backwallRect)
        {
            if (sim == null)
                throw new ArgumentNullException(nameof(sim));
            if (sim.Version != SimSaveSection.ExpectedVersion)
                throw new InvalidDataException($"Unsupported SIMSAVE version {sim.Version} (expected {SimSaveSection.ExpectedVersion}).");

            int sw = sim.SimWidth;
            int sh = sim.SimHeight;
            int simCellCount = sw * sh;
            int expectedLen = SimSaveSection.HeaderSize
                + simCellCount * (SimSaveSection.BytesPerCellMain + SimSaveSection.BytesPerCellDisease + SimSaveSection.BytesPerCellBackwall);
            if (sim.RawBytes.Length != expectedLen)
                throw new InvalidDataException($"Unexpected SIMSAVE length {sim.RawBytes.Length} (expected {expectedLen}).");

            int w = Math.Max(0, targetWorld.Width);
            int h = Math.Max(0, targetWorld.Height);
            int rectCells = w * h;
            mainRect = new byte[rectCells * SimSaveSection.BytesPerCellMain];
            diseaseRect = new byte[rectCells * SimSaveSection.BytesPerCellDisease];
            backwallRect = new byte[rectCells * SimSaveSection.BytesPerCellBackwall];
            if (rectCells == 0)
                return;

            int mainBase = SimSaveSection.HeaderSize;
            int diseaseBase = mainBase + simCellCount * SimSaveSection.BytesPerCellMain;
            int backwallBase = diseaseBase + simCellCount * SimSaveSection.BytesPerCellDisease;

            int minX = Math.Max(0, targetWorld.OffsetX);
            int maxX = Math.Min(sim.GridWidth, targetWorld.MaxXExclusive);
            int minY = Math.Max(0, targetWorld.OffsetY);
            int maxY = Math.Min(sim.GridHeight, targetWorld.MaxYExclusive);
            int rowCells = Math.Max(0, maxX - minX);
            if (rowCells <= 0 || maxY <= minY)
                return;

            for (int y = minY; y < maxY; y++)
            {
                int srcSimStart = (y + 1) * sw + (minX + 1);
                int dstRowStart = (y - targetWorld.OffsetY) * w + (minX - targetWorld.OffsetX);

                Buffer.BlockCopy(
                    sim.RawBytes, mainBase + srcSimStart * SimSaveSection.BytesPerCellMain,
                    mainRect, dstRowStart * SimSaveSection.BytesPerCellMain,
                    rowCells * SimSaveSection.BytesPerCellMain);

                Buffer.BlockCopy(
                    sim.RawBytes, diseaseBase + srcSimStart * SimSaveSection.BytesPerCellDisease,
                    diseaseRect, dstRowStart * SimSaveSection.BytesPerCellDisease,
                    rowCells * SimSaveSection.BytesPerCellDisease);

                Buffer.BlockCopy(
                    sim.RawBytes, backwallBase + srcSimStart * SimSaveSection.BytesPerCellBackwall,
                    backwallRect, dstRowStart * SimSaveSection.BytesPerCellBackwall,
                    rowCells * SimSaveSection.BytesPerCellBackwall);
            }
        }

        /// <summary>
        /// Extracts ONLY <paramref name="options"/>.<see cref="SingleWorldSpliceOptions.TargetWorld"/>'s historical
        /// KSAV entities and SolidConduitSerializer items for a live in-place world swap, deduplicating BOTH
        /// <c>KPrefabID.InstanceID</c> and <c>NetworkIdentity.NetId</c> against all kept live entities on other worlds
        /// and ordering groups strictly so <c>SimCellOccupier</c> -> <c>MinionIdentity</c>/<c>StoredMinionIdentity</c>
        /// -> <c>MinionAssignablesProxy</c> -> regular/<c>Equippable</c> -> <c>StickerBomb</c> -> <c>*UnderConstruction</c>
        /// spawn cleanly in one frame on Host and every Client with identical canonical NetIds.
        /// </summary>
        public static TargetWorldLiveSwapExtract ExtractTargetWorldForLiveSwap(
            SaveFileDocument liveDoc,
            SaveFileDocument histDoc,
            SingleWorldSpliceOptions options,
            IEnumerable<int>? extraUsedNetIds = null)
        {
            if (liveDoc == null) throw new ArgumentNullException(nameof(liveDoc));
            if (histDoc == null) throw new ArgumentNullException(nameof(histDoc));
            if (options == null) throw new ArgumentNullException(nameof(options));

            var live = liveDoc.Ksav;
            var historical = histDoc.Ksav;
            var targetWorld = options.TargetWorld;
            int gridWidth = liveDoc.SimSave.GridWidth;

            int liveStorageHeaderBytes = ComputeFixedPrefixSizeFromDirectory(liveDoc.DirectoryTemplates, "Storage", defaultSize: 10);
            int histStorageHeaderBytes = ComputeFixedPrefixSizeFromDirectory(histDoc.DirectoryTemplates, "Storage", defaultSize: 10);
            int liveEquipAssigneeOffset = ComputeFieldOffsetFromDirectory(liveDoc.DirectoryTemplates, "Equippable", "assignee_identityRef", defaultOffset: 3);
            int histEquipAssigneeOffset = ComputeFieldOffsetFromDirectory(histDoc.DirectoryTemplates, "Equippable", "assignee_identityRef", defaultOffset: 3);

            var liveStoredTargetIds = CollectStoredMinionIdsInWorld(live, liveDoc.DirectoryRawBytes, targetWorld, options.ReadMinionStorageTargetIds);
            var histStoredTargetIds = CollectStoredMinionIdsInWorld(historical, histDoc.DirectoryRawBytes, targetWorld, options.ReadMinionStorageTargetIds);

            var liveTargetDupeIds = new HashSet<int>(liveStoredTargetIds);
            var histTargetDupeIds = new HashSet<int>(histStoredTargetIds);
            CollectDuplicantIdsInWorld(live, targetWorld, liveTargetDupeIds);
            CollectDuplicantIdsInWorld(historical, targetWorld, histTargetDupeIds);

            var liveTargetProxyIds = CollectMinionProxyIdsForDupes(live, liveTargetDupeIds);
            var histTargetProxyIds = CollectMinionProxyIdsForDupes(historical, histTargetDupeIds);

            var usedInstanceIds = new HashSet<int>();
            var usedNetIds = new HashSet<int>();
            if (extraUsedNetIds != null)
            {
                foreach (int nid in extraUsedNetIds)
                {
                    if (nid != 0)
                        usedNetIds.Add(nid);
                }
            }
            int localMaxId = 100000;

            void RegisterKept(SaveLoadRootRecord rec, int storageHeaderBytes)
            {
                if (rec.TryReadKPrefabInstanceId(out int id) && id != 0)
                {
                    usedInstanceIds.Add(id);
                    if (id > localMaxId) localMaxId = id;
                }
                if (rec.TryReadNetworkIdentityNetId(out int nid) && nid != 0)
                    usedNetIds.Add(nid);
                CollectInlineStorageIdsAndNetIds(rec, storageHeaderBytes, usedInstanceIds, usedNetIds, ref localMaxId);
            }

            // 1. Register all KEPT live records (other worlds + global singletons + SaveGame + other-world solid conduits).
            SaveLoadRootRecord? liveSaveGame = FindSaveGameRecord(live);
            SaveLoadRootRecord? histSaveGame = FindSaveGameRecord(historical);
            if (liveSaveGame != null)
            {
                RegisterKept(liveSaveGame, liveStorageHeaderBytes);
                var liveScs = liveSaveGame.FindComponent("SolidConduitSerializer");
                if (liveScs != null && liveScs.RawBytes.Length >= 4)
                {
                    foreach (var item in ReadSolidConduitEntries(liveScs.RawBytes))
                    {
                        if (!targetWorld.ContainsCell(item.Cell, gridWidth))
                            RegisterKept(item.Root, liveStorageHeaderBytes);
                    }
                }
            }

            foreach (var g in live.Groups)
            {
                if (g.PrefabTag == "SaveGame")
                    continue;
                for (int i = 0; i < g.Records.Count; i++)
                {
                    var rec = g.Records[i];
                    if (IsRecordOwnedByTargetWorld(rec, targetWorld, liveTargetDupeIds, liveTargetProxyIds, liveStoredTargetIds, liveEquipAssigneeOffset, options.IsClusterGridEntityPrefab))
                        continue;
                    RegisterKept(rec, liveStorageHeaderBytes);
                }
            }

            // 2. Collect all target-world historical records and scan max InstanceID.
            var histAdditions = new List<(string Tag, SaveLoadRootRecord Record)>();
            var groupOrder = new List<string>();
            var groupMap = new Dictionary<string, List<SaveLoadRootRecord>>(StringComparer.Ordinal);
            void EnsureGroup(string tag)
            {
                if (!groupMap.ContainsKey(tag))
                {
                    groupOrder.Add(tag);
                    groupMap[tag] = new List<SaveLoadRootRecord>();
                }
            }

            foreach (var g in historical.Groups)
            {
                if (g.PrefabTag == "SaveGame")
                    continue;
                for (int i = 0; i < g.Records.Count; i++)
                {
                    var rec = g.Records[i];
                    if (IsRecordOwnedByTargetWorld(rec, targetWorld, histTargetDupeIds, histTargetProxyIds, histStoredTargetIds, histEquipAssigneeOffset, options.IsClusterGridEntityPrefab))
                    {
                        EnsureGroup(g.PrefabTag);
                        histAdditions.Add((g.PrefabTag, rec));
                    }
                }
            }

            var tempMaxScan = new HashSet<int>();
            for (int i = 0; i < histAdditions.Count; i++)
            {
                var r = histAdditions[i].Record;
                if (r.TryReadKPrefabInstanceId(out int id) && id > localMaxId)
                    localMaxId = id;
                CollectInlineStorageIds(r, histStorageHeaderBytes, tempMaxScan, ref localMaxId);
            }

            // 3. Deduplicate InstanceIDs AND NetworkIdentity.NetIds deterministically across all target records!
            var remappedIds = new Dictionary<int, int>();
            int dedupInstanceIds = 0;
            int dedupNetIds = 0;
            int netIdSeed = unchecked(targetWorld.WorldId * 73856093 ^ 0x51A7F319);

            for (int i = 0; i < histAdditions.Count; i++)
            {
                var (tag, rec) = histAdditions[i];
                if (rec.TryReadKPrefabInstanceId(out int id) && id != 0)
                {
                    if (!usedInstanceIds.Add(id))
                    {
                        int newId = ++localMaxId;
                        usedInstanceIds.Add(newId);
                        remappedIds[id] = newId;
                        rec.TryWriteKPrefabInstanceId(newId);
                        dedupInstanceIds++;
                    }
                }
                if (rec.TryReadNetworkIdentityNetId(out int nid))
                {
                    if (nid == 0 || !usedNetIds.Add(nid))
                    {
                        int newNid = LiveWorldSwapRules.AllocateUniqueNetId(ref netIdSeed, usedNetIds);
                        rec.TryWriteNetworkIdentityNetId(newNid);
                        dedupNetIds++;
                    }
                }
                DeduplicateInlineStorageIdsAndNetIds(rec, histStorageHeaderBytes, usedInstanceIds, usedNetIds, ref localMaxId, ref netIdSeed, ref dedupInstanceIds, ref dedupNetIds);
                groupMap[tag].Add(rec);
            }

            // 4. Remap paired MinionAssignablesProxy -> target_instance_id and Equippable -> assignee_identityRef.
            if (remappedIds.Count > 0)
            {
                if (groupMap.TryGetValue("MinionAssignablesProxy", out var proxies))
                {
                    for (int i = 0; i < proxies.Count; i++)
                    {
                        if (proxies[i].TryReadMinionProxyTargetId(out int tid) && remappedIds.TryGetValue(tid, out int mappedTid))
                            proxies[i].TryWriteMinionProxyTargetId(mappedTid);
                    }
                }
                for (int i = 0; i < histAdditions.Count; i++)
                {
                    var rec = histAdditions[i].Record;
                    if (rec.TryReadEquippableAssigneeId(histEquipAssigneeOffset, out int aid) && remappedIds.TryGetValue(aid, out int mappedAid))
                        rec.TryWriteEquippableAssigneeId(histEquipAssigneeOffset, mappedAid);
                }
            }

            // 5. Extract & deduplicate ONLY target-world SolidConduitSerializer entries.
            byte[] targetSolidConduits = Array.Empty<byte>();
            if (histSaveGame != null)
            {
                var histScs = histSaveGame.FindComponent("SolidConduitSerializer");
                if (histScs != null && histScs.RawBytes.Length >= 4)
                {
                    var targetItems = new List<(int Cell, string Tag, SaveLoadRootRecord Root)>();
                    foreach (var item in ReadSolidConduitEntries(histScs.RawBytes))
                    {
                        if (!targetWorld.ContainsCell(item.Cell, gridWidth))
                            continue;
                        var root = item.Root;
                        if (root.TryReadKPrefabInstanceId(out int id) && id != 0 && !usedInstanceIds.Add(id))
                        {
                            int newId = ++localMaxId;
                            usedInstanceIds.Add(newId);
                            root.TryWriteKPrefabInstanceId(newId);
                            dedupInstanceIds++;
                        }
                        if (root.TryReadNetworkIdentityNetId(out int nid) && (nid == 0 || !usedNetIds.Add(nid)))
                        {
                            int newNid = LiveWorldSwapRules.AllocateUniqueNetId(ref netIdSeed, usedNetIds);
                            root.TryWriteNetworkIdentityNetId(newNid);
                            dedupNetIds++;
                        }
                        DeduplicateInlineStorageIdsAndNetIds(root, histStorageHeaderBytes, usedInstanceIds, usedNetIds, ref localMaxId, ref netIdSeed, ref dedupInstanceIds, ref dedupNetIds);
                        targetItems.Add(item);
                    }

                    if (targetItems.Count > 0)
                    {
                        using var scsMs = new MemoryStream(targetItems.Count * 128 + 16);
                        using var scsW = new BinaryWriter(scsMs, Encoding.UTF8, leaveOpen: true);
                        scsW.Write(targetItems.Count);
                        for (int i = 0; i < targetItems.Count; i++)
                        {
                            scsW.Write(targetItems[i].Cell);
                            WriteKleiString(scsW, targetItems[i].Tag);
                            WriteSaveLoadRoot(scsW, targetItems[i].Root);
                        }
                        scsW.Flush();
                        targetSolidConduits = scsMs.ToArray();
                    }
                }
            }

            // 6. Strict live-spawn ordering:
            //    Bucket 0: SimCellOccupier prefabs (tiles/doors first so buildings & items spawn on top of solid tiles)
            //    Bucket 1: MinionIdentity / StoredMinionIdentity (so KPrefabIDTracker registers dupes first)
            //    Bucket 2: MinionAssignablesProxy (so proxies resolve targets and register before worn Equippables)
            //    Bucket 3: Everything else (incl. Equippables, buildings, critters, plants, loose items)
            //    Bucket 4: StickerBomb
            //    Bucket 5: *UnderConstruction
            var buckets = new List<KsavPrefabGroup>[6];
            for (int b = 0; b < buckets.Length; b++)
                buckets[b] = new List<KsavPrefabGroup>();

            for (int i = 0; i < groupOrder.Count; i++)
            {
                string tag = groupOrder[i];
                var recs = groupMap[tag];
                if (recs.Count == 0)
                    continue;

                int bucket;
                if (options.IsSimCellOccupierPrefab != null && options.IsSimCellOccupierPrefab(tag))
                {
                    bucket = 0;
                }
                else if (tag.IndexOf("UnderConstruction", StringComparison.Ordinal) >= 0)
                {
                    bucket = 5;
                }
                else if (string.Equals(tag, "StickerBomb", StringComparison.Ordinal))
                {
                    bucket = 4;
                }
                else if (string.Equals(tag, "MinionAssignablesProxy", StringComparison.Ordinal))
                {
                    bucket = 2;
                }
                else if (recs[0].FindComponent("MinionIdentity") != null || recs[0].FindComponent("StoredMinionIdentity") != null)
                {
                    bucket = 1;
                }
                else
                {
                    bucket = 3;
                }

                buckets[bucket].Add(new KsavPrefabGroup { PrefabTag = tag, Records = recs });
            }

            var orderedGroups = new List<KsavPrefabGroup>(groupOrder.Count);
            for (int b = 0; b < buckets.Length; b++)
                orderedGroups.AddRange(buckets[b]);

            return new TargetWorldLiveSwapExtract
            {
                EntityGroups = orderedGroups,
                SolidConduitEntriesForTarget = targetSolidConduits,
                RemappedInstanceIds = remappedIds,
                TargetHistoricalDupeOriginalIds = histTargetDupeIds,
                ReplacedEntityCount = histAdditions.Count,
                DeduplicatedInstanceIds = dedupInstanceIds,
                DeduplicatedNetIds = dedupNetIds,
                OutputMaxInstanceId = localMaxId,
            };
        }

        /// <summary>
        /// Collects every non-zero KPrefabID.InstanceID referenced by <paramref name="payload"/> (top-level EntityGroups,
        /// inline Storage items, and SolidConduit items) so a client can relocate any colliding live local KPrefabIDs
        /// (such as TargetLocator or post-join W_other entities) BEFORE Phase 4 deserializes <paramref name="payload"/>
        /// unmodified — preserving every opaque internal Ref&lt;T&gt; (Geyser, StateMachine, Studyable, etc.) inside payload.
        /// </summary>
        public static HashSet<int> CollectPayloadInstanceIds(LiveWorldSwapPayload payload, out int maxPayloadInstanceId)
        {
            var ids = new HashSet<int>();
            maxPayloadInstanceId = payload?.OutputMaxInstanceId ?? 0;
            if (payload == null)
                return ids;

            int storageHeaderBytes = 10;
            if (payload.MergedKSerializationDirectory != null && payload.MergedKSerializationDirectory.Length >= 4)
            {
                try
                {
                    using var dirMs = new MemoryStream(payload.MergedKSerializationDirectory, writable: false);
                    using var dirR = new BinaryReader(dirMs, Encoding.UTF8, leaveOpen: true);
                    var templates = ReadKSerializationDirectory(dirR);
                    storageHeaderBytes = ComputeFixedPrefixSizeFromDirectory(templates, "Storage", defaultSize: 10);
                }
                catch { }
            }

            for (int g = 0; g < payload.EntityGroups.Count; g++)
            {
                var recs = payload.EntityGroups[g].Records;
                for (int i = 0; i < recs.Count; i++)
                {
                    var rec = recs[i];
                    if (rec.TryReadKPrefabInstanceId(out int id) && id != 0 && id != -1)
                    {
                        ids.Add(id);
                        if (id > maxPayloadInstanceId)
                            maxPayloadInstanceId = id;
                    }
                    CollectInlineStorageIds(rec, storageHeaderBytes, ids, ref maxPayloadInstanceId);
                }
            }

            if (payload.SolidConduitEntriesForW != null && payload.SolidConduitEntriesForW.Length >= 4)
            {
                try
                {
                    var solidItems = ReadSolidConduitEntries(payload.SolidConduitEntriesForW);
                    for (int i = 0; i < solidItems.Count; i++)
                    {
                        var root = solidItems[i].Root;
                        if (root.TryReadKPrefabInstanceId(out int sid) && sid != 0 && sid != -1)
                        {
                            ids.Add(sid);
                            if (sid > maxPayloadInstanceId)
                                maxPayloadInstanceId = sid;
                        }
                        CollectInlineStorageIds(root, storageHeaderBytes, ids, ref maxPayloadInstanceId);
                    }
                }
                catch { }
            }

            return ids;
        }

        private static KsavSection SpliceKsav(
            SaveFileDocument liveDoc,
            SaveFileDocument histDoc,
            SingleWorldSpliceOptions options,
            Func<string, byte[]?, byte[]?, byte[]?>? spliceSaveGameComponent,
            out int replacedCount,
            out int keptCount,
            out int dedupCount,
            out int maxInstanceId)
        {
            var live = liveDoc.Ksav;
            var historical = histDoc.Ksav;
            var targetWorld = options.TargetWorld;

            replacedCount = 0;
            keptCount = 0;
            dedupCount = 0;

            int liveStorageHeaderBytes = ComputeFixedPrefixSizeFromDirectory(liveDoc.DirectoryTemplates, "Storage", defaultSize: 10);
            int histStorageHeaderBytes = ComputeFixedPrefixSizeFromDirectory(histDoc.DirectoryTemplates, "Storage", defaultSize: 10);
            int liveEquipAssigneeOffset = ComputeFieldOffsetFromDirectory(liveDoc.DirectoryTemplates, "Equippable", "assignee_identityRef", defaultOffset: 3);
            int histEquipAssigneeOffset = ComputeFieldOffsetFromDirectory(histDoc.DirectoryTemplates, "Equippable", "assignee_identityRef", defaultOffset: 3);

            // Build paired ownership sets: living dupes + StoredMinionIdentity (via MinionStorage) -> MinionAssignablesProxy -> worn Equippable!
            var liveStoredTargetIds = CollectStoredMinionIdsInWorld(live, liveDoc.DirectoryRawBytes, targetWorld, options.ReadMinionStorageTargetIds);
            var histStoredTargetIds = CollectStoredMinionIdsInWorld(historical, histDoc.DirectoryRawBytes, targetWorld, options.ReadMinionStorageTargetIds);

            var liveTargetDupeIds = new HashSet<int>(liveStoredTargetIds);
            var histTargetDupeIds = new HashSet<int>(histStoredTargetIds);
            CollectDuplicantIdsInWorld(live, targetWorld, liveTargetDupeIds);
            CollectDuplicantIdsInWorld(historical, targetWorld, histTargetDupeIds);

            var liveTargetProxyIds = CollectMinionProxyIdsForDupes(live, liveTargetDupeIds);
            var histTargetProxyIds = CollectMinionProxyIdsForDupes(historical, histTargetDupeIds);

            var groupOrder = new List<string>(live.Groups.Count + 16);
            var groupMap = new Dictionary<string, List<SaveLoadRootRecord>>(StringComparer.Ordinal);
            void EnsureGroup(string tag)
            {
                if (!groupMap.ContainsKey(tag))
                {
                    groupOrder.Add(tag);
                    groupMap[tag] = new List<SaveLoadRootRecord>();
                }
            }

            SaveLoadRootRecord? liveSaveGame = null;
            SaveLoadRootRecord? histSaveGame = null;
            foreach (var g in live.Groups)
            {
                EnsureGroup(g.PrefabTag);
                if (g.PrefabTag == "SaveGame" && g.Records.Count > 0)
                    liveSaveGame = g.Records[0];
            }
            foreach (var g in historical.Groups)
            {
                EnsureGroup(g.PrefabTag);
                if (g.PrefabTag == "SaveGame" && g.Records.Count > 0)
                    histSaveGame = g.Records[0];
            }

            var usedInstanceIds = new HashSet<int>();
            int localMaxId = 100000;

            void RegisterKeptRecordIds(SaveLoadRootRecord rec, int storageHeaderBytes)
            {
                if (rec.TryReadKPrefabInstanceId(out int id) && id != 0)
                {
                    usedInstanceIds.Add(id);
                    if (id > localMaxId) localMaxId = id;
                }
                CollectInlineStorageIds(rec, storageHeaderBytes, usedInstanceIds, ref localMaxId);
            }

            // 1. Splice Group 0 ("SaveGame") singleton components (defer SolidConduitSerializer dedup until after entity IDs are known).
            SaveLoadRootRecord? mergedSaveGame = null;
            if (liveSaveGame != null)
            {
                mergedSaveGame = SpliceSaveGameRoot(liveSaveGame, histSaveGame, spliceSaveGameComponent);
                groupMap["SaveGame"].Add(mergedSaveGame);
                RegisterKeptRecordIds(mergedSaveGame, liveStorageHeaderBytes);
            }

            // 2. Keep all non-target-world records from Live (and register ALL their top-level + inline Storage InstanceIDs).
            foreach (var g in live.Groups)
            {
                if (g.PrefabTag == "SaveGame")
                    continue;

                var dest = groupMap[g.PrefabTag];
                for (int i = 0; i < g.Records.Count; i++)
                {
                    var rec = g.Records[i];
                    if (IsRecordOwnedByTargetWorld(rec, targetWorld, liveTargetDupeIds, liveTargetProxyIds, liveStoredTargetIds, liveEquipAssigneeOffset, options.IsClusterGridEntityPrefab))
                        continue;

                    dest.Add(rec);
                    keptCount++;
                    RegisterKeptRecordIds(rec, liveStorageHeaderBytes);
                }
            }

            // 3. Collect all target-world records from Historical.
            var histAdditions = new List<(string Tag, SaveLoadRootRecord Record)>();
            foreach (var g in historical.Groups)
            {
                if (g.PrefabTag == "SaveGame")
                    continue;
                for (int i = 0; i < g.Records.Count; i++)
                {
                    var rec = g.Records[i];
                    if (IsRecordOwnedByTargetWorld(rec, targetWorld, histTargetDupeIds, histTargetProxyIds, histStoredTargetIds, histEquipAssigneeOffset, options.IsClusterGridEntityPrefab))
                        histAdditions.Add((g.PrefabTag, rec));
                }
            }

            // Scan max ID across historical additions (including inline Storage) so newly allocated IDs never collide!
            var tempMaxScan = new HashSet<int>();
            for (int i = 0; i < histAdditions.Count; i++)
            {
                var r = histAdditions[i].Record;
                if (r.TryReadKPrefabInstanceId(out int id) && id > localMaxId)
                    localMaxId = id;
                CollectInlineStorageIds(r, histStorageHeaderBytes, tempMaxScan, ref localMaxId);
            }

            // Register kept Live SolidConduitSerializer inline item IDs into usedInstanceIds before deduping Historical entities!
            int gridWidth = liveDoc.SimSave.GridWidth;
            if (liveSaveGame != null)
            {
                var liveScs = liveSaveGame.FindComponent("SolidConduitSerializer");
                if (liveScs != null && liveScs.RawBytes.Length >= 4)
                {
                    foreach (var item in ReadSolidConduitEntries(liveScs.RawBytes))
                    {
                        if (!targetWorld.ContainsCell(item.Cell, gridWidth))
                            RegisterKeptRecordIds(item.Root, liveStorageHeaderBytes);
                    }
                }
            }

            var remappedIds = new Dictionary<int, int>();
            for (int i = 0; i < histAdditions.Count; i++)
            {
                var (tag, rec) = histAdditions[i];
                if (rec.TryReadKPrefabInstanceId(out int id) && id != 0)
                {
                    if (!usedInstanceIds.Add(id))
                    {
                        int newId = ++localMaxId;
                        usedInstanceIds.Add(newId);
                        remappedIds[id] = newId;
                        rec.TryWriteKPrefabInstanceId(newId);
                        dedupCount++;
                    }
                }
                dedupCount += DeduplicateInlineStorageIds(rec, histStorageHeaderBytes, usedInstanceIds, ref localMaxId);
                groupMap[tag].Add(rec);
                replacedCount++;
            }

            // Also deduplicate any Historical conveyor-rail items inside mergedSaveGame.SolidConduitSerializer!
            if (mergedSaveGame != null)
            {
                var scsBlob = mergedSaveGame.FindComponent("SolidConduitSerializer");
                if (scsBlob != null && scsBlob.RawBytes.Length >= 4)
                {
                    scsBlob.RawBytes = DeduplicateSolidConduitTargetEntries(
                        scsBlob.RawBytes, targetWorld, gridWidth, histStorageHeaderBytes, usedInstanceIds, ref localMaxId, ref dedupCount);
                }
            }
            maxInstanceId = localMaxId;

            // If any restored MinionIdentity or MinionAssignablesProxy had its InstanceID remapped, update paired references!
            if (remappedIds.Count > 0)
            {
                if (groupMap.TryGetValue("MinionAssignablesProxy", out var proxies))
                {
                    for (int i = 0; i < proxies.Count; i++)
                    {
                        if (proxies[i].TryReadMinionProxyTargetId(out int tid) && remappedIds.TryGetValue(tid, out int mappedTid))
                            proxies[i].TryWriteMinionProxyTargetId(mappedTid);
                    }
                }
                for (int i = 0; i < histAdditions.Count; i++)
                {
                    var rec = histAdditions[i].Record;
                    if (rec.TryReadEquippableAssigneeId(histEquipAssigneeOffset, out int aid) && remappedIds.TryGetValue(aid, out int mappedAid))
                        rec.TryWriteEquippableAssigneeId(histEquipAssigneeOffset, mappedAid);
                }
            }

            // Replicate SaveManager.Save ordering strictly:
            //   Group 0: "SaveGame"
            //   Remaining tags: StickerBomb & UnderConstruction last, then TWO-PASS split:
            //   Pass 1 = SimCellOccupier prefabs first, Pass 2 = all other prefabs second!
            var nonSaveGameTags = new List<string>(groupOrder.Count);
            for (int i = 0; i < groupOrder.Count; i++)
            {
                string tag = groupOrder[i];
                if (tag != "SaveGame" && groupMap[tag].Count > 0)
                    nonSaveGameTags.Add(tag);
            }

            var orderedTags = new List<string>(nonSaveGameTags.Count);
            for (int pass = 0; pass < 3; pass++)
            {
                for (int i = 0; i < nonSaveGameTags.Count; i++)
                {
                    string t = nonSaveGameTags[i];
                    bool isUnder = t.IndexOf("UnderConstruction", StringComparison.Ordinal) >= 0;
                    bool isSticker = string.Equals(t, "StickerBomb", StringComparison.Ordinal);
                    int bucket = isUnder ? 2 : (isSticker ? 1 : 0);
                    if (bucket == pass)
                        orderedTags.Add(t);
                }
            }

            var outKsav = new KsavSection
            {
                MajorVersion = live.MajorVersion,
                MinorVersion = live.MinorVersion,
            };
            if (groupMap.TryGetValue("SaveGame", out var sgRecs) && sgRecs.Count > 0)
            {
                outKsav.Groups.Add(new KsavPrefabGroup { PrefabTag = "SaveGame", Records = sgRecs });
            }

            if (options.IsSimCellOccupierPrefab != null)
            {
                for (int i = 0; i < orderedTags.Count; i++)
                {
                    string tag = orderedTags[i];
                    if (options.IsSimCellOccupierPrefab(tag))
                        outKsav.Groups.Add(new KsavPrefabGroup { PrefabTag = tag, Records = groupMap[tag] });
                }
                for (int i = 0; i < orderedTags.Count; i++)
                {
                    string tag = orderedTags[i];
                    if (!options.IsSimCellOccupierPrefab(tag))
                        outKsav.Groups.Add(new KsavPrefabGroup { PrefabTag = tag, Records = groupMap[tag] });
                }
            }
            else
            {
                for (int i = 0; i < orderedTags.Count; i++)
                {
                    string tag = orderedTags[i];
                    outKsav.Groups.Add(new KsavPrefabGroup { PrefabTag = tag, Records = groupMap[tag] });
                }
            }

            return outKsav;
        }

        private static SaveLoadRootRecord SpliceSaveGameRoot(
            SaveLoadRootRecord liveRoot,
            SaveLoadRootRecord? histRoot,
            Func<string, byte[]?, byte[]?, byte[]?>? spliceComponent)
        {
            var outRoot = new SaveLoadRootRecord
            {
                PrefabTag = liveRoot.PrefabTag,
                PosX = liveRoot.PosX,
                PosY = liveRoot.PosY,
                PosZ = liveRoot.PosZ,
                RotX = liveRoot.RotX,
                RotY = liveRoot.RotY,
                RotZ = liveRoot.RotZ,
                RotW = liveRoot.RotW,
                ScaleX = liveRoot.ScaleX,
                ScaleY = liveRoot.ScaleY,
                ScaleZ = liveRoot.ScaleZ,
                Flags = liveRoot.Flags,
            };

            for (int i = 0; i < liveRoot.Components.Count; i++)
            {
                var lc = liveRoot.Components[i];
                var hc = histRoot?.FindComponent(lc.TypeName);
                byte[]? finalBytes = spliceComponent != null
                    ? spliceComponent(lc.TypeName, lc.RawBytes, hc?.RawBytes)
                    : lc.RawBytes;
                outRoot.Components.Add(new SaveComponentBlob
                {
                    TypeName = lc.TypeName,
                    RawBytes = finalBytes ?? lc.RawBytes,
                });
            }
            return outRoot;
        }

        private static SaveLoadRootRecord? FindSaveGameRecord(KsavSection ksav)
        {
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                if (ksav.Groups[g].PrefabTag == "SaveGame" && ksav.Groups[g].Records.Count > 0)
                    return ksav.Groups[g].Records[0];
            }
            return null;
        }

        private static byte[]? FindPodMailBlob(SaveLoadRootRecord? saveGame)
        {
            if (saveGame == null)
                return null;
            for (int i = 0; i < saveGame.Components.Count; i++)
            {
                if (saveGame.Components[i].TypeName.EndsWith("PodMailState", StringComparison.Ordinal))
                    return saveGame.Components[i].RawBytes;
            }
            return null;
        }

        private static bool IsRecordOwnedByTargetWorld(
            SaveLoadRootRecord rec,
            WorldRect targetWorld,
            HashSet<int> targetWorldDupeIds,
            HashSet<int> targetWorldProxyIds,
            HashSet<int> targetWorldStoredMinionIds,
            int equippableAssigneeRefOffset,
            Func<string, bool>? isClusterGridEntityPrefab)
        {
            // 1. Global singletons & all starmap ClusterGridEntity subclasses (which sit at (0,0,0)!) are never spliced by tile bounds.
            if (rec.PrefabTag == "SaveGame"
                || rec.PrefabTag == "Asteroid"
                || rec.PrefabTag == "TemporalTear"
                || rec.PrefabTag == "Clustercraft"
                || rec.PrefabTag == "ClusterGridEntity"
                || rec.PrefabTag == "StarmapHexCellInventory"
                || rec.PrefabTag == "RailGunPayload"
                || rec.PrefabTag.StartsWith("HarvestableSpacePOI_", StringComparison.Ordinal)
                || rec.PrefabTag.StartsWith("ArtifactSpacePOI_", StringComparison.Ordinal)
                || rec.PrefabTag.StartsWith("ClusterMapMeteorShower_", StringComparison.Ordinal)
                || (isClusterGridEntityPrefab != null && isClusterGridEntityPrefab(rec.PrefabTag))
                || rec.FindComponent("WorldContainer") != null
                || rec.FindComponent("ClusterManager") != null
                || rec.FindComponent("ClusterGridEntity") != null
                || rec.FindComponent("Clustercraft") != null
                || rec.FindComponent("ClusterTraveler") != null
                || rec.FindComponent("ClusterDestinationSelector") != null
                || rec.FindComponent("HarvestablePOIClusterGridEntity") != null
                || rec.FindComponent("ArtifactPOIClusterGridEntity") != null
                || rec.FindComponent("StarmapHexCellInventory") != null)
            {
                return false;
            }

            // 2. MinionAssignablesProxy lives at (0,0,0); pair strictly by target_instance_id!
            if (rec.PrefabTag == "MinionAssignablesProxy" || rec.FindComponent("MinionAssignablesProxy") != null)
            {
                return rec.TryReadMinionProxyTargetId(out int targetId) && targetWorldDupeIds.Contains(targetId);
            }

            // 3. StoredMinionIdentity (cryotank / rocket capsule) lives at (0,0,0); pair strictly by owning MinionStorage!
            if (rec.FindComponent("StoredMinionIdentity") != null)
            {
                return rec.TryReadKPrefabInstanceId(out int sid) && targetWorldStoredMinionIds.Contains(sid);
            }

            // 4. Worn Equippable (Atmo/Jet/Lead suits, masks, clothing) lives at (0,0,0) under MinionAssignablesProxy!
            //    If assigned, pair strictly by assignee_identityRef; if unassigned (on the floor), fall through to tile position.
            if (rec.FindComponent("Equippable") != null
                && rec.TryReadEquippableAssigneeId(equippableAssigneeRefOffset, out int assigneeId)
                && assigneeId > 0)
            {
                return targetWorldProxyIds.Contains(assigneeId) || targetWorldDupeIds.Contains(assigneeId);
            }

            // 5. Guard World 0 rollback against unknown 3rd-party mod singleton managers parked at exact (0,0,0) without physical components.
            if (rec.PosX == 0f && rec.PosY == 0f && rec.PosZ == 0f
                && rec.FindComponent("PrimaryElement") == null
                && rec.FindComponent("BuildingComplete") == null
                && rec.FindComponent("BuildingUnderConstruction") == null
                && rec.FindComponent("MinionIdentity") == null
                && rec.FindComponent("Equippable") == null
                && rec.FindComponent("Pickupable") == null
                && rec.FindComponent("Diggable") == null)
            {
                return false;
            }

            return targetWorld.ContainsPosition(rec.PosX, rec.PosY);
        }

        private static HashSet<int> CollectStoredMinionIdsInWorld(
            KsavSection ksav,
            byte[] dirRawBytes,
            WorldRect targetWorld,
            Func<byte[], byte[], List<int>>? readMinionStorageTargetIds)
        {
            var dest = new HashSet<int>();
            if (readMinionStorageTargetIds == null)
                return dest;
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                var grp = ksav.Groups[g];
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    var rec = grp.Records[i];
                    var msBlob = rec.FindComponent("MinionStorage");
                    if (msBlob == null || !targetWorld.ContainsPosition(rec.PosX, rec.PosY))
                        continue;
                    var ids = readMinionStorageTargetIds(dirRawBytes, msBlob.RawBytes);
                    if (ids != null)
                    {
                        for (int k = 0; k < ids.Count; k++)
                        {
                            if (ids[k] > 0)
                                dest.Add(ids[k]);
                        }
                    }
                }
            }
            return dest;
        }

        private static HashSet<int> CollectMinionProxyIdsForDupes(KsavSection ksav, HashSet<int> dupeIds)
        {
            var proxyIds = new HashSet<int>();
            if (dupeIds.Count == 0)
                return proxyIds;
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                var grp = ksav.Groups[g];
                if (grp.PrefabTag != "MinionAssignablesProxy")
                    continue;
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    var rec = grp.Records[i];
                    if (rec.TryReadMinionProxyTargetId(out int tid) && dupeIds.Contains(tid)
                        && rec.TryReadKPrefabInstanceId(out int pid) && pid != 0)
                    {
                        proxyIds.Add(pid);
                    }
                }
            }
            return proxyIds;
        }

        private static void CollectDuplicantIdsInWorld(KsavSection ksav, WorldRect targetWorld, HashSet<int> dest)
        {
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                var grp = ksav.Groups[g];
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    var rec = grp.Records[i];
                    if (rec.FindComponent("MinionIdentity") == null)
                        continue;
                    if (!targetWorld.ContainsPosition(rec.PosX, rec.PosY))
                        continue;
                    if (rec.TryReadKPrefabInstanceId(out int id) && id != 0)
                        dest.Add(id);
                }
            }
        }

        private static void CollectDuplicants(
            KsavSection ksav,
            WorldRect targetWorld,
            HashSet<int> storedMinionIdsInTarget,
            Dictionary<int, string> inTarget,
            Dictionary<int, string> outside)
        {
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                var grp = ksav.Groups[g];
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    var rec = grp.Records[i];
                    bool isLiving = rec.FindComponent("MinionIdentity") != null;
                    bool isStored = !isLiving && rec.FindComponent("StoredMinionIdentity") != null;
                    if (!isLiving && !isStored)
                        continue;
                    if (!rec.TryReadKPrefabInstanceId(out int id) || id == 0)
                        continue;
                    string label = rec.PrefabTag;
                    bool inside = isLiving
                        ? targetWorld.ContainsPosition(rec.PosX, rec.PosY)
                        : storedMinionIdsInTarget.Contains(id);
                    if (inside)
                        inTarget[id] = label;
                    else
                        outside[id] = label;
                }
            }
        }

        private static void CollectRocketsOnWorld(
            KsavSection ksav,
            WorldRect targetWorld,
            Dictionary<int, int>? interiorParents,
            out HashSet<int> interiorWorldIds,
            out HashSet<int> moduleInstanceIds)
        {
            interiorWorldIds = new HashSet<int>();
            moduleInstanceIds = new HashSet<int>();

            if (interiorParents != null)
            {
                foreach (var kv in interiorParents)
                {
                    if (kv.Value == targetWorld.WorldId)
                        interiorWorldIds.Add(kv.Key);
                }
            }

            // Read ClustercraftExteriorDoor.targetWorldId & ALL rocket modules (incl. RoboPilotModule & RocketModuleCluster) physically inside targetWorld!
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                var grp = ksav.Groups[g];
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    var rec = grp.Records[i];
                    if (!targetWorld.ContainsPosition(rec.PosX, rec.PosY))
                        continue;

                    if (rec.TryReadClustercraftExteriorDoorTargetWorldId(out int doorInteriorWid))
                        interiorWorldIds.Add(doorInteriorWid);

                    if (rec.FindComponent("ClustercraftExteriorDoor") != null
                        || rec.FindComponent("PassengerRocketModule") != null
                        || rec.FindComponent("RoboPilotModule") != null
                        || rec.FindComponent("RocketModuleCluster") != null)
                    {
                        if (rec.TryReadKPrefabInstanceId(out int modId) && modId != 0)
                            moduleInstanceIds.Add(modId);
                    }
                }
            }
        }

        // ---- Inline Storage & SolidConduitSerializer InstanceID scanning / deduplication -------------------

        private static void CollectInlineStorageIdsAndNetIds(
            SaveLoadRootRecord rec,
            int storageHeaderBytes,
            HashSet<int> usedIds,
            HashSet<int> usedNetIds,
            ref int maxId)
        {
            for (int c = 0; c < rec.Components.Count; c++)
            {
                var comp = rec.Components[c];
                if (comp.TypeName != "Storage" || comp.RawBytes.Length < storageHeaderBytes + 4)
                    continue;
                try
                {
                    using var ms = new MemoryStream(comp.RawBytes, storageHeaderBytes, comp.RawBytes.Length - storageHeaderBytes, writable: false);
                    using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
                    int count = r.ReadInt32();
                    if (count <= 0 || count > 100000)
                        continue;
                    for (int i = 0; i < count; i++)
                    {
                        string tag = ReadKleiString(r) ?? string.Empty;
                        var child = ReadSaveLoadRoot(r, tag);
                        if (child.TryReadKPrefabInstanceId(out int cid) && cid != 0)
                        {
                            usedIds.Add(cid);
                            if (cid > maxId) maxId = cid;
                        }
                        if (child.TryReadNetworkIdentityNetId(out int cnid) && cnid != 0)
                            usedNetIds.Add(cnid);
                        CollectInlineStorageIdsAndNetIds(child, storageHeaderBytes, usedIds, usedNetIds, ref maxId);
                    }
                }
                catch { }
            }
        }

        private static void DeduplicateInlineStorageIdsAndNetIds(
            SaveLoadRootRecord rec,
            int storageHeaderBytes,
            HashSet<int> usedIds,
            HashSet<int> usedNetIds,
            ref int maxId,
            ref int netIdSeed,
            ref int dedupIds,
            ref int dedupNetIds)
        {
            for (int c = 0; c < rec.Components.Count; c++)
            {
                var comp = rec.Components[c];
                if (comp.TypeName != "Storage" || comp.RawBytes.Length < storageHeaderBytes + 4)
                    continue;
                try
                {
                    using var ms = new MemoryStream(comp.RawBytes, storageHeaderBytes, comp.RawBytes.Length - storageHeaderBytes, writable: false);
                    using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
                    int count = r.ReadInt32();
                    if (count <= 0 || count > 100000)
                        continue;

                    var children = new List<(string Tag, SaveLoadRootRecord Root)>(count);
                    bool changed = false;
                    for (int i = 0; i < count; i++)
                    {
                        string tag = ReadKleiString(r) ?? string.Empty;
                        var child = ReadSaveLoadRoot(r, tag);
                        if (child.TryReadKPrefabInstanceId(out int cid) && cid != 0 && !usedIds.Add(cid))
                        {
                            int newId = ++maxId;
                            usedIds.Add(newId);
                            child.TryWriteKPrefabInstanceId(newId);
                            dedupIds++;
                            changed = true;
                        }
                        if (child.TryReadNetworkIdentityNetId(out int cnid) && (cnid == 0 || !usedNetIds.Add(cnid)))
                        {
                            int newNid = LiveWorldSwapRules.AllocateUniqueNetId(ref netIdSeed, usedNetIds);
                            child.TryWriteNetworkIdentityNetId(newNid);
                            dedupNetIds++;
                            changed = true;
                        }
                        int prevDedupIds = dedupIds;
                        int prevDedupNetIds = dedupNetIds;
                        DeduplicateInlineStorageIdsAndNetIds(child, storageHeaderBytes, usedIds, usedNetIds, ref maxId, ref netIdSeed, ref dedupIds, ref dedupNetIds);
                        if (dedupIds != prevDedupIds || dedupNetIds != prevDedupNetIds)
                            changed = true;
                        children.Add((tag, child));
                    }

                    if (changed && ms.Position == ms.Length)
                    {
                        using var outMs = new MemoryStream(comp.RawBytes.Length + 64);
                        using var w = new BinaryWriter(outMs, Encoding.UTF8, leaveOpen: true);
                        w.Write(comp.RawBytes, 0, storageHeaderBytes);
                        w.Write(children.Count);
                        for (int i = 0; i < children.Count; i++)
                        {
                            WriteKleiString(w, children[i].Tag);
                            WriteSaveLoadRoot(w, children[i].Root);
                        }
                        w.Flush();
                        comp.RawBytes = outMs.ToArray();
                    }
                }
                catch { }
            }
        }

        private static void CollectInlineStorageIds(SaveLoadRootRecord rec, int storageHeaderBytes, HashSet<int> usedIds, ref int maxId)
        {
            for (int c = 0; c < rec.Components.Count; c++)
            {
                var comp = rec.Components[c];
                if (comp.TypeName != "Storage" || comp.RawBytes.Length < storageHeaderBytes + 4)
                    continue;
                try
                {
                    using var ms = new MemoryStream(comp.RawBytes, storageHeaderBytes, comp.RawBytes.Length - storageHeaderBytes, writable: false);
                    using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
                    int count = r.ReadInt32();
                    if (count <= 0 || count > 100000)
                        continue;
                    for (int i = 0; i < count; i++)
                    {
                        string tag = ReadKleiString(r) ?? string.Empty;
                        var child = ReadSaveLoadRoot(r, tag);
                        if (child.TryReadKPrefabInstanceId(out int cid) && cid != 0)
                        {
                            usedIds.Add(cid);
                            if (cid > maxId) maxId = cid;
                        }
                        CollectInlineStorageIds(child, storageHeaderBytes, usedIds, ref maxId);
                    }
                }
                catch
                {
                    // Skip custom-layout storage blobs cleanly without crashing parse.
                }
            }
        }

        private static int DeduplicateInlineStorageIds(SaveLoadRootRecord rec, int storageHeaderBytes, HashSet<int> usedIds, ref int maxId)
        {
            int dedup = 0;
            for (int c = 0; c < rec.Components.Count; c++)
            {
                var comp = rec.Components[c];
                if (comp.TypeName != "Storage" || comp.RawBytes.Length < storageHeaderBytes + 4)
                    continue;
                try
                {
                    using var ms = new MemoryStream(comp.RawBytes, storageHeaderBytes, comp.RawBytes.Length - storageHeaderBytes, writable: false);
                    using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
                    int count = r.ReadInt32();
                    if (count <= 0 || count > 100000)
                        continue;

                    var children = new List<(string Tag, SaveLoadRootRecord Root)>(count);
                    bool changed = false;
                    for (int i = 0; i < count; i++)
                    {
                        string tag = ReadKleiString(r) ?? string.Empty;
                        var child = ReadSaveLoadRoot(r, tag);
                        if (child.TryReadKPrefabInstanceId(out int cid) && cid != 0)
                        {
                            if (!usedIds.Add(cid))
                            {
                                int newId = ++maxId;
                                usedIds.Add(newId);
                                child.TryWriteKPrefabInstanceId(newId);
                                dedup++;
                                changed = true;
                            }
                        }
                        int nestedDedup = DeduplicateInlineStorageIds(child, storageHeaderBytes, usedIds, ref maxId);
                        if (nestedDedup > 0)
                        {
                            dedup += nestedDedup;
                            changed = true;
                        }
                        children.Add((tag, child));
                    }

                    if (changed && ms.Position == ms.Length)
                    {
                        using var outMs = new MemoryStream(comp.RawBytes.Length + 64);
                        using var w = new BinaryWriter(outMs, Encoding.UTF8, leaveOpen: true);
                        w.Write(comp.RawBytes, 0, storageHeaderBytes);
                        w.Write(children.Count);
                        for (int i = 0; i < children.Count; i++)
                        {
                            WriteKleiString(w, children[i].Tag);
                            WriteSaveLoadRoot(w, children[i].Root);
                        }
                        w.Flush();
                        comp.RawBytes = outMs.ToArray();
                    }
                }
                catch
                {
                    // Keep original bytes if custom layout.
                }
            }
            return dedup;
        }

        private static byte[] DeduplicateSolidConduitTargetEntries(
            byte[] raw,
            WorldRect targetWorld,
            int gridWidth,
            int storageHeaderBytes,
            HashSet<int> usedIds,
            ref int maxId,
            ref int dedupCount)
        {
            var entries = ReadSolidConduitEntries(raw);
            bool changed = false;
            for (int i = 0; i < entries.Count; i++)
            {
                if (!targetWorld.ContainsCell(entries[i].Cell, gridWidth))
                    continue;
                var root = entries[i].Root;
                if (root.TryReadKPrefabInstanceId(out int id) && id != 0)
                {
                    if (!usedIds.Add(id))
                    {
                        int newId = ++maxId;
                        usedIds.Add(newId);
                        root.TryWriteKPrefabInstanceId(newId);
                        dedupCount++;
                        changed = true;
                    }
                }
                int nested = DeduplicateInlineStorageIds(root, storageHeaderBytes, usedIds, ref maxId);
                if (nested > 0)
                {
                    dedupCount += nested;
                    changed = true;
                }
            }
            if (!changed)
                return raw;

            using var ms = new MemoryStream(raw.Length + 64);
            using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            w.Write(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                w.Write(entries[i].Cell);
                WriteKleiString(w, entries[i].Tag);
                WriteSaveLoadRoot(w, entries[i].Root);
            }
            w.Flush();
            return ms.ToArray();
        }

        private static int ComputeFixedPrefixSizeFromDirectory(IReadOnlyList<KSerializationTemplateEntry> templates, string typeName, int defaultSize)
        {
            for (int i = 0; i < templates.Count; i++)
            {
                if (!string.Equals(templates[i].TypeName, typeName, StringComparison.Ordinal))
                    continue;
                try
                {
                    using var ms = new MemoryStream(templates[i].RawBytes, writable: false);
                    using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
                    ReadKleiString(r);
                    int fc = r.ReadInt32();
                    int pc = r.ReadInt32();
                    int total = 0;
                    for (int f = 0; f < fc; f++)
                    {
                        ReadKleiString(r);
                        int sz = ReadFixedPrimitiveSize(r);
                        if (sz < 0) return defaultSize;
                        total += sz;
                    }
                    for (int p = 0; p < pc; p++)
                    {
                        ReadKleiString(r);
                        int sz = ReadFixedPrimitiveSize(r);
                        if (sz < 0) return defaultSize;
                        total += sz;
                    }
                    return total;
                }
                catch { return defaultSize; }
            }
            return defaultSize;
        }

        private static int ComputeFieldOffsetFromDirectory(IReadOnlyList<KSerializationTemplateEntry> templates, string typeName, string fieldName, int defaultOffset)
        {
            for (int i = 0; i < templates.Count; i++)
            {
                if (!string.Equals(templates[i].TypeName, typeName, StringComparison.Ordinal))
                    continue;
                try
                {
                    using var ms = new MemoryStream(templates[i].RawBytes, writable: false);
                    using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
                    ReadKleiString(r);
                    int fc = r.ReadInt32();
                    r.ReadInt32(); // pc
                    int offset = 0;
                    for (int f = 0; f < fc; f++)
                    {
                        string fn = ReadKleiString(r) ?? string.Empty;
                        if (string.Equals(fn, fieldName, StringComparison.Ordinal))
                            return offset;
                        int sz = ReadFixedPrimitiveSize(r);
                        if (sz < 0) return defaultOffset;
                        offset += sz;
                    }
                }
                catch { return defaultOffset; }
            }
            return defaultOffset;
        }

        private static int ReadFixedPrimitiveSize(BinaryReader r)
        {
            byte t = r.ReadByte();
            int info = t & 0x3F;
            if ((t & 0x80) != 0)
            {
                if (info == 0) ReadKleiString(r);
                byte sc = r.ReadByte();
                for (int i = 0; i < sc; i++) SkipSerializationTypeInfo(r);
                return -1;
            }
            switch (info)
            {
                case 1: case 2: case 3: return 1;      // SByte, Byte, Boolean
                case 4: case 5: return 2;              // Int16, UInt16
                case 6: case 7: case 10: return 4;     // Int32, UInt32, Single
                case 8: case 9: case 11: return 8;     // Int64, UInt64, Double
                case 13: ReadKleiString(r); return 4;  // Enum (Int32)
                case 0: ReadKleiString(r); return -1;  // UserDefined
                case 17: SkipSerializationTypeInfo(r); return -1; // Array
                default: return -1;
            }
        }

        /// <summary>
        /// Splices <c>SolidConduitSerializer</c> (ISaveLoadableDetails inline conveyor-rail items) by cell ownership.
        /// Exact wire format verified from ONI U60-766861: int32 count, followed by count x (int32 cell, KleiString tag, SaveLoadRoot).
        /// </summary>
        public static byte[] SpliceSolidConduitSerializerBlob(
            byte[]? liveBytes,
            byte[]? historicalBytes,
            WorldRect targetWorld,
            int gridWidth)
        {
            var merged = new List<(int Cell, string Tag, SaveLoadRootRecord Root)>();

            if (liveBytes != null && liveBytes.Length >= 4)
            {
                foreach (var item in ReadSolidConduitEntries(liveBytes))
                {
                    if (!targetWorld.ContainsCell(item.Cell, gridWidth))
                        merged.Add(item);
                }
            }

            if (historicalBytes != null && historicalBytes.Length >= 4)
            {
                foreach (var item in ReadSolidConduitEntries(historicalBytes))
                {
                    if (targetWorld.ContainsCell(item.Cell, gridWidth))
                        merged.Add(item);
                }
            }

            using var ms = new MemoryStream(Math.Max(64, (liveBytes?.Length ?? 0) + 64));
            using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            w.Write(merged.Count);
            for (int i = 0; i < merged.Count; i++)
            {
                w.Write(merged[i].Cell);
                WriteKleiString(w, merged[i].Tag);
                WriteSaveLoadRoot(w, merged[i].Root);
            }
            w.Flush();
            return ms.ToArray();
        }

        public static List<(int Cell, string Tag, SaveLoadRootRecord Root)> ReadSolidConduitEntries(byte[] raw)
        {
            var list = new List<(int, string, SaveLoadRootRecord)>();
            using var ms = new MemoryStream(raw, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);
            int count = r.ReadInt32();
            if (count < 0 || count > 200000)
                throw new InvalidDataException($"Invalid SolidConduitSerializer count {count}");
            for (int i = 0; i < count; i++)
            {
                int cell = r.ReadInt32();
                string tag = ReadKleiString(r) ?? string.Empty;
                var root = ReadSaveLoadRoot(r, tag);
                list.Add((cell, tag, root));
            }
            return list;
        }

        // ---- Body parsing & serialization ------------------------------------------------------------------

        private static void ParseBody(byte[] body, SaveFileDocument doc)
        {
            int simMagicIdx = FindMagic(body, SimSaveMagic, 4);
            if (simMagicIdx < 4)
                throw new InvalidDataException("SIMSAVE magic not found in save body.");

            int simLen = BitConverter.ToInt32(body, simMagicIdx - 4);
            if (simLen < SimSaveSection.HeaderSize || simMagicIdx + simLen > body.Length)
                throw new InvalidDataException($"Invalid SIMSAVE length {simLen} at offset {simMagicIdx}.");

            doc.PrefixSection = new byte[simMagicIdx - 4];
            Buffer.BlockCopy(body, 0, doc.PrefixSection, 0, doc.PrefixSection.Length);

            byte[] simRaw = new byte[simLen];
            Buffer.BlockCopy(body, simMagicIdx, simRaw, 0, simLen);
            int ver = BitConverter.ToInt32(simRaw, 8);
            int sw = BitConverter.ToInt32(simRaw, 12);
            int sh = BitConverter.ToInt32(simRaw, 16);
            int xo = BitConverter.ToInt32(simRaw, 20);
            int yo = BitConverter.ToInt32(simRaw, 24);
            byte flags = simRaw[28];

            doc.SimSave = new SimSaveSection
            {
                Version = ver,
                SimWidth = sw,
                SimHeight = sh,
                XOffset = xo,
                YOffset = yo,
                Flags = flags,
                RawBytes = simRaw,
            };

            int ksavOff = simMagicIdx + simLen;
            if (ksavOff + 16 > body.Length || !MatchesAt(body, ksavOff, KsavMagic))
                throw new InvalidDataException($"KSAV magic not found right after SIMSAVE (offset {ksavOff}).");

            using var ms = new MemoryStream(body, ksavOff, body.Length - ksavOff, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            r.ReadBytes(4); // "KSAV"
            doc.Ksav = new KsavSection
            {
                MajorVersion = r.ReadInt32(),
                MinorVersion = r.ReadInt32(),
            };
            int groupCount = r.ReadInt32();
            if (groupCount < 0 || groupCount > 100000)
                throw new InvalidDataException($"Invalid KSAV group count {groupCount}");

            for (int g = 0; g < groupCount; g++)
            {
                string tag = ReadKleiString(r) ?? string.Empty;
                int recCount = r.ReadInt32();
                int byteLen = r.ReadInt32();
                long groupEnd = ms.Position + byteLen;
                if (recCount < 0 || byteLen < 0 || groupEnd > ms.Length)
                    throw new InvalidDataException($"Invalid KSAV group '{tag}' (count={recCount}, len={byteLen}).");

                var group = new KsavPrefabGroup
                {
                    PrefabTag = tag,
                    Records = new List<SaveLoadRootRecord>(recCount),
                };
                for (int i = 0; i < recCount; i++)
                {
                    group.Records.Add(ReadSaveLoadRoot(r, tag));
                }
                if (ms.Position != groupEnd)
                    throw new InvalidDataException($"KSAV group '{tag}' length mismatch: pos={ms.Position}, expected={groupEnd}.");
                doc.Ksav.Groups.Add(group);
            }

            long remaining = ms.Length - ms.Position;
            doc.GameSaveDataSection = remaining > 0 ? r.ReadBytes((int)remaining) : Array.Empty<byte>();
        }

        private static byte[] WriteBody(SaveFileDocument doc)
        {
            using var ms = new MemoryStream(doc.PrefixSection.Length + doc.SimSave.RawBytes.Length + doc.GameSaveDataSection.Length + 65536);
            using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

            w.Write(doc.PrefixSection);
            w.Write(doc.SimSave.RawBytes.Length);
            w.Write(doc.SimSave.RawBytes);

            w.Write(KsavMagic);
            w.Write(doc.Ksav.MajorVersion);
            w.Write(doc.Ksav.MinorVersion);
            w.Write(doc.Ksav.Groups.Count);

            using var groupBuf = new MemoryStream(4096);
            using var gw = new BinaryWriter(groupBuf, Encoding.UTF8, leaveOpen: true);
            for (int g = 0; g < doc.Ksav.Groups.Count; g++)
            {
                var grp = doc.Ksav.Groups[g];
                groupBuf.SetLength(0);
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    WriteSaveLoadRoot(gw, grp.Records[i]);
                }
                gw.Flush();

                WriteKleiString(w, grp.PrefabTag);
                w.Write(grp.Records.Count);
                w.Write((int)groupBuf.Length);
                w.Write(groupBuf.GetBuffer(), 0, (int)groupBuf.Length);
            }

            w.Write(doc.GameSaveDataSection);
            w.Flush();
            return ms.ToArray();
        }

        public static SaveLoadRootRecord ReadSaveLoadRoot(BinaryReader r, string tag)
        {
            var rec = new SaveLoadRootRecord
            {
                PrefabTag = tag,
                PosX = r.ReadSingle(),
                PosY = r.ReadSingle(),
                PosZ = r.ReadSingle(),
                RotX = r.ReadSingle(),
                RotY = r.ReadSingle(),
                RotZ = r.ReadSingle(),
                RotW = r.ReadSingle(),
                ScaleX = r.ReadSingle(),
                ScaleY = r.ReadSingle(),
                ScaleZ = r.ReadSingle(),
                Flags = r.ReadByte(),
            };
            int compCount = r.ReadInt32();
            if (compCount < 0 || compCount > 4096)
                throw new InvalidDataException($"Invalid component count {compCount} on prefab '{tag}'.");

            rec.Components = new List<SaveComponentBlob>(compCount);
            for (int c = 0; c < compCount; c++)
            {
                string compName = ReadKleiString(r) ?? string.Empty;
                int compLen = r.ReadInt32();
                if (compLen < 0 || compLen > 64 * 1024 * 1024)
                    throw new InvalidDataException($"Invalid component length {compLen} for '{compName}' on '{tag}'.");
                byte[] compBytes = r.ReadBytes(compLen);
                if (compBytes.Length != compLen)
                    throw new InvalidDataException($"Truncated component '{compName}' on '{tag}'.");
                rec.Components.Add(new SaveComponentBlob
                {
                    TypeName = compName,
                    RawBytes = compBytes,
                });
            }
            return rec;
        }

        public static void WriteSaveLoadRoot(BinaryWriter w, SaveLoadRootRecord rec)
        {
            w.Write(rec.PosX);
            w.Write(rec.PosY);
            w.Write(rec.PosZ);
            w.Write(rec.RotX);
            w.Write(rec.RotY);
            w.Write(rec.RotZ);
            w.Write(rec.RotW);
            w.Write(rec.ScaleX);
            w.Write(rec.ScaleY);
            w.Write(rec.ScaleZ);
            w.Write(rec.Flags);
            w.Write(rec.Components.Count);
            for (int c = 0; c < rec.Components.Count; c++)
            {
                var comp = rec.Components[c];
                WriteKleiString(w, comp.TypeName);
                w.Write(comp.RawBytes.Length);
                w.Write(comp.RawBytes);
            }
        }

        // ---- KSerialization Directory Parser & Writer ------------------------------------------------------

        public static List<KSerializationTemplateEntry> ReadKSerializationDirectory(BinaryReader r)
        {
            int count = r.ReadInt32();
            if (count < 0 || count > 100000)
                throw new InvalidDataException($"Invalid KSerialization template count: {count}");

            var list = new List<KSerializationTemplateEntry>(count);
            var stream = r.BaseStream;
            for (int i = 0; i < count; i++)
            {
                long start = stream.Position;
                string typeName = ReadKleiString(r) ?? string.Empty;
                int fieldCount = r.ReadInt32();
                int propCount = r.ReadInt32();
                if (fieldCount < 0 || propCount < 0 || fieldCount > 4096 || propCount > 4096)
                    throw new InvalidDataException($"Invalid KSerialization template '{typeName}' ({fieldCount}f/{propCount}p).");

                for (int f = 0; f < fieldCount; f++)
                {
                    ReadKleiString(r);
                    SkipSerializationTypeInfo(r);
                }
                for (int p = 0; p < propCount; p++)
                {
                    ReadKleiString(r);
                    SkipSerializationTypeInfo(r);
                }

                long end = stream.Position;
                stream.Position = start;
                byte[] raw = r.ReadBytes((int)(end - start));
                list.Add(new KSerializationTemplateEntry
                {
                    TypeName = typeName,
                    RawBytes = raw,
                });
            }
            return list;
        }

        public static byte[] WriteKSerializationDirectory(IReadOnlyList<KSerializationTemplateEntry> templates)
        {
            using var ms = new MemoryStream(templates.Count * 96);
            using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
            w.Write(templates.Count);
            for (int i = 0; i < templates.Count; i++)
                w.Write(templates[i].RawBytes);
            w.Flush();
            return ms.ToArray();
        }

        private static void SkipSerializationTypeInfo(BinaryReader r)
        {
            byte t = r.ReadByte();
            int info = t & 0x3F;
            if ((t & 0x80) != 0) // IS_GENERIC_TYPE
            {
                if (info == 0) // UserDefined generic
                    ReadKleiString(r);
                byte subCount = r.ReadByte();
                for (int i = 0; i < subCount; i++)
                    SkipSerializationTypeInfo(r);
            }
            else if (info == 0 || info == 13) // UserDefined or Enumeration
            {
                ReadKleiString(r);
            }
            else if (info == 17) // Array
            {
                SkipSerializationTypeInfo(r);
            }
        }

        // ---- KleiString & RFC-1950 Zlib Codec (pure netstandard2.1, zero external deps) --------------------

        public static string? ReadKleiString(BinaryReader r)
        {
            int len = r.ReadInt32();
            if (len < 0)
                return null;
            if (len == 0)
                return string.Empty;
            if (len > 4 * 1024 * 1024)
                throw new InvalidDataException($"Invalid KleiString length {len}");
            byte[] bytes = r.ReadBytes(len);
            if (bytes.Length != len)
                throw new InvalidDataException("Truncated KleiString.");
            return Encoding.UTF8.GetString(bytes);
        }

        public static void WriteKleiString(BinaryWriter w, string? value)
        {
            if (value == null)
            {
                w.Write(-1);
                return;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            w.Write(bytes.Length);
            if (bytes.Length > 0)
                w.Write(bytes);
        }

        public static byte[] ZlibDecompress(byte[] data, int offset, int length)
        {
            if (length < 6)
                throw new InvalidDataException("Zlib buffer too short.");
            byte cmf = data[offset];
            byte flg = data[offset + 1];
            if ((cmf & 0x0F) != 8 || (((cmf << 8) + flg) % 31) != 0)
                throw new InvalidDataException($"Invalid zlib header 0x{cmf:X2} 0x{flg:X2}.");

            int headerLen = (flg & 0x20) != 0 ? 6 : 2;
            int deflateLen = length - headerLen - 4;
            if (deflateLen <= 0)
                throw new InvalidDataException("Empty zlib deflate stream.");

            using var src = new MemoryStream(data, offset + headerLen, deflateLen, writable: false);
            using var deflate = new DeflateStream(src, CompressionMode.Decompress);
            using var dst = new MemoryStream(deflateLen * 4);
            deflate.CopyTo(dst);
            byte[] raw = dst.ToArray();

            // Verify trailing 4-byte RFC 1950 big-endian Adler-32 checksum to catch truncated/corrupted saves immediately.
            int adlerOff = offset + length - 4;
            uint expectedAdler = ((uint)data[adlerOff] << 24)
                | ((uint)data[adlerOff + 1] << 16)
                | ((uint)data[adlerOff + 2] << 8)
                | data[adlerOff + 3];
            uint actualAdler = ComputeAdler32(raw);
            if (actualAdler != expectedAdler)
                throw new InvalidDataException($"Zlib Adler-32 checksum mismatch (actual=0x{actualAdler:X8}, expected=0x{expectedAdler:X8}).");
            return raw;
        }

        public static byte[] ZlibCompress(byte[] raw)
        {
            using var ms = new MemoryStream(raw.Length / 4 + 16);
            // Standard zlib header: CMF=0x78 (deflate, 32K window), FLG=0x9C (default compression, FCHECK valid).
            ms.WriteByte(0x78);
            ms.WriteByte(0x9C);
            using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                deflate.Write(raw, 0, raw.Length);
            }
            uint adler = ComputeAdler32(raw);
            ms.WriteByte((byte)((adler >> 24) & 0xFF));
            ms.WriteByte((byte)((adler >> 16) & 0xFF));
            ms.WriteByte((byte)((adler >> 8) & 0xFF));
            ms.WriteByte((byte)(adler & 0xFF));
            return ms.ToArray();
        }

        public static uint ComputeAdler32(byte[] data)
        {
            // RFC 1950 chunked Adler-32 (NMAX = 5552 bytes before uint32 overflow -> ~8-10x faster than per-byte modulo!).
            const uint ModAdler = 65521;
            const int NMax = 5552;
            uint a = 1;
            uint b = 0;
            int idx = 0;
            int len = data.Length;
            while (len > 0)
            {
                int chunk = len < NMax ? len : NMax;
                len -= chunk;
                int end = idx + chunk;
                for (; idx < end; idx++)
                {
                    a += data[idx];
                    b += a;
                }
                a %= ModAdler;
                b %= ModAdler;
            }
            return (b << 16) | a;
        }

        private static int FindMagic(byte[] haystack, byte[] needle, int startIndex)
        {
            int limit = haystack.Length - needle.Length;
            for (int i = startIndex; i <= limit; i++)
            {
                if (haystack[i] != needle[0])
                    continue;
                bool match = true;
                for (int j = 1; j < needle.Length; j++)
                {
                    if (haystack[i + j] != needle[j])
                    {
                        match = false;
                        break;
                    }
                }
                if (match)
                    return i;
            }
            return -1;
        }

        private static bool MatchesAt(byte[] data, int offset, byte[] magic)
        {
            if (offset < 0 || offset + magic.Length > data.Length)
                return false;
            for (int i = 0; i < magic.Length; i++)
            {
                if (data[offset + i] != magic[i])
                    return false;
            }
            return true;
        }
    }
}
