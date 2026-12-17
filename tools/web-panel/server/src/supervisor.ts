import { spawn, type ChildProcess } from 'node:child_process';
import crypto from 'node:crypto';
import fs from 'node:fs';
import path from 'node:path';
import type {
  CatalogData,
  EngineMode,
  LogEntry,
  PanelConfig,
  PreviewRequest,
  PreviewResponse,
  SaveMeta,
  SaveServerSettings,
  SaveSummary,
  SupervisorStatus,
  TelemetrySnapshot,
  WorldgenCreateRequest,
  WorldgenStatus,
  WsServerMessage,
} from './types.js';
import { assertSafeRunHome, writeFileAtomic } from './config.js';
import { EngineBridgeClient, type BridgeHealth } from './bridgeClient.js';
import { buildOfflinePreview, createBuiltinFallbackCatalog, resolveMixingConflicts } from './defaultCatalog.js';
import { HostMetricsSampler } from './hostMetrics.js';
import { normalizeRawLogLines } from './logNormalizer.js';
import { parseOniSaveHeaderFromFile } from './savParser.js';
import { isValidColonyName, MAX_COLONY_NAME_LENGTH, sanitizeFolderName, SaveLibrary } from './saveLibrary.js';

export interface SupervisorOptions {
  dataDir: string;
  getConfig: () => PanelConfig;
  saveLibrary: SaveLibrary;
  onBroadcast: (msg: WsServerMessage) => void;
  pollIntervalMs?: number;
  gracefulStopTimeoutMs?: number;
  spawnProcess?: typeof spawn;
  bridgeBaseUrlOverride?: string;
}

export class ConflictError extends Error {
  public readonly statusCode = 409;
  constructor(message: string) {
    super(message);
    this.name = 'ConflictError';
  }
}

export class ServerSupervisor {
  private readonly dataDir: string;
  private readonly getConfig: () => PanelConfig;
  private readonly saveLibrary: SaveLibrary;
  private readonly onBroadcast: (msg: WsServerMessage) => void;
  private readonly pollIntervalMs: number;
  private readonly gracefulStopTimeoutMs: number;
  private readonly spawnFn: typeof spawn;
  private readonly bridgeBaseUrlOverride?: string;

  public readonly bridge: EngineBridgeClient;
  private readonly hostSampler = new HostMetricsSampler();

  private mode: EngineMode = 'stopped';
  private activeSaveId: string | null = null;
  private sessionId = '';
  private childProc: ChildProcess | null = null;
  private startedAt: string | null = null;
  private bridgeReachable = false;
  private bridgeState: string | null = null;
  private protocolVersion = 38;
  private lastError: string | null = null;

  private lastBridgeLogSeq = 0;
  private localLogSeq = 1;
  private playerLogOffset = 0;
  private playerLogPath = '';
  private stdoutStream: fs.WriteStream | null = null;

  private latestTelemetry: TelemetrySnapshot | null = null;
  private lastKnownPlayerKeys = new Set<string>();
  private sessionErrorCount = 0;
  private sessionWarnCount = 0;
  private lastMetaSyncAt = 0;
  private liveEngineSavePath: string | null = null;
  private preSessionExternalBackups = new Set<string>();
  private lastHealthDlcs: BridgeHealth['dlcs'];
  private recentBridgeLogKeys = new Map<string, number>();
  private stopInFlight: Promise<SupervisorStatus> | null = null;

  private pollTimer: NodeJS.Timeout | null = null;
  private pollInFlight = false;
  private worldgenTimer: NodeJS.Timeout | null = null;
  private worldgenStatus: WorldgenStatus = {
    active: false,
    saveId: null,
    phase: 'idle',
    progressPct: 0,
    currentStep: '',
    seed: null,
    attempt: 0,
    logs: [],
    updatedAt: Date.now(),
  };

  private cachedCatalog: CatalogData | null = null;

  constructor(opts: SupervisorOptions) {
    this.dataDir = opts.dataDir;
    this.getConfig = opts.getConfig;
    this.saveLibrary = opts.saveLibrary;
    this.onBroadcast = opts.onBroadcast;
    this.pollIntervalMs = opts.pollIntervalMs ?? 2000;
    this.gracefulStopTimeoutMs = opts.gracefulStopTimeoutMs ?? 45_000;
    this.spawnFn = opts.spawnProcess ?? spawn;
    this.bridgeBaseUrlOverride = opts.bridgeBaseUrlOverride;

    this.protocolVersion = this.getConfig().protocolVersion || 38;
    this.bridge = new EngineBridgeClient(() => {
      const cfg = this.getConfig();
      return {
        baseUrl: this.bridgeBaseUrlOverride || `http://127.0.0.1:${cfg.bridgePort}`,
        token: cfg.bridgeToken,
      };
    });

    this.loadCatalogCacheFromDisk();
  }

  public startBackgroundLoop(): void {
    if (this.pollTimer) return;
    this.pollTimer = setInterval(() => {
      void this.tick();
    }, this.pollIntervalMs);
    this.pollTimer.unref?.();
  }

  public stopBackgroundLoop(): void {
    if (this.pollTimer) {
      clearInterval(this.pollTimer);
      this.pollTimer = null;
    }
    if (this.worldgenTimer) {
      clearInterval(this.worldgenTimer);
      this.worldgenTimer = null;
    }
    this.closeStdoutArchive();
  }

  public getStatus(): SupervisorStatus {
    const cfg = this.getConfig();
    const activeMeta = this.activeSaveId ? this.saveLibrary.getSaveMeta(this.activeSaveId) : null;
    return {
      mode: this.mode,
      activeSaveId: this.activeSaveId,
      activeSaveName: activeMeta?.name ?? null,
      pid: this.childProc?.pid ?? null,
      startedAt: this.startedAt,
      bridgeReachable: this.bridgeReachable,
      bridgeState: this.bridgeState,
      protocolVersion: this.protocolVersion,
      gamePort: cfg.gamePort,
      tcpTransferPort: cfg.gamePort + 1,
      lanAddress: cfg.lanAddress,
      tailscaleAddress: cfg.tailscaleAddress,
      hostMetrics: this.hostSampler.sample(),
      worldgen: { ...this.worldgenStatus },
      lastError: this.lastError,
    };
  }

  public getLatestTelemetryForSave(saveId: string): TelemetrySnapshot | null {
    if (this.activeSaveId === saveId && this.latestTelemetry) {
      return this.latestTelemetry;
    }
    return this.saveLibrary.openDb(saveId).getLatestTelemetry();
  }

