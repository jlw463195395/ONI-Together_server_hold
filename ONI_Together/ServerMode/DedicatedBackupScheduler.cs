#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using Shared.ServerMode;
using Shared.Time;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Monotonic-clock rolling auto-save and auto-backup scheduler for Dedicated Server.
    /// Automatically skips idle intervals when the colony simulation clock has not advanced since
    /// the last save/backup so paused servers never wear SSDs unnecessarily.
    /// </summary>
    internal static class DedicatedBackupScheduler
    {
        private static double _lastAutoSaveAt;
        private static double _lastAutoBackupAt;
        private static double _lastSavedGameTime = -1.0;
        private static double _lastBackedUpGameTime = -1.0;
        private static bool _initialized;

        public static void ResetForNewWorld()
        {
            double now = MonotonicClock.Seconds;
            double gameTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
            _lastAutoSaveAt = now;
            _lastAutoBackupAt = now;
            _lastSavedGameTime = gameTime;
            _lastBackedUpGameTime = gameTime;
            _initialized = true;
        }

        public static void Tick()
        {
            if (!MultiplayerSession.IsDedicatedServer || !MultiplayerSession.IsHostInSession || !Utils.IsInGame())
                return;
            if (SaveLoader.Instance == null || GameClock.Instance == null)
                return;
            if (QuickCheckpointService.IsReloading || GameServerHardSync.IsHardSyncInProgress || SaveFileRequestPacket.IsSnapshotInProgress)
                return;

            if (!_initialized)
                ResetForNewWorld();

            var cfg = DedicatedServerConfig.Current;
            double now = MonotonicClock.Seconds;
            double gameTime = GameClock.Instance.GetTime();

            if (cfg.AutoSaveIntervalMinutes > 0)
            {
                double intervalSec = cfg.AutoSaveIntervalMinutes * 60.0;
                if (now - _lastAutoSaveAt >= intervalSec)
                {
                    _lastAutoSaveAt = now;
                    if (gameTime > _lastSavedGameTime + 0.5)
                    {
                        if (SaveActiveColonyNow(out string saveMsg))
                            DebugConsole.Log($"[DedicatedBackup] Auto-save completed: {saveMsg}");
                        else
                            DebugConsole.LogWarning($"[DedicatedBackup] Auto-save failed: {saveMsg}");
                    }
                }
            }

            if (cfg.BackupIntervalMinutes > 0)
            {
                double intervalSec = cfg.BackupIntervalMinutes * 60.0;
                if (now - _lastAutoBackupAt >= intervalSec)
                {
                    _lastAutoBackupAt = now;
                    if (gameTime > _lastBackedUpGameTime + 0.5)
                    {
                        if (CreateBackupNow(tag: null, out string backupMsg))
                            DebugConsole.Log($"[DedicatedBackup] Auto-backup completed: {backupMsg}");
                        else
                            DebugConsole.LogWarning($"[DedicatedBackup] Auto-backup failed: {backupMsg}");
                    }
                }
            }
        }

        public static bool SaveActiveColonyNow(out string message)
        {
            message = string.Empty;
            if (!Utils.IsInGame() || SaveLoader.Instance == null)
            {
                message = "游戏尚未载入存档，无法保存。";
                return false;
            }

            string activePath = SaveLoader.GetActiveSaveFilePath();
            if (string.IsNullOrWhiteSpace(activePath))
            {
                message = "当前活动存档路径为空。";
                return false;
            }

            try
            {
                double t0 = MonotonicClock.Seconds;
                SaveLoader.Instance.Save(activePath, isAutoSave: false, updateSavePointer: true);
                MoonoDedicatedBridge.WaitAllBackgroundSaves();
                double elapsedMs = (MonotonicClock.Seconds - t0) * 1000.0;

                _lastAutoSaveAt = MonotonicClock.Seconds;
                if (GameClock.Instance != null)
                    _lastSavedGameTime = GameClock.Instance.GetTime();

                long bytes = File.Exists(activePath) ? new FileInfo(activePath).Length : 0;
                message = $"已保存 {Path.GetFileName(activePath)} ({bytes / 1024} KB, {elapsedMs:F0} ms)";
                return true;
            }
            catch (Exception ex)
            {
                message = $"保存失败: {ex.Message}";
                return false;
            }
        }

        public static bool CreateBackupNow(string? tag, out string message)
        {
            message = string.Empty;
            if (!Utils.IsInGame() || SaveLoader.Instance == null)
            {
                message = "游戏尚未载入存档，无法备份。";
                return false;
            }

            string activePath = SaveLoader.GetActiveSaveFilePath();
            if (string.IsNullOrWhiteSpace(activePath))
            {
                message = "当前活动存档路径为空。";
                return false;
            }

            try
            {
                // Flush the latest active save first if simulation has advanced since last save (or file missing).
                double gameTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
                if (!File.Exists(activePath) || gameTime > _lastSavedGameTime + 0.5)
                {
                    if (!SaveActiveColonyNow(out string saveErr))
                    {
                        message = $"备份前保存失败: {saveErr}";
                        return false;
                    }
                }
                else
                {
                    MoonoDedicatedBridge.WaitAllBackgroundSaves();
                }

                string runHome = DedicatedServerConfig.GetRunHomeDirectory();
                string backupsRoot = Path.Combine(runHome, "backups");
                Directory.CreateDirectory(backupsRoot);

                string colonyName = SanitizeFileSegment(Path.GetFileNameWithoutExtension(activePath));
                if (string.IsNullOrEmpty(colonyName))
                    colonyName = "colony";

                string safeTag = DedicatedCommandParser.SanitizeBackupTag(tag);
                string stamp = System.DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                string folderName = string.IsNullOrEmpty(safeTag)
                    ? $"{colonyName}_{stamp}"
                    : $"{colonyName}_{stamp}_{safeTag}";

                string destDir = Path.Combine(backupsRoot, folderName);
                int suffix = 1;
                while (Directory.Exists(destDir) && suffix < 100)
                    destDir = Path.Combine(backupsRoot, $"{folderName}_{suffix++}");

                Directory.CreateDirectory(destDir);

                string saveFileName = Path.GetFileName(activePath);
                string destSave = Path.Combine(destDir, saveFileName);
                File.Copy(activePath, destSave, overwrite: true);

                string pngSrc = Path.ChangeExtension(activePath, ".png");
                if (File.Exists(pngSrc))
                {
                    try { File.Copy(pngSrc, Path.Combine(destDir, Path.GetFileName(pngSrc)), overwrite: true); }
                    catch { }
                }

                int checkpointFiles = 0;
                string? cpDir = QuickCheckpointService.GetCheckpointDir();
                if (!string.IsNullOrEmpty(cpDir) && Directory.Exists(cpDir))
                {
                    string destCpDir = Path.Combine(destDir, QuickCheckpointRules.SubFolderName);
                    checkpointFiles = CopyDirectoryBestEffort(cpDir!, destCpDir);
                }

                int pruned = PruneOldBackups(backupsRoot, DedicatedServerConfig.Current.BackupKeepCount);

                _lastAutoBackupAt = MonotonicClock.Seconds;
                _lastBackedUpGameTime = gameTime;

                long saveKb = File.Exists(destSave) ? new FileInfo(destSave).Length / 1024 : 0;
                message = $"备份成功 -> backups/{Path.GetFileName(destDir)} (save={saveKb} KB, checkpoints={checkpointFiles}, pruned={pruned})";
                return true;
            }
            catch (Exception ex)
            {
                message = $"备份失败: {ex.Message}";
                return false;
            }
        }

        private static int CopyDirectoryBestEffort(string sourceDir, string destDir)
        {
            int copied = 0;
            try
            {
                Directory.CreateDirectory(destDir);
                foreach (string file in Directory.GetFiles(sourceDir))
                {
                    try
                    {
                        string name = Path.GetFileName(file);
                        File.Copy(file, Path.Combine(destDir, name), overwrite: true);
                        copied++;
                    }
                    catch (Exception ex)
                    {
                        DebugConsole.LogWarning($"[DedicatedBackup] Skipped checkpoint file '{file}': {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBackup] Copy checkpoints failed: {ex.Message}");
            }
            return copied;
        }

        private static int PruneOldBackups(string backupsRoot, int keepCount)
        {
            int deleted = 0;
            try
            {
                if (keepCount < 1 || !Directory.Exists(backupsRoot))
                    return 0;

                var dirs = new List<DirectoryInfo>(new DirectoryInfo(backupsRoot).GetDirectories());
                if (dirs.Count <= keepCount)
                    return 0;

                // Sort newest first by LastWriteTimeUtc then folder name descending.
                dirs.Sort((a, b) =>
                {
                    int cmp = b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc);
                    if (cmp != 0) return cmp;
                    return string.CompareOrdinal(b.Name, a.Name);
                });

                for (int i = keepCount; i < dirs.Count; i++)
                {
                    try
                    {
                        dirs[i].Delete(recursive: true);
                        deleted++;
                    }
                    catch (Exception ex)
                    {
                        DebugConsole.LogWarning($"[DedicatedBackup] Could not prune backup '{dirs[i].Name}': {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBackup] PruneOldBackups failed: {ex.Message}");
            }
            return deleted;
        }

        private static string SanitizeFileSegment(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            var sb = new StringBuilder(raw!.Length);
            for (int i = 0; i < raw.Length && sb.Length < 48; i++)
            {
                char ch = raw[i];
                if (char.IsLetterOrDigit(ch) || ch == '-' || ch == '_')
                    sb.Append(ch);
                else if (ch == ' ')
                    sb.Append('_');
            }
            return sb.ToString().Trim('_', '-');
        }
    }
}
