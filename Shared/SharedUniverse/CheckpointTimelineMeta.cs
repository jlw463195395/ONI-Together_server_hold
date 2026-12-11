using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Shared.ServerMode;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Per-world snapshot entry stored in a checkpoint's lightweight sidecar metadata file (<c>.sav.meta</c>)
    /// and sent to clients so the rollback UI shows each planet's own independent active cycle and pause state.
    /// </summary>
    public sealed class CheckpointWorldEntry
    {
        public int WorldId;
        public string WorldName = string.Empty;
        public string OwnerKey = string.Empty;
        public string OwnerName = string.Empty;
        public double ActiveSeconds;
        public int ActiveCycle;
        public int ActiveCyclePercent;
        public bool IsPaused;
    }

    public sealed class CheckpointTimelineMeta
    {
        public const int FormatVersion = 1;
        public const string SidecarSuffix = ".timeline.bin";
        public const int MaxWorlds = 256;
        public const int MaxWireCheckpoints = 64;

        public string FileName = string.Empty;
        public QuickCheckpointKind Kind;
        public long FileSizeBytes;
        public long TimestampLocalTicks;
        public double GlobalTimeSeconds;
        public int GlobalCycle;
        public int GlobalCyclePercent;
        public List<CheckpointWorldEntry> Worlds = new List<CheckpointWorldEntry>();

        public System.DateTime TimestampLocal => new System.DateTime(TimestampLocalTicks, DateTimeKind.Local);

        public static string SidecarPathFor(string savePath) => savePath + SidecarSuffix;

        public CheckpointWorldEntry? FindWorld(int worldId)
        {
            if (Worlds == null)
                return null;
            for (int i = 0; i < Worlds.Count; i++)
            {
                if (Worlds[i].WorldId == worldId)
                    return Worlds[i];
            }
            return null;
        }

        public string FormatForWorld(int worldId, string kindLabel)
        {
            var entry = FindWorld(worldId);
            if (entry != null)
            {
                string pausedTag = entry.IsPaused ? " [当时已暂停]" : string.Empty;
                return string.Format(
                    CultureInfo.InvariantCulture,
                    "[{0}] 本星 C{1} {2:D2}% · 全局 C{3} {4:D2}% ({5:HH:mm:ss}){6}",
                    kindLabel,
                    entry.ActiveCycle,
                    entry.ActiveCyclePercent,
                    GlobalCycle,
                    GlobalCyclePercent,
                    TimestampLocal,
                    pausedTag);
            }
            return string.Format(
                CultureInfo.InvariantCulture,
                "[{0}] 全局 C{1} {2:D2}% ({3:HH:mm:ss})",
                kindLabel,
                GlobalCycle,
                GlobalCyclePercent,
                TimestampLocal);
        }

        public void Write(BinaryWriter w)
        {
            w.Write(FormatVersion);
            w.Write(FileName ?? string.Empty);
            w.Write((byte)Kind);
            w.Write(FileSizeBytes);
            w.Write(TimestampLocalTicks);
            w.Write(GlobalTimeSeconds);
            w.Write(GlobalCycle);
            w.Write(GlobalCyclePercent);

            int count = Math.Min(Worlds?.Count ?? 0, MaxWorlds);
            w.Write(count);
            for (int i = 0; i < count; i++)
            {
                var e = Worlds![i];
                w.Write(e.WorldId);
                w.Write(e.WorldName ?? string.Empty);
                w.Write(e.OwnerKey ?? string.Empty);
                w.Write(e.OwnerName ?? string.Empty);
                w.Write(e.ActiveSeconds);
                w.Write(e.ActiveCycle);
                w.Write(e.ActiveCyclePercent);
                w.Write(e.IsPaused);
            }
        }

        public static CheckpointTimelineMeta Read(BinaryReader r)
        {
            int ver = r.ReadInt32();
            if (ver != FormatVersion)
                throw new InvalidDataException($"Unsupported CheckpointTimelineMeta version {ver}");

            var meta = new CheckpointTimelineMeta
            {
                FileName = r.ReadString(),
                Kind = (QuickCheckpointKind)r.ReadByte(),
                FileSizeBytes = r.ReadInt64(),
                TimestampLocalTicks = r.ReadInt64(),
                GlobalTimeSeconds = r.ReadDouble(),
                GlobalCycle = r.ReadInt32(),
                GlobalCyclePercent = r.ReadInt32(),
            };

            int count = r.ReadInt32();
            if (count < 0 || count > MaxWorlds)
                throw new InvalidDataException($"Invalid checkpoint world count {count}");
            meta.Worlds = new List<CheckpointWorldEntry>(count);
            for (int i = 0; i < count; i++)
            {
                meta.Worlds.Add(new CheckpointWorldEntry
                {
                    WorldId = r.ReadInt32(),
                    WorldName = r.ReadString(),
                    OwnerKey = r.ReadString(),
                    OwnerName = r.ReadString(),
                    ActiveSeconds = r.ReadDouble(),
                    ActiveCycle = r.ReadInt32(),
                    ActiveCyclePercent = r.ReadInt32(),
                    IsPaused = r.ReadBoolean(),
                });
            }
            return meta;
        }

        public static void SaveSidecar(string savePath, CheckpointTimelineMeta meta)
        {
            if (string.IsNullOrEmpty(savePath) || meta == null)
                return;
            string sidecar = SidecarPathFor(savePath);
            string tmp = sidecar + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            using (var w = new BinaryWriter(fs))
            {
                meta.Write(w);
            }
            if (File.Exists(sidecar))
                File.Delete(sidecar);
            File.Move(tmp, sidecar);
        }

        public static bool TryLoadSidecar(string savePath, out CheckpointTimelineMeta? meta)
        {
            meta = null;
            if (string.IsNullOrEmpty(savePath))
                return false;
            string sidecar = SidecarPathFor(savePath);
            if (!File.Exists(sidecar))
                return false;
            try
            {
                using var fs = new FileStream(sidecar, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var r = new BinaryReader(fs);
                meta = Read(r);
                return true;
            }
            catch
            {
                meta = null;
                return false;
            }
        }
    }
}