  public listSaveSummaries(): SaveSummary[] {
    const metas = this.saveLibrary.listSaveMetas();
    return metas.map((meta) => {
      const isActive = this.activeSaveId === meta.id;
      let runtimeState: SaveSummary['runtimeState'] = 'stopped';
      if (isActive) {
        if (this.mode === 'running') runtimeState = 'running';
        else if (this.mode === 'starting') runtimeState = 'starting';
        else if (this.mode === 'stopping') runtimeState = 'stopping';
        else if (this.mode === 'worldgen') runtimeState = 'worldgen';
      }

      const latest = isActive && this.latestTelemetry
        ? this.latestTelemetry
        : this.saveLibrary.openDb(meta.id).getLatestTelemetry();

      let saveFileBytes = 0;
      try {
        const abs = this.saveLibrary.getActiveSaveAbsolutePath(meta);
        if (abs && fs.existsSync(abs)) saveFileBytes = fs.statSync(abs).size;
      } catch {
        // ignore
      }

      let backupCount = 0;
      let checkpointCount = 0;
      try {
        const items = this.saveLibrary.listBackups(meta.id);
        for (const it of items) {
          if (it.kind === 'backup') backupCount++;
          else if (it.kind.startsWith('checkpoint')) checkpointCount++;
        }
      } catch {
        // ignore
      }

      return {
        ...meta,
        runtimeState,
        isActive,
        onlinePlayers: isActive ? (latest?.onlinePlayers ?? 0) : 0,
        lastFps: latest?.fps ?? null,
        lastWorkingSetMb: latest?.workingSetMb ?? null,
        errorCountSession: isActive ? this.sessionErrorCount : (latest?.errorCountSession ?? 0),
        warnCountSession: isActive ? this.sessionWarnCount : (latest?.warnCountSession ?? 0),
        saveFileBytes,
        backupCount,
        checkpointCount,
      };
    });
  }

  /**
   * Builds the exact dedicated_server.json schema consumed by Shared.ServerMode.DedicatedServerConfigData.
   */
  public writeDedicatedServerJson(opts: {
    mode: 'standby' | 'active';
    savePath?: string;
    serverName?: string;
    overrides?: SaveServerSettings;
  }): string {
    const cfg = this.getConfig();
    assertSafeRunHome(cfg.serverRunHome);
    fs.mkdirSync(cfg.serverRunHome, { recursive: true });

    const ov = opts.overrides || {};
    const payload = {
      SavePath: opts.mode === 'active' ? (opts.savePath || '') : '',
      AutoLoadLatestSave: false,
      AutoStartHost: opts.mode === 'active',
      Port: cfg.gamePort,
      MaxPlayers: ov.maxPlayers ?? cfg.defaultMaxPlayers ?? 8,
      ServerName: ov.serverName || opts.serverName || 'ONI Together Dedicated Server',
      Password: ov.password ?? '',
      ActiveFrameRate: ov.activeFrameRate ?? 64,
      IdleFrameRate: ov.idleFrameRate ?? 12,
      HotJoinEnabled: ov.hotJoinEnabled ?? true,
      HotJoinMaxBufferBytes: 24 * 1024 * 1024,
      HotJoinMaxSeconds: 180,
      SpeedPolicy: ov.speedPolicy ?? 'MinActiveRunning',
      LockedSpeed: ov.lockedSpeed ?? 0,
      AdminPlayerKeys: ov.adminPlayerKeys ?? [],
      AutoSaveIntervalMinutes: ov.autoSaveIntervalMinutes ?? 10,
      BackupIntervalMinutes: ov.backupIntervalMinutes ?? 30,
      BackupKeepCount: ov.backupKeepCount ?? 24,
      BandwidthCapBytesPerSecTotal: ov.bandwidthCapBytesPerSecTotal ?? 500 * 1024,
      TcpTransferMaxBytesPerSecond: ov.tcpTransferMaxBytesPerSecond ?? 384 * 1024,
      LoadingClientTimeoutSeconds: 390,
      ExternalAddress: cfg.tailscaleAddress || cfg.lanAddress || '',
      EnableHeadlessPatches: ov.enableHeadlessPatches ?? true,
    };

    const jsonPath = path.join(cfg.serverRunHome, 'dedicated_server.json');
    writeFileAtomic(jsonPath, JSON.stringify(payload, null, 2) + '\n');
    return jsonPath;
  }

  public async startSave(saveId: string, opts?: { switchIfRunning?: boolean }): Promise<SupervisorStatus> {
    const meta = this.saveLibrary.getSaveMeta(saveId);
    if (!meta) throw new Error(`存档 '${saveId}' 不存在`);

    if (this.activeSaveId === saveId && (this.mode === 'running' || this.mode === 'starting')) {
      return this.getStatus();
    }

    if (this.mode === 'worldgen') {
      throw new ConflictError('当前正在创建新世界，请等待创世完成后再切换存档');
    }

    if (this.activeSaveId && this.activeSaveId !== saveId && this.mode !== 'stopped') {
      if (!opts?.switchIfRunning) {
        const cur = this.saveLibrary.getSaveMeta(this.activeSaveId);
        throw new ConflictError(
          `存档「${cur?.name || this.activeSaveId}」正在运行中，确认要安全停服并切换到「${meta.name}」吗？`,
        );
      }
      await this.stopActiveServer('switch-save');
    } else if (this.mode === 'standby' && this.childProc) {
      await this.stopActiveServer('switch-from-standby');
    }

    const activeSavPath = this.saveLibrary.getActiveSaveAbsolutePath(meta);
    if (!activeSavPath || !fs.existsSync(activeSavPath)) {
      throw new Error(`存档文件不存在: ${activeSavPath || '(未设置 activeSaveRelPath)'}`);
    }

    this.writeDedicatedServerJson({
      mode: 'active',
      savePath: activeSavPath,
      serverName: meta.serverSettings?.serverName || meta.name,
      overrides: meta.serverSettings,
    });

    this.resetSessionState(saveId);
    this.snapshotExternalBackupFolders();
    this.liveEngineSavePath = activeSavPath;
    this.mode = 'starting';
    this.activeSaveId = saveId;
    this.startedAt = new Date().toISOString();
    this.lastError = null;

    meta.lastStartedAt = this.startedAt;
    this.saveLibrary.saveMeta(meta);
    this.saveLibrary.openDb(saveId).insertEvent({
      ts: Date.now(),
      kind: 'start',
      severity: 'info',
      summary: `启动专用服务器加载存档「${meta.name}」`,
      detail: { savePath: activeSavPath, port: this.getConfig().gamePort },
    });

    this.broadcastStatus();
    this.onBroadcast({ type: 'saves_changed', reason: 'save_starting' });

    // If an external/mock bridge is already reachable (e.g. integration tests or pre-launched engine),
    // instruct it to load this save directly instead of failing on missing OniMoono.exe.
    const alreadyUp = await this.probeBridgeHealth();
    if (alreadyUp && this.bridgeBaseUrlOverride) {
      await this.bridge.saveLoad(activeSavPath);
      this.mode = 'running';
      this.broadcastStatus();
      await this.tick();
      return this.getStatus();
    }

    this.launchEngineProcess(saveId);
    return this.getStatus();
  }

