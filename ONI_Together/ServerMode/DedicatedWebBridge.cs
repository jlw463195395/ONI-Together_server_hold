#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Numerics;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using HarmonyLib;
using Klei.CustomSettings;
using LiteNetLib;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using ONI_Together.SharedUniverse;
using ProcGen;
using ProcGenGame;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Engine-native loopback-only HTTP bridge (<c>http://127.0.0.1:&lt;port&gt;/</c>) for the Dedicated Server Web Control Panel.
    /// Activated strictly when <see cref="DedicatedServerConfig.IsDedicatedProcess"/> is true and
    /// <c>ONI_TOGETHER_WEB_BRIDGE_PORT</c> is set to a valid port (1..65535).
    /// Unity/ONI API requests are queued from the <see cref="HttpListener"/> thread, wake OniMoono frame sleep immediately,
    /// and are drained on the Unity main thread inside <see cref="DedicatedServerBootstrap.TickFromBehaviour"/>.
    /// </summary>
    internal static class DedicatedWebBridge
    {
        private const int RequestTimeoutMs = 15000;
        private const int MaxBodyBytes = 2 * 1024 * 1024;
        private const int MaxInFlightRequests = 32;
        private const int MaxRequestsDrainedPerFrame = 16;

        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        private static readonly JsonSerializerSettings JsonSettings = new JsonSerializerSettings
        {
            Formatting = Formatting.None,
            NullValueHandling = NullValueHandling.Include,
        };

        private static readonly object LifecycleLock = new object();
        private static readonly object QueueLock = new object();
        private static readonly Queue<PendingRequest> PendingQueue = new Queue<PendingRequest>();

        private static HttpListener? _listener;
        private static Thread? _acceptThread;
        private static volatile bool _started;
        private static volatile bool _running;
        private static volatile bool _saveLoadPending;
        private static int _boundPort;
        private static string _authToken = string.Empty;
        private static int _inFlightCount;

        // Cached reflection fields for read-only telemetry on non-edited syncer modules.
        private static readonly FieldInfo? NetStatsGateField = AccessTools.Field(typeof(NetStats), "Gate");
        private static readonly FieldInfo? NetStatsCountersField = AccessTools.Field(typeof(NetStats), "Counters");
        private static readonly FieldInfo? StorageBackoffsField = AccessTools.Field(typeof(StorageReconciler), "UnresolvedChunkBackoffUntil");
        private static readonly FieldInfo? CellDeltaClientsField = AccessTools.Field(typeof(CellDeltaSyncer), "Clients");
        private static readonly FieldInfo? OxySyncWheelPosField = AccessTools.Field(typeof(OxySyncManager), "_wheelPos");
        private static readonly FieldInfo? LogicTrackedField = AccessTools.Field(typeof(LogicStateSyncer), "_tracked");
        private static readonly FieldInfo? PlantActiveSyncersField = AccessTools.Field(typeof(PlantSyncer), "ActiveSyncers");
        private static Type? _cachedCellDeltaClientType;
        private static FieldInfo? _cellDeltaChunks0Field;
        private static FieldInfo? _cellDeltaChunks1Field;
        private static FieldInfo? _cellDeltaChunks2Field;

        // Telemetry rate delta state (main thread only).
        private static double _prevRateTimeSec = -1.0;
        private static long _prevTotalTxBytes;
        private static long _prevTotalRxBytes;
        private static long _prevTotalTxMsgs;
        private static long _prevTotalRxMsgs;
        private static readonly Dictionary<string, (long TxB, long RxB, long TxM, long RxM)> PrevCatTotals = new Dictionary<string, (long, long, long, long)>(StringComparer.Ordinal);
        private static readonly Dictionary<ulong, (long TxB, long RxB)> PrevPeerTotals = new Dictionary<ulong, (long, long)>();
        private static readonly Dictionary<ulong, double> PeerFirstSeenSec = new Dictionary<ulong, double>();

        // Last computed rate snapshot (so >2 Hz polling doesn't divide by near-zero dt).
        private static double _lastTxBps;
        private static double _lastRxBps;
        private static double _lastTxPps;
        private static double _lastRxPps;
        private static readonly Dictionary<string, (double TxBps, double RxBps, double TxPps, double RxPps)> LastCatRates = new Dictionary<string, (double, double, double, double)>(StringComparer.Ordinal);
        private static readonly Dictionary<ulong, (double TxBps, double RxBps)> LastPeerRates = new Dictionary<ulong, (double, double)>();

        // Cached checkpoint listing (refreshed at most once every 5s to keep 1 Hz telemetry disk-free).
        private static double _nextCheckpointRefreshSec;
        private static List<CheckpointTimelineMeta> _cachedCheckpoints = new List<CheckpointTimelineMeta>();

        public static bool IsRunning => _running;
        public static int BoundPort => _boundPort;

        internal static void OnMainMenuEntered()
        {
            _saveLoadPending = false;
        }

        internal static void OnHostSessionStarted()
        {
            _saveLoadPending = false;
        }

        private sealed class PendingRequest
        {
            public string Method = "GET";
            public string Path = "/";
            public string Query = string.Empty;
            public string Body = string.Empty;
            public readonly TaskCompletionSource<(int StatusCode, string ResponseJson)> Completion =
                new TaskCompletionSource<(int StatusCode, string ResponseJson)>(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public static void EnsureStarted()
        {
            if (_started || !DedicatedServerConfig.IsDedicatedProcess || DedicatedServerBootstrap.IsShuttingDown)
                return;

            lock (LifecycleLock)
            {
                if (_started || DedicatedServerBootstrap.IsShuttingDown)
                    return;

                string? rawPort = Environment.GetEnvironmentVariable(DedicatedBridgeHelpers.BridgePortEnv);
                if (!DedicatedBridgeHelpers.TryParseBridgePort(rawPort, out int port))
                {
                    // Port not configured -> stay dormant (mark started so we don't re-probe env every frame).
                    _started = true;
                    return;
                }

                _started = true;
                _boundPort = port;
                _authToken = Environment.GetEnvironmentVariable(DedicatedBridgeHelpers.BridgeTokenEnv) ?? string.Empty;

                try
                {
                    var listener = new HttpListener();
                    string prefix = $"http://127.0.0.1:{port}/";
                    listener.Prefixes.Add(prefix);
                    listener.Start();

                    _listener = listener;
                    _running = true;
                    _acceptThread = new Thread(AcceptLoop)
                    {
                        Name = "ONI_DedicatedWebBridge",
                        IsBackground = true,
                    };
                    _acceptThread.Start();
                    DebugConsole.Log($"[DedicatedWebBridge] Listening on {prefix} (tokenRequired={!string.IsNullOrEmpty(_authToken)}).");
                }
                catch (Exception ex)
                {
                    _running = false;
                    DebugConsole.LogError($"[DedicatedWebBridge] Failed to bind http://127.0.0.1:{port}/: {ex.Message}");
                }
            }
        }

        public static void Shutdown()
        {
            HttpListener? toClose;
            lock (LifecycleLock)
            {
                _running = false;
                toClose = _listener;
                _listener = null;
            }

            if (toClose != null)
            {
                try { toClose.Stop(); }
                catch { }
                try { toClose.Close(); }
                catch { }
            }

            lock (QueueLock)
            {
                while (PendingQueue.Count > 0)
                {
                    var req = PendingQueue.Dequeue();
                    req.Completion.TrySetResult((503, SerializeError("bridge_shutting_down")));
                }
            }

            DebugConsole.Log("[DedicatedWebBridge] Stopped.");
        }

        private static void AcceptLoop()
        {
            while (_running)
            {
                HttpListener? listener = _listener;
                if (listener == null || !listener.IsListening)
                    break;

                HttpListenerContext? ctx;
                try
                {
                    ctx = listener.GetContext();
                }
                catch (HttpListenerException)
                {
                    if (!_running) break;
                    continue;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    if (_running)
                        DebugConsole.LogWarning($"[DedicatedWebBridge] AcceptLoop error: {ex.Message}");
                    continue;
                }

                if (ctx == null)
                    continue;

                if (Interlocked.Increment(ref _inFlightCount) > MaxInFlightRequests)
                {
                    Interlocked.Decrement(ref _inFlightCount);
                    WriteResponseSafe(ctx.Response, 503, SerializeError("too_many_requests"));
                    continue;
                }

                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        HandleContextOnWorker(ctx);
                    }
                    catch (Exception ex)
                    {
                        WriteResponseSafe(ctx.Response, 500, SerializeError("internal_error: " + ex.Message));
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _inFlightCount);
                    }
                });
            }
        }

        private static void HandleContextOnWorker(HttpListenerContext ctx)
        {
            var req = ctx.Request;
            var res = ctx.Response;

            // Defense-in-depth loopback verification (listener prefix is already strictly 127.0.0.1).
            var remoteIp = req.RemoteEndPoint?.Address;
            if (remoteIp != null && !IPAddress.IsLoopback(remoteIp))
            {
                WriteResponseSafe(res, 403, SerializeError("loopback_only"));
                return;
            }

            // Optional X-Bridge-Token check.
            if (!string.IsNullOrEmpty(_authToken))
            {
                string? headerToken = req.Headers[DedicatedBridgeHelpers.BridgeTokenHeader];
                if (!DedicatedBridgeHelpers.ValidateBridgeToken(_authToken, headerToken))
                {
                    WriteResponseSafe(res, 401, SerializeError("unauthorized"));
                    return;
                }
            }

            string method = (req.HttpMethod ?? "GET").ToUpperInvariant();
            string path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
            if (string.IsNullOrEmpty(path)) path = "/";
            string query = req.Url?.Query ?? string.Empty;

            // Fast thread-safe endpoints that touch zero Unity objects and stay responsive even during heavy save loads.
            if (method == "GET" && string.Equals(path, "/api/bridge/logs/recent", StringComparison.OrdinalIgnoreCase))
            {
                string json = HandleLogsRecent(query);
                WriteResponseSafe(res, 200, json);
                return;
            }

            if (method == "GET" && string.Equals(path, "/api/bridge/worldgen/status", StringComparison.OrdinalIgnoreCase))
            {
                string json = HandleWorldGenStatus();
                WriteResponseSafe(res, 200, json);
                return;
            }

            if (!IsKnownMainThreadRoute(method, path, out int routeErrCode, out string routeErr))
            {
                WriteResponseSafe(res, routeErrCode, SerializeError(routeErr));
                return;
            }

            string body = string.Empty;
            if (method == "POST" && req.HasEntityBody)
            {
                if (!TryReadBody(req, out body, out string bodyErr))
                {
                    WriteResponseSafe(res, 400, SerializeError(bodyErr));
                    return;
                }
            }

            var pending = new PendingRequest
            {
                Method = method,
                Path = path,
                Query = query,
                Body = body,
            };

            lock (QueueLock)
            {
                if (!_running)
                {
                    WriteResponseSafe(res, 503, SerializeError("bridge_shutting_down"));
                    return;
                }
                PendingQueue.Enqueue(pending);
            }

            // Wake OniMoono 12 FPS idle sleep immediately so requests resolve in single-digit milliseconds.
            MoonoDedicatedBridge.WakeFrameSleep();

            var task = pending.Completion.Task;
            if (!task.Wait(RequestTimeoutMs))
            {
                pending.Completion.TrySetResult((503, SerializeError("bridge_timeout")));
            }

            var result = task.GetAwaiter().GetResult();
            WriteResponseSafe(res, result.StatusCode, result.ResponseJson);
        }

        private static bool IsKnownMainThreadRoute(string method, string path, out int statusCode, out string error)
        {
            statusCode = 200;
            error = string.Empty;
            string lower = path.ToLowerInvariant();
            switch (lower)
            {
                case "/api/bridge/logs/recent":
                case "/api/bridge/worldgen/status":
                    // Valid GET routes are handled on the worker thread above; any other method is 405.
                    statusCode = 405;
                    error = "method_not_allowed";
                    return false;

                case "/api/bridge/health":
                case "/api/bridge/catalog":
                case "/api/bridge/telemetry":
                case "/api/bridge/snapshots":
                case "/api/bridge/snapshots/report":
                    if (method != "GET") { statusCode = 405; error = "method_not_allowed"; return false; }
                    return true;

                case "/api/bridge/preview":
                case "/api/bridge/worldgen/create":
                case "/api/bridge/save/load":
                case "/api/bridge/command":
                    if (method != "POST") { statusCode = 405; error = "method_not_allowed"; return false; }
                    return true;

                default:
                    statusCode = 404;
                    error = "not_found";
                    return false;
            }
        }

        private static bool TryReadBody(HttpListenerRequest req, out string body, out string error)
        {
            body = string.Empty;
            error = string.Empty;
            try
            {
                if (req.ContentLength64 > MaxBodyBytes)
                {
                    error = "payload_too_large";
                    return false;
                }
                using var ms = new MemoryStream();
                byte[] buf = new byte[8192];
                int read;
                int total = 0;
                while ((read = req.InputStream.Read(buf, 0, buf.Length)) > 0)
                {
                    total += read;
                    if (total > MaxBodyBytes)
                    {
                        error = "payload_too_large";
                        return false;
                    }
                    ms.Write(buf, 0, read);
                }
                body = Utf8NoBom.GetString(ms.ToArray());
                return true;
            }
            catch (Exception ex)
            {
                error = "read_body_failed: " + ex.Message;
                return false;
            }
        }

        private static void WriteResponseSafe(HttpListenerResponse res, int statusCode, string json)
        {
            try
            {
                byte[] bytes = Utf8NoBom.GetBytes(json ?? "{}");
                res.StatusCode = statusCode;
                res.ContentType = "application/json; charset=utf-8";
                res.ContentEncoding = Utf8NoBom;
                res.ContentLength64 = bytes.Length;
                res.Headers["Cache-Control"] = "no-store";
                using var output = res.OutputStream;
                output.Write(bytes, 0, bytes.Length);
            }
            catch
            {
                try { res.Abort(); }
                catch { }
            }
        }

        /// <summary>Drains queued HTTP bridge requests on the Unity main thread (called every frame from DedicatedServerBootstrap).</summary>
        public static void DrainPendingRequests()
        {
            if (!_running)
                return;

            for (int i = 0; i < MaxRequestsDrainedPerFrame; i++)
            {
                PendingRequest? req;
                lock (QueueLock)
                {
                    if (PendingQueue.Count == 0)
                        return;
                    req = PendingQueue.Dequeue();
                }

                if (req.Completion.Task.IsCompleted)
                    continue;

                int status = 200;
                string json;
                try
                {
                    json = DispatchOnMainThread(req, out status);
                }
                catch (Exception ex)
                {
                    status = 500;
                    json = SerializeError(ex.GetType().Name + ": " + ex.Message);
                    DebugConsole.LogWarning($"[DedicatedWebBridge] {req.Method} {req.Path} failed: {ex.Message}");
                }

                req.Completion.TrySetResult((status, json));
            }
        }

        private static string DispatchOnMainThread(PendingRequest req, out int statusCode)
        {
            statusCode = 200;
            switch (req.Path.ToLowerInvariant())
            {
                case "/api/bridge/health":
                    return HandleHealth();
                case "/api/bridge/catalog":
                    return HandleCatalog();
                case "/api/bridge/preview":
                    return HandlePreview(req.Body, out statusCode);
                case "/api/bridge/worldgen/create":
                    return HandleWorldGenCreate(req.Body, out statusCode);
                case "/api/bridge/save/load":
                    return HandleSaveLoad(req.Body, out statusCode);
                case "/api/bridge/telemetry":
                    return HandleTelemetry();
                case "/api/bridge/command":
                    return HandleCommand(req.Body, out statusCode);
                case "/api/bridge/snapshots":
                    // Sync snapshots (start one with POST /api/bridge/command {"command":"snapshot start TAG"}).
                    return ONI_Together.DebugTools.SyncSnapshot.SyncSnapshotFiles.ListJson();
                case "/api/bridge/snapshots/report":
                    return ONI_Together.DebugTools.SyncSnapshot.SyncSnapshotFiles.ReportJson(QueryValue(req.Query, "tag"), out statusCode);
                default:
                    statusCode = 404;
                    return SerializeError("not_found");
            }
        }

        // =========================================================================
        // 1. GET /api/bridge/health
        // =========================================================================

        private static string GetCurrentEngineState()
        {
            if (DedicatedServerBootstrap.IsShuttingDown)
                return "stopping";
            if (NewUniverseFlow.Running)
                return "worldgen";
            if (Utils.IsInGame() && MultiplayerSession.IsHostInSession)
            {
                _saveLoadPending = false;
                return "running";
            }
            if (_saveLoadPending)
                return "loading";
            if (Utils.IsInMenu() || MainMenu.Instance != null)
                return "main_menu";
            return "loading";
        }

        private static string HandleHealth()
        {
            string state = GetCurrentEngineState();
            bool hasActiveColony = Utils.IsInGame() || _saveLoadPending || state == "loading";

            string colony = string.Empty;
            if (hasActiveColony)
            {
                try { colony = SaveGame.Instance != null ? (SaveGame.Instance.BaseName ?? string.Empty) : (SaveHelper.WorldName ?? string.Empty); }
                catch { }
            }

            string savePath = string.Empty;
            if (hasActiveColony)
            {
                try { savePath = SaveLoader.GetActiveSaveFilePath() ?? string.Empty; }
                catch { }
            }

            var mods = new List<object>();
            try
            {
                var modList = Global.Instance?.modManager?.mods;
                if (modList != null)
                {
                    for (int i = 0; i < modList.Count; i++)
                    {
                        var m = modList[i];
                        if (m == null) continue;
                        mods.Add(new
                        {
                            id = m.staticID ?? m.label.id ?? string.Empty,
                            title = DedicatedBridgeHelpers.StripRichText(m.title ?? m.label.title ?? string.Empty),
                            label = m.label.ToString(),
                            enabled = m.IsEnabledForActiveDlc(),
                        });
                    }
                }
            }
            catch { }

            var dlcs = new List<object>();
            try
            {
                // DlcManager.RELEASED_VERSIONS includes EXPANSION1_ID + all DLC_PACKS (DLC2..DLC5);
                // DlcManager.RELEASE_ORDER only contains base + EXPANSION1_ID.
                var dlcIds = DlcManager.RELEASED_VERSIONS ?? new List<string> { "EXPANSION1_ID", "DLC2_ID", "DLC3_ID", "DLC4_ID", "DLC5_ID" };
                for (int i = 0; i < dlcIds.Count; i++)
                {
                    string dlcId = dlcIds[i];
                    if (string.IsNullOrEmpty(dlcId) || DlcManager.IsVanillaId(dlcId))
                        continue;
                    string dlcName;
                    try { dlcName = DedicatedBridgeHelpers.StripRichText(DlcManager.GetDlcTitleNoFormatting(dlcId)); }
                    catch { dlcName = dlcId; }
                    dlcs.Add(new
                    {
                        id = dlcId,
                        name = string.IsNullOrEmpty(dlcName) ? dlcId : dlcName,
                        enabled = DlcManager.IsContentSubscribed(dlcId),
                    });
                }
            }
            catch { }

            return JsonConvert.SerializeObject(new
            {
                ok = true,
                state,
                colony,
                savePath,
                port = DedicatedServerConfig.Current.Port,
                protocolVersion = ProtocolCompatibility.CurrentProtocolVersion,
                gameBuild = (int)KleiVersion.ChangeList,
                uptimeSec = DedicatedServerBootstrap.UptimeSeconds,
                worldgenRunning = NewUniverseFlow.Running,
                mods,
                dlcs,
            }, JsonSettings);
        }

        // =========================================================================
        // 2. GET /api/bridge/catalog
        // =========================================================================

        private static void EnsureWorldGenCatalogLoaded()
        {
            ProcGenGame.WorldGen.WaitForPendingLoadSettings();
            if (SettingsCache.clusterLayouts == null
                || SettingsCache.clusterLayouts.clusterCache == null
                || SettingsCache.clusterLayouts.clusterCache.Count == 0)
            {
                ProcGenGame.WorldGen.LoadSettings();
            }

            // Never mutate live CustomGameSettings while a save is running unless ClusterLayout has no levels yet.
            var cgs = CustomGameSettings.Instance;
            if (cgs != null && (!Utils.IsInGame() || CustomGameSettingConfigs.ClusterLayout.levels == null || CustomGameSettingConfigs.ClusterLayout.levels.Count == 0))
            {
                cgs.LoadClusters();
            }
        }

        private static string HandleCatalog()
        {
            EnsureWorldGenCatalogLoaded();
            var cgs = CustomGameSettings.Instance;

            var categories = new List<object>
            {
                BuildCategoryDto(ClusterLayout.ClusterCategory.SpacedOutStyle, "STRINGS.UI.FRONTEND.CLUSTERCATEGORYSELECTSCREEN.SPACEDOUT_TITLE", "STRINGS.UI.FRONTEND.CLUSTERCATEGORYSELECTSCREEN.SPACEDOUT_DESC", "Spaced Out! Style", "Smaller connected asteroids focused on space travel."),
                BuildCategoryDto(ClusterLayout.ClusterCategory.SpacedOutVanillaStyle, "STRINGS.UI.FRONTEND.CLUSTERCATEGORYSELECTSCREEN.CLASSIC_TITLE", "STRINGS.UI.FRONTEND.CLUSTERCATEGORYSELECTSCREEN.CLASSIC_DESC", "Classic Style", "Larger classic starting asteroid in a Spaced Out! starmap."),
                BuildCategoryDto(ClusterLayout.ClusterCategory.Vanilla, "STRINGS.UI.FRONTEND.CLUSTERCATEGORYSELECTSCREEN.VANILLA_TITLE", "STRINGS.UI.FRONTEND.CLUSTERCATEGORYSELECTSCREEN.VANILLA_DESC", "Base Game", "Single large classic asteroid."),
                BuildCategoryDto(ClusterLayout.ClusterCategory.Special, "STRINGS.UI.FRONTEND.CLUSTERCATEGORYSELECTSCREEN.EVENT_TITLE", "STRINGS.UI.FRONTEND.CLUSTERCATEGORYSELECTSCREEN.EVENT_DESC", "Special", "Special and Lab cluster scenarios."),
            };

            var clusters = new List<object>();
            var cache = SettingsCache.clusterLayouts?.clusterCache;
            if (cache != null)
            {
                foreach (var kv in cache.OrderBy(p => p.Value?.menuOrder ?? int.MaxValue).ThenBy(p => p.Key, StringComparer.Ordinal))
                {
                    var layout = kv.Value;
                    if (layout == null || layout.skip != ClusterLayout.Skip.Never)
                        continue;

                    string clusterId = kv.Key;
                    bool isShared = SharedUniverseLayout.IsSharedUniverseCluster(clusterId);
                    int homeCount = SharedUniverseLayout.HomeCountOf(clusterId);
                    int worldCount = layout.worldPlacements?.Count ?? 0;
                    int sharedCount = isShared ? Math.Max(0, worldCount - homeCount) : 0;

                    var worldsDto = new List<object>(worldCount);
                    if (layout.worldPlacements != null)
                    {
                        for (int i = 0; i < layout.worldPlacements.Count; i++)
                        {
                            var wp = layout.worldPlacements[i];
                            if (wp == null) continue;
                            var wd = SettingsCache.worlds?.GetWorldData(wp.world);
                            worldsDto.Add(new
                            {
                                index = i,
                                worldId = wp.world ?? string.Empty,
                                name = ResolveLoc(wd?.name, wp.world ?? string.Empty),
                                description = ResolveLoc(wd?.description, string.Empty),
                                locationType = FormatLocationType(wp.locationType, i == layout.startWorldIndex),
                                isClaimableHome = isShared && SharedUniverseLayout.IsHomeWorld(wp.world),
                                width = wd != null ? wd.worldsize.x : wp.width,
                                height = wd != null ? wd.worldsize.y : wp.height,
                                ringsMin = wp.allowedRings.min,
                                ringsMax = wp.allowedRings.max,
                                fixedTraits = BuildFixedTraitsDto(wd?.fixedTraits),
                                worldType = wd != null ? wd.category.ToString() : string.Empty,
                            });
                        }
                    }

                    clusters.Add(new
                    {
                        id = clusterId,
                        name = ResolveLoc(layout.name, clusterId),
                        description = ResolveLoc(layout.description, string.Empty),
                        category = layout.clusterCategory.ToString(),
                        coordinatePrefix = layout.GetCoordinatePrefix() ?? string.Empty,
                        difficulty = layout.difficulty,
                        isSharedUniverse = isShared,
                        homeCount,
                        sharedCount,
                        worldCount,
                        requiredDlcIds = layout.GetRequiredDlcIds() ?? Array.Empty<string>(),
                        forbiddenDlcIds = layout.GetForbiddenDlcIds() ?? Array.Empty<string>(),
                        fixedCoordinate = layout.fixedCoordinate,
                        defaultSeedHint = layout.fixedCoordinate != -1 ? layout.fixedCoordinate : 0,
                        worlds = worldsDto,
                    });
                }
            }

            var gameModes = new List<object>
            {
                new
                {
                    id = "Survival",
                    name = ResolveLoc("STRINGS.UI.FRONTEND.MODESELECTSCREEN.SURVIVAL_TITLE", "Survival"),
                    description = ResolveLoc("STRINGS.UI.FRONTEND.MODESELECTSCREEN.SURVIVAL_DESC", "Standard Oxygen Not Included survival difficulty."),
                },
                new
                {
                    id = "NoSweat",
                    name = ResolveLoc("STRINGS.UI.FRONTEND.MODESELECTSCREEN.NOSWEAT_TITLE", "No Sweat"),
                    description = ResolveLoc("STRINGS.UI.FRONTEND.MODESELECTSCREEN.NOSWEAT_DESC", "Relaxed survival settings with reduced stress and calorie burn."),
                },
            };

            var qualitySettings = new List<object>();
            if (cgs?.QualitySettings != null)
            {
                var orderedIds = BuildOrderedSettingIds(cgs.CoordinatedQualitySettings, cgs.QualitySettings.Keys);
                for (int i = 0; i < orderedIds.Count; i++)
                {
                    if (!cgs.QualitySettings.TryGetValue(orderedIds[i], out var cfg) || cfg == null)
                        continue;
                    if (cfg.deprecated)
                        continue;
                    // FastWorkersMode is marked debug_only=true by Klei but explicitly supported for server customization.
                    bool isFastWorkers = string.Equals(cfg.id, CustomGameSettingConfigs.FastWorkersMode.id, StringComparison.OrdinalIgnoreCase);
                    if (cfg.debug_only && !isFastWorkers)
                        continue;
                    if (string.Equals(cfg.id, CustomGameSettingConfigs.ClusterLayout.id, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(cfg.id, CustomGameSettingConfigs.WorldgenSeed.id, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(cfg.id, CustomGameSettingConfigs.SaveToCloud.id, StringComparison.OrdinalIgnoreCase))
                        continue;

                    qualitySettings.Add(new
                    {
                        id = cfg.id,
                        name = ResolveLocOrLiteral(cfg.label, cfg.id),
                        description = ResolveLocOrLiteral(cfg.tooltip, string.Empty),
                        defaultLevel = cfg.GetDefaultLevelId() ?? string.Empty,
                        nosweatDefaultLevel = cfg.GetNoSweatDefaultLevelId() ?? string.Empty,
                        coordinateDimension = cfg.coordinate_range,
                        levels = BuildSettingLevelsDto(cfg.GetLevels()),
                    });
                }
            }

            var storyTraits = new List<object>();
            if (cgs?.StorySettings != null)
            {
                var orderedStories = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var dbStories = Db.Get()?.Stories;
                try
                {
                    var sorted = dbStories?.GetStoriesSortedByCoordinateOrder();
                    if (sorted != null)
                    {
                        for (int i = 0; i < sorted.Count; i++)
                        {
                            var st = sorted[i];
                            if (st != null && cgs.StorySettings.ContainsKey(st.Id) && seen.Add(st.Id))
                                orderedStories.Add(st.Id);
                        }
                    }
                }
                catch { }
                foreach (var k in cgs.StorySettings.Keys)
                    if (seen.Add(k)) orderedStories.Add(k);

                for (int i = 0; i < orderedStories.Count; i++)
                {
                    if (!cgs.StorySettings.TryGetValue(orderedStories[i], out var cfg) || cfg == null)
                        continue;

                    // Klei leaves StorySettings[id].label/tooltip empty; actual localized strings live on Database.Story.StoryTrait.
                    ProcGen.WorldTrait? storyTrait = null;
                    try { storyTrait = dbStories?.TryGet(cfg.id)?.StoryTrait; }
                    catch { }

                    string storyName = !string.IsNullOrEmpty(storyTrait?.name)
                        ? ResolveLoc(storyTrait!.name, cfg.id)
                        : ResolveLocOrLiteral(cfg.label, cfg.id);
                    string storyDesc = !string.IsNullOrEmpty(storyTrait?.description)
                        ? ResolveLoc(storyTrait!.description, string.Empty)
                        : ResolveLocOrLiteral(cfg.tooltip, string.Empty);

                    storyTraits.Add(new
                    {
                        id = cfg.id,
                        name = storyName,
                        description = storyDesc,
                        defaultState = cfg.GetDefaultLevelId() ?? CustomGameSettings.STORY_DISABLED_LEVEL,
                        levels = BuildStorySettingLevelsDto(cfg.GetLevels()),
                    });
                }
            }

            var mixingSettings = new List<object>();
            if (cgs?.MixingSettings != null)
            {
                var orderedMix = BuildOrderedSettingIds(cgs.CoordinatedMixingSettings, cgs.MixingSettings.Keys);
                for (int i = 0; i < orderedMix.Count; i++)
                {
                    if (!cgs.MixingSettings.TryGetValue(orderedMix[i], out var cfg) || cfg == null)
                        continue;
                    if (cfg.debug_only || cfg.deprecated)
                        continue;

                    string kind = "subworld";
                    string requiredDlcId = string.Empty;
                    string defaultLevel = cfg.GetDefaultLevelId() ?? "Disabled";
                    if (cfg is DlcMixingSettingConfig dlcMix)
                    {
                        kind = "dlc";
                        requiredDlcId = !string.IsNullOrEmpty(dlcMix.dlcIdFrom) ? dlcMix.dlcIdFrom : FirstNonEmpty(cfg.required_content);
                        defaultLevel = DlcManager.IsContentSubscribed(dlcMix.id)
                            ? DlcMixingSettingConfig.EnabledLevelId
                            : DlcMixingSettingConfig.DisabledLevelId;
                    }
                    else if (cfg is WorldMixingSettingConfig worldMix)
                    {
                        kind = "world";
                        requiredDlcId = !string.IsNullOrEmpty(worldMix.dlcIdFrom) ? worldMix.dlcIdFrom : FirstNonEmpty(cfg.required_content);
                        // Skip world mixing entries whose worldgen file is not loaded (e.g., DLC not installed).
                        if (SettingsCache.TryGetCachedWorldMixingSetting(worldMix.worldgenPath) == null)
                            continue;
                    }
                    else if (cfg is SubworldMixingSettingConfig subMix)
                    {
                        kind = "subworld";
                        requiredDlcId = !string.IsNullOrEmpty(subMix.dlcIdFrom) ? subMix.dlcIdFrom : FirstNonEmpty(cfg.required_content);
                        if (SettingsCache.TryGetCachedSubworldMixingSetting(subMix.worldgenPath) == null)
                            continue;
                    }

                    string mixName = SafeReadSettingLabel(cfg);
                    string mixDesc = SafeReadSettingTooltip(cfg);

                    mixingSettings.Add(new
                    {
                        id = cfg.id,
                        kind,
                        name = mixName,
                        description = mixDesc,
                        requiredDlcId,
                        defaultLevel,
                        levels = BuildSettingLevelsDto(cfg.GetLevels()),
                    });
                }
            }

            var dcfg = DedicatedServerConfig.Current;
            return JsonConvert.SerializeObject(new
            {
                ok = true,
                generatedAtUtc = System.DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
                gameBuild = (int)KleiVersion.ChangeList,
                protocolVersion = ProtocolCompatibility.CurrentProtocolVersion,
                categories,
                clusters,
                gameModes,
                qualitySettings,
                storyTraits,
                mixingSettings,
                sharedUniverseDefaults = new
                {
                    perWorldImmigration = SharedUniverseSettings.PerWorldImmigration,
                    perPlayerResearch = SharedUniverseSettings.PerPlayerResearch,
                    perPlayerSchedules = SharedUniverseSettings.PerPlayerSchedules,
                    perWorldPause = SharedUniverseSettings.PerWorldPause,
                    podMail = SharedUniverseSettings.PodMail,
                    podMailTransitCycles = SharedUniverseSettings.PodMailTransitCycles,
                    activeFrameRate = dcfg.ActiveFrameRate,
                    idleFrameRate = dcfg.IdleFrameRate,
                    speedPolicy = dcfg.SpeedPolicy,
                    maxPlayers = dcfg.MaxPlayers,
                },
            }, JsonSettings);
        }

        // =========================================================================
        // 3. POST /api/bridge/preview (STRICTLY NON-DESTRUCTIVE!)
        // =========================================================================

        private sealed class PreviewRequestDto
        {
            [JsonProperty("clusterId")] public string? ClusterId { get; set; }
            [JsonProperty("seed")] public int? Seed { get; set; }
            [JsonProperty("coordinate")] public string? Coordinate { get; set; }
            [JsonProperty("gameMode")] public string? GameMode { get; set; }
            [JsonProperty("qualitySettings")] public Dictionary<string, string>? QualitySettings { get; set; }
            [JsonProperty("gameSettings")] public Dictionary<string, string>? GameSettingsAlias { get; set; }
            [JsonProperty("storySettings")] public Dictionary<string, string>? StorySettings { get; set; }
            [JsonProperty("storyTraits")] public Dictionary<string, string>? StoryTraitsAlias { get; set; }
            [JsonProperty("mixingSettings")] public Dictionary<string, string>? MixingSettings { get; set; }
            [JsonProperty("mixing")] public Dictionary<string, string>? MixingAlias { get; set; }
        }

        private static string HandlePreview(string body, out int statusCode)
        {
            statusCode = 200;
            PreviewRequestDto? req;
            try
            {
                req = string.IsNullOrWhiteSpace(body)
                    ? new PreviewRequestDto()
                    : (JsonConvert.DeserializeObject<PreviewRequestDto>(body) ?? new PreviewRequestDto());
            }
            catch (Exception ex)
            {
                statusCode = 400;
                return SerializeError("invalid_json: " + ex.Message);
            }

            EnsureWorldGenCatalogLoaded();
            var cgs = CustomGameSettings.Instance;
            if (cgs == null)
                return SerializeError("custom_game_settings_unavailable");

            var reqQuality = req.QualitySettings ?? req.GameSettingsAlias;
            var reqStory = req.StorySettings ?? req.StoryTraitsAlias;
            var reqMixing = req.MixingSettings ?? req.MixingAlias;

            bool isNoSweat = DedicatedBridgeHelpers.IsNoSweatGameMode(req.GameMode);

            // Build completely local working copies — NEVER mutate CustomGameSettings.Instance!
            var appliedQuality = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in cgs.QualitySettings)
            {
                if (kv.Value == null) continue;
                string def = isNoSweat ? kv.Value.GetNoSweatDefaultLevelId() : kv.Value.GetDefaultLevelId();
                appliedQuality[kv.Key] = def ?? string.Empty;
            }
            appliedQuality[CustomGameSettingConfigs.SaveToCloud.id] = "Disabled";

            var appliedStory = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in cgs.StorySettings)
            {
                if (kv.Value == null) continue;
                appliedStory[kv.Key] = kv.Value.GetDefaultLevelId() ?? CustomGameSettings.STORY_DISABLED_LEVEL;
            }

            var appliedMixing = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in cgs.MixingSettings)
            {
                if (kv.Value == null) continue;
                appliedMixing[kv.Key] = kv.Value.GetDefaultLevelId() ?? "Disabled";
            }

            string? resolvedClusterId = null;
            int resolvedSeed = 0;
            bool hasCoordMixing = false;

            if (!string.IsNullOrWhiteSpace(req.Coordinate))
            {
                if (!DedicatedBridgeHelpers.TryParseCoordinateParts(
                    req.Coordinate,
                    out string coordPrefix,
                    out int coordSeed,
                    out string coordQualityCode,
                    out string coordStoryCode,
                    out string coordMixingCode,
                    out bool hasStorySeg,
                    out hasCoordMixing))
                {
                    return SerializeError("invalid_coordinate");
                }

                if (!string.IsNullOrWhiteSpace(coordPrefix))
                    resolvedClusterId = FindClusterIdByPrefix(coordPrefix);

                resolvedSeed = coordSeed;

                if (!string.IsNullOrEmpty(coordQualityCode))
                    DecodeCoordinateSegment(coordQualityCode, cgs.CoordinatedQualitySettings, cgs.QualitySettings, appliedQuality);
                if (hasStorySeg && !string.IsNullOrEmpty(coordStoryCode))
                    DecodeCoordinateSegment(coordStoryCode, cgs.CoordinatedStorySettings, cgs.StorySettings, appliedStory);
                if (hasCoordMixing && !string.IsNullOrEmpty(coordMixingCode))
                    DecodeCoordinateSegment(coordMixingCode, cgs.CoordinatedMixingSettings, cgs.MixingSettings, appliedMixing);
            }

            if (!string.IsNullOrWhiteSpace(req.ClusterId))
                resolvedClusterId = req.ClusterId!.Trim();
            if (string.IsNullOrWhiteSpace(resolvedClusterId))
                resolvedClusterId = SharedUniverseLayout.ClusterId;

            if (req.Seed.HasValue && req.Seed.Value >= 0)
                resolvedSeed = req.Seed.Value;

            var layout = SettingsCache.clusterLayouts?.GetClusterData(resolvedClusterId);
            if (layout == null)
                return SerializeError($"unknown_cluster: {resolvedClusterId}");

            if (layout.fixedCoordinate != -1)
                resolvedSeed = layout.fixedCoordinate;

            // Apply explicit overrides onto local maps.
            if (reqQuality != null)
            {
                foreach (var kv in reqQuality)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    if (TryFindConfig(cgs.QualitySettings, kv.Key, out var cfg) && cfg != null)
                    {
                        string? level = MatchLevelId(cfg, kv.Value);
                        if (level != null)
                            appliedQuality[cfg.id] = level;
                    }
                }
            }
            appliedQuality[CustomGameSettingConfigs.ClusterLayout.id] = resolvedClusterId!;
            appliedQuality[CustomGameSettingConfigs.WorldgenSeed.id] = resolvedSeed.ToString(CultureInfo.InvariantCulture);
            appliedQuality[CustomGameSettingConfigs.SaveToCloud.id] = "Disabled";

            if (reqStory != null)
            {
                foreach (var kv in reqStory)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key)) continue;
                    if (TryFindConfig(cgs.StorySettings, kv.Key, out var cfg) && cfg != null)
                    {
                        if (DedicatedBridgeHelpers.TryNormalizeStoryLevel(kv.Value, out string normalized))
                            appliedStory[cfg.id] = normalized;
                    }
                }
            }

            if (reqMixing != null)
            {
                foreach (var kv in reqMixing)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    if (TryFindConfig(cgs.MixingSettings, kv.Key, out var cfg) && cfg != null)
                    {
                        string? level = MatchLevelId(cfg, kv.Value);
                        if (level != null)
                            appliedMixing[cfg.id] = level;
                    }
                }
            }
            else if (!hasCoordMixing)
            {
                // Match CustomGameSettings.OnPrefabInit & NewUniverseFlow default when mixing is omitted:
                // enable subscribed DLC mixing (e.g. DLC3 Bionic), then RemoveInvalidMixingNonDestructive strips cluster-required DLCs.
                foreach (var kv in cgs.MixingSettings)
                {
                    if (kv.Value is DlcMixingSettingConfig dlcMix && DlcManager.IsContentSubscribed(dlcMix.id))
                        appliedMixing[dlcMix.id] = DlcMixingSettingConfig.EnabledLevelId;
                }
            }

            // Replicate CustomGameSettings.RemoveInvalidMixingSettings() non-destructively.
            var invalidMixingRemoved = RemoveInvalidMixingNonDestructive(layout, cgs.MixingSettings, appliedMixing);

            // Compute exact native coordinate string locally (matching CheckCustomGameMode + DlcManager subscription checks).
            var effectiveMode = ComputeEffectiveCustomGameMode(cgs.QualitySettings, appliedQuality);
            string qualityCode = EncodeQualityCoordinateSegment(cgs.CoordinatedQualitySettings, cgs.QualitySettings, appliedQuality, effectiveMode);
            string storyCode = EncodeCoordinateSegment(cgs.CoordinatedStorySettings, cgs.StorySettings, appliedStory, checkDlcSubscription: false);
            string mixingCode = EncodeCoordinateSegment(cgs.CoordinatedMixingSettings, cgs.MixingSettings, appliedMixing, checkDlcSubscription: true);
            string coordinate = $"{layout.GetCoordinatePrefix()}-{resolvedSeed.ToString(CultureInfo.InvariantCulture)}-{qualityCode}-{storyCode}-{mixingCode}";

            // Collect active mixing ids for world mixing notes.
            var activeWorldMixing = new List<WorldMixingSettingConfig>();
            var activeSubworldMixing = new List<SubworldMixingSettingConfig>();
            foreach (var kv in cgs.MixingSettings)
            {
                if (!appliedMixing.TryGetValue(kv.Key, out string lvl) || string.Equals(lvl, "Disabled", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (kv.Value is WorldMixingSettingConfig wm) activeWorldMixing.Add(wm);
                else if (kv.Value is SubworldMixingSettingConfig sm) activeSubworldMixing.Add(sm);
            }

            bool isShared = SharedUniverseLayout.IsSharedUniverseCluster(resolvedClusterId);
            var worldsDto = new List<object>();
            if (layout.worldPlacements != null)
            {
                for (int i = 0; i < layout.worldPlacements.Count; i++)
                {
                    var wp = layout.worldPlacements[i];
                    if (wp == null) continue;
                    var wd = SettingsCache.worlds?.GetWorldData(wp.world);

                    // Exact ONI U60 trait seed formula verified from ColonyDestinationAsteroidBeltData.GetWorldTraits
                    // & ProcGenGame.Cluster.InitializeWorlds: seed == 0 produces no random traits; seed > 0 uses seed + worldIndex.
                    var randomTraitsDto = new List<object>();
                    if (wd != null && !wd.disableWorldTraits && resolvedSeed > 0)
                    {
                        try
                        {
                            var traitIds = SettingsCache.GetRandomTraits(resolvedSeed + i, wd);
                            if (traitIds != null)
                            {
                                for (int t = 0; t < traitIds.Count; t++)
                                {
                                    var trait = SettingsCache.GetCachedWorldTrait(traitIds[t], assertMissingTrait: false);
                                    randomTraitsDto.Add(new
                                    {
                                        id = traitIds[t],
                                        name = ResolveLoc(trait?.name, traitIds[t]),
                                        description = ResolveLoc(trait?.description, string.Empty),
                                        colorHex = trait?.colorHex ?? string.Empty,
                                    });
                                }
                            }
                        }
                        catch { }
                    }

                    var seasonsDto = BuildSeasonsDto(wd?.seasons);
                    var biomesDto = BuildBiomesDto(wd);
                    var geyserHintsDto = BuildGeyserHintsDto(wd);
                    var mixingNotesDto = BuildWorldMixingNotes(wp, wd, activeWorldMixing, activeSubworldMixing);

                    worldsDto.Add(new
                    {
                        index = i,
                        worldId = wp.world ?? string.Empty,
                        name = ResolveLoc(wd?.name, wp.world ?? string.Empty),
                        description = ResolveLoc(wd?.description, string.Empty),
                        locationType = FormatLocationType(wp.locationType, i == layout.startWorldIndex),
                        isClaimableHome = isShared && SharedUniverseLayout.IsHomeWorld(wp.world),
                        width = wd != null ? wd.worldsize.x : wp.width,
                        height = wd != null ? wd.worldsize.y : wp.height,
                        ringsMin = wp.allowedRings.min,
                        ringsMax = wp.allowedRings.max,
                        worldType = wd != null ? wd.category.ToString() : string.Empty,
                        fixedTraits = BuildFixedTraitsDto(wd?.fixedTraits),
                        randomTraits = randomTraitsDto,
                        seasons = seasonsDto,
                        biomes = biomesDto,
                        geyserHints = geyserHintsDto,
                        mixingNotes = mixingNotesDto,
                    });
                }
            }

            // Strip ClusterLayout/WorldgenSeed from appliedQualitySettings output dictionary for clarity, or keep all settings?
            // Keeping all applied non-internal quality settings (excluding ClusterLayout/WorldgenSeed which are top-level fields) is clean.
            var appliedQualityPublic = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in appliedQuality)
            {
                if (string.Equals(kv.Key, CustomGameSettingConfigs.ClusterLayout.id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(kv.Key, CustomGameSettingConfigs.WorldgenSeed.id, StringComparison.OrdinalIgnoreCase))
                    continue;
                appliedQualityPublic[kv.Key] = kv.Value;
            }

            return JsonConvert.SerializeObject(new
            {
                ok = true,
                error = (string?)null,
                clusterId = resolvedClusterId,
                clusterName = ResolveLoc(layout.name, resolvedClusterId!),
                seed = resolvedSeed,
                coordinate,
                fixedCoordinate = layout.fixedCoordinate,
                appliedQualitySettings = appliedQualityPublic,
                appliedStorySettings = appliedStory,
                appliedMixingSettings = appliedMixing,
                invalidMixingRemoved,
                worlds = worldsDto,
            }, JsonSettings);
        }

        // =========================================================================
        // 4. POST /api/bridge/worldgen/create
        // =========================================================================

        private sealed class WorldGenCreateRequestDto
        {
            [JsonProperty("colonyName")] public string? ColonyName { get; set; }
            [JsonProperty("clusterId")] public string? ClusterId { get; set; }
            [JsonProperty("seed")] public int? Seed { get; set; }
            [JsonProperty("coordinate")] public string? Coordinate { get; set; }
            [JsonProperty("gameMode")] public string? GameMode { get; set; }
            [JsonProperty("qualitySettings")] public Dictionary<string, string>? QualitySettings { get; set; }
            [JsonProperty("gameSettings")] public Dictionary<string, string>? GameSettingsAlias { get; set; }
            [JsonProperty("storySettings")] public Dictionary<string, string>? StorySettings { get; set; }
            [JsonProperty("storyTraits")] public JToken? StoryTraits { get; set; }
            [JsonProperty("mixingSettings")] public Dictionary<string, string>? MixingSettings { get; set; }
            [JsonProperty("mixing")] public Dictionary<string, string>? MixingAlias { get; set; }
            [JsonProperty("sharedUniverse")] public SharedUniverseOverridesDto? SharedUniverse { get; set; }
            [JsonProperty("sharedUniverseSettings")] public SharedUniverseOverridesDto? SharedUniverseSettings { get; set; }
            [JsonProperty("port")] public int? Port { get; set; }
            [JsonProperty("maxPlayers")] public int? MaxPlayers { get; set; }
            [JsonProperty("ip")] public string? Ip { get; set; }
        }

        private sealed class SharedUniverseOverridesDto
        {
            [JsonProperty("perWorldImmigration")] public bool? PerWorldImmigration { get; set; }
            [JsonProperty("perPlayerResearch")] public bool? PerPlayerResearch { get; set; }
            [JsonProperty("perPlayerSchedules")] public bool? PerPlayerSchedules { get; set; }
            [JsonProperty("perWorldPause")] public bool? PerWorldPause { get; set; }
            [JsonProperty("singleWorldPause")] public bool? SingleWorldPauseAlias { get; set; }
            [JsonProperty("podMail")] public bool? PodMail { get; set; }
            [JsonProperty("podMailTransitCycles")] public float? PodMailTransitCycles { get; set; }
        }

        private static string HandleWorldGenCreate(string body, out int statusCode)
        {
            statusCode = 200;
            if (Utils.IsInGame() || MainMenu.Instance == null)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = "must_be_main_menu",
                    started = false,
                    jobId = (string?)null,
                }, JsonSettings);
            }

            if (_saveLoadPending)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = "save_load_in_progress",
                    started = false,
                    jobId = (string?)null,
                }, JsonSettings);
            }

            if (NewUniverseFlow.Running)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = "worldgen_already_running",
                    started = false,
                    jobId = NewUniverseFlow.GetStatusSnapshot().JobId,
                }, JsonSettings);
            }

            WorldGenCreateRequestDto? dto;
            try
            {
                dto = string.IsNullOrWhiteSpace(body)
                    ? new WorldGenCreateRequestDto()
                    : (JsonConvert.DeserializeObject<WorldGenCreateRequestDto>(body) ?? new WorldGenCreateRequestDto());
            }
            catch (Exception ex)
            {
                statusCode = 400;
                return SerializeError("invalid_json: " + ex.Message);
            }

            string? colonyName = string.IsNullOrWhiteSpace(dto.ColonyName) ? null : dto.ColonyName!.Trim();
            if (colonyName != null && !NewUniverseRequest.IsValidColonyName(colonyName))
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = $"invalid_colony_name: must be 1-{NewUniverseRequest.MaxColonyNameLength} letters, digits, spaces, '-' or '_'",
                    started = false,
                    jobId = (string?)null,
                }, JsonSettings);
            }

            // Resolve canonical fields + safe Web Panel aliases before mutating any configuration.
            var qualityOverrides = dto.QualitySettings ?? dto.GameSettingsAlias;
            var mixingOverrides = dto.MixingSettings ?? dto.MixingAlias;
            var storyOverrides = dto.StorySettings;
            string? legacyStoryTraits = null;
            if (dto.StoryTraits != null && dto.StoryTraits.Type != JTokenType.Null)
            {
                if (dto.StoryTraits.Type == JTokenType.String)
                {
                    legacyStoryTraits = dto.StoryTraits.Value<string>();
                }
                else if (dto.StoryTraits is JObject storyObj)
                {
                    if (storyOverrides == null)
                    {
                        storyOverrides = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var prop in storyObj.Properties())
                        {
                            if (!string.IsNullOrWhiteSpace(prop.Name) && prop.Value != null && prop.Value.Type != JTokenType.Null)
                                storyOverrides[prop.Name] = prop.Value.ToString();
                        }
                    }
                }
                else
                {
                    statusCode = 400;
                    return SerializeError("invalid_story_traits_field");
                }
            }

            int seed;
            if (dto.Seed.HasValue && dto.Seed.Value >= 0)
            {
                seed = dto.Seed.Value;
            }
            else if (!string.IsNullOrWhiteSpace(dto.Coordinate))
            {
                seed = -1; // Allow NewUniverseFlow.ApplySettings to extract seed from Coordinate.
            }
            else
            {
                seed = new System.Random().Next(1, int.MaxValue);
            }

            string clusterId = !string.IsNullOrWhiteSpace(dto.ClusterId)
                ? dto.ClusterId!.Trim()
                : (!string.IsNullOrWhiteSpace(dto.Coordinate) ? string.Empty : SharedUniverseLayout.ClusterId);

            // Validate coordinate, cluster, and explicit setting overrides synchronously BEFORE mutating any state.
            EnsureWorldGenCatalogLoaded();
            string resolvedCheckCluster = clusterId;
            if (!string.IsNullOrWhiteSpace(dto.Coordinate))
            {
                if (!DedicatedBridgeHelpers.TryParseCoordinateParts(
                    dto.Coordinate,
                    out string coordPrefix,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _,
                    out _))
                {
                    return JsonConvert.SerializeObject(new
                    {
                        ok = false,
                        error = "invalid_coordinate",
                        started = false,
                        jobId = (string?)null,
                    }, JsonSettings);
                }
                if (string.IsNullOrWhiteSpace(resolvedCheckCluster) && !string.IsNullOrWhiteSpace(coordPrefix))
                    resolvedCheckCluster = FindClusterIdByPrefix(coordPrefix) ?? string.Empty;
            }
            if (string.IsNullOrWhiteSpace(resolvedCheckCluster))
                resolvedCheckCluster = SharedUniverseLayout.ClusterId;
            if (SettingsCache.clusterLayouts?.GetClusterData(resolvedCheckCluster) == null)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = $"unknown_cluster: {resolvedCheckCluster}",
                    started = false,
                    jobId = (string?)null,
                }, JsonSettings);
            }

            string? validationError = ValidateExplicitOverrides(CustomGameSettings.Instance, qualityOverrides, storyOverrides, mixingOverrides);
            if (validationError != null)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = validationError,
                    started = false,
                    jobId = (string?)null,
                }, JsonSettings);
            }

            var cfg = DedicatedServerConfig.LoadOrCreate(createIfMissing: true);
            if (dto.Port.HasValue && dto.Port.Value >= 1 && dto.Port.Value <= 65535)
                cfg.Port = dto.Port.Value;
            if (dto.MaxPlayers.HasValue && dto.MaxPlayers.Value >= 1 && dto.MaxPlayers.Value <= 64)
                cfg.MaxPlayers = dto.MaxPlayers.Value;
            DedicatedServerConfig.ApplyToModConfiguration();

            if (!string.IsNullOrWhiteSpace(legacyStoryTraits) && storyOverrides == null && Configuration.Instance?.Host?.Server != null)
            {
                Configuration.Instance.Host.Server.SharedUniverseStoryTraits = legacyStoryTraits!.Trim();
                Configuration.Instance.Save();
            }

            var suDto = dto.SharedUniverse ?? dto.SharedUniverseSettings;
            SharedUniverseSettingsOverrides? suOverrides = null;
            if (suDto != null)
            {
                suOverrides = new SharedUniverseSettingsOverrides
                {
                    PerWorldImmigration = suDto.PerWorldImmigration,
                    PerPlayerResearch = suDto.PerPlayerResearch,
                    PerPlayerSchedules = suDto.PerPlayerSchedules,
                    PerWorldPause = suDto.PerWorldPause ?? suDto.SingleWorldPauseAlias,
                    PodMail = suDto.PodMail,
                    PodMailTransitCycles = suDto.PodMailTransitCycles,
                };
            }

            string jobId = Guid.NewGuid().ToString("N");
            var request = new NewUniverseRequest
            {
                JobId = jobId,
                Seed = seed,
                ClusterId = clusterId,
                ColonyName = colonyName,
                Transport = HostTransport.Lan,
                Ip = !string.IsNullOrWhiteSpace(dto.Ip)
                    ? dto.Ip!.Trim()
                    : (!string.IsNullOrWhiteSpace(cfg.ExternalAddress) ? cfg.ExternalAddress : "127.0.0.1"),
                Port = cfg.Port,
                Interactive = false,
                LobbySize = cfg.MaxPlayers,
                GameMode = dto.GameMode,
                Coordinate = dto.Coordinate,
                QualitySettings = qualityOverrides,
                StorySettings = storyOverrides,
                MixingSettings = mixingOverrides,
                SharedUniverseOverrides = suOverrides,
            };

            DedicatedServerBootstrap.MarkManualBootHandled();
            NewUniverseFlow.Start(request, line => DebugConsole.Log("[DedicatedWebBridge/WorldGen] " + line));

            return JsonConvert.SerializeObject(new
            {
                ok = true,
                error = (string?)null,
                started = true,
                jobId,
            }, JsonSettings);
        }

        // =========================================================================
        // 5. GET /api/bridge/worldgen/status (THREAD-SAFE)
        // =========================================================================

        private static string HandleWorldGenStatus()
        {
            var snap = NewUniverseFlow.GetStatusSnapshot();
            return JsonConvert.SerializeObject(new
            {
                ok = true,
                jobId = snap.JobId,
                running = snap.Running,
                step = snap.Step,
                percent = snap.Percent,
                seed = snap.Seed,
                attempt = snap.Attempt,
                maxAttempts = snap.MaxAttempts,
                elapsedSec = snap.ElapsedSec,
                coordinate = snap.Coordinate,
                savePath = snap.SavePath,
                lastReport = snap.LastReport,
                error = snap.Error,
                completed = snap.Completed,
            }, JsonSettings);
        }

        // =========================================================================
        // 6. POST /api/bridge/save/load
        // =========================================================================

        private sealed class SaveLoadRequestDto
        {
            [JsonProperty("savePath")] public string? SavePath { get; set; }
            [JsonProperty("port")] public int? Port { get; set; }
            [JsonProperty("maxPlayers")] public int? MaxPlayers { get; set; }
            [JsonProperty("autoStartHost")] public bool? AutoStartHost { get; set; }
        }

        private static string HandleSaveLoad(string body, out int statusCode)
        {
            statusCode = 200;
            if (Utils.IsInGame() || MainMenu.Instance == null)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = "must_be_main_menu",
                }, JsonSettings);
            }

            if (_saveLoadPending)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = "save_load_in_progress",
                }, JsonSettings);
            }

            if (NewUniverseFlow.Running)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    error = "worldgen_in_progress",
                }, JsonSettings);
            }

            SaveLoadRequestDto? dto;
            try
            {
                dto = string.IsNullOrWhiteSpace(body)
                    ? null
                    : JsonConvert.DeserializeObject<SaveLoadRequestDto>(body);
            }
            catch (Exception ex)
            {
                statusCode = 400;
                return SerializeError("invalid_json: " + ex.Message);
            }

            if (dto == null || string.IsNullOrWhiteSpace(dto.SavePath))
                return SerializeError("missing_save_path");

            var probeCfg = new DedicatedServerConfigData
            {
                SavePath = dto.SavePath!.Trim(),
                AutoLoadLatestSave = false,
            };
            string? resolvedSave = DedicatedServerBootstrap.ResolveBootSavePath(probeCfg);
            if (string.IsNullOrEmpty(resolvedSave) || !File.Exists(resolvedSave))
                return SerializeError($"save_not_found: {dto.SavePath}");
            if (!resolvedSave!.EndsWith(".sav", StringComparison.OrdinalIgnoreCase))
                return SerializeError($"invalid_save_extension: {resolvedSave}");

            var cfg = DedicatedServerConfig.LoadOrCreate(createIfMissing: true);
            if (dto.Port.HasValue && dto.Port.Value >= 1 && dto.Port.Value <= 65535)
                cfg.Port = dto.Port.Value;
            if (dto.MaxPlayers.HasValue && dto.MaxPlayers.Value >= 1 && dto.MaxPlayers.Value <= 64)
                cfg.MaxPlayers = dto.MaxPlayers.Value;
            DedicatedServerConfig.ApplyToModConfiguration();

            bool autoStartHost = dto.AutoStartHost ?? true;
            Configuration.Instance.Host.LanSettings.Transport = LanTransportType.LiteNetLib;
            Configuration.Instance.Host.LanSettings.Port = cfg.Port;
            Configuration.Instance.Host.MaxLobbySize = cfg.MaxPlayers;
            NetworkConfig.UpdateLanTransport();

            _saveLoadPending = true;
            DedicatedServerBootstrap.MarkManualBootHandled();
            MultiplayerSession.ShouldHostAfterLoad = autoStartHost;
            KCrashReporter.MOST_RECENT_SAVEFILE = resolvedSave;
            SaveLoader.SetActiveSaveFilePath(resolvedSave);

            DebugConsole.Log($"[DedicatedWebBridge] Loading save '{resolvedSave}' (port={cfg.Port}, maxPlayers={cfg.MaxPlayers}, autoStartHost={autoStartHost}).");
            CoroutineRunner.RunOne(DeferredLoadBackendScene());

            return JsonConvert.SerializeObject(new
            {
                ok = true,
                state = "loading",
                savePath = resolvedSave,
                port = cfg.Port,
                maxPlayers = cfg.MaxPlayers,
            }, JsonSettings);
        }

        private static IEnumerator DeferredLoadBackendScene()
        {
            // Yield one frame so the HTTP response flushes cleanly before synchronous scene transition begins.
            yield return null;
            try
            {
                App.LoadScene("backend");
            }
            catch (Exception ex)
            {
                _saveLoadPending = false;
                DebugConsole.LogError($"[DedicatedWebBridge] App.LoadScene('backend') failed: {ex.Message}");
            }
        }

        // =========================================================================
        // 7. GET /api/bridge/telemetry
        // =========================================================================

        private static string HandleTelemetry()
        {
            double nowSec = MonotonicClock.Seconds;
            string state = GetCurrentEngineState();
            bool inGame = Utils.IsInGame();

            bool hasActiveColony = inGame || _saveLoadPending || state == "loading";
            string colony = string.Empty;
            if (hasActiveColony)
            {
                try { colony = SaveGame.Instance != null ? (SaveGame.Instance.BaseName ?? string.Empty) : (SaveHelper.WorldName ?? string.Empty); }
                catch { }
            }

            string savePath = string.Empty;
            if (hasActiveColony)
            {
                try { savePath = SaveLoader.GetActiveSaveFilePath() ?? string.Empty; }
                catch { }
            }

            string coordinate = string.Empty;
            try { coordinate = CustomGameSettings.Instance?.GetSettingsCoordinate() ?? string.Empty; }
            catch { }

            string clusterId = string.Empty;
            try
            {
                clusterId = SharedUniverseState.CurrentClusterId()
                    ?? CustomGameSettings.Instance?.GetCurrentQualitySetting(CustomGameSettingConfigs.ClusterLayout)?.id
                    ?? string.Empty;
            }
            catch { }

            int cycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 0;
            double cycleProgress = GameClock.Instance != null ? Math.Round(GameClock.Instance.GetCurrentCycleAsPercentage(), 4) : 0.0;

            var frameSnap = DedicatedServerBootstrap.GetFrameTimeSnapshot();
            int targetFps = WorldTimelineService.CurrentTargetFrameRate > 0
                ? WorldTimelineService.CurrentTargetFrameRate
                : Application.targetFrameRate;

            int effectiveSpeed = GameSpeedSyncer.LastDecision.EffectiveSpeed;
            if (SpeedControlScreen.Instance != null && !SpeedControlScreen.Instance.IsPaused)
                effectiveSpeed = SpeedControlScreen.Instance.GetSpeed();

            long workingSetMb = 0;
            try
            {
                using var proc = Process.GetCurrentProcess();
                workingSetMb = proc.WorkingSet64 / (1024 * 1024);
            }
            catch { }
            long managedHeapMb = GC.GetTotalMemory(false) / (1024 * 1024);

            // --- Network telemetry ---
            object networkDto = BuildNetworkTelemetry(nowSec, out long logicFlipsSent);

            // --- Worlds & Census single-pass O(N) scan ---
            object worldsDto;
            object censusDto;
            int totalPlants = 0;
            int wiltingPlants = 0;
            if (inGame && ClusterManager.Instance != null)
            {
                BuildWorldsAndCensus(nowSec, out worldsDto, out censusDto, out totalPlants, out wiltingPlants);
            }
            else
            {
                worldsDto = Array.Empty<object>();
                censusDto = new
                {
                    dupesTotal = 0,
                    dupesAlive = 0,
                    dupesStressed = 0,
                    critters = 0,
                    plantsTotal = 0,
                    plantsWilting = 0,
                    buildings = 0,
                    pickupables = 0,
                    rocketsLanded = 0,
                    rocketsInFlight = 0,
                    activeAlerts = 0,
                };
            }

            // --- Sync counters ---
            object syncDto = BuildSyncTelemetry(logicFlipsSent, totalPlants, wiltingPlants);

            // --- Players ---
            object playersDto = BuildPlayersTelemetry(nowSec);

            return JsonConvert.SerializeObject(new
            {
                ok = true,
                timestampUtc = System.DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                engine = new
                {
                    state,
                    colony,
                    savePath,
                    coordinate,
                    clusterId,
                    cycle,
                    cycleProgress,
                    uptimeSec = DedicatedServerBootstrap.UptimeSeconds,
                    fps = DedicatedServerBootstrap.SmoothedFps,
                    targetFps,
                    frameMsAvg = Math.Round(frameSnap.AvgMs, 2),
                    frameMsP95 = Math.Round(frameSnap.P95Ms, 2),
                    frameMsMax = Math.Round(frameSnap.MaxMs, 2),
                    sim200msMs = Math.Round(DedicatedServerBootstrap.Sim200msMs, 2),
                    effectiveTps = GameServer.EffectiveTps,
                    effectiveSpeed,
                    paused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused,
                    speedLimiter = GameSpeedSyncer.LastDecision.LimitingPlayerName ?? string.Empty,
                    workingSetMB = workingSetMb,
                    managedHeapMB = managedHeapMb,
                    gcGen0 = GC.CollectionCount(0),
                    gcGen1 = GC.CollectionCount(1),
                    gcGen2 = GC.CollectionCount(2),
                    hotJoinSessions = JoinReplayManager.ActiveSessionCount,
                    protocolVersion = ProtocolCompatibility.CurrentProtocolVersion,
                    gameBuild = (int)KleiVersion.ChangeList,
                },
                network = networkDto,
                perf = NetPerf.Describe(),
                sync = syncDto,
                players = playersDto,
                worlds = worldsDto,
                census = censusDto,
            }, JsonSettings);
        }

        private static object BuildNetworkTelemetry(double nowSec, out long logicFlipsSent)
        {
            logicFlipsSent = 0;
            NetStats.ReadTotals(out long sentMsgs, out long sentBytes, out long recvMsgs, out long recvBytes);

            var catCur = new Dictionary<string, (long TxB, long RxB, long TxM, long RxM)>(StringComparer.Ordinal);
            var peerCur = new Dictionary<ulong, (long TxB, long RxB)>();
            var packetTotals = new Dictionary<string, (long Count, long Bytes)>(StringComparer.Ordinal);

            try
            {
                object? gate = NetStatsGateField?.GetValue(null);
                var counters = NetStatsCountersField?.GetValue(null) as TrafficCounters;
                if (gate != null && counters != null)
                {
                    lock (gate)
                    {
                        foreach (var kv in counters.Types)
                        {
                            string name = PacketRegistry.TryGetPacketType(kv.Key.Id, out var type)
                                ? type.Name
                                : ("id:" + kv.Key.Id);
                            if (kv.Key.Inner != 0 && PacketRegistry.TryGetPacketType(kv.Key.Inner, out var innerType))
                                name = innerType.Name;

                            long msgs = kv.Value.Messages;
                            long bytes = kv.Value.Bytes;

                            if (kv.Key.Dir == TrafficDirection.Sent && string.Equals(name, "LogicStatePacket", StringComparison.Ordinal))
                                logicFlipsSent += msgs;

                            string cat = DedicatedBridgeHelpers.ClassifyPacketCategory(name);
                            catCur.TryGetValue(cat, out var acc);
                            if (kv.Key.Dir == TrafficDirection.Sent)
                                catCur[cat] = (acc.TxB + bytes, acc.RxB, acc.TxM + msgs, acc.RxM);
                            else
                                catCur[cat] = (acc.TxB, acc.RxB + bytes, acc.TxM, acc.RxM + msgs);

                            packetTotals.TryGetValue(name, out var pt);
                            packetTotals[name] = (pt.Count + msgs, pt.Bytes + bytes);
                        }

                        foreach (var kv in counters.Peers)
                        {
                            peerCur.TryGetValue(kv.Key.Peer, out var pa);
                            if (kv.Key.Dir == TrafficDirection.Sent)
                                peerCur[kv.Key.Peer] = (pa.TxB + kv.Value.Bytes, pa.RxB);
                            else
                                peerCur[kv.Key.Peer] = (pa.TxB, pa.RxB + kv.Value.Bytes);
                        }
                    }
                }
            }
            catch { }

            double dt = _prevRateTimeSec >= 0.0 ? (nowSec - _prevRateTimeSec) : -1.0;
            if (dt < 0.0)
            {
                // First sample: initialize baseline and use transport bandwidth estimate if available.
                _prevRateTimeSec = nowSec;
                _prevTotalTxBytes = sentBytes;
                _prevTotalRxBytes = recvBytes;
                _prevTotalTxMsgs = sentMsgs;
                _prevTotalRxMsgs = recvMsgs;
                PrevCatTotals.Clear();
                foreach (var kv in catCur) PrevCatTotals[kv.Key] = kv.Value;
                PrevPeerTotals.Clear();
                foreach (var kv in peerCur) PrevPeerTotals[kv.Key] = kv.Value;

                var srv = NetworkConfig.TransportServer;
                _lastTxBps = srv != null ? srv.OutgoingBandwidth : 0.0;
                _lastRxBps = srv != null ? srv.IncomingBandwidth : 0.0;
                _lastTxPps = 0.0;
                _lastRxPps = 0.0;
            }
            else if (dt >= 0.4)
            {
                long dTxB = Math.Max(0L, sentBytes - _prevTotalTxBytes);
                long dRxB = Math.Max(0L, recvBytes - _prevTotalRxBytes);
                long dTxM = Math.Max(0L, sentMsgs - _prevTotalTxMsgs);
                long dRxM = Math.Max(0L, recvMsgs - _prevTotalRxMsgs);

                _lastTxBps = dTxB / dt;
                _lastRxBps = dRxB / dt;
                _lastTxPps = dTxM / dt;
                _lastRxPps = dRxM / dt;

                LastCatRates.Clear();
                foreach (var kv in catCur)
                {
                    PrevCatTotals.TryGetValue(kv.Key, out var prev);
                    LastCatRates[kv.Key] = (
                        Math.Max(0L, kv.Value.TxB - prev.TxB) / dt,
                        Math.Max(0L, kv.Value.RxB - prev.RxB) / dt,
                        Math.Max(0L, kv.Value.TxM - prev.TxM) / dt,
                        Math.Max(0L, kv.Value.RxM - prev.RxM) / dt);
                }

                LastPeerRates.Clear();
                foreach (var kv in peerCur)
                {
                    PrevPeerTotals.TryGetValue(kv.Key, out var prev);
                    LastPeerRates[kv.Key] = (
                        Math.Max(0L, kv.Value.TxB - prev.TxB) / dt,
                        Math.Max(0L, kv.Value.RxB - prev.RxB) / dt);
                }

                _prevRateTimeSec = nowSec;
                _prevTotalTxBytes = sentBytes;
                _prevTotalRxBytes = recvBytes;
                _prevTotalTxMsgs = sentMsgs;
                _prevTotalRxMsgs = recvMsgs;
                PrevCatTotals.Clear();
                foreach (var kv in catCur) PrevCatTotals[kv.Key] = kv.Value;
                PrevPeerTotals.Clear();
                foreach (var kv in peerCur) PrevPeerTotals[kv.Key] = kv.Value;
            }

            var categoriesDto = new List<object>(LastCatRates.Count);
            foreach (var kv in LastCatRates.OrderByDescending(p => p.Value.TxBps + p.Value.RxBps))
            {
                categoriesDto.Add(new
                {
                    name = kv.Key,
                    txBytesPerSec = Math.Round(kv.Value.TxBps, 1),
                    rxBytesPerSec = Math.Round(kv.Value.RxBps, 1),
                    txPacketsPerSec = Math.Round(kv.Value.TxPps, 2),
                    rxPacketsPerSec = Math.Round(kv.Value.RxPps, 2),
                });
            }

            var topPacketsDto = packetTotals
                .OrderByDescending(p => p.Value.Bytes)
                .Take(15)
                .Select(p => (object)new
                {
                    name = p.Key,
                    count = p.Value.Count,
                    bytes = p.Value.Bytes,
                })
                .ToList();

            return new
            {
                txBytesPerSec = Math.Round(_lastTxBps, 1),
                rxBytesPerSec = Math.Round(_lastRxBps, 1),
                txPacketsPerSec = Math.Round(_lastTxPps, 2),
                rxPacketsPerSec = Math.Round(_lastRxPps, 2),
                totalTxBytes = sentBytes,
                totalRxBytes = recvBytes,
                categories = categoriesDto,
                topPackets = topPacketsDto,
            };
        }

        private static object BuildSyncTelemetry(long logicFlipsSent, int plantsTotal, int plantsWilting)
        {
            int storageBackoffs = 0;
            try
            {
                if (StorageBackoffsField?.GetValue(null) is IDictionary dict)
                    storageBackoffs = dict.Count;
            }
            catch { }

            long cellChunksSent = 0;
            try
            {
                if (CellDeltaClientsField?.GetValue(null) is IDictionary clientsDict)
                {
                    foreach (DictionaryEntry entry in clientsDict)
                    {
                        var client = entry.Value;
                        if (client == null) continue;
                        var t = client.GetType();
                        if (_cachedCellDeltaClientType != t)
                        {
                            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                            _cellDeltaChunks0Field = t.GetField("Chunks0", flags);
                            _cellDeltaChunks1Field = t.GetField("Chunks1", flags);
                            _cellDeltaChunks2Field = t.GetField("Chunks2", flags);
                            _cachedCellDeltaClientType = t;
                        }
                        cellChunksSent += ReadLongField(_cellDeltaChunks0Field, client);
                        cellChunksSent += ReadLongField(_cellDeltaChunks1Field, client);
                        cellChunksSent += ReadLongField(_cellDeltaChunks2Field, client);
                    }
                }
            }
            catch { }

            int oxyBehaviours = 0;
            int oxyDirty = 0;
            int oxyWheelDepth = 0;
            try
            {
                var mgr = OxySyncManager.Instance;
                if (mgr != null)
                {
                    oxyBehaviours = mgr.RegisteredCount;
                    var all = mgr.AllBehaviours;
                    for (int i = 0; i < all.Count; i++)
                    {
                        var b = all[i];
                        if (b != null && !b.IsDestroyed && b.SyncVarDirtyBits != 0)
                            oxyDirty++;
                    }
                    if (OxySyncWheelPosField?.GetValue(mgr) is IDictionary wheelPos)
                        oxyWheelDepth = wheelPos.Count;
                }
            }
            catch { }

            int logicTracked = 0;
            try
            {
                var lss = LogicStateSyncer.Instance;
                if (lss != null && LogicTrackedField?.GetValue(lss) is IDictionary tracked)
                    logicTracked = tracked.Count;
            }
            catch { }

            return new
            {
                storageDigests = StorageReconciler.DigestsSent + StorageReconciler.DigestsChecked,
                storageMismatches = StorageReconciler.Mismatches,
                storageRequests = StorageReconciler.Requests,
                storageApplied = StorageReconciler.StatesSent + StorageReconciler.StatesApplied,
                storageBackoffs,
                entityChecks = EntityReconciler.DigestsSent + EntityReconciler.DigestsChecked,
                entityDiffs = EntityReconciler.Mismatches + EntityReconciler.StatesSent,
                cellChunksSent,
                oxySyncBehaviours = oxyBehaviours,
                oxySyncDirty = oxyDirty,
                oxySyncWheelDepth = oxyWheelDepth,
                logicTracked,
                logicFlipsSent,
                plantsTotal,
                plantsWilting,
            };
        }

        private static object BuildPlayersTelemetry(double nowSec)
        {
            var list = new List<object>();
            var aliveIds = new HashSet<ulong>();
            ulong hostId = MultiplayerSession.HostUserID;
            var universe = SharedUniverseState.Instance;
            var cfg = DedicatedServerConfig.Current;

            foreach (var kv in MultiplayerSession.ConnectedPlayers)
            {
                ulong peerId = kv.Key;
                var player = kv.Value;
                if (player == null || peerId == hostId)
                    continue;

                aliveIds.Add(peerId);
                if (!PeerFirstSeenSec.TryGetValue(peerId, out double firstSeen))
                {
                    firstSeen = nowSec;
                    PeerFirstSeenSec[peerId] = firstSeen;
                }

                string playerKey = PlayerIdentityService.TryGetPlayerKey(peerId, out string key) ? (key ?? string.Empty) : string.Empty;
                int pingMs = -1;
                double lossPct = 0.0;
                try
                {
                    if (player.Connection is NetPeer peer)
                    {
                        int rtt = peer.RoundTripTime > 0 ? peer.RoundTripTime : peer.Ping * 2;
                        pingMs = rtt >= 0 ? rtt : 0;
                        long sent = peer.Statistics.PacketsSent;
                        lossPct = sent > 0 ? Math.Round(100.0 * peer.Statistics.PacketLoss / sent, 3) : 0.0;
                    }
                }
                catch { }

                LastPeerRates.TryGetValue(peerId, out var rates);
                int viewedWorld = WorldViewRegistry.GetActiveWorld(peerId);
                int claimedHome = -1;
                if (universe != null && !string.IsNullOrEmpty(playerKey) && universe.Model.Claims.TryGetHome(playerKey, out int h))
                    claimedHome = h;

                int speedVote = 0;
                if (!string.IsNullOrEmpty(playerKey) && GameSpeedSyncer.Governance.TryGetPlayerDesiredSpeed(playerKey, out int desired))
                    speedVote = desired;

                list.Add(new
                {
                    peerId,
                    name = player.PlayerName ?? string.Empty,
                    playerKey,
                    pingMs,
                    packetLossPct = lossPct,
                    txBytesPerSec = Math.Round(rates.TxBps, 1),
                    rxBytesPerSec = Math.Round(rates.RxBps, 1),
                    viewedWorldId = viewedWorld,
                    claimedHomeWorldId = claimedHome,
                    isOp = cfg.IsAdminKey(playerKey),
                    speedVote,
                    connectedSec = (long)Math.Max(0.0, nowSec - firstSeen),
                    state = player.readyState.ToString(),
                });
            }

            // Prune disconnected peers from PeerFirstSeenSec.
            if (PeerFirstSeenSec.Count > aliveIds.Count)
            {
                var stale = new List<ulong>();
                foreach (ulong id in PeerFirstSeenSec.Keys)
                    if (!aliveIds.Contains(id)) stale.Add(id);
                for (int i = 0; i < stale.Count; i++)
                    PeerFirstSeenSec.Remove(stale[i]);
            }

            return list;
        }

        private sealed class WorldCensusBucket
        {
            public int Dupes;
            public int Critters;
            public int PlantsTotal;
            public int PlantsWilting;
            public int Buildings;
            public int Pickupables;
        }

        private static void BuildWorldsAndCensus(
            double nowSec,
            out object worldsDto,
            out object censusDto,
            out int totalPlants,
            out int wiltingPlants)
        {
            var cm = ClusterManager.Instance;
            var buckets = new Dictionary<int, WorldCensusBucket>();
            WorldCensusBucket GetBucket(int wid)
            {
                if (!buckets.TryGetValue(wid, out var b))
                    buckets[wid] = b = new WorldCensusBucket();
                return b;
            }

            int dupesTotal = 0;
            int dupesAlive = 0;
            int dupesStressed = 0;
            try
            {
                dupesTotal = global::Components.MinionIdentities.Count;
                var minions = global::Components.LiveMinionIdentities.Items;
                dupesAlive = minions.Count;
                for (int i = 0; i < minions.Count; i++)
                {
                    var m = minions[i];
                    if (m == null) continue;
                    GetBucket(m.GetMyWorldId()).Dupes++;
                    var smi = m.GetSMI<StressMonitor.Instance>();
                    if (smi != null && smi.IsStressed())
                        dupesStressed++;
                }
            }
            catch { }

            int crittersTotal = 0;
            try
            {
                var brains = global::Components.Brains.Items;
                for (int i = 0; i < brains.Count; i++)
                {
                    var b = brains[i];
                    if (b == null || !b.HasTag(GameTags.Creature)) continue;
                    crittersTotal++;
                    GetBucket(b.GetMyWorldId()).Critters++;
                }
            }
            catch { }

            totalPlants = 0;
            wiltingPlants = 0;
            try
            {
                var activePlantSyncers = PlantActiveSyncersField?.GetValue(null) as IEnumerable<PlantSyncer>;
                bool countedFromSyncer = false;
                if (activePlantSyncers != null)
                {
                    foreach (var ps in activePlantSyncers)
                    {
                        if (ps == null || ps.IsNullOrDestroyed()) continue;
                        countedFromSyncer = true;
                        totalPlants++;
                        int wid = ps.gameObject.GetMyWorldId();
                        var bucket = GetBucket(wid);
                        bucket.PlantsTotal++;
                        var wilt = ps.GetComponent<WiltCondition>();
                        if (wilt != null && wilt.IsWilting())
                        {
                            wiltingPlants++;
                            bucket.PlantsWilting++;
                        }
                    }
                }

                if (!countedFromSyncer)
                {
                    var crops = global::Components.Crops.Items;
                    for (int i = 0; i < crops.Count; i++)
                    {
                        var crop = crops[i];
                        if (crop == null) continue;
                        totalPlants++;
                        var bucket = GetBucket(crop.GetMyWorldId());
                        bucket.PlantsTotal++;
                        var wilt = crop.GetComponent<WiltCondition>();
                        if (wilt != null && wilt.IsWilting())
                        {
                            wiltingPlants++;
                            bucket.PlantsWilting++;
                        }
                    }
                }
            }
            catch { }

            int buildingsTotal = 0;
            try
            {
                var buildings = global::Components.BuildingCompletes.Items;
                buildingsTotal = buildings.Count;
                for (int i = 0; i < buildings.Count; i++)
                {
                    var b = buildings[i];
                    if (b != null) GetBucket(b.GetMyWorldId()).Buildings++;
                }
            }
            catch { }

            int pickupablesTotal = 0;
            try
            {
                var pickups = global::Components.Pickupables.Items;
                pickupablesTotal = pickups.Count;
                for (int i = 0; i < pickups.Count; i++)
                {
                    var p = pickups[i];
                    if (p != null) GetBucket(p.GetMyWorldId()).Pickupables++;
                }
            }
            catch { }

            int rocketsLanded = 0;
            int rocketsInFlight = 0;
            try
            {
                var crafts = global::Components.Clustercrafts.Items;
                for (int i = 0; i < crafts.Count; i++)
                {
                    var c = crafts[i];
                    if (c == null) continue;
                    if (c.Status == Clustercraft.CraftStatus.Grounded)
                        rocketsLanded++;
                    else
                        rocketsInFlight++;
                }
            }
            catch { }

            // Refresh checkpoint list at most once every 5s.
            if (nowSec >= _nextCheckpointRefreshSec)
            {
                _nextCheckpointRefreshSec = nowSec + 5.0;
                try { _cachedCheckpoints = SingleWorldRollbackService.ListCheckpointsWithTimeline(); }
                catch { _cachedCheckpoints = new List<CheckpointTimelineMeta>(); }
            }

            int activeAlerts = 0;
            try
            {
                var notifs = NotificationManager.Instance?.notifications;
                if (notifs != null)
                {
                    for (int i = 0; i < notifs.Count; i++)
                    {
                        var n = notifs[i];
                        if (n != null && (n.Type == NotificationType.Bad || n.Type == NotificationType.BadMinor || n.Type == NotificationType.DuplicantThreatening))
                            activeAlerts++;
                    }
                }
            }
            catch { }

            var worldsList = new List<object>();
            var timeline = WorldTimelineState.Instance;
            var universe = SharedUniverseState.Instance;
            bool globalPaused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
            double globalTimeSec = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
            int globalCycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 0;

            if (cm?.WorldContainers != null)
            {
                for (int i = 0; i < cm.WorldContainers.Count; i++)
                {
                    var w = cm.WorldContainers[i];
                    if (w == null) continue;
                    int wid = w.id;

                    try
                    {
                        if (w.AlertManager != null && w.AlertManager.IsOn())
                            activeAlerts++;
                    }
                    catch { }

                    string ownerKey = string.Empty;
                    string ownerName = string.Empty;
                    if (universe != null && universe.Model.Claims.TryGetOwner(wid, out string? homeOwner) && !string.IsNullOrEmpty(homeOwner))
                        ownerKey = homeOwner!;
                    else if (timeline != null && timeline.Model.SecondaryClaims.TryGetOwner(wid, out string? secOwner) && !string.IsNullOrEmpty(secOwner))
                        ownerKey = secOwner!;

                    if (!string.IsNullOrEmpty(ownerKey) && PlayerIdentityService.Registry.TryGetPlayer(ownerKey, out var pInfo) && pInfo != null)
                        ownerName = pInfo.DisplayName;

                    string pauseState = "running";
                    int localCycle = globalCycle;
                    double localTimeSec = globalTimeSec;
                    if (timeline != null && timeline.IsEnabled && timeline.Model.TryGetEntry(wid, out var tlEntry) && tlEntry != null)
                    {
                        localCycle = tlEntry.ActiveCycle;
                        localTimeSec = tlEntry.ActiveSeconds;
                        if (tlEntry.IsPaused)
                        {
                            if ((tlEntry.PauseReason & WorldPauseReason.Offline) != 0) pauseState = "offline";
                            else if ((tlEntry.PauseReason & WorldPauseReason.Host) != 0) pauseState = "host";
                            else if ((tlEntry.PauseReason & WorldPauseReason.Player) != 0) pauseState = "player";
                            else pauseState = "paused";
                        }
                        else if (globalPaused)
                        {
                            pauseState = "paused";
                        }
                    }
                    else if (globalPaused)
                    {
                        pauseState = "paused";
                    }

                    int cpCount = 0;
                    string latestCp = string.Empty;
                    for (int c = 0; c < _cachedCheckpoints.Count; c++)
                    {
                        var cp = _cachedCheckpoints[c];
                        if (cp == null) continue;
                        if (cp.Worlds == null || cp.Worlds.Count == 0 || cp.FindWorld(wid) != null)
                        {
                            cpCount++;
                            if (string.IsNullOrEmpty(latestCp))
                                latestCp = cp.FileName;
                        }
                    }

                    buckets.TryGetValue(wid, out var b);
                    string displayName = string.Empty;
                    try
                    {
                        var gridEntity = w.GetComponent<ClusterGridEntity>();
                        displayName = gridEntity != null && !string.IsNullOrEmpty(gridEntity.Name)
                            ? DedicatedBridgeHelpers.StripRichText(gridEntity.Name)
                            : PodMailState.WorldName(wid);
                    }
                    catch
                    {
                        displayName = w.worldName ?? $"w{wid}";
                    }

                    worldsList.Add(new
                    {
                        worldId = wid,
                        name = displayName,
                        worldType = w.worldName ?? w.worldType ?? string.Empty,
                        isStartWorld = w.IsStartWorld,
                        isRocketInterior = w.IsModuleInterior,
                        isDiscovered = w.IsDiscovered,
                        ownerKey,
                        ownerName,
                        pauseState,
                        localCycle,
                        localTimeSec = Math.Round(localTimeSec, 1),
                        dupes = b?.Dupes ?? 0,
                        critters = b?.Critters ?? 0,
                        plantsTotal = b?.PlantsTotal ?? 0,
                        plantsWilting = b?.PlantsWilting ?? 0,
                        buildings = b?.Buildings ?? 0,
                        pickupables = b?.Pickupables ?? 0,
                        checkpointCount = cpCount,
                        latestCheckpoint = latestCp,
                    });
                }
            }

            worldsDto = worldsList;
            censusDto = new
            {
                dupesTotal,
                dupesAlive,
                dupesStressed,
                critters = crittersTotal,
                plantsTotal = totalPlants,
                plantsWilting = wiltingPlants,
                buildings = buildingsTotal,
                pickupables = pickupablesTotal,
                rocketsLanded,
                rocketsInFlight,
                activeAlerts,
            };
        }

        // =========================================================================
        // 8. POST /api/bridge/command
        // =========================================================================

        private sealed class CommandRequestDto
        {
            [JsonProperty("command")] public string? Command { get; set; }
        }

        private static string HandleCommand(string body, out int statusCode)
        {
            statusCode = 200;
            CommandRequestDto? dto;
            try
            {
                dto = string.IsNullOrWhiteSpace(body)
                    ? null
                    : JsonConvert.DeserializeObject<CommandRequestDto>(body);
            }
            catch (Exception ex)
            {
                statusCode = 400;
                return SerializeError("invalid_json: " + ex.Message);
            }

            string cmd = dto?.Command?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(cmd))
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    command = string.Empty,
                    output = string.Empty,
                    error = "empty_command",
                }, JsonSettings);
            }

            try
            {
                string output = DedicatedCommandHandler.Execute(
                    cmd,
                    MultiplayerSession.HostUserID,
                    "console",
                    "WebPanel",
                    isConsole: true,
                    out bool broadcastPublic,
                    out string? publicNotice);

                if (broadcastPublic && !string.IsNullOrEmpty(publicNotice))
                    DedicatedCommandHandler.BroadcastSystemNotice(publicNotice!);

                DebugConsole.Log($"[DedicatedWebBridge/Cmd] '{cmd}' => {output}");

                return JsonConvert.SerializeObject(new
                {
                    ok = true,
                    command = cmd,
                    output = output ?? string.Empty,
                    error = (string?)null,
                }, JsonSettings);
            }
            catch (Exception ex)
            {
                return JsonConvert.SerializeObject(new
                {
                    ok = false,
                    command = cmd,
                    output = string.Empty,
                    error = ex.Message,
                }, JsonSettings);
            }
        }

        // =========================================================================
        // 9. GET /api/bridge/logs/recent?sinceSeq=0&limit=500 (THREAD-SAFE)
        // =========================================================================

        private static string HandleLogsRecent(string query)
        {
            DedicatedBridgeHelpers.ParseLogsQuery(query, out long sinceSeq, out int limit);
            var entries = DedicatedLogBuffer.ReadSince(sinceSeq, limit, out long latestSeq);
            var dtoEntries = new List<object>(entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                dtoEntries.Add(new
                {
                    seq = e.Seq,
                    timestampUtc = e.TimestampUtc,
                    level = e.Level,
                    tag = e.Tag,
                    message = e.Message,
                });
            }

            return JsonConvert.SerializeObject(new
            {
                ok = true,
                latestSeq,
                entries = dtoEntries,
            }, JsonSettings);
        }

        // =========================================================================
        // Helpers: localization, coordinates, traits, biomes, geysers, mixing
        // =========================================================================

        /// <summary>One value of a URL query ("?tag=x&amp;y=z"), URL-decoded; "" when absent.</summary>
        private static string QueryValue(string query, string key)
        {
            foreach (var part in (query ?? string.Empty).TrimStart('?').Split('&'))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && string.Equals(part.Substring(0, eq), key, StringComparison.OrdinalIgnoreCase))
                {
                    try { return Uri.UnescapeDataString(part.Substring(eq + 1).Replace('+', ' ')); }
                    catch (UriFormatException) { return string.Empty; }
                }
            }
            return string.Empty;
        }

        private static string SerializeError(string error)
        {
            return JsonConvert.SerializeObject(new { ok = false, error }, JsonSettings);
        }

        private static string ResolveLoc(string? key, string fallback)
        {
            if (string.IsNullOrWhiteSpace(key))
                return fallback;
            try
            {
                if (Strings.TryGet(key!, out var entry) && entry != null && !string.IsNullOrEmpty(entry.String))
                    return DedicatedBridgeHelpers.StripRichText(entry.String);
            }
            catch { }
            return DedicatedBridgeHelpers.StripRichText(fallback);
        }

        private static string ResolveLocOrLiteral(string? keyOrLiteral, string fallback)
        {
            if (string.IsNullOrWhiteSpace(keyOrLiteral))
                return fallback;
            string raw = keyOrLiteral!;
            if (raw.StartsWith("STRINGS.", StringComparison.Ordinal))
                return ResolveLoc(raw, fallback);
            return DedicatedBridgeHelpers.StripRichText(raw);
        }

        private static object BuildCategoryDto(ClusterLayout.ClusterCategory cat, string nameKey, string descKey, string fallbackName, string fallbackDesc)
        {
            return new
            {
                id = cat.ToString(),
                name = ResolveLoc(nameKey, fallbackName),
                description = ResolveLoc(descKey, fallbackDesc),
            };
        }

        private static string FormatLocationType(WorldPlacement.LocationType loc, bool isStartWorld)
        {
            if (isStartWorld || loc == WorldPlacement.LocationType.Startworld)
                return "StartWorld";
            return loc.ToString();
        }

        private static List<object> BuildSettingLevelsDto(List<SettingLevel>? levels)
        {
            var result = new List<object>();
            if (levels == null)
                return result;
            for (int i = 0; i < levels.Count; i++)
            {
                var lvl = levels[i];
                if (lvl == null) continue;
                result.Add(new
                {
                    id = lvl.id ?? string.Empty,
                    name = ResolveLocOrLiteral(lvl.label, lvl.id ?? string.Empty),
                    description = ResolveLocOrLiteral(lvl.tooltip, string.Empty),
                    coordinateValue = lvl.coordinate_value,
                });
            }
            return result;
        }

        private static List<object> BuildStorySettingLevelsDto(List<SettingLevel>? levels)
        {
            var result = new List<object>();
            if (levels == null)
                return result;
            for (int i = 0; i < levels.Count; i++)
            {
                var lvl = levels[i];
                if (lvl == null) continue;
                string id = lvl.id ?? string.Empty;
                string fallbackName = string.Equals(id, CustomGameSettings.STORY_DISABLED_LEVEL, StringComparison.OrdinalIgnoreCase)
                    ? ResolveLoc("STRINGS.UI.FRONTEND.CUSTOMGAMESETTINGSSCREEN.SETTINGS.DLC_MIXING.LEVELS.DISABLED.NAME", "Disabled")
                    : (string.Equals(id, CustomGameSettings.STORY_GUARANTEED_LEVEL, StringComparison.OrdinalIgnoreCase)
                        ? ResolveLoc("STRINGS.UI.FRONTEND.CUSTOMGAMESETTINGSSCREEN.SETTINGS.DLC_MIXING.LEVELS.ENABLED.NAME", "Guaranteed")
                        : id);
                result.Add(new
                {
                    id,
                    name = !string.IsNullOrWhiteSpace(lvl.label) ? ResolveLocOrLiteral(lvl.label, fallbackName) : fallbackName,
                    description = ResolveLocOrLiteral(lvl.tooltip, string.Empty),
                    coordinateValue = lvl.coordinate_value,
                });
            }
            return result;
        }

        private static string SafeReadSettingLabel(SettingConfig cfg)
        {
            try
            {
                string raw = cfg.label;
                return ResolveLocOrLiteral(raw, cfg.id);
            }
            catch
            {
                return cfg.id;
            }
        }

        private static string SafeReadSettingTooltip(SettingConfig cfg)
        {
            try
            {
                string raw = cfg.tooltip;
                return ResolveLocOrLiteral(raw, string.Empty);
            }
            catch
            {
                return string.Empty;
            }
        }

        private static List<string>? TryGetForbiddenClusterTags(MixingSettingConfig mixCfg)
        {
            try
            {
                if (mixCfg is WorldMixingSettingConfig wm)
                    return SettingsCache.TryGetCachedWorldMixingSetting(wm.worldgenPath)?.forbiddenClusterTags;
                if (mixCfg is SubworldMixingSettingConfig sm)
                    return SettingsCache.TryGetCachedSubworldMixingSetting(sm.worldgenPath)?.forbiddenClusterTags;
                return mixCfg.forbiddenClusterTags;
            }
            catch
            {
                return null;
            }
        }

        private static string? ValidateExplicitOverrides(
            CustomGameSettings? settings,
            Dictionary<string, string>? qualityOverrides,
            Dictionary<string, string>? storyOverrides,
            Dictionary<string, string>? mixingOverrides)
        {
            if (settings == null)
                return null;

            if (qualityOverrides != null)
            {
                foreach (var kv in qualityOverrides)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    if (string.Equals(kv.Key, CustomGameSettingConfigs.ClusterLayout.id, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Key, CustomGameSettingConfigs.WorldgenSeed.id, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(kv.Key, CustomGameSettingConfigs.SaveToCloud.id, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!TryFindConfig(settings.QualitySettings, kv.Key, out var cfg) || cfg == null)
                        return $"unknown_quality_setting: {kv.Key}";
                    if (MatchLevelId(cfg, kv.Value) == null)
                        return $"invalid_quality_level: {cfg.id}={kv.Value}";
                }
            }

            if (storyOverrides != null)
            {
                foreach (var kv in storyOverrides)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key))
                        continue;
                    if (!TryFindConfig(settings.StorySettings, kv.Key, out var cfg) || cfg == null)
                        return $"unknown_story_setting: {kv.Key}";
                    if (!DedicatedBridgeHelpers.TryNormalizeStoryLevel(kv.Value, out _))
                        return $"invalid_story_level: {cfg.id}={kv.Value}";
                }
            }

            if (mixingOverrides != null)
            {
                foreach (var kv in mixingOverrides)
                {
                    if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrWhiteSpace(kv.Value))
                        continue;
                    if (!TryFindConfig(settings.MixingSettings, kv.Key, out var cfg) || cfg == null)
                        return $"unknown_mixing_setting: {kv.Key}";
                    if (MatchLevelId(cfg, kv.Value) == null)
                        return $"invalid_mixing_level: {cfg.id}={kv.Value}";
                }
            }

            return null;
        }

        private static List<object> BuildFixedTraitsDto(List<string>? fixedTraits)
        {
            var result = new List<object>();
            if (fixedTraits == null)
                return result;
            for (int i = 0; i < fixedTraits.Count; i++)
            {
                string id = fixedTraits[i];
                if (string.IsNullOrEmpty(id)) continue;
                var cached = SettingsCache.GetCachedWorldTrait(id, assertMissingTrait: false);
                if (cached != null)
                {
                    result.Add(new
                    {
                        id,
                        name = ResolveLoc(cached.name, id),
                        description = ResolveLoc(cached.description, string.Empty),
                        colorHex = cached.colorHex ?? string.Empty,
                    });
                }
                else
                {
                    string upper = id.ToUpperInvariant();
                    string name = ResolveLoc($"STRINGS.WORLD_TRAITS.FIXEDTRAITS.{upper}.NAME", id);
                    string desc = ResolveLoc($"STRINGS.WORLD_TRAITS.FIXEDTRAITS.{upper}.DESCRIPTION", string.Empty);
                    result.Add(new
                    {
                        id,
                        name,
                        description = desc,
                        colorHex = string.Empty,
                    });
                }
            }
            return result;
        }

        private static List<object> BuildSeasonsDto(List<string>? seasons)
        {
            var result = new List<object>();
            if (seasons == null)
                return result;
            var dbSeasons = Db.Get()?.GameplaySeasons;
            for (int i = 0; i < seasons.Count; i++)
            {
                string sid = seasons[i];
                if (string.IsNullOrEmpty(sid)) continue;
                string name = sid;
                try
                {
                    var s = dbSeasons?.TryGet(sid);
                    if (s != null && !string.IsNullOrEmpty(s.Name))
                        name = DedicatedBridgeHelpers.StripRichText(s.Name);
                }
                catch { }
                result.Add(new { id = sid, name });
            }
            return result;
        }

        private static List<string> BuildBiomesDto(ProcGen.World? wd)
        {
            var result = new List<string>();
            if (wd?.subworldFiles == null)
                return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < wd.subworldFiles.Count; i++)
            {
                var swRef = wd.subworldFiles[i];
                if (swRef == null || string.IsNullOrEmpty(swRef.name)) continue;
                string? label = null;
                try
                {
                    var sw = SettingsCache.TryGetCachedSubWorld(swRef.name);
                    if (sw != null)
                    {
                        string zone = sw.zoneType.ToString();
                        label = ResolveLoc($"STRINGS.SUBWORLDS.{zone.ToUpperInvariant()}.NAME", zone);
                    }
                }
                catch { }
                if (string.IsNullOrEmpty(label))
                {
                    // Fallback: infer biome folder segment from subworld path (e.g. "subworlds/sandstone/SandstoneStart" -> "sandstone").
                    string[] segs = swRef.name.Replace('\\', '/').Split('/');
                    string folder = segs.Length >= 2 ? segs[segs.Length - 2] : swRef.name;
                    label = ResolveLoc($"STRINGS.SUBWORLDS.{folder.ToUpperInvariant()}.NAME", folder);
                }
                if (!string.IsNullOrEmpty(label) && seen.Add(label!))
                    result.Add(label!);
            }
            return result;
        }

        private static List<string> BuildGeyserHintsDto(ProcGen.World? wd)
        {
            var result = new List<string>();
            if (wd == null)
                return result;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (wd.worldTemplateRules != null)
            {
                for (int i = 0; i < wd.worldTemplateRules.Count; i++)
                {
                    var rule = wd.worldTemplateRules[i];
                    if (rule?.names == null) continue;
                    for (int j = 0; j < rule.names.Count; j++)
                    {
                        string tname = rule.names[j];
                        if (string.IsNullOrEmpty(tname)) continue;
                        if (tname.IndexOf("geyser", StringComparison.OrdinalIgnoreCase) >= 0
                            || tname.IndexOf("volcano", StringComparison.OrdinalIgnoreCase) >= 0
                            || tname.IndexOf("oil", StringComparison.OrdinalIgnoreCase) >= 0
                            || tname.IndexOf("geothermal", StringComparison.OrdinalIgnoreCase) >= 0
                            || tname.IndexOf("vent", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            string shortName = ShortTemplateName(tname);
                            if (seen.Add(shortName))
                                result.Add(shortName);
                        }
                    }
                }
            }
            return result;
        }

        private static string ShortTemplateName(string path)
        {
            int slash = path.LastIndexOf('/');
            string s = slash >= 0 && slash + 1 < path.Length ? path.Substring(slash + 1) : path;
            return s.Replace('_', ' ').Trim();
        }

        private static List<string> BuildWorldMixingNotes(
            WorldPlacement wp,
            ProcGen.World? wd,
            List<WorldMixingSettingConfig> activeWorldMixing,
            List<SubworldMixingSettingConfig> activeSubworldMixing)
        {
            var notes = new List<string>();
            if (wp.IsMixingPlacement() && activeWorldMixing.Count > 0)
            {
                for (int i = 0; i < activeWorldMixing.Count; i++)
                {
                    string lbl = SafeReadSettingLabel(activeWorldMixing[i]);
                    notes.Add($"World Mixing eligible: {lbl}");
                }
            }
            if (wd?.subworldMixingRules != null && wd.subworldMixingRules.Count > 0 && activeSubworldMixing.Count > 0)
            {
                for (int i = 0; i < activeSubworldMixing.Count; i++)
                {
                    string lbl = SafeReadSettingLabel(activeSubworldMixing[i]);
                    notes.Add($"Subworld Mixing eligible: {lbl}");
                }
            }
            return notes;
        }

        private static List<string> RemoveInvalidMixingNonDestructive(
            ClusterLayout layout,
            Dictionary<string, SettingConfig> mixingConfigs,
            Dictionary<string, string> appliedMixing)
        {
            var removed = new List<string>();
            var requiredDlcs = layout.requiredDlcIds ?? Array.Empty<string>();

            // Step 1: Disable DlcMixingSettingConfig entries already required by the cluster,
            // and mirror CustomGameSettings.GetCurrentDlcMixingIds() (requires DlcManager.IsAllContentSubscribed).
            var availableDlcs = new HashSet<string>(requiredDlcs, StringComparer.Ordinal);
            foreach (var kv in mixingConfigs)
            {
                if (kv.Value is DlcMixingSettingConfig dlcCfg)
                {
                    bool alreadyRequired = false;
                    for (int i = 0; i < requiredDlcs.Length; i++)
                    {
                        if (string.Equals(requiredDlcs[i], dlcCfg.id, StringComparison.Ordinal))
                        {
                            alreadyRequired = true;
                            break;
                        }
                    }
                    if (alreadyRequired)
                    {
                        if (appliedMixing.TryGetValue(dlcCfg.id, out string cur) && dlcCfg.IsOnLevel(cur))
                            removed.Add(dlcCfg.id);
                        appliedMixing[dlcCfg.id] = DlcMixingSettingConfig.DisabledLevelId;
                    }
                    else if (appliedMixing.TryGetValue(dlcCfg.id, out string cur)
                        && dlcCfg.IsOnLevel(cur)
                        && DlcManager.IsAllContentSubscribed(dlcCfg.required_content))
                    {
                        availableDlcs.Add(dlcCfg.id);
                    }
                }
            }

            // Step 2: Disable WorldMixing / SubworldMixing entries missing required content or forbidden by cluster tags.
            foreach (var kv in mixingConfigs)
            {
                if (kv.Value is MixingSettingConfig mixCfg)
                {
                    bool hasReq = HasRequiredContent(mixCfg.required_content, availableDlcs);
                    var forbiddenTags = TryGetForbiddenClusterTags(mixCfg);
                    bool forbidden = forbiddenTags != null && forbiddenTags.Count > 0 && layout.HasAnyTags(forbiddenTags);
                    if (!hasReq || forbidden)
                    {
                        if (appliedMixing.TryGetValue(mixCfg.id, out string cur) && !string.Equals(cur, "Disabled", StringComparison.OrdinalIgnoreCase))
                            removed.Add(mixCfg.id);
                        appliedMixing[mixCfg.id] = "Disabled";
                    }
                }
            }
            return removed;
        }

        private static bool HasRequiredContent(string[]? requiredContent, HashSet<string> availableDlcs)
        {
            if (requiredContent == null)
                return true;
            for (int i = 0; i < requiredContent.Length; i++)
            {
                string req = requiredContent[i];
                if (string.IsNullOrEmpty(req))
                    continue;
                if (!availableDlcs.Contains(req))
                    return false;
            }
            return true;
        }

        private static CustomGameSettings.CustomGameMode ComputeEffectiveCustomGameMode(
            Dictionary<string, SettingConfig> configs,
            Dictionary<string, string> values)
        {
            bool allSurvival = true;
            bool allNosweat = true;
            foreach (var kv in values)
            {
                if (!configs.TryGetValue(kv.Key, out var cfg) || cfg == null || !cfg.triggers_custom_game)
                    continue;
                if (!string.Equals(kv.Value, cfg.GetDefaultLevelId(), StringComparison.Ordinal))
                    allSurvival = false;
                if (!string.Equals(kv.Value, cfg.GetNoSweatDefaultLevelId(), StringComparison.Ordinal))
                    allNosweat = false;
                if (!allSurvival && !allNosweat)
                    break;
            }
            if (allSurvival) return CustomGameSettings.CustomGameMode.Survival;
            if (allNosweat) return CustomGameSettings.CustomGameMode.Nosweat;
            return CustomGameSettings.CustomGameMode.Custom;
        }

        private static string EncodeQualityCoordinateSegment(
            List<string>? coordinatedOrder,
            Dictionary<string, SettingConfig> configs,
            Dictionary<string, string> values,
            CustomGameSettings.CustomGameMode effectiveMode)
        {
            if (coordinatedOrder == null || coordinatedOrder.Count == 0)
                return "0";

            BigInteger acc = BigInteger.Zero;
            for (int i = 0; i < coordinatedOrder.Count; i++)
            {
                string id = coordinatedOrder[i];
                if (!configs.TryGetValue(id, out var cfg) || cfg == null)
                    continue;
                if (cfg.coordinate_range == CustomGameSettings.NO_COORDINATE_RANGE || cfg.coordinate_range <= 0)
                    continue;

                string? levelId;
                if (effectiveMode == CustomGameSettings.CustomGameMode.Survival && cfg.triggers_custom_game)
                    levelId = cfg.GetDefaultLevelId();
                else if (effectiveMode == CustomGameSettings.CustomGameMode.Nosweat && cfg.triggers_custom_game)
                    levelId = cfg.GetNoSweatDefaultLevelId();
                else if (!DlcManager.IsAllContentSubscribed(cfg.required_content))
                    levelId = cfg.GetDefaultLevelId();
                else
                    values.TryGetValue(id, out levelId);

                var level = !string.IsNullOrEmpty(levelId) ? cfg.GetLevel(levelId) : null;
                level ??= cfg.GetLevel(cfg.GetDefaultLevelId());
                long coordVal = level != null ? level.coordinate_value : 0L;
                acc = acc * cfg.coordinate_range + coordVal;
            }
            return DedicatedBridgeHelpers.KleiBinaryToBase36(acc);
        }

        private static string EncodeCoordinateSegment(
            List<string>? coordinatedOrder,
            Dictionary<string, SettingConfig> configs,
            Dictionary<string, string> values,
            bool checkDlcSubscription)
        {
            if (coordinatedOrder == null || coordinatedOrder.Count == 0)
                return "0";

            BigInteger acc = BigInteger.Zero;
            for (int i = 0; i < coordinatedOrder.Count; i++)
            {
                string id = coordinatedOrder[i];
                if (!configs.TryGetValue(id, out var cfg) || cfg == null)
                    continue;
                if (cfg.coordinate_range == CustomGameSettings.NO_COORDINATE_RANGE || cfg.coordinate_range <= 0)
                    continue;

                string? levelId;
                if (checkDlcSubscription && !DlcManager.IsAllContentSubscribed(cfg.required_content))
                    levelId = cfg.GetDefaultLevelId();
                else
                    values.TryGetValue(id, out levelId);

                var level = !string.IsNullOrEmpty(levelId) ? cfg.GetLevel(levelId) : null;
                level ??= cfg.GetLevel(cfg.GetDefaultLevelId());
                long coordVal = level != null ? level.coordinate_value : 0L;
                acc = acc * cfg.coordinate_range + coordVal;
            }
            return DedicatedBridgeHelpers.KleiBinaryToBase36(acc);
        }

        private static void DecodeCoordinateSegment(
            string code,
            List<string>? coordinatedOrder,
            Dictionary<string, SettingConfig> configs,
            Dictionary<string, string> target)
        {
            if (coordinatedOrder == null || coordinatedOrder.Count == 0)
                return;
            if (!DedicatedBridgeHelpers.TryKleiBase36ToBinary(code, out BigInteger acc))
                return;

            for (int i = coordinatedOrder.Count - 1; i >= 0; i--)
            {
                string id = coordinatedOrder[i];
                if (!configs.TryGetValue(id, out var cfg) || cfg == null)
                    continue;
                long range = cfg.coordinate_range;
                if (range == CustomGameSettings.NO_COORDINATE_RANGE || range <= 0)
                    continue;

                long coordVal = (long)(acc % range);
                acc /= range;

                var levels = cfg.GetLevels();
                if (levels != null)
                {
                    for (int j = 0; j < levels.Count; j++)
                    {
                        if (levels[j].coordinate_value == coordVal)
                        {
                            target[id] = levels[j].id;
                            break;
                        }
                    }
                }
            }
        }

        private static string? FindClusterIdByPrefix(string prefix)
        {
            var cache = SettingsCache.clusterLayouts?.clusterCache;
            if (cache == null) return null;
            foreach (var kv in cache)
            {
                if (kv.Value != null && string.Equals(kv.Value.GetCoordinatePrefix(), prefix, StringComparison.OrdinalIgnoreCase))
                    return kv.Key;
            }
            return null;
        }

        private static bool TryFindConfig(Dictionary<string, SettingConfig> map, string key, out SettingConfig? cfg)
        {
            if (map.TryGetValue(key, out cfg))
                return true;
            foreach (var kv in map)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    cfg = kv.Value;
                    return true;
                }
            }
            cfg = null;
            return false;
        }

        private static string? MatchLevelId(SettingConfig cfg, string raw)
        {
            var levels = cfg.GetLevels();
            if (levels == null) return null;
            string normalized = DedicatedBridgeHelpers.NormalizeMixingLevelAlias(raw);
            for (int i = 0; i < levels.Count; i++)
            {
                if (string.Equals(levels[i].id, normalized, StringComparison.OrdinalIgnoreCase))
                    return levels[i].id;
            }
            // Fallback alias between "Disabled" and "Off" (e.g. DemoliorDifficulty uses "Off").
            string? alt = string.Equals(normalized, "Disabled", StringComparison.OrdinalIgnoreCase)
                ? "Off"
                : (string.Equals(normalized, "Off", StringComparison.OrdinalIgnoreCase) ? "Disabled" : null);
            if (alt != null)
            {
                for (int i = 0; i < levels.Count; i++)
                {
                    if (string.Equals(levels[i].id, alt, StringComparison.OrdinalIgnoreCase))
                        return levels[i].id;
                }
            }
            return null;
        }

        private static List<string> BuildOrderedSettingIds(List<string>? coordinated, IEnumerable<string> allKeys)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (coordinated != null)
            {
                for (int i = 0; i < coordinated.Count; i++)
                    if (seen.Add(coordinated[i])) result.Add(coordinated[i]);
            }
            foreach (string k in allKeys)
                if (seen.Add(k)) result.Add(k);
            return result;
        }

        private static string FirstNonEmpty(string[]? arr)
        {
            if (arr == null) return string.Empty;
            for (int i = 0; i < arr.Length; i++)
                if (!string.IsNullOrWhiteSpace(arr[i]))
                    return arr[i];
            return string.Empty;
        }

        private static long ReadLongField(FieldInfo? fi, object obj)
        {
            if (fi == null) return 0L;
            object? val = fi.GetValue(obj);
            if (val is long l) return l;
            if (val is int iv) return iv;
            return 0L;
        }
    }
}
