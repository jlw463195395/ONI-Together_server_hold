#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using HarmonyLib;
using Newtonsoft.Json;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// End-to-end Dedicated Server lifecycle manager:
    /// - MainMenu auto-load + auto-host on configured LAN port with zero manual clicks.
    /// - OniMoono headless canvas skip &amp; graceful shutdown callback registration (Ctrl+C / SIGTERM / /stop).
    /// - 5-second atomic <c>&lt;run-home&gt;/server_status.json</c> heartbeat for watchdogs.
    /// - Drives control channel polling, rolling backups, hot-join expiry, and 1 Hz idle/rocket sleep check.
    /// </summary>
    public static class DedicatedServerBootstrap
    {
        private const double HeartbeatIntervalSeconds = 5.0;
        private const double IdleCheckIntervalSeconds = 1.0;

        private static readonly double ProcessBootMonotonicSec = MonotonicClock.Seconds;
        private static readonly Shared.ServerMode.FrameTimeStats FrameStats = new Shared.ServerMode.FrameTimeStats(Shared.ServerMode.FrameTimeStats.DefaultCapacity);
        private static bool _autoBootTriggered;
        private static bool _manualBootRequested;
        private static bool _shutdownCallbackRegistered;
        private static int _shutdownRequested;
        private static double _nextHeartbeatAt;
        private static double _nextIdleCheckAt;
        private static float _smoothedFps;

        public static bool IsShuttingDown => Volatile.Read(ref _shutdownRequested) != 0;

        public static long UptimeSeconds => Math.Max(0L, (long)(MonotonicClock.Seconds - ProcessBootMonotonicSec));

        public static double SmoothedFps => Math.Round(_smoothedFps, 1);

        public static Shared.ServerMode.FrameTimeSnapshot GetFrameTimeSnapshot() => FrameStats.GetSnapshot();

        public static double Sim200msMs => FrameStats.Sim200msMs;

        internal static void RecordSim200msDuration(double ms) => FrameStats.RecordSim200ms(ms);

        internal static void MarkManualBootHandled()
        {
            _autoBootTriggered = true;
            _manualBootRequested = true;
        }

        /// <summary>Ensures a persistent <see cref="DedicatedServerBehaviour"/> exists even in MainMenu standby mode.</summary>
        internal static void EnsureBehaviour()
        {
            if (DedicatedServerBehaviour.Instance != null)
                return;
            try
            {
                var existing = UnityEngine.Object.FindFirstObjectByType<DedicatedServerBehaviour>();
                if (existing != null)
                    return;
                var go = GameObject.Find("Multiplayer_Modules");
                if (go == null)
                {
                    go = new GameObject("DedicatedServer_Lifecycle");
                    UnityEngine.Object.DontDestroyOnLoad(go);
                }
                go.AddComponent<DedicatedServerBehaviour>();
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBootstrap] Could not ensure DedicatedServerBehaviour: {ex.Message}");
            }
        }

        /// <summary>Called from MainMenu.OnSpawn Postfix to auto-load save and start LAN host (or enter MainMenu standby with Web Bridge active).</summary>
        internal static void OnMainMenuSpawned()
        {
            if (!DedicatedServerConfig.IsDedicatedProcess)
                return;

            DedicatedLogBuffer.InstallIfDedicated();
            EnsureBehaviour();

            var cfg = DedicatedServerConfig.LoadOrCreate(createIfMissing: true);
            DedicatedServerConfig.ApplyToModConfiguration();
            EnsureShutdownCallbackRegistered();
            DedicatedWebBridge.OnMainMenuEntered();
            DedicatedWebBridge.EnsureStarted();

            // Respect TestHarness auto-launch when explicitly configured.
            if (TestHarness.Enabled && !string.IsNullOrEmpty(TestHarness.Auto))
                return;

            // Never re-trigger boot if already triggered or currently shutting down.
            if (_autoBootTriggered || IsShuttingDown)
                return;

            if (!cfg.AutoStartHost && string.IsNullOrEmpty(cfg.SavePath) && !cfg.AutoLoadLatestSave)
            {
                DebugConsole.Log("[DedicatedBootstrap] AutoStartHost & AutoLoadLatestSave disabled; waiting at MainMenu (Web Bridge & control channel active).");
                WriteStatusHeartbeat("main_menu");
                return;
            }

            _autoBootTriggered = true;
            CoroutineRunner.RunOne(AutoBootFromMainMenuRoutine());
        }

        /// <summary>Called once the dedicated host session is active inside a loaded colony.</summary>
        internal static void OnHostSessionStarted()
        {
            if (!MultiplayerSession.IsDedicatedServer)
                return;

            DedicatedLogBuffer.InstallIfDedicated();
            EnsureBehaviour();

            var cfg = DedicatedServerConfig.LoadOrCreate(createIfMissing: true);
            DedicatedServerConfig.ApplyToRuntimeServices();
            EnsureShutdownCallbackRegistered();
            DedicatedWebBridge.OnHostSessionStarted();
            DedicatedWebBridge.EnsureStarted();

            if (cfg.EnableHeadlessPatches)
            {
                MoonoDedicatedBridge.SetSkipCanvasUpdate(true);
                DebugConsole.Log("[DedicatedBootstrap] Enabled MoonoDedicatedBridge.SetSkipCanvasUpdate(true).");
            }

            DedicatedBackupScheduler.ResetForNewWorld();
            WorldTimelineService.OnDedicatedServerStarted();
            GameSpeedSyncer.ReevaluateDedicatedSpeed();
            DedicatedDiagnostics.OnHostSessionStarted();
            WriteStatusHeartbeat("running");
        }

        private static void EnsureShutdownCallbackRegistered()
        {
            if (_shutdownCallbackRegistered)
                return;
            _shutdownCallbackRegistered = true;
            MoonoDedicatedBridge.RegisterShutdownCallback(() => RequestGracefulShutdown("moono-signal"));
        }

        /// <summary>
        /// Thread-safe entry point for Ctrl+C / SIGTERM (via OniMoono) or <c>/stop</c>.
        /// Marshals cleanly onto the Unity main thread and wakes frame sleep immediately.
        /// </summary>
        public static void RequestGracefulShutdown() => RequestGracefulShutdown("signal");

        public static void RequestGracefulShutdown(string reason)
        {
            if (Interlocked.Exchange(ref _shutdownRequested, 1) != 0)
                return;

            DebugConsole.Log($"[DedicatedBootstrap] Graceful shutdown requested ({reason}).");
            MoonoDedicatedBridge.WakeFrameSleep();

            System.Action startRoutine = () =>
            {
                try
                {
                    CoroutineRunner.RunOne(GracefulShutdownCoroutine(reason));
                }
                catch (Exception ex)
                {
                    DebugConsole.LogError($"[DedicatedBootstrap] Could not start shutdown coroutine: {ex}");
                    CompleteShutdownDirect();
                }
            };

            if (MainThreadExecutor.dispatcher != null)
                MainThreadExecutor.dispatcher.QueueEvent(startRoutine);
            else if (NetworkingComponent.scheduler != null)
                NetworkingComponent.scheduler.Run(startRoutine);
            else
                CompleteShutdownDirect();
        }

        private static IEnumerator AutoBootFromMainMenuRoutine()
        {
            // Give MainMenu / DLC / ModManager two seconds to settle cleanly before scene switch.
            yield return new WaitForSecondsRealtime(1.5f);

            if (IsShuttingDown || _manualBootRequested || NewUniverseFlow.Running)
                yield break;

            var cfg = DedicatedServerConfig.LoadOrCreate(createIfMissing: true);
            DedicatedServerConfig.ApplyToModConfiguration();

            string? resolvedSave = ResolveBootSavePath(cfg);
            if (string.IsNullOrEmpty(resolvedSave) || !File.Exists(resolvedSave))
            {
                DebugConsole.LogError($"[DedicatedBootstrap] No save file found to auto-load (SavePath='{cfg.SavePath}', AutoLoadLatestSave={cfg.AutoLoadLatestSave}, SavePrefix='{DedicatedServerConfig.GetSaveFilesDirectory()}'). Place a .sav under save_files/ or configure SavePath in dedicated_server.json.");
                WriteStatusHeartbeat("waiting_for_save");
                yield break;
            }

            DebugConsole.Log($"[DedicatedBootstrap] Auto-loading '{resolvedSave}' and hosting on UDP/TCP port {cfg.Port}/{cfg.Port + 1} (maxPlayers={cfg.MaxPlayers})...");
            WriteStatusHeartbeat("loading");

            Configuration.Instance.Host.LanSettings.Transport = LanTransportType.LiteNetLib;
            Configuration.Instance.Host.LanSettings.Port = cfg.Port;
            NetworkConfig.UpdateLanTransport();

            MultiplayerSession.ShouldHostAfterLoad = cfg.AutoStartHost;
            KCrashReporter.MOST_RECENT_SAVEFILE = resolvedSave;
            SaveLoader.SetActiveSaveFilePath(resolvedSave);
            App.LoadScene("backend");
        }

        private static IEnumerator GracefulShutdownCoroutine(string reason)
        {
            WriteStatusHeartbeat("stopping");

            if (MultiplayerSession.IsHostInSession)
            {
                DedicatedCommandHandler.BroadcastSystemNotice("[Server] 服务器正在安全保存并关闭，请稍后重连。");
                // Yield one frame so LiteNetLib flushes the disconnect notice before the synchronous save runs.
                yield return null;
            }

            if (Utils.IsInGame() && SaveLoader.Instance != null)
            {
                try
                {
                    if (DedicatedBackupScheduler.SaveActiveColonyNow(out string saveMsg))
                        DebugConsole.Log($"[DedicatedBootstrap] Final shutdown save complete: {saveMsg}");
                    else
                        DebugConsole.LogWarning($"[DedicatedBootstrap] Final shutdown save warning: {saveMsg}");
                }
                catch (Exception ex)
                {
                    DebugConsole.LogError($"[DedicatedBootstrap] Final shutdown save failed: {ex}");
                }
            }

            try
            {
                MoonoDedicatedBridge.WaitAllBackgroundSaves();
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBootstrap] WaitAllBackgroundSaves failed: {ex.Message}");
            }

            // Give LiteNetLib a brief window to flush the disconnect notice.
            yield return new WaitForSecondsRealtime(0.3f);

            CompleteShutdownDirect();
        }

        private static void CompleteShutdownDirect()
        {
            try
            {
                DedicatedWebBridge.Shutdown();
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBootstrap] DedicatedWebBridge.Shutdown failed: {ex.Message}");
            }

            try
            {
                if (MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
                    NetworkConfig.Stop();
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBootstrap] NetworkConfig.Stop during shutdown failed: {ex.Message}");
            }

            DedicatedDiagnostics.ResetOnShutdown();
            WriteStatusHeartbeat("stopped");

            try
            {
                MoonoDedicatedBridge.CompleteShutdown();
            }
            catch { }

            if (!MoonoDedicatedBridge.IsDedicatedEngine)
            {
                try { App.Quit(); }
                catch { Application.Quit(); }
            }
        }

        internal static void TickFromBehaviour()
        {
            if (!DedicatedServerConfig.IsDedicatedProcess)
                return;

            DedicatedLogBuffer.InstallIfDedicated();
            DedicatedWebBridge.EnsureStarted();

            float dt = Time.unscaledDeltaTime;
            if (dt > 0.0001f && dt <= 60.0f)
            {
                double frameMs = dt * 1000.0;
                DedicatedDiagnostics.RecordFrameMs(frameMs);
                if (dt < 2.0f)
                {
                    float instFps = 1.0f / dt;
                    _smoothedFps = _smoothedFps <= 0.1f ? instFps : (_smoothedFps * 0.9f + instFps * 0.1f);
                    FrameStats.RecordFrameMs(frameMs);
                }
            }

            DedicatedWebBridge.DrainPendingRequests();
            DedicatedCommandHandler.PollControlChannel();
            ONI_Together.DebugTools.SyncSnapshot.SyncSnapshotService.TickFromHostUpdate();

            if (IsShuttingDown)
                return;

            DedicatedBackupScheduler.Tick();

            double now = MonotonicClock.Seconds;
            if (now >= _nextIdleCheckAt)
            {
                _nextIdleCheckAt = now + IdleCheckIntervalSeconds;
                JoinReplayManager.PruneExpired();
                WorldTimelineService.PollDedicatedIdleCheck();
            }

            if (now >= _nextHeartbeatAt)
            {
                _nextHeartbeatAt = now + HeartbeatIntervalSeconds;
                string state = NewUniverseFlow.Running
                    ? "worldgen"
                    : (Utils.IsInGame() && MultiplayerSession.IsHostInSession
                        ? "running"
                        : (Utils.IsInMenu() ? "main_menu" : "loading"));
                WriteStatusHeartbeat(state);
            }

            DedicatedDiagnostics.TickHealthSummaryIfDue(now);
        }

        public static string BuildStatusSummary()
        {
            var snap = CaptureStatusSnapshot(Utils.IsInGame() && MultiplayerSession.IsHostInSession ? "running" : "idle");
            string limiter = string.IsNullOrEmpty(snap.SpeedLimiter) ? "无" : snap.SpeedLimiter;
            return string.Format(
                CultureInfo.InvariantCulture,
                "状态={0} 运行={1}s 周期={2} FPS={3:F1}/{4} Tick={5}Hz 在线={6} 星球(运行/暂停)={7}/{8} 速度={9}x(限速:{10}) 内存={11}MB 热加入={12}",
                snap.State,
                snap.UptimeSec,
                snap.Cycle,
                snap.Fps,
                snap.TargetFps,
                snap.ActiveTickRate,
                snap.OnlinePlayers,
                snap.ActiveWorlds,
                snap.PausedWorlds,
                snap.EffectiveSpeed + 1,
                limiter,
                snap.MemoryMB,
                snap.HotJoinSessions);
        }

        private sealed class StatusSnapshot
        {
            [JsonProperty("timestampUtc")] public string TimestampUtc = string.Empty;
            [JsonProperty("state")] public string State = string.Empty;
            [JsonProperty("colony")] public string Colony = string.Empty;
            [JsonProperty("port")] public int Port;
            [JsonProperty("uptimeSec")] public long UptimeSec;
            [JsonProperty("cycle")] public int Cycle;
            [JsonProperty("fps")] public double Fps;
            [JsonProperty("targetFps")] public int TargetFps;
            [JsonProperty("activeTickRate")] public int ActiveTickRate;
            [JsonProperty("onlinePlayers")] public int OnlinePlayers;
            [JsonProperty("pausedWorlds")] public int PausedWorlds;
            [JsonProperty("activeWorlds")] public int ActiveWorlds;
            [JsonProperty("effectiveSpeed")] public int EffectiveSpeed;
            [JsonProperty("speedLimiter")] public string SpeedLimiter = string.Empty;
            [JsonProperty("memoryMB")] public long MemoryMB;
            [JsonProperty("hotJoinSessions")] public int HotJoinSessions;
        }

        private static StatusSnapshot CaptureStatusSnapshot(string state)
        {
            int pausedWorlds = 0;
            int activeWorlds = 0;
            try
            {
                var cm = ClusterManager.Instance;
                var timeline = WorldTimelineState.Instance;
                if (cm?.WorldContainers != null)
                {
                    for (int i = 0; i < cm.WorldContainers.Count; i++)
                    {
                        var w = cm.WorldContainers[i];
                        if (w == null || w.IsModuleInterior || !w.IsDiscovered)
                            continue;
                        if (timeline != null && timeline.IsEnabled && timeline.Model.IsWorldPaused(w.id))
                            pausedWorlds++;
                        else
                            activeWorlds++;
                    }
                }
            }
            catch { }

            int effectiveSpeed = GameSpeedSyncer.LastDecision.EffectiveSpeed;
            if (SpeedControlScreen.Instance != null && !SpeedControlScreen.Instance.IsPaused)
                effectiveSpeed = SpeedControlScreen.Instance.GetSpeed();

            long memMb = 0;
            try
            {
                using var proc = System.Diagnostics.Process.GetCurrentProcess();
                memMb = proc.WorkingSet64 / (1024 * 1024);
            }
            catch
            {
                memMb = GC.GetTotalMemory(false) / (1024 * 1024);
            }

            string colony = string.Empty;
            try { colony = SaveHelper.WorldName ?? string.Empty; }
            catch { }

            return new StatusSnapshot
            {
                TimestampUtc = System.DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                State = state,
                Colony = colony,
                Port = DedicatedServerConfig.Current.Port,
                UptimeSec = Math.Max(0L, (long)(MonotonicClock.Seconds - ProcessBootMonotonicSec)),
                Cycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 0,
                Fps = Math.Round(_smoothedFps, 1),
                TargetFps = WorldTimelineService.CurrentTargetFrameRate > 0 ? WorldTimelineService.CurrentTargetFrameRate : Application.targetFrameRate,
                ActiveTickRate = GameServer.EffectiveTps,
                OnlinePlayers = MultiplayerSession.RemotePlayerCount,
                PausedWorlds = pausedWorlds,
                ActiveWorlds = activeWorlds,
                EffectiveSpeed = effectiveSpeed,
                SpeedLimiter = GameSpeedSyncer.LastDecision.LimitingPlayerName ?? string.Empty,
                MemoryMB = memMb,
                HotJoinSessions = JoinReplayManager.ActiveSessionCount,
            };
        }

        private static void WriteStatusHeartbeat(string state)
        {
            try
            {
                string runHome = DedicatedServerConfig.GetRunHomeDirectory();
                if (string.IsNullOrWhiteSpace(runHome))
                    return;

                var snap = CaptureStatusSnapshot(state);
                string json = JsonConvert.SerializeObject(snap, Formatting.Indented);
                string path = Path.Combine(runHome, "server_status.json");
                DedicatedServerConfig.WriteAllTextAtomic(path, json + "\n");
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBootstrap] Writing server_status.json failed: {ex.Message}");
            }
        }

        internal static string? ResolveBootSavePath(Shared.ServerMode.DedicatedServerConfigData cfg)
        {
            // Note: SaveLoader.GetSavePrefix() ALREADY points to "<RootFolder>/save_files" in ONI!
            string savePrefix = DedicatedServerConfig.GetSaveFilesDirectory();
            string runHome = DedicatedServerConfig.GetRunHomeDirectory();
            string runHomeSaveFiles = string.IsNullOrWhiteSpace(runHome) ? string.Empty : Path.Combine(runHome, "save_files");

            var saveRoots = new List<string>(3);
            AddUniqueExistingDir(saveRoots, savePrefix);
            AddUniqueExistingDir(saveRoots, runHomeSaveFiles);
            if (!string.IsNullOrWhiteSpace(savePrefix))
                AddUniqueExistingDir(saveRoots, Path.Combine(savePrefix, "save_files"));

            // 1. Explicit SavePath (absolute path, relative path, .sav filename, or colony folder name).
            if (!string.IsNullOrWhiteSpace(cfg.SavePath))
            {
                string raw = cfg.SavePath.Trim();
                if (File.Exists(raw))
                    return Path.GetFullPath(raw);

                if (Directory.Exists(raw))
                {
                    string? inDir = FindNewestSaveInDirectory(raw);
                    if (!string.IsNullOrEmpty(inDir))
                        return inDir;
                }

                string stem = Path.GetFileNameWithoutExtension(raw);
                string savName = raw.EndsWith(".sav", StringComparison.OrdinalIgnoreCase) ? raw : raw + ".sav";
                var baseDirs = new List<string>(saveRoots.Count + 1);
                baseDirs.AddRange(saveRoots);
                AddUniqueExistingDir(baseDirs, runHome);

                for (int r = 0; r < baseDirs.Count; r++)
                {
                    string root = baseDirs[r];
                    string[] candidates =
                    {
                        Path.Combine(root, raw),
                        Path.Combine(root, raw, savName),
                        Path.Combine(root, stem, savName),
                    };
                    for (int i = 0; i < candidates.Length; i++)
                    {
                        string c = candidates[i];
                        if (File.Exists(c))
                            return Path.GetFullPath(c);
                        if (Directory.Exists(c))
                        {
                            string? inDir = FindNewestSaveInDirectory(c);
                            if (!string.IsNullOrEmpty(inDir))
                                return inDir;
                        }
                    }
                }
            }

            // 2. AutoLoadLatestSave: newest .sav under SaveLoader.GetSavePrefix() / <run-home>/save_files
            //    (excluding checkpoints, backups, and temp files).
            if (cfg.AutoLoadLatestSave)
            {
                for (int r = 0; r < saveRoots.Count; r++)
                {
                    string? newest = FindNewestSaveInDirectory(saveRoots[r]);
                    if (!string.IsNullOrEmpty(newest))
                        return newest;
                }

                try
                {
                    string latestDlc = SaveLoader.GetLatestSaveForCurrentDLC();
                    if (!string.IsNullOrEmpty(latestDlc) && File.Exists(latestDlc))
                        return Path.GetFullPath(latestDlc);
                }
                catch { }
            }

            return null;
        }

        private static void AddUniqueExistingDir(List<string> list, string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir))
                return;
            string full;
            try { full = Path.GetFullPath(dir!).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar); }
            catch { return; }
            if (!Directory.Exists(full))
                return;
            for (int i = 0; i < list.Count; i++)
            {
                if (string.Equals(list[i], full, StringComparison.OrdinalIgnoreCase))
                    return;
            }
            list.Add(full);
        }

        private static string? FindNewestSaveInDirectory(string rootDir)
        {
            string? bestPath = null;
            System.DateTime bestUtc = System.DateTime.MinValue;

            try
            {
                foreach (string file in Directory.GetFiles(rootDir, "*.sav", SearchOption.AllDirectories))
                {
                    if (file.IndexOf(Shared.ServerMode.QuickCheckpointRules.SubFolderName, StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                    if (ContainsDirectorySegment(file, "backups"))
                        continue;
                    if (file.EndsWith(".tmp.sav", StringComparison.OrdinalIgnoreCase))
                        continue;

                    System.DateTime mtime = File.GetLastWriteTimeUtc(file);
                    if (mtime > bestUtc)
                    {
                        bestUtc = mtime;
                        bestPath = Path.GetFullPath(file);
                    }
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBootstrap] Scanning '{rootDir}' failed: {ex.Message}");
            }

            return bestPath;
        }

        private static bool ContainsDirectorySegment(string path, string segment)
        {
            string? dir = Path.GetDirectoryName(path);
            while (!string.IsNullOrEmpty(dir))
            {
                if (string.Equals(Path.GetFileName(dir), segment, StringComparison.OrdinalIgnoreCase))
                    return true;
                string? parent = Path.GetDirectoryName(dir);
                if (string.Equals(parent, dir, StringComparison.Ordinal))
                    break;
                dir = parent;
            }
            return false;
        }
    }

    internal sealed class DedicatedServerBehaviour : MonoBehaviour
    {
        public static DedicatedServerBehaviour? Instance { get; private set; }

        private void Awake()
        {
            Instance = this;
            if (DedicatedServerConfig.HasDedicatedLaunchFlag)
                DedicatedLogBuffer.InstallIfDedicated();
        }

        private void OnDestroy()
        {
            if (Instance == this)
                Instance = null;
        }

        private void Update()
        {
            try
            {
                DedicatedServerBootstrap.TickFromBehaviour();
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedBootstrap] Behaviour update failed: {ex.Message}");
            }
        }
    }

    [HarmonyPatch(typeof(Game), "UnsafeSim200ms", new[] { typeof(float) })]
    internal static class Game_UnsafeSim200ms_TelemetryPatch
    {
        private static void Prefix(float dt, out long __state)
        {
            // Game.SimEveryTick invokes UnsafeSim200ms(0f) on every non-sim frame and while paused;
            // only measure actual 200ms simulation ticks (dt > 0f).
            __state = (dt > 0f && DedicatedServerConfig.IsDedicatedProcess)
                ? System.Diagnostics.Stopwatch.GetTimestamp()
                : 0L;
        }

        private static void Postfix(long __state)
        {
            if (__state == 0L)
                return;
            double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - __state) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            DedicatedServerBootstrap.RecordSim200msDuration(ms);
        }
    }

    [HarmonyPatch(typeof(MainMenu), "OnSpawn")]
    internal static class MainMenu_DedicatedAutoBoot_Patch
    {
        private static void Postfix()
        {
            try
            {
                DedicatedServerBootstrap.OnMainMenuSpawned();
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[DedicatedBootstrap] MainMenu auto-boot failed: {ex}");
            }
        }
    }
}