  public async ensureStandbyEngine(
    waitMs = 30_000,
    opts?: {
      preserveWorldgenForSaveId?: string;
      requireMainMenu?: boolean;
      serverName?: string;
      overrides?: SaveServerSettings;
    },
  ): Promise<boolean> {
    const initialHealth = await this.probeBridgeHealthDetailed();
    if (
      initialHealth?.ok &&
      (!opts?.requireMainMenu ||
        initialHealth.state === 'main_menu' ||
        Boolean(this.bridgeBaseUrlOverride))
    ) {
      return true;
    }

    const cfg = this.getConfig();
    if (!fs.existsSync(cfg.moonoExe)) {
      return false;
    }

    if (this.mode === 'running' || this.mode === 'starting') {
      throw new ConflictError('专用服务器正在运行存档，无法进入待机主菜单模式');
    }

    if (!this.childProc || this.childProc.exitCode !== null) {
      this.writeDedicatedServerJson({
        mode: 'standby',
        serverName: opts?.serverName,
        overrides: opts?.overrides,
      });
      if (opts?.preserveWorldgenForSaveId) {
        this.mode = 'worldgen';
        this.activeSaveId = opts.preserveWorldgenForSaveId;
      } else {
        this.mode = 'standby';
        this.activeSaveId = null;
      }
      this.startedAt = new Date().toISOString();
      this.lastError = null;
      this.launchEngineProcess(opts?.preserveWorldgenForSaveId ?? null);
      this.broadcastStatus();
    }

    const deadline = Date.now() + waitMs;
    while (Date.now() < deadline) {
      const h = await this.probeBridgeHealthDetailed();
      if (h?.ok && (!opts?.requireMainMenu || h.state === 'main_menu')) {
        return true;
      }
      if (!this.childProc || this.childProc.exitCode !== null) {
        return false;
      }
      await sleep(500);
    }
    return false;
  }

  public async stopActiveServer(reason = 'admin-stop'): Promise<SupervisorStatus> {
    if (this.stopInFlight) {
      return this.stopInFlight;
    }
    this.stopInFlight = this.doStopActiveServer(reason).finally(() => {
      this.stopInFlight = null;
    });
    return this.stopInFlight;
  }

  private async doStopActiveServer(reason: string): Promise<SupervisorStatus> {
    const stoppingSaveId = this.activeSaveId;
    if (this.mode === 'stopped' && !this.childProc && !this.bridgeReachable) {
      return this.getStatus();
    }

    this.mode = 'stopping';
    this.broadcastStatus();
    this.onBroadcast({ type: 'saves_changed', reason: 'save_stopping' });

    // Capture live save path before shutdown in case this was the first worldgen session
    if (stoppingSaveId) {
      try {
        const h = await this.bridge.health(1500);
        if (h.activeSavePath) this.liveEngineSavePath = h.activeSavePath;
      } catch {
        // best effort
      }
    }

    // 1. Graceful /stop via Bridge API, falling back to <run-home>/control/cmd.txt
    let sentViaBridge = false;
    try {
      await this.bridge.command('/stop', 5000);
      sentViaBridge = true;
    } catch {
      // Fallback to control/cmd.txt
      try {
        this.writeControlCmdFile('/stop');
      } catch {
        // best effort
      }
    }

    if (stoppingSaveId) {
      this.appendPanelLog(
        stoppingSaveId,
        'INFO',
        'Supervisor',
        `已发送安全停服指令 (${reason}, via=${sentViaBridge ? 'bridge' : 'cmd.txt'})`,
      );
    }

    // 2. Wait up to gracefulStopTimeoutMs (default 45s) for child process exit
    if (this.childProc && this.childProc.exitCode === null) {
      const exited = await this.waitForChildExit(this.childProc, this.gracefulStopTimeoutMs);
      if (!exited && this.childProc && this.childProc.exitCode === null) {
        if (stoppingSaveId) {
          this.appendPanelLog(stoppingSaveId, 'WARN', 'Supervisor', '等待安全退服超时，强制结束引擎进程');
        }
        try {
          this.childProc.kill('SIGTERM');
          const afterTerm = await this.waitForChildExit(this.childProc, 3000);
          if (!afterTerm && this.childProc.exitCode === null) {
            this.childProc.kill('SIGKILL');
          }
        } catch {
          // ignore
        }
      }
    }

    await this.finalizeStoppedSession(stoppingSaveId, reason, false);
    return this.getStatus();
  }

  public async getCatalog(): Promise<CatalogData> {
    if (await this.probeBridgeHealth()) {
      try {
        const live = await this.bridge.catalog(15_000, this.lastHealthDlcs);
        this.saveCatalogCache(live);
        return live;
      } catch {
        // fall through to cache
      }
    }
    if (this.cachedCatalog) {
      return this.cachedCatalog;
    }
    return createBuiltinFallbackCatalog();
  }

  public async refreshCatalog(): Promise<CatalogData> {
    let reachable = await this.probeBridgeHealth();
    if (!reachable && this.mode === 'stopped') {
      reachable = await this.ensureStandbyEngine(25_000);
    }
    if (!reachable) {
      throw new Error('游戏引擎桥接未在线且无法自动启动待机引擎（请检查 OniMoono.exe 路径配置）');
    }
    const live = await this.bridge.catalog(20_000, this.lastHealthDlcs);
    this.saveCatalogCache(live);
    return live;
  }

  public async previewWorld(req: PreviewRequest): Promise<PreviewResponse> {
    const catalog = await this.getCatalog();
    const isCoordinateParseOnly = Boolean(req.coordinate && req.coordinate.trim() && !req.clusterId);
    const { cleaned, conflictsCleared } = isCoordinateParseOnly
      ? { cleaned: undefined, conflictsCleared: [] }
      : resolveMixingConflicts(req.mixing, catalog);
    const normalizedReq: PreviewRequest = isCoordinateParseOnly
      ? { coordinate: req.coordinate, gameMode: req.gameMode, autoBootStandby: req.autoBootStandby }
      : { ...req, mixing: cleaned };

    let reachable = await this.probeBridgeHealth();
    if (!reachable && req.autoBootStandby !== false && this.mode === 'stopped') {
      try {
        reachable = await this.ensureStandbyEngine(25_000);
      } catch {
        reachable = false;
      }
    }

    if (reachable) {
      const livePreview = await this.bridge.preview(normalizedReq, 20_000);
      if (conflictsCleared.length > 0 && livePreview.conflictsCleared.length === 0) {
        livePreview.conflictsCleared = conflictsCleared;
      }
      return livePreview;
    }

    return buildOfflinePreview(normalizedReq, catalog);
  }

