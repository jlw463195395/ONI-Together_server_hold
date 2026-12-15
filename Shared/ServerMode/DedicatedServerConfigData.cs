#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.ServerMode
{
    public enum DedicatedSpeedPolicy
    {
        MinActiveRunning = 0,
        Free = 1,
        Locked = 2,
    }

    /// <summary>
    /// Pure, framework-free configuration data model for dedicated_server.json.
    /// Normalized via <see cref="Normalize"/> so malformed user JSON can never crash or produce invalid bounds.
    /// </summary>
    public sealed class DedicatedServerConfigData
    {
        public const int DefaultPort = 7777;
        public const int DefaultMaxPlayers = 8;
        public const string DefaultServerName = "ONI Together Dedicated Server";
        public const int DefaultActiveFrameRate = 64;
        public const int DefaultIdleFrameRate = 12;
        public const int DefaultHotJoinMaxBufferBytes = 24 * 1024 * 1024;
        public const int DefaultHotJoinMaxSeconds = 180;
        public const int DefaultLockedSpeed = 0;
        public const int DefaultAutoSaveIntervalMinutes = 10;
        public const int DefaultBackupIntervalMinutes = 30;
        public const int DefaultBackupKeepCount = 24;
        public const int DefaultBandwidthCapBytesPerSecTotal = 500 * 1024;
        public const int DefaultTcpTransferMaxBytesPerSecond = 384 * 1024;
        public const int DefaultLoadingClientTimeoutSeconds = 390;

        public string SavePath { get; set; } = string.Empty;
        public bool AutoLoadLatestSave { get; set; } = true;
        public bool AutoStartHost { get; set; } = true;
        public int Port { get; set; } = DefaultPort;
        public int MaxPlayers { get; set; } = DefaultMaxPlayers;
        public string ServerName { get; set; } = DefaultServerName;
        public string Password { get; set; } = string.Empty;
        public int ActiveFrameRate { get; set; } = DefaultActiveFrameRate;
        public int IdleFrameRate { get; set; } = DefaultIdleFrameRate;
        public bool HotJoinEnabled { get; set; } = true;
        public int HotJoinMaxBufferBytes { get; set; } = DefaultHotJoinMaxBufferBytes;
        public int HotJoinMaxSeconds { get; set; } = DefaultHotJoinMaxSeconds;
        public string SpeedPolicy { get; set; } = nameof(DedicatedSpeedPolicy.MinActiveRunning);
        public int LockedSpeed { get; set; } = DefaultLockedSpeed;
        public List<string> AdminPlayerKeys { get; set; } = new List<string>();
        public int AutoSaveIntervalMinutes { get; set; } = DefaultAutoSaveIntervalMinutes;
        public int BackupIntervalMinutes { get; set; } = DefaultBackupIntervalMinutes;
        public int BackupKeepCount { get; set; } = DefaultBackupKeepCount;
        public int BandwidthCapBytesPerSecTotal { get; set; } = DefaultBandwidthCapBytesPerSecTotal;
        public int TcpTransferMaxBytesPerSecond { get; set; } = DefaultTcpTransferMaxBytesPerSecond;
        public int LoadingClientTimeoutSeconds { get; set; } = DefaultLoadingClientTimeoutSeconds;
        public string ExternalAddress { get; set; } = string.Empty;
        public bool EnableHeadlessPatches { get; set; } = true;

        public DedicatedSpeedPolicy ResolvedSpeedPolicy => ParseSpeedPolicy(SpeedPolicy);

        public static DedicatedSpeedPolicy ParseSpeedPolicy(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return DedicatedSpeedPolicy.MinActiveRunning;

            string trimmed = raw!.Trim();
            if (trimmed.Equals("Free", StringComparison.OrdinalIgnoreCase))
                return DedicatedSpeedPolicy.Free;
            if (trimmed.Equals("Locked", StringComparison.OrdinalIgnoreCase))
                return DedicatedSpeedPolicy.Locked;
            return DedicatedSpeedPolicy.MinActiveRunning;
        }

        public static int ClampSpeed(int speed)
        {
            if (speed < 0) return 0;
            if (speed > 2) return 2;
            return speed;
        }

        public void Normalize()
        {
            SavePath = SavePath?.Trim() ?? string.Empty;
            if (Port < 1 || Port > 65535)
                Port = DefaultPort;
            if (MaxPlayers < 1)
                MaxPlayers = 1;
            else if (MaxPlayers > 64)
                MaxPlayers = 64;

            ServerName = string.IsNullOrWhiteSpace(ServerName) ? DefaultServerName : ServerName.Trim();
            Password = Password ?? string.Empty;

            if (ActiveFrameRate < 15)
                ActiveFrameRate = 15;
            else if (ActiveFrameRate > 240)
                ActiveFrameRate = 240;

            if (IdleFrameRate < 1)
                IdleFrameRate = 1;
            else if (IdleFrameRate > 60)
                IdleFrameRate = 60;
            if (IdleFrameRate > ActiveFrameRate)
                IdleFrameRate = ActiveFrameRate;

            if (HotJoinMaxBufferBytes < 1024 * 1024)
                HotJoinMaxBufferBytes = 1024 * 1024;
            else if (HotJoinMaxBufferBytes > 256 * 1024 * 1024)
                HotJoinMaxBufferBytes = 256 * 1024 * 1024;

            if (HotJoinMaxSeconds < 5)
                HotJoinMaxSeconds = 5;
            else if (HotJoinMaxSeconds > 600)
                HotJoinMaxSeconds = 600;

            SpeedPolicy = ParseSpeedPolicy(SpeedPolicy).ToString();
            LockedSpeed = ClampSpeed(LockedSpeed);

            if (AutoSaveIntervalMinutes < 0)
                AutoSaveIntervalMinutes = 0;
            else if (AutoSaveIntervalMinutes > 1440)
                AutoSaveIntervalMinutes = 1440;

            if (BackupIntervalMinutes < 0)
                BackupIntervalMinutes = 0;
            else if (BackupIntervalMinutes > 10080)
                BackupIntervalMinutes = 10080;

            if (BackupKeepCount < 1)
                BackupKeepCount = 1;
            else if (BackupKeepCount > 500)
                BackupKeepCount = 500;

            if (BandwidthCapBytesPerSecTotal < 32 * 1024)
                BandwidthCapBytesPerSecTotal = 32 * 1024;
            else if (BandwidthCapBytesPerSecTotal > 16 * 1024 * 1024)
                BandwidthCapBytesPerSecTotal = 16 * 1024 * 1024;

            // 0 means unlimited (for LAN when explicitly configured); negative falls back to default 384 KiB/s.
            if (TcpTransferMaxBytesPerSecond < 0)
                TcpTransferMaxBytesPerSecond = DefaultTcpTransferMaxBytesPerSecond;
            else if (TcpTransferMaxBytesPerSecond > 0 && TcpTransferMaxBytesPerSecond < 32 * 1024)
                TcpTransferMaxBytesPerSecond = 32 * 1024;
            else if (TcpTransferMaxBytesPerSecond > 64 * 1024 * 1024)
                TcpTransferMaxBytesPerSecond = 64 * 1024 * 1024;

            if (LoadingClientTimeoutSeconds < 15)
                LoadingClientTimeoutSeconds = 15;
            else if (LoadingClientTimeoutSeconds > 600)
                LoadingClientTimeoutSeconds = 600;

            ExternalAddress = ExternalAddress?.Trim() ?? string.Empty;

            AdminPlayerKeys ??= new List<string>();
            var deduped = new List<string>(AdminPlayerKeys.Count);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < AdminPlayerKeys.Count; i++)
            {
                string? raw = AdminPlayerKeys[i];
                if (string.IsNullOrWhiteSpace(raw))
                    continue;
                string cleaned = raw!.Trim();
                if (seen.Add(cleaned))
                    deduped.Add(cleaned);
            }
            AdminPlayerKeys = deduped;
        }

        public bool IsAdminKey(string? playerKey)
        {
            if (string.IsNullOrWhiteSpace(playerKey) || AdminPlayerKeys == null || AdminPlayerKeys.Count == 0)
                return false;
            string needle = playerKey!.Trim();
            for (int i = 0; i < AdminPlayerKeys.Count; i++)
            {
                if (string.Equals(AdminPlayerKeys[i], needle, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        public bool AddAdminKey(string? playerKey)
        {
            if (string.IsNullOrWhiteSpace(playerKey))
                return false;
            string cleaned = playerKey!.Trim();
            AdminPlayerKeys ??= new List<string>();
            if (IsAdminKey(cleaned))
                return false;
            AdminPlayerKeys.Add(cleaned);
            return true;
        }

        public bool RemoveAdminKey(string? playerKey)
        {
            if (string.IsNullOrWhiteSpace(playerKey) || AdminPlayerKeys == null)
                return false;
            string needle = playerKey!.Trim();
            for (int i = 0; i < AdminPlayerKeys.Count; i++)
            {
                if (string.Equals(AdminPlayerKeys[i], needle, StringComparison.OrdinalIgnoreCase))
                {
                    AdminPlayerKeys.RemoveAt(i);
                    return true;
                }
            }
            return false;
        }
    }
}
