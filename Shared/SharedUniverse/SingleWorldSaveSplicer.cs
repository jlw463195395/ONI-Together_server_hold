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
        /// <summary>Optional delegate to splice SaveFileRoot + Game.SaveSettings prefix bytes (args: liveDir, histDir, livePrefix, histPrefix).</summary>
        public Func<byte[], byte[], byte[], byte[], byte[]>? SplicePrefixSection;
        /// <summary>Optional delegate to splice Game+GameSaveData bytes (args: liveDir, histDir, liveGsd, histGsd).</summary>
        public Func<byte[], byte[], byte[], byte[], byte[]>? SpliceGameSaveDataSection;
        /// <summary>Optional delegate to splice individual SaveGame (group 0) component blobs (args: liveDir, histDir, compName, liveComp, histComp).</summary>
        public Func<byte[], byte[], string, byte[]?, byte[]?, byte[]?>? SpliceSaveGameComponent;
        /// <summary>Optional delegate called AFTER all section splicers run to capture any newly registered KSerialization templates from runtime Serializer.Serialize calls.</summary>
        public Func<byte[]>? GetExtraDirectoryBytes;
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
            IReadOnlyList<KSerializationTemplateEntry> historicalTemplates)
        {
            var merged = new List<KSerializationTemplateEntry>(liveTemplates.Count + 16);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < liveTemplates.Count; i++)
            {
                var t = liveTemplates[i];
                if (seen.Add(t.TypeName))
                    merged.Add(t);
            }
            for (int i = 0; i < historicalTemplates.Count; i++)
            {
                var t = historicalTemplates[i];
                if (seen.Add(t.TypeName))
                    merged.Add(t);
            }
            return merged;
        }

        /// <summary>
        /// Validates whether any duplicant or rocket crossed <paramref name="targetWorld"/>'s boundary
        /// between <paramref name="historical"/> (T0) and <paramref name="live"/> (T1).
        /// </summary>
        public static CrossWorldConflictReport ValidateCrossWorldSafety(
            SaveFileDocument live,
            SaveFileDocument historical,
            WorldRect targetWorld,
            Dictionary<int, int>? liveInteriorParents = null,
            Dictionary<int, int>? histInteriorParents = null)
        {
            var report = new CrossWorldConflictReport();

            var histDupesInTarget = new Dictionary<int, string>();
            var histDupesOutside = new Dictionary<int, string>();
            CollectDuplicants(historical.Ksav, targetWorld, histDupesInTarget, histDupesOutside);

            var liveDupesInTarget = new Dictionary<int, string>();
            var liveDupesOutside = new Dictionary<int, string>();
            CollectDuplicants(live.Ksav, targetWorld, liveDupesInTarget, liveDupesOutside);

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

            // Case 3: Rocket launchpad / interior docking changes touching target world between T0 and T1.
            var histRockets = CollectRocketInteriorsOnWorld(historical.Ksav, targetWorld, histInteriorParents);
            var liveRockets = CollectRocketInteriorsOnWorld(live.Ksav, targetWorld, liveInteriorParents);
            report.HistoricalWorldRocketIds.AddRange(histRockets);
            report.LiveWorldRocketIds.AddRange(liveRockets);

            foreach (int rId in histRockets)
            {
                if (!liveRockets.Contains(rId))
                    report.Conflicts.Add($"火箭/舱室 (ID={rId}) 在该存档点之后离开或拆离了本星，无法安全单星回档。");
            }
            foreach (int rId in liveRockets)
            {
                if (!histRockets.Contains(rId))
                    report.Conflicts.Add($"火箭/舱室 (ID={rId}) 在该存档点之后降落或新建于本星，无法安全单星回档。");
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
                options.HistoricalInteriorParentByWorld);
            result.ConflictReport = conflict;
            if (conflict.HasConflict)
            {
                result.Error = string.Join("\n", conflict.Conflicts);
                return result;
            }

            // 1. Merge KSerialization directories (union by type name).
            var mergedTemplates = MergeDirectories(live.DirectoryTemplates, hist.DirectoryTemplates);
            result.MergedTemplateCount = mergedTemplates.Count;

            // 2. Splice SIMSAVE v15 native cell rectangle.
            byte[] splicedSim = SpliceSimSaveRect(live.SimSave, hist.SimSave, options.TargetWorld, out int copiedCells);
            result.SplicedSimCells = copiedCells;

            // 3. Splice KSAV entities (keep SaveGame group 0 + non-target-world entities from Live; replace target-world entities from Hist).
            Func<string, byte[]?, byte[]?, byte[]?>? boundCompSplicer = options.SpliceSaveGameComponent != null
                ? (name, lc, hc) => options.SpliceSaveGameComponent(live.DirectoryRawBytes, hist.DirectoryRawBytes, name, lc, hc)
                : null;
            var splicedKsav = SpliceKsav(
                live.Ksav,
                hist.Ksav,
                options.TargetWorld,
                boundCompSplicer,
                out int replacedCount,
                out int keptCount,
                out int dedupCount);
            result.ReplacedEntityCount = replacedCount;
            result.KeptOtherWorldEntityCount = keptCount;
            result.DeduplicatedInstanceIds = dedupCount;

            // 4. Splice Prefix (SaveFileRoot + Game.SaveSettings) & GameSaveData via host callbacks when supplied.
            byte[] splicedPrefix = options.SplicePrefixSection != null
                ? options.SplicePrefixSection(live.DirectoryRawBytes, hist.DirectoryRawBytes, live.PrefixSection, hist.PrefixSection)
                : live.PrefixSection;

            byte[] splicedGameSaveData = options.SpliceGameSaveDataSection != null
                ? options.SpliceGameSaveDataSection(live.DirectoryRawBytes, hist.DirectoryRawBytes, live.GameSaveDataSection, hist.GameSaveDataSection)
                : live.GameSaveDataSection;

            // 5. Merge any additional KSerialization templates registered during host Serializer.Serialize calls.
            if (options.GetExtraDirectoryBytes != null)
            {
                byte[] extraDir = options.GetExtraDirectoryBytes();
                if (extraDir != null && extraDir.Length >= 4)
                {
                    using var ems = new MemoryStream(extraDir, writable: false);
                    using var er = new BinaryReader(ems, Encoding.UTF8, leaveOpen: true);
                    var extraTemplates = ReadKSerializationDirectory(er);
                    mergedTemplates = MergeDirectories(mergedTemplates, extraTemplates);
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
                throw new InvalidDataException($"Unsupported SIMSAVE version (live={live.Version}, hist={historical.Version})");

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

        private static KsavSection SpliceKsav(
            KsavSection live,
            KsavSection historical,
            WorldRect targetWorld,
            Func<string, byte[]?, byte[]?, byte[]?>? spliceSaveGameComponent,
            out int replacedCount,
            out int keptCount,
            out int dedupCount)
        {
            replacedCount = 0;
            keptCount = 0;
            dedupCount = 0;

            // Collect MinionIdentity InstanceIDs inside target world in Live vs Historical so MinionAssignablesProxy
            // (which sits at world-independent coordinates) is paired strictly with its owning duplicant!
            var liveTargetDupeIds = new HashSet<int>();
            var histTargetDupeIds = new HashSet<int>();
            CollectDuplicantIdsInWorld(live, targetWorld, liveTargetDupeIds);
            CollectDuplicantIdsInWorld(historical, targetWorld, histTargetDupeIds);

            // Preserve original group ordering from Live, then append any prefab tags that existed only in Historical.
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
            int maxInstanceId = 100000;

            // 1. Splice Group 0 ("SaveGame") singleton components.
            if (liveSaveGame != null)
            {
                var mergedSaveGame = SpliceSaveGameRoot(liveSaveGame, histSaveGame, spliceSaveGameComponent);
                groupMap["SaveGame"].Add(mergedSaveGame);
                if (mergedSaveGame.TryReadKPrefabInstanceId(out int sgId) && sgId != 0)
                {
                    usedInstanceIds.Add(sgId);
                    if (sgId > maxInstanceId) maxInstanceId = sgId;
                }
            }

            // 2. Keep all non-target-world records from Live.
            foreach (var g in live.Groups)
            {
                if (g.PrefabTag == "SaveGame")
                    continue;

                var dest = groupMap[g.PrefabTag];
                for (int i = 0; i < g.Records.Count; i++)
                {
                    var rec = g.Records[i];
                    if (IsRecordOwnedByTargetWorld(rec, targetWorld, liveTargetDupeIds))
                        continue;

                    dest.Add(rec);
                    keptCount++;
                    if (rec.TryReadKPrefabInstanceId(out int id) && id != 0)
                    {
                        usedInstanceIds.Add(id);
                        if (id > maxInstanceId) maxInstanceId = id;
                    }
                }
            }

            // 3. Collect all target-world records from Historical and resolve any colliding InstanceIDs.
            var histAdditions = new List<(string Tag, SaveLoadRootRecord Record)>();
            foreach (var g in historical.Groups)
            {
                if (g.PrefabTag == "SaveGame")
                    continue;
                for (int i = 0; i < g.Records.Count; i++)
                {
                    var rec = g.Records[i];
                    if (IsRecordOwnedByTargetWorld(rec, targetWorld, histTargetDupeIds))
                        histAdditions.Add((g.PrefabTag, rec));
                }
            }

            // Scan max ID across historical additions too so newly allocated dedup IDs never collide with anything.
            for (int i = 0; i < histAdditions.Count; i++)
            {
                if (histAdditions[i].Record.TryReadKPrefabInstanceId(out int id) && id > maxInstanceId)
                    maxInstanceId = id;
            }

            var remappedIds = new Dictionary<int, int>();
            for (int i = 0; i < histAdditions.Count; i++)
            {
                var (tag, rec) = histAdditions[i];
                if (rec.TryReadKPrefabInstanceId(out int id) && id != 0)
                {
                    if (!usedInstanceIds.Add(id))
                    {
                        int newId = ++maxInstanceId;
                        usedInstanceIds.Add(newId);
                        remappedIds[id] = newId;
                        rec.TryWriteKPrefabInstanceId(newId);
                        dedupCount++;
                    }
                }
                groupMap[tag].Add(rec);
                replacedCount++;
            }

            // If any restored MinionIdentity had its InstanceID remapped, update its paired MinionAssignablesProxy.target_instance_id.
            if (remappedIds.Count > 0 && groupMap.TryGetValue("MinionAssignablesProxy", out var proxies))
            {
                for (int i = 0; i < proxies.Count; i++)
                {
                    if (proxies[i].TryReadMinionProxyTargetId(out int tid) && remappedIds.TryGetValue(tid, out int mappedTid))
                        proxies[i].TryWriteMinionProxyTargetId(mappedTid);
                }
            }

            var outKsav = new KsavSection
            {
                MajorVersion = live.MajorVersion,
                MinorVersion = live.MinorVersion,
            };
            for (int i = 0; i < groupOrder.Count; i++)
            {
                string tag = groupOrder[i];
                var recs = groupMap[tag];
                if (recs.Count > 0)
                {
                    outKsav.Groups.Add(new KsavPrefabGroup
                    {
                        PrefabTag = tag,
                        Records = recs,
                    });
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

        private static bool IsRecordOwnedByTargetWorld(
            SaveLoadRootRecord rec,
            WorldRect targetWorld,
            HashSet<int> targetWorldDupeIds)
        {
            // Global singletons/cluster-map objects are never spliced by tile bounds.
            if (rec.PrefabTag == "SaveGame"
                || rec.PrefabTag == "Asteroid"
                || rec.PrefabTag == "TemporalTear"
                || rec.PrefabTag == "Clustercraft"
                || rec.PrefabTag == "ClusterGridEntity"
                || rec.FindComponent("WorldContainer") != null
                || rec.FindComponent("ClusterManager") != null)
            {
                return false;
            }

            // MinionAssignablesProxy is positioned outside world bounds; pair strictly by target_instance_id!
            if (rec.PrefabTag == "MinionAssignablesProxy" || rec.FindComponent("MinionAssignablesProxy") != null)
            {
                return rec.TryReadMinionProxyTargetId(out int targetId) && targetWorldDupeIds.Contains(targetId);
            }

            return targetWorld.ContainsPosition(rec.PosX, rec.PosY);
        }

        private static void CollectDuplicantIdsInWorld(KsavSection ksav, WorldRect targetWorld, HashSet<int> dest)
        {
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                var grp = ksav.Groups[g];
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    var rec = grp.Records[i];
                    if (rec.FindComponent("MinionIdentity") == null && rec.FindComponent("StoredMinionIdentity") == null)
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
            Dictionary<int, string> inTarget,
            Dictionary<int, string> outside)
        {
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                var grp = ksav.Groups[g];
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    var rec = grp.Records[i];
                    if (rec.FindComponent("MinionIdentity") == null && rec.FindComponent("StoredMinionIdentity") == null)
                        continue;
                    if (!rec.TryReadKPrefabInstanceId(out int id) || id == 0)
                        continue;
                    string label = rec.PrefabTag;
                    if (targetWorld.ContainsPosition(rec.PosX, rec.PosY))
                        inTarget[id] = label;
                    else
                        outside[id] = label;
                }
            }
        }

        private static HashSet<int> CollectRocketInteriorsOnWorld(
            KsavSection ksav,
            WorldRect targetWorld,
            Dictionary<int, int>? interiorParents)
        {
            var ids = new HashSet<int>();
            if (interiorParents != null)
            {
                foreach (var kv in interiorParents)
                {
                    if (kv.Value == targetWorld.WorldId)
                        ids.Add(kv.Key);
                }
            }

            // Also track rocket base modules (LaunchPad / RocketModuleCluster / PassengerRocketModule) physically on targetWorld.
            for (int g = 0; g < ksav.Groups.Count; g++)
            {
                var grp = ksav.Groups[g];
                for (int i = 0; i < grp.Records.Count; i++)
                {
                    var rec = grp.Records[i];
                    if (rec.FindComponent("ClustercraftExteriorDoor") == null && rec.FindComponent("PassengerRocketModule") == null)
                        continue;
                    if (!targetWorld.ContainsPosition(rec.PosX, rec.PosY))
                        continue;
                    if (rec.TryReadKPrefabInstanceId(out int id) && id != 0)
                        ids.Add(id);
                }
            }
            return ids;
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

        private static List<(int Cell, string Tag, SaveLoadRootRecord Root)> ReadSolidConduitEntries(byte[] raw)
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

        private static SaveLoadRootRecord ReadSaveLoadRoot(BinaryReader r, string tag)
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

        private static void WriteSaveLoadRoot(BinaryWriter w, SaveLoadRootRecord rec)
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

        private static List<KSerializationTemplateEntry> ReadKSerializationDirectory(BinaryReader r)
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

        private static byte[] WriteKSerializationDirectory(IReadOnlyList<KSerializationTemplateEntry> templates)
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
            return dst.ToArray();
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
            const uint ModAdler = 65521;
            uint a = 1;
            uint b = 0;
            for (int i = 0; i < data.Length; i++)
            {
                a = (a + data[i]) % ModAdler;
                b = (b + a) % ModAdler;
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