  public async createNewSave(req: WorldgenCreateRequest): Promise<{ save: SaveMeta; worldgen: WorldgenStatus }> {
    const colonyName = (req.colonyName || '').trim();
    if (!isValidColonyName(colonyName)) {
      throw new Error(
        `殖民地名称无效：长度须为 1-${MAX_COLONY_NAME_LENGTH} 个字符，仅允许中英文字符、数字、空格、连字符 (-) 和下划线 (_)`,
      );
    }

    if (this.mode === 'worldgen') {
      throw new ConflictError('当前已有创世任务正在执行，请等待完成');
    }

    if (this.activeSaveId && (this.mode === 'running' || this.mode === 'starting')) {
      if (!req.stopCurrentIfRunning) {
        const cur = this.saveLibrary.getSaveMeta(this.activeSaveId);
        throw new ConflictError(
          `当前存档「${cur?.name || this.activeSaveId}」正在运行中，创建新存档前需要先安全停服。确认停止当前存档并继续创世吗？`,
        );
      }
      await this.stopActiveServer('worldgen-create');
    }

    const catalog = await this.getCatalog();
    const cluster = catalog.clusters.find((c) => c.id === req.clusterId);
    const meta = this.saveLibrary.createSaveRecord({
      name: colonyName,
      notes: req.notes || '',
      clusterId: req.clusterId,
      clusterName: cluster?.name || req.clusterId,
      coordinate: req.coordinate || '',
      seed: typeof req.seed === 'number' ? req.seed : null,
      dlcs: cluster?.requiredDlcs || ['EXPANSION1_ID'],
      source: 'created',
      creationConfig: req as unknown as Record<string, unknown>,
      serverSettings: req.serverSettings || {},
    });

    this.resetSessionState(meta.id);
    this.snapshotExternalBackupFolders();
    this.activeSaveId = meta.id;
    this.mode = 'worldgen';
    this.worldgenStatus = {
      active: true,
      saveId: meta.id,
      phase: 'booting_standby',
      progressPct: 5,
      currentStep: '正在准备引擎待机主菜单环境...',
      seed: req.seed ?? null,
      attempt: 1,
      logs: [`[${new Date().toLocaleTimeString('zh-CN')}] 创建存档记录「${meta.name}」(${meta.id})`],
      updatedAt: Date.now(),
    };
    this.broadcastWorldgen();
    this.broadcastStatus();
    this.onBroadcast({ type: 'saves_changed', reason: 'worldgen_started' });

    try {
      const ready = await this.ensureStandbyEngine(35_000, {
        preserveWorldgenForSaveId: meta.id,
        requireMainMenu: !this.bridgeBaseUrlOverride,
        serverName: req.serverSettings?.serverName || colonyName,
        overrides: req.serverSettings,
      });
      if (!ready) {
        throw new Error('游戏引擎桥接未在线，且未能启动待机主菜单引擎（请确认 188 上的 OniMoono.exe 与游戏目录路径）');
      }

      // Restore worldgen tracking cleanly before calling bridge
      this.mode = 'worldgen';
      this.activeSaveId = meta.id;
      this.worldgenStatus = {
        ...this.worldgenStatus,
        phase: 'applying_config',
        progressPct: 12,
        currentStep: '正在应用星群、特质、混搭与联机配置...',
        logs: [...this.worldgenStatus.logs, '已连接游戏引擎主菜单桥接，正在下发创世配置...'],
        updatedAt: Date.now(),
      };
      this.broadcastWorldgen();

      const createRes = await this.bridge.worldgenCreate(req, this.getConfig().gamePort, 25_000);
      this.worldgenStatus = {
        ...createRes,
        saveId: meta.id,
        logs: [...this.worldgenStatus.logs, ...createRes.logs],
        updatedAt: Date.now(),
      };
      this.broadcastWorldgen();

      // Start polling GET /api/bridge/worldgen/status until completed or failed
      this.startWorldgenPolling(meta.id);

      return { save: meta, worldgen: { ...this.worldgenStatus } };
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      this.worldgenStatus = {
        ...this.worldgenStatus,
        active: false,
        phase: 'failed',
        error: msg,
        currentStep: `创世启动失败：${msg}`,
        updatedAt: Date.now(),
      };
      this.mode = this.childProc && this.childProc.exitCode === null ? 'standby' : 'stopped';
      this.activeSaveId = null;
      this.lastError = msg;

      // Remove empty orphan save directory if no .sav was ever created
      try {
        const latestMeta = this.saveLibrary.getSaveMeta(meta.id);
        if (latestMeta && !latestMeta.activeSaveRelPath) {
          this.saveLibrary.deleteSave(meta.id);
        }
      } catch {
        // best effort
      }

      this.broadcastWorldgen();
      this.broadcastStatus();
      this.onBroadcast({ type: 'saves_changed', reason: 'worldgen_failed' });
      throw err;
    }
  }

  public getWorldgenStatus(): WorldgenStatus {
    return { ...this.worldgenStatus };
  }

  public async executeCommand(rawCommand: string): Promise<{ ok: boolean; output: string; via: 'bridge' | 'cmd.txt' }> {
    const cmd = rawCommand.trim();
    if (!cmd) throw new Error('命令不能为空');

    // Normalize convenient aliases: /deop <target> -> /op remove <target>
    let effectiveCmd = cmd;
    const deopMatch = cmd.match(/^\/?deop\s+(.+)$/i);
    if (deopMatch) {
      effectiveCmd = `/op remove ${deopMatch[1].trim()}`;
    } else if (!effectiveCmd.startsWith('/')) {
      effectiveCmd = `/${effectiveCmd}`;
    }

    // Route /stop or /shutdown through stopActiveServer so supervisor transitions cleanly
    // through mode='stopping' and syncs first-session worldgen saves + Player.log!
    if (/^\/(stop|shutdown)$/i.test(effectiveCmd)) {
      await this.stopActiveServer('console-stop');
      return { ok: true, output: '已安全保存并关闭服务器', via: 'bridge' };
    }

    let ok = false;
    let output = '';
    let via: 'bridge' | 'cmd.txt' = 'bridge';

    try {
      const res = await this.bridge.command(effectiveCmd);
      ok = res.ok;
      output = res.output || res.error || (ok ? '命令已执行' : '命令执行失败');
    } catch (bridgeErr) {
      // Fallback to control/cmd.txt when process is running
      if (this.childProc && this.childProc.exitCode === null) {
        this.writeControlCmdFile(effectiveCmd);
        via = 'cmd.txt';
        ok = true;
        output = '桥接暂不可达，已通过 control/cmd.txt 投递命令';
      } else {
        throw new Error(`执行命令失败：引擎桥接不可达 (${(bridgeErr as Error).message})`);
      }
    }

    if (this.activeSaveId) {
      const db = this.saveLibrary.openDb(this.activeSaveId);
      db.insertEvent({
        ts: Date.now(),
        kind: effectiveCmd.toLowerCase().startsWith('/backup') ? 'backup' : 'command',
        severity: ok ? 'info' : 'warn',
        summary: `执行命令 ${effectiveCmd} => ${output.slice(0, 180)}`,
        detail: { command: effectiveCmd, output, via },
      });
      this.appendPanelLog(this.activeSaveId, ok ? 'CHAT' : 'WARN', 'Console', `${effectiveCmd} => ${output}`);

      // Sync live save & filtered external backup folder into per-save directory after /save or /backup
      const lowerCmd = effectiveCmd.toLowerCase();
      if (ok && (lowerCmd.startsWith('/backup') || lowerCmd.startsWith('/save'))) {
        await this.syncActiveSaveArtifacts(this.activeSaveId);
      }
    }

    return { ok, output, via };
  }

