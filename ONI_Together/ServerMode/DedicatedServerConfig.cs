#nullable enable
using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using Shared.ServerMode;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Runtime loader/saver for <c>dedicated_server.json</c> (stored in <see cref="SaveLoader.GetSavePrefix"/>,
    /// which sits inside <c>--run-home</c> on OniMoono) plus dedicated-mode command-line/environment detection.
    /// </summary>
    public static class DedicatedServerConfig
    {
        public const string FileName = "dedicated_server.json";

        private static readonly object SyncLock = new object();
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static DedicatedServerConfigData _current = new DedicatedServerConfigData();
        private static bool _loaded;
        private static string _loadedPath = string.Empty;

        private static readonly bool CachedDedicatedCmdArg = DetectCommandLineFlag("--dedicated-server");
        private static readonly string? CachedRunHomeArg = DetectRunHomeCommandLineArg();

        public static DedicatedServerConfigData Current
        {
            get
            {
                EnsureLoadedIfPossible();
                return _current;
            }
        }

        public static string ConfigFilePath => _loadedPath;

        /// <summary>
        /// True when dedicated server mode was requested via engine bridge, CLI flag, or environment variable
        /// (safe to call before Unity/Configuration/SaveLoader initialization).
        /// </summary>
        public static bool HasDedicatedLaunchFlag =>
            CachedDedicatedCmdArg
            || MoonoDedicatedBridge.IsDedicatedEngine
            || MultiplayerPauseHold.ServerOverride
            || string.Equals(Environment.GetEnvironmentVariable("ONI_TOGETHER_DEDICATED"), "1", StringComparison.Ordinal)
            || string.Equals(Environment.GetEnvironmentVariable("ONI_MOONO_DEDICATED"), "1", StringComparison.Ordinal);

        /// <summary>
        /// True when dedicated server mode is enabled via launch flag, engine bridge, env var, or mod config.
        /// </summary>
        public static bool IsDedicatedProcess =>
            HasDedicatedLaunchFlag
            || (Configuration.Instance?.Host?.Server?.DedicatedServer ?? false);

        /// <summary>
        /// Early headless audio check usable during mod/FMOD startup before a session is hosted.
        /// Reads any already-existing dedicated_server.json without creating files prematurely.
        /// </summary>
        public static bool IsEarlyHeadlessAudioDisabled
        {
            get
            {
                bool hasEarlyFlag = CachedDedicatedCmdArg
                    || MoonoDedicatedBridge.IsDedicatedEngine
                    || string.Equals(Environment.GetEnvironmentVariable("ONI_TOGETHER_DEDICATED"), "1", StringComparison.Ordinal)
                    || string.Equals(Environment.GetEnvironmentVariable("ONI_MOONO_DEDICATED"), "1", StringComparison.Ordinal);
                if (!hasEarlyFlag)
                    return false;

                TryLoadExistingOnlyEarly();
                return _current.EnableHeadlessPatches;
            }
        }

        /// <summary>
        /// Resolves the dedicated server <c>--run-home</c> root directory
        /// (checking OniMoono's <c>DedicatedServerRuntime.RunHome</c>, <c>ONI_DEDICATED_RUN_HOME</c>,
        /// raw CLI <c>--run-home</c>, then <see cref="Util.RootFolder"/> and <see cref="SaveLoader.GetSavePrefix"/>).
        /// </summary>
        public static string GetRunHomeDirectory()
        {
            string? explicitRunHome = TryGetExplicitRunHome();
            if (!string.IsNullOrWhiteSpace(explicitRunHome))
                return explicitRunHome!;

            string rootFolder = TryGetRootFolder();
            if (!string.IsNullOrWhiteSpace(rootFolder))
                return TrimTrailingSeparators(rootFolder);

            string savePrefix = TryGetSavePrefix();
            if (!string.IsNullOrWhiteSpace(savePrefix))
                return TrimTrailingSeparators(savePrefix);

            return Directory.GetCurrentDirectory();
        }

        private static string? TryGetExplicitRunHome()
        {
            string? bridgeRunHome = MoonoDedicatedBridge.RunHomeDirectory;
            if (!string.IsNullOrWhiteSpace(bridgeRunHome))
            {
                try { return TrimTrailingSeparators(Path.GetFullPath(bridgeRunHome!)); }
                catch { return TrimTrailingSeparators(bridgeRunHome!); }
            }

            string? envRunHome = Environment.GetEnvironmentVariable("ONI_DEDICATED_RUN_HOME");
            if (!string.IsNullOrWhiteSpace(envRunHome))
            {
                try { return TrimTrailingSeparators(Path.GetFullPath(envRunHome!)); }
                catch { return TrimTrailingSeparators(envRunHome!); }
            }

            if (!string.IsNullOrWhiteSpace(CachedRunHomeArg))
            {
                try { return TrimTrailingSeparators(Path.GetFullPath(CachedRunHomeArg!)); }
                catch { return TrimTrailingSeparators(CachedRunHomeArg!); }
            }

            return null;
        }

        /// <summary>
        /// Resolves ONI's <c>save_files/</c> directory (<see cref="SaveLoader.GetSavePrefix"/>,
        /// falling back to <c>&lt;run-home&gt;/save_files</c>).
        /// </summary>
        public static string GetSaveFilesDirectory()
        {
            string savePrefix = TryGetSavePrefix();
            if (!string.IsNullOrWhiteSpace(savePrefix))
                return TrimTrailingSeparators(savePrefix);
            string runHome = GetRunHomeDirectory();
            return string.IsNullOrWhiteSpace(runHome) ? string.Empty : Path.Combine(runHome, "save_files");
        }

        /// <summary>
        /// Resolves the primary directory where <c>dedicated_server.json</c> is loaded/created
        /// (explicit <c>--run-home</c> root when launched with one, else <see cref="SaveLoader.GetSavePrefix"/>).
        /// </summary>
        public static string GetConfigDirectory()
        {
            string? explicitRunHome = TryGetExplicitRunHome();
            if (!string.IsNullOrWhiteSpace(explicitRunHome))
                return explicitRunHome!;

            string savePrefix = TryGetSavePrefix();
            if (!string.IsNullOrWhiteSpace(savePrefix))
                return TrimTrailingSeparators(savePrefix);
            return GetRunHomeDirectory();
        }

        public static DedicatedServerConfigData LoadOrCreate(bool createIfMissing = true)
        {
            lock (SyncLock)
            {
                string dir = GetConfigDirectory();
                if (string.IsNullOrWhiteSpace(dir))
                {
                    _current.Normalize();
                    return _current;
                }

                string path = Path.Combine(dir, FileName);
                // If not in primary dir yet, also check SavePrefix / --run-home fallback when they differ.
                if (!File.Exists(path))
                {
                    string savePrefix = TryGetSavePrefix();
                    if (!string.IsNullOrWhiteSpace(savePrefix) && !string.Equals(savePrefix, dir, StringComparison.OrdinalIgnoreCase))
                    {
                        string altSave = Path.Combine(TrimTrailingSeparators(savePrefix), FileName);
                        if (File.Exists(altSave))
                            path = altSave;
                    }
                }
                if (!File.Exists(path))
                {
                    string runHome = GetRunHomeDirectory();
                    if (!string.IsNullOrWhiteSpace(runHome) && !string.Equals(runHome, dir, StringComparison.OrdinalIgnoreCase))
                    {
                        string alt = Path.Combine(runHome, FileName);
                        if (File.Exists(alt))
                            path = alt;
                    }
                }

                if (_loaded && string.Equals(_loadedPath, path, StringComparison.OrdinalIgnoreCase))
                    return _current;

                _loadedPath = path;
                if (File.Exists(path))
                {
                    try
                    {
                        string json = File.ReadAllText(path, Utf8NoBom);
                        var parsed = JsonConvert.DeserializeObject<DedicatedServerConfigData>(json);
                        _current = parsed ?? new DedicatedServerConfigData();
                        _current.Normalize();
                        _loaded = true;
                        DebugConsole.Log($"[DedicatedConfig] Loaded '{path}' (port={_current.Port}, maxPlayers={_current.MaxPlayers}, fps={_current.IdleFrameRate}/{_current.ActiveFrameRate}, hotJoin={_current.HotJoinEnabled}, speedPolicy={_current.SpeedPolicy}).");
                        return _current;
                    }
                    catch (Exception ex)
                    {
                        DebugConsole.LogWarning($"[DedicatedConfig] Failed to parse '{path}', using defaults: {ex.Message}");
                        _current = new DedicatedServerConfigData();
                        _current.Normalize();
                        _loaded = true;
                        return _current;
                    }
                }

                _current = new DedicatedServerConfigData();
                _current.Normalize();
                _loaded = true;

                if (createIfMissing && IsDedicatedProcess)
                {
                    SaveLocked();
                    DebugConsole.Log($"[DedicatedConfig] Created default config at '{path}'.");
                }
                return _current;
            }
        }

        public static void Reload()
        {
            lock (SyncLock)
            {
                _loaded = false;
            }
            LoadOrCreate(createIfMissing: IsDedicatedProcess);
            ApplyToRuntimeServices();
        }

        public static void Save()
        {
            lock (SyncLock)
            {
                if (string.IsNullOrWhiteSpace(_loadedPath))
                    _loadedPath = Path.Combine(GetConfigDirectory(), FileName);
                SaveLocked();
            }
        }

        public static void ApplyToModConfiguration()
        {
            var cfg = LoadOrCreate(createIfMissing: IsDedicatedProcess);
            var modCfg = Configuration.Instance;
            if (modCfg != null)
            {
                modCfg.Host ??= new HostSettings();
                modCfg.Host.LanSettings ??= new LanSettings();
                modCfg.Host.Lobby ??= new LobbySettings();
                modCfg.Host.Server ??= new ServerSettings();

                modCfg.Host.LanSettings.Transport = LanTransportType.LiteNetLib;
                modCfg.Host.LanSettings.Port = cfg.Port;
                if (!string.IsNullOrWhiteSpace(cfg.ExternalAddress))
                    modCfg.Host.LanSettings.Ip = cfg.ExternalAddress;
                if (!string.IsNullOrWhiteSpace(cfg.ServerName))
                    modCfg.Host.LanSettings.DisplayName = cfg.ServerName;

                modCfg.Host.MaxLobbySize = cfg.MaxPlayers;
                modCfg.Host.Server.DedicatedServer = true;
                modCfg.Host.Server.TotalServerUploadCapBytesPerSecond = cfg.BandwidthCapBytesPerSecTotal;

                if (!string.IsNullOrEmpty(cfg.Password))
                {
                    modCfg.Host.Lobby.RequirePassword = true;
                    modCfg.Host.Lobby.PasswordHash = PasswordHelper.HashPassword(cfg.Password);
                }
                else
                {
                    modCfg.Host.Lobby.RequirePassword = false;
                    modCfg.Host.Lobby.PasswordHash = string.Empty;
                }
            }

            ApplyToRuntimeServices();
        }

        public static void ApplyToRuntimeServices()
        {
            var cfg = Current;
            GameSpeedSyncer.Governance.Policy = cfg.ResolvedSpeedPolicy;
            GameSpeedSyncer.Governance.LockedSpeed = cfg.LockedSpeed;
        }

        internal static void WriteAllTextAtomic(string path, string content)
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, Utf8NoBom);
            try
            {
                if (File.Exists(path))
                {
                    File.Replace(tmp, path, null);
                }
                else
                {
                    File.Move(tmp, path);
                }
            }
            catch
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                    File.Move(tmp, path);
                }
                catch
                {
                    File.WriteAllText(path, content, Utf8NoBom);
                    try { if (File.Exists(tmp)) File.Delete(tmp); }
                    catch { }
                }
            }
        }

        private static void EnsureLoadedIfPossible()
        {
            if (_loaded)
                return;

            string savePrefix = TryGetSavePrefix();
            if (!string.IsNullOrWhiteSpace(savePrefix))
            {
                LoadOrCreate(createIfMissing: IsDedicatedProcess);
                return;
            }

            // SaveLoader.GetSavePrefix() is not initialized yet (early OnLoad):
            // read an existing dedicated_server.json if present, without creating one in the wrong directory.
            TryLoadExistingOnlyEarly();
        }

        private static void TryLoadExistingOnlyEarly()
        {
            if (_loaded)
                return;

            lock (SyncLock)
            {
                if (_loaded)
                    return;

                string? candidate = null;
                // P2-4: Match LoadOrCreate / GetConfigDirectory precedence:
                // explicit run-home (MoonoDedicatedBridge.RunHomeDirectory -> ONI_DEDICATED_RUN_HOME -> --run-home) FIRST,
                // then SaveLoader.GetSavePrefix().
                string? explicitRunHome = TryGetExplicitRunHome();
                if (!string.IsNullOrWhiteSpace(explicitRunHome))
                {
                    string pRoot = Path.Combine(explicitRunHome!, FileName);
                    string pSave = Path.Combine(explicitRunHome!, "save_files", FileName);
                    if (File.Exists(pRoot))
                        candidate = pRoot;
                    else if (File.Exists(pSave))
                        candidate = pSave;
                }
                if (candidate == null)
                {
                    string savePrefix = TryGetSavePrefix();
                    if (!string.IsNullOrWhiteSpace(savePrefix))
                    {
                        string p = Path.Combine(TrimTrailingSeparators(savePrefix), FileName);
                        if (File.Exists(p))
                            candidate = p;
                    }
                }
                if (candidate == null)
                    return;

                try
                {
                    string json = File.ReadAllText(candidate, Utf8NoBom);
                    var parsed = JsonConvert.DeserializeObject<DedicatedServerConfigData>(json);
                    _current = parsed ?? new DedicatedServerConfigData();
                    _current.Normalize();
                    _loadedPath = candidate;
                    _loaded = true;
                }
                catch { }
            }
        }

        private static string TryGetRootFolder()
        {
            try
            {
                return Util.RootFolder() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void SaveLocked()
        {
            try
            {
                _current.Normalize();
                if (string.IsNullOrWhiteSpace(_loadedPath))
                    return;
                string json = JsonConvert.SerializeObject(_current, Formatting.Indented);
                WriteAllTextAtomic(_loadedPath, json + "\n");
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedConfig] Failed to save '{_loadedPath}': {ex.Message}");
            }
        }

        private static string TryGetSavePrefix()
        {
            try
            {
                return SaveLoader.GetSavePrefix() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string TrimTrailingSeparators(string path)
        {
            string trimmed = path.Trim();
            while (trimmed.Length > 1 && (trimmed[trimmed.Length - 1] == Path.DirectorySeparatorChar || trimmed[trimmed.Length - 1] == Path.AltDirectorySeparatorChar))
            {
                // Preserve Windows drive roots like "C:\"
                if (trimmed.Length == 3 && trimmed[1] == ':')
                    break;
                trimmed = trimmed.Substring(0, trimmed.Length - 1);
            }
            return trimmed;
        }

        private static bool DetectCommandLineFlag(string flag)
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length; i++)
                {
                    if (string.Equals(args[i], flag, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static string? DetectRunHomeCommandLineArg()
        {
            try
            {
                string[] args = Environment.GetCommandLineArgs();
                for (int i = 0; i < args.Length; i++)
                {
                    string a = args[i];
                    if (string.Equals(a, "--run-home", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                    {
                        string val = args[i + 1].Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(val))
                            return val;
                    }
                    const string prefix = "--run-home=";
                    if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        string val = a.Substring(prefix.Length).Trim().Trim('"');
                        if (!string.IsNullOrWhiteSpace(val))
                            return val;
                    }
                }
            }
            catch { }
            return null;
        }
    }
}