  public async syncActiveSaveArtifacts(saveId: string): Promise<void> {
    if (this.activeSaveId !== saveId) return;
    if (this.liveEngineSavePath) {
      try {
        await this.saveLibrary.syncLiveSaveIntoLibrary(saveId, this.liveEngineSavePath);
      } catch {
        // best effort
      }
    }
    this.saveLibrary.syncExternalBackupsIntoSave(
      saveId,
      path.join(this.getConfig().serverRunHome, 'backups'),
      { excludeFolderNames: this.preSessionExternalBackups },
    );
  }

  public notifyConfigChanged(): void {
    this.broadcastStatus();
  }

  public async triggerBackupForSave(saveId: string, tag?: string): Promise<{ ok: boolean; message: string }> {
    const meta = this.saveLibrary.getSaveMeta(saveId);
    if (!meta) throw new Error(`存档 '${saveId}' 不存在`);

    if (this.activeSaveId === saveId && this.mode === 'running') {
      const cmd = tag ? `/backup ${tag.trim()}` : '/backup';
      const res = await this.executeCommand(cmd);
      await this.syncActiveSaveArtifacts(saveId);
      return { ok: res.ok, message: res.output };
    }

    const item = this.saveLibrary.createOfflineBackup(saveId, tag);
    return {
      ok: true,
      message: `已创建离线备份 ${item.folderName} (${Math.round(item.sizeBytes / 1024)} KB)`,
    };
  }

  public async tick(): Promise<void> {
    if (this.pollInFlight) return;
    this.pollInFlight = true;
    try {
      const host = this.hostSampler.sample();
      const cfg = this.getConfig();
      const wasReachable = this.bridgeReachable;

      let healthOk = false;
      try {
        const h = await this.bridge.health(2000);
        healthOk = h.ok;
        this.bridgeReachable = true;
        this.bridgeState = h.state;
        if (h.protocolVersion > 0) this.protocolVersion = h.protocolVersion;
        if (h.dlcs && h.dlcs.length > 0) this.lastHealthDlcs = h.dlcs;
        if (h.activeSavePath && this.activeSaveId) this.liveEngineSavePath = h.activeSavePath;

        if (this.mode === 'starting' && (h.state === 'running' || h.state === 'in_game')) {
          this.mode = 'running';
          this.broadcastStatus();
          this.onBroadcast({ type: 'saves_changed', reason: 'save_running' });
        }
      } catch {
        this.bridgeReachable = false;
        this.bridgeState = null;
      }

      if (wasReachable !== this.bridgeReachable) {
        this.broadcastStatus();
      }

      if (!this.activeSaveId) return;
      const saveId = this.activeSaveId;
      const meta = this.saveLibrary.getSaveMeta(saveId);
      if (!meta) return;

      // 1. Fetch & store live telemetry when bridge is reachable and running/starting
      if (healthOk && (this.mode === 'running' || this.mode === 'starting')) {
        try {
          const snap = await this.bridge.telemetry(saveId, host, {
            protocolVersion: this.protocolVersion,
            maxPlayers: meta.serverSettings?.maxPlayers ?? cfg.defaultMaxPlayers ?? 8,
            errorCount: this.sessionErrorCount,
            warnCount: this.sessionWarnCount,
          });
          snap.errorCountSession = Math.max(snap.errorCountSession, this.sessionErrorCount);
          snap.warnCountSession = Math.max(snap.warnCountSession, this.sessionWarnCount);

          this.latestTelemetry = snap;
          if (this.mode === 'starting' && snap.state === 'running') {
            this.mode = 'running';
            this.broadcastStatus();
          }

          const db = this.saveLibrary.openDb(saveId);
          db.insertTelemetrySample(snap);
          this.trackPlayerJoinLeave(saveId, snap);

          // Update meta.json cycle/dupes at most every 30s
          const now = Date.now();
          if (now - this.lastMetaSyncAt > 30_000) {
            this.lastMetaSyncAt = now;
            if (snap.cycle > 0) meta.cycle = snap.cycle;
            if (snap.entities.dupes >= 0) meta.dupes = snap.entities.dupes;
            this.saveLibrary.saveMeta(meta);
          }

          this.onBroadcast({ type: 'telemetry', saveId, payload: snap });
        } catch {
          // bridge may still be loading scene
        }

        // 2. Pull structured Mod logs from bridge
        try {
          const { entries, nextSeq } = await this.bridge.recentLogs(
            this.lastBridgeLogSeq,
            200,
            this.sessionId,
          );
          if (nextSeq > this.lastBridgeLogSeq) this.lastBridgeLogSeq = nextSeq;
          if (entries.length > 0) {
            this.ingestLogEntries(saveId, entries);
          }
        } catch {
          // ignore transient log fetch errors
        }
      }

      // 3. Live tail of <run-home>/logs/Player.log
      this.tailPlayerLog(saveId);
    } finally {
      this.pollInFlight = false;
    }
  }

  private startWorldgenPolling(saveId: string): void {
    if (this.worldgenTimer) {
      clearInterval(this.worldgenTimer);
      this.worldgenTimer = null;
    }

    const pollOnce = async () => {
      try {
        const st = await this.bridge.worldgenStatus(5000);
        const mergedLogs = Array.from(new Set([...this.worldgenStatus.logs, ...st.logs])).slice(-200);
        this.worldgenStatus = {
          ...st,
          saveId,
          logs: mergedLogs,
          updatedAt: Date.now(),
        };
        this.broadcastWorldgen();

        if (st.phase === 'completed') {
          if (this.worldgenTimer) {
            clearInterval(this.worldgenTimer);
            this.worldgenTimer = null;
          }
          await this.finalizeWorldgenSuccess(saveId, st);
        } else if (st.phase === 'failed') {
          if (this.worldgenTimer) {
            clearInterval(this.worldgenTimer);
            this.worldgenTimer = null;
          }
          this.mode = 'standby';
          this.activeSaveId = null;
          this.lastError = st.error || '世界生成失败';
          this.saveLibrary.openDb(saveId).insertEvent({
            ts: Date.now(),
            kind: 'worldgen',
            severity: 'error',
            summary: `创世失败: ${this.lastError}`,
          });
          this.broadcastStatus();
          this.onBroadcast({ type: 'saves_changed', reason: 'worldgen_failed' });
        }
      } catch (err) {
        // Keep polling while engine might be heavily busy during worldgen
        this.worldgenStatus = {
          ...this.worldgenStatus,
          logs: [...this.worldgenStatus.logs, `轮询创世状态等待中: ${(err as Error).message}`].slice(-200),
          updatedAt: Date.now(),
        };
        this.broadcastWorldgen();
      }
    };

    this.worldgenTimer = setInterval(() => {
      void pollOnce();
    }, 1500);
    this.worldgenTimer.unref?.();
    void pollOnce();
  }

  private async finalizeWorldgenSuccess(saveId: string, st: WorldgenStatus): Promise<void> {
    let meta = this.saveLibrary.getSaveMeta(saveId);
    if (!meta) return;

    let engineSavPath = '';
    if (st.savePath && fs.existsSync(st.savePath)) {
      engineSavPath = st.savePath;
    } else {
      // Fallback: discover newest .sav written inside <run-home> save_files directories
      const runHome = this.getConfig().serverRunHome;
      const scanRoots = [
        path.join(runHome, 'Documents', 'Klei', 'OxygenNotIncluded', 'save_files'),
        path.join(runHome, 'save_files'),
      ];
      let newestSav = '';
      let newestMtime = 0;
      const walkFind = (dir: string) => {
        if (!fs.existsSync(dir)) return;
        for (const ent of fs.readdirSync(dir, { withFileTypes: true })) {
          const full = path.join(dir, ent.name);
          if (ent.isDirectory()) {
            const lower = ent.name.toLowerCase();
            if (lower === 'oni_together_checkpoints' || lower === 'backups') continue;
            walkFind(full);
          } else if (ent.isFile() && ent.name.toLowerCase().endsWith('.sav') && !ent.name.toLowerCase().endsWith('.tmp.sav')) {
            const m = fs.statSync(full).mtimeMs;
            if (m > newestMtime) {
              newestMtime = m;
              newestSav = full;
            }
          }
        }
      };
      for (const r of scanRoots) walkFind(r);
      engineSavPath = newestSav;
    }

    if (engineSavPath && fs.existsSync(engineSavPath)) {
      this.liveEngineSavePath = engineSavPath;
      const saveFilesDir = this.saveLibrary.getSaveFilesDir(saveId);
      const colonyFolder = sanitizeFolderName(meta.name, 'Colony');
      const targetColonyDir = path.join(saveFilesDir, colonyFolder);
      fs.mkdirSync(targetColonyDir, { recursive: true });
      const targetSav = path.join(targetColonyDir, path.basename(engineSavPath));
      if (path.resolve(engineSavPath).toLowerCase() !== path.resolve(targetSav).toLowerCase()) {
        await this.saveLibrary.syncLiveSaveIntoLibrary(saveId, engineSavPath);
        meta = this.saveLibrary.getSaveMeta(saveId) || meta;
      } else {
        meta.activeSaveRelPath = path.relative(saveFilesDir, targetSav).replace(/\\/g, '/');
        try {
          const header = await parseOniSaveHeaderFromFile(targetSav);
          meta.cycle = Math.max(1, header.numberOfCycles || 1);
          meta.dupes = Math.max(0, header.numberOfDuplicants || 3);
          if (header.clusterId) meta.clusterId = header.clusterId;
          if (header.dlcIds.length > 0) meta.dlcs = header.dlcIds;
          if (header.colonyGuid) meta.colonyGuid = header.colonyGuid;
        } catch {
          // ignore if header unreadable
        }
      }
    }

    if (typeof st.seed === 'number') meta.seed = st.seed;
    if (st.coordinate) meta.coordinate = st.coordinate;
    meta.lastStartedAt = new Date().toISOString();
    this.saveLibrary.saveMeta(meta);

    this.saveLibrary.openDb(saveId).insertEvent({
      ts: Date.now(),
      kind: 'worldgen',
      severity: 'info',
      summary: `新宇宙「${meta.name}」创世完成并已启动联机主机（种子 ${meta.seed ?? '-'}）`,
      detail: { savePath: meta.activeSaveRelPath, attempt: st.attempt },
    });

    this.mode = 'running';
    this.activeSaveId = saveId;
    this.startedAt = meta.lastStartedAt;
    this.worldgenStatus = {
      ...this.worldgenStatus,
      active: false,
      phase: 'completed',
      progressPct: 100,
      currentStep: '创世完成，联机服务器已上线！',
      updatedAt: Date.now(),
    };
    this.broadcastWorldgen();
    this.broadcastStatus();
    this.onBroadcast({ type: 'saves_changed', reason: 'worldgen_completed' });
  }

  private launchEngineProcess(saveId: string | null): void {
    const cfg = this.getConfig();
    assertSafeRunHome(cfg.serverRunHome);
    fs.mkdirSync(cfg.serverRunHome, { recursive: true });
    fs.mkdirSync(path.join(cfg.serverRunHome, 'logs'), { recursive: true });

    if (!fs.existsSync(cfg.moonoExe)) {
      const msg = `找不到 OniMoono.exe: ${cfg.moonoExe}`;
      this.mode = 'error';
      this.lastError = msg;
      this.activeSaveId = null;
      this.broadcastStatus();
      throw new Error(msg);
    }

    const args = [
      '--dedicated-server',
      '--run-home',
      cfg.serverRunHome,
      '--game',
      cfg.gameDir,
      '--gc',
      cfg.gcMode || 'low-memory',
    ];

    const env: NodeJS.ProcessEnv = {
      ...process.env,
      ONI_TOGETHER_DEDICATED: '1',
      ONI_MOONO_DEDICATED: '1',
      ONI_DEDICATED_RUN_HOME: cfg.serverRunHome,
      ONI_TOGETHER_WEB_BRIDGE_PORT: String(cfg.bridgePort),
      ONI_TOGETHER_WEB_BRIDGE_TOKEN: cfg.bridgeToken,
    };

    const child = this.spawnFn(cfg.moonoExe, args, {
      cwd: cfg.serverRunHome,
      env,
      stdio: ['ignore', 'pipe', 'pipe'],
      windowsHide: true,
    });
    this.childProc = child;

    if (saveId) {
      const stdoutArchivePath = path.join(this.saveLibrary.getLogsDir(saveId), `stdout_${this.sessionId}.log`);
      fs.mkdirSync(path.dirname(stdoutArchivePath), { recursive: true });
      this.stdoutStream = fs.createWriteStream(stdoutArchivePath, { flags: 'a' });
    }

    let stdoutRemainder = '';
    child.stdout?.on('data', (chunk: Buffer) => {
      const text = chunk.toString('utf8');
      this.stdoutStream?.write(text);
      if (!this.activeSaveId) return;
      stdoutRemainder += text;
      const lines = stdoutRemainder.split(/\r?\n/);
      stdoutRemainder = lines.pop() || '';
      if (lines.length > 0) {
        const normalized = normalizeRawLogLines(lines, 'stdout', this.sessionId, this.localLogSeq);
        this.localLogSeq += normalized.length;
        this.ingestLogEntries(this.activeSaveId, normalized);
      }
    });

    let stderrRemainder = '';
    child.stderr?.on('data', (chunk: Buffer) => {
      const text = chunk.toString('utf8');
      this.stdoutStream?.write(text);
      if (!this.activeSaveId) return;
      stderrRemainder += text;
      const lines = stderrRemainder.split(/\r?\n/);
      stderrRemainder = lines.pop() || '';
      if (lines.length > 0) {
        const normalized = normalizeRawLogLines(lines, 'stderr', this.sessionId, this.localLogSeq);
        this.localLogSeq += normalized.length;
        this.ingestLogEntries(this.activeSaveId, normalized);
      }
    });

    child.on('error', (err) => {
      this.lastError = `启动引擎失败: ${err.message}`;
      this.mode = 'error';
      if (this.activeSaveId) {
        this.appendPanelLog(this.activeSaveId, 'ERROR', 'Supervisor', this.lastError);
      }
      this.broadcastStatus();
    });

    child.on('exit', (code, signal) => {
      const expectedStop = this.mode === 'stopping';
      const crashed = !expectedStop && code !== 0;
      const exitedSaveId = this.activeSaveId;
      this.childProc = null;
      if (!expectedStop) {
        void this.finalizeStoppedSession(
          exitedSaveId,
          crashed ? `unexpected-exit(code=${code},signal=${signal})` : 'process-exited',
          crashed,
        );
      }
    });
  }

  private async finalizeStoppedSession(saveId: string | null, reason: string, crashed: boolean): Promise<void> {
    this.closeStdoutArchive();

    if (saveId) {
      this.tailPlayerLog(saveId, true);
      const cfg = this.getConfig();

      // CRITICAL: Reverse-sync live engine save path back into saves/<saveId>/save_files/
      // (prevents first-session worldgen progress & checkpoints written under <run-home> from being lost!)
      if (this.liveEngineSavePath) {
        try {
          await this.saveLibrary.syncLiveSaveIntoLibrary(saveId, this.liveEngineSavePath);
        } catch {
          // best effort
        }
      }

      // Archive verbatim Player.log into saves/<saveId>/logs/player_<sessionId>.log
      const liveLogs = [
        path.join(cfg.serverRunHome, 'AppData', 'LocalLow', 'Klei', 'Oxygen Not Included', 'Player.log'),
        path.join(cfg.serverRunHome, 'logs', 'Player.log'),
        path.join(cfg.serverRunHome, 'Player.log'),
      ];
      for (const src of liveLogs) {
        if (fs.existsSync(src)) {
          try {
            const dst = path.join(this.saveLibrary.getLogsDir(saveId), `player_${this.sessionId || Date.now()}.log`);
            fs.copyFileSync(src, dst);
          } catch {
            // best effort
          }
          break;
        }
      }

      // Sync ONLY backups belonging to this save created by DedicatedBackupScheduler
      this.saveLibrary.syncExternalBackupsIntoSave(
        saveId,
        path.join(cfg.serverRunHome, 'backups'),
        { excludeFolderNames: this.preSessionExternalBackups },
      );

      const meta = this.saveLibrary.getSaveMeta(saveId);
      if (meta) {
        meta.lastStoppedAt = new Date().toISOString();
        if (this.latestTelemetry?.cycle) meta.cycle = this.latestTelemetry.cycle;
        if (this.latestTelemetry?.entities?.dupes !== undefined) meta.dupes = this.latestTelemetry.entities.dupes;
        this.saveLibrary.saveMeta(meta);
      }

      this.saveLibrary.openDb(saveId).insertEvent({
        ts: Date.now(),
        kind: crashed ? 'crash' : 'stop',
        severity: crashed ? 'error' : 'info',
        summary: crashed ? `服务器异常退出 (${reason})` : `服务器已安全停止 (${reason})`,
      });
    }

    this.mode = 'stopped';
    this.activeSaveId = null;
    this.startedAt = null;
    this.bridgeReachable = false;
    this.bridgeState = null;
    this.latestTelemetry = null;
    this.liveEngineSavePath = null;
    this.preSessionExternalBackups.clear();
    this.recentBridgeLogKeys.clear();
    this.lastKnownPlayerKeys.clear();
    if (crashed) {
      this.lastError = `引擎异常退出: ${reason}`;
    }

    this.broadcastStatus();
    this.onBroadcast({ type: 'saves_changed', reason: crashed ? 'save_crashed' : 'save_stopped' });
  }

  private trackPlayerJoinLeave(saveId: string, snap: TelemetrySnapshot): void {
    const currentKeys = new Map<string, string>();
    for (const p of snap.players) {
      const key = p.playerKey || p.connId || p.name;
      currentKeys.set(key, p.name);
    }

    const db = this.saveLibrary.openDb(saveId);
    for (const [k, name] of currentKeys.entries()) {
      if (!this.lastKnownPlayerKeys.has(k)) {
        db.insertEvent({
          ts: snap.ts,
          kind: 'join',
          severity: 'info',
          summary: `玩家「${name}」加入了服务器`,
          detail: { playerKey: k, name },
        });
      }
    }
    for (const k of this.lastKnownPlayerKeys) {
      if (!currentKeys.has(k)) {
        db.insertEvent({
          ts: snap.ts,
          kind: 'leave',
          severity: 'info',
          summary: `玩家 (${k}) 离开了服务器`,
          detail: { playerKey: k },
        });
      }
    }
    this.lastKnownPlayerKeys = new Set(currentKeys.keys());
  }

  private tailPlayerLog(saveId: string, flushPartial = false): void {
    const cfg = this.getConfig();
    const candidates = [
      path.join(cfg.serverRunHome, 'AppData', 'LocalLow', 'Klei', 'Oxygen Not Included', 'Player.log'),
      path.join(cfg.serverRunHome, 'logs', 'Player.log'),
      path.join(cfg.serverRunHome, 'Player.log'),
    ];
    const found = candidates.find((p) => fs.existsSync(p));
    if (!found) return;

    if (this.playerLogPath !== found) {
      this.playerLogPath = found;
      this.playerLogOffset = 0;
    }

    try {
      const stat = fs.statSync(found);
      if (stat.size < this.playerLogOffset) {
        // Log rotated/truncated
        this.playerLogOffset = 0;
      }
      if (stat.size === this.playerLogOffset) return;

      const maxChunk = 512 * 1024;
      const bytesToRead = Math.min(stat.size - this.playerLogOffset, maxChunk);
      const buf = Buffer.alloc(bytesToRead);
      const fd = fs.openSync(found, 'r');
      let bytesRead = 0;
      try {
        bytesRead = fs.readSync(fd, buf, 0, bytesToRead, this.playerLogOffset);
      } finally {
        fs.closeSync(fd);
      }
      if (bytesRead <= 0) return;

      let sliceEnd = bytesRead;
      if (!flushPartial) {
        const lastNewline = buf.lastIndexOf(0x0a, bytesRead - 1);
        if (lastNewline >= 0) {
          sliceEnd = lastNewline + 1;
        } else if (bytesRead < maxChunk) {
          // Incomplete trailing line still being written by Unity -> wait for newline
          return;
        }
      }

      this.playerLogOffset += sliceEnd;
      const lines = buf.subarray(0, sliceEnd).toString('utf8').split(/\r?\n/);
      const normalized = normalizeRawLogLines(lines, 'player_log', this.sessionId, this.localLogSeq);
      this.localLogSeq += normalized.length;
      if (normalized.length > 0) {
        this.ingestLogEntries(saveId, normalized);
      }
    } catch {
      // ignore transient read lock
    }
  }

  private ingestLogEntries(saveId: string, entries: LogEntry[]): void {
    if (entries.length === 0) return;

    const now = Date.now();
    // Prune stale bridge dedupe keys (> 12s)
    if (this.recentBridgeLogKeys.size > 256) {
      for (const [k, ts] of this.recentBridgeLogKeys.entries()) {
        if (now - ts > 12_000) this.recentBridgeLogKeys.delete(k);
      }
    }

    const deduped: LogEntry[] = [];
    for (const e of entries) {
      const stripped = e.message.replace(/^(?:-\[ERROR\]\s*|\[[^\]]{1,48}\]\s*)+/i, '').trim();
      const normKey = stripped || e.message.trim();
      if (e.source === 'bridge') {
        if (normKey) this.recentBridgeLogKeys.set(normKey, now);
        deduped.push(e);
      } else if (e.source === 'player_log' || e.source === 'stdout' || e.source === 'stderr') {
        const prevTs = normKey ? this.recentBridgeLogKeys.get(normKey) : undefined;
        if (prevTs !== undefined && now - prevTs <= 12_000) {
          continue; // Already captured with structured metadata via DedicatedLogBuffer bridge
        }
        deduped.push(e);
      } else {
        deduped.push(e);
      }
    }

    if (deduped.length === 0) return;

    for (const e of deduped) {
      if (e.level === 'ERROR') this.sessionErrorCount++;
      else if (e.level === 'WARN') this.sessionWarnCount++;
    }

    const db = this.saveLibrary.openDb(saveId);
    const inserted = db.insertLogs(deduped);

    // Append to per-save logs/structured.jsonl
    try {
      const jsonlPath = path.join(this.saveLibrary.getLogsDir(saveId), 'structured.jsonl');
      fs.mkdirSync(path.dirname(jsonlPath), { recursive: true });
      const chunk = inserted.map((e) => JSON.stringify(e)).join('\n') + '\n';
      fs.appendFileSync(jsonlPath, chunk, 'utf8');
    } catch {
      // best effort
    }

    this.onBroadcast({ type: 'logs', saveId, payload: inserted });
  }

  private appendPanelLog(saveId: string, level: LogEntry['level'], tag: string, message: string): void {
    const entry: LogEntry = {
      ts: Date.now(),
      sessionId: this.sessionId || 'panel',
      seq: this.localLogSeq++,
      level,
      tag,
      source: 'panel',
      message,
    };
    this.ingestLogEntries(saveId, [entry]);
  }

  private writeControlCmdFile(commandLine: string): void {
    const cfg = this.getConfig();
    const controlDir = path.join(cfg.serverRunHome, 'control');
    fs.mkdirSync(controlDir, { recursive: true });
    writeFileAtomic(path.join(controlDir, 'cmd.txt'), `${commandLine.trim()}\n`);
  }

  private async probeBridgeHealthDetailed(): Promise<BridgeHealth | null> {
    try {
      const h = await this.bridge.health(2000);
      this.bridgeReachable = h.ok;
      this.bridgeState = h.state;
      if (h.protocolVersion > 0) this.protocolVersion = h.protocolVersion;
      if (h.dlcs && h.dlcs.length > 0) this.lastHealthDlcs = h.dlcs;
      if (h.activeSavePath && this.activeSaveId) this.liveEngineSavePath = h.activeSavePath;
      return h;
    } catch {
      this.bridgeReachable = false;
      this.bridgeState = null;
      return null;
    }
  }

  private async probeBridgeHealth(): Promise<boolean> {
    const h = await this.probeBridgeHealthDetailed();
    return Boolean(h?.ok);
  }

  private snapshotExternalBackupFolders(): void {
    this.preSessionExternalBackups.clear();
    try {
      const backupsDir = path.join(this.getConfig().serverRunHome, 'backups');
      if (!fs.existsSync(backupsDir)) return;
      for (const ent of fs.readdirSync(backupsDir, { withFileTypes: true })) {
        if (ent.isDirectory()) this.preSessionExternalBackups.add(ent.name);
      }
    } catch {
      // best effort
    }
  }

  private resetSessionState(saveId: string): void {
    this.sessionId = `${Date.now()}_${crypto.randomBytes(3).toString('hex')}`;
    this.lastBridgeLogSeq = 0;
    this.localLogSeq = 1;
    this.playerLogOffset = 0;
    this.playerLogPath = '';
    this.latestTelemetry = null;
    this.liveEngineSavePath = null;
    this.recentBridgeLogKeys.clear();
    this.lastKnownPlayerKeys.clear();
    this.sessionErrorCount = 0;
    this.sessionWarnCount = 0;
    this.lastMetaSyncAt = 0;
    this.closeStdoutArchive();
    this.saveLibrary.openDb(saveId);
  }

  private closeStdoutArchive(): void {
    if (this.stdoutStream) {
      try {
        this.stdoutStream.end();
      } catch {
        // ignore
      }
      this.stdoutStream = null;
    }
  }

  private waitForChildExit(proc: ChildProcess, timeoutMs: number): Promise<boolean> {
    if (proc.exitCode !== null) return Promise.resolve(true);
    return new Promise<boolean>((resolve) => {
      const timer = setTimeout(() => {
        proc.off('exit', onExit);
        resolve(false);
      }, timeoutMs);
      const onExit = () => {
        clearTimeout(timer);
        resolve(true);
      };
      proc.once('exit', onExit);
    });
  }

  private loadCatalogCacheFromDisk(): void {
    const cachePath = path.join(this.dataDir, 'catalog_cache.json');
    if (!fs.existsSync(cachePath)) return;
    try {
      const parsed = JSON.parse(fs.readFileSync(cachePath, 'utf8')) as CatalogData;
      if (parsed && Array.isArray(parsed.clusters) && parsed.clusters.length > 0) {
        this.cachedCatalog = { ...parsed, source: 'cached' };
      }
    } catch {
      // ignore invalid cache
    }
  }

  private saveCatalogCache(catalog: CatalogData): void {
    this.cachedCatalog = { ...catalog, source: 'engine_live' };
    try {
      const cachePath = path.join(this.dataDir, 'catalog_cache.json');
      writeFileAtomic(cachePath, JSON.stringify({ ...catalog, source: 'cached' }, null, 2) + '\n');
    } catch {
      // best effort
    }
  }

  private broadcastStatus(): void {
    this.onBroadcast({ type: 'status', payload: this.getStatus() });
  }

  private broadcastWorldgen(): void {
    this.onBroadcast({ type: 'worldgen', payload: { ...this.worldgenStatus } });
  }
}

function sleep(ms: number): Promise<void> {
  return new Promise((resolve) => setTimeout(resolve, ms));
}
