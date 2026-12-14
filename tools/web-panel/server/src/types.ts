export type LogLevel = 'ERROR' | 'WARN' | 'INFO' | 'SYNC' | 'NET' | 'CHAT' | 'ENGINE';

export type EngineMode = 'stopped' | 'standby' | 'starting' | 'running' | 'stopping' | 'worldgen' | 'error';

export interface PanelConfig {
  host: string;
  port: number;
  passwordSalt: string;
  passwordHash: string;
  passwordVersion: number;
  sessionSecret: string;
  sessionTtlHours: number;
  moonoExe: string;
  gameDir: string;
  serverRunHome: string;
  gamePort: number;
  bridgePort: number;
  bridgeToken: string;
  defaultMaxPlayers: number;
  lanAddress: string;
  tailscaleAddress: string;
  protocolVersion: number;
  gcMode: string;
}

export interface PublicPanelConfig {
  host: string;
  port: number;
  sessionTtlHours: number;
  moonoExe: string;
  gameDir: string;
  serverRunHome: string;
  gamePort: number;
  bridgePort: number;
  defaultMaxPlayers: number;
  lanAddress: string;
  tailscaleAddress: string;
  protocolVersion: number;
  gcMode: string;
  dataDir: string;
  hasInitialPasswordFile: boolean;
}

export interface SaveServerSettings {
  serverName?: string;
  maxPlayers?: number;
  password?: string;
  activeFrameRate?: number;
  idleFrameRate?: number;
  speedPolicy?: 'MinActiveRunning' | 'Free' | 'Locked';
  lockedSpeed?: number;
  autoSaveIntervalMinutes?: number;
  backupIntervalMinutes?: number;
  backupKeepCount?: number;
  hotJoinEnabled?: boolean;
  bandwidthCapBytesPerSecTotal?: number;
  tcpTransferMaxBytesPerSecond?: number;
  enableHeadlessPatches?: boolean;
  adminPlayerKeys?: string[];
}

export interface SaveMeta {
  id: string;
  name: string;
  notes: string;
  clusterId: string;
  clusterName: string;
  coordinate: string;
  seed: number | null;
  cycle: number;
  dupes: number;
  dlcs: string[];
  source: 'created' | 'imported';
  createdAt: string;
  lastStartedAt: string | null;
  lastStoppedAt: string | null;
  creationConfig?: Record<string, unknown> | null;
  activeSaveRelPath: string;
  colonyGuid?: string;
  sandboxEnabled?: boolean;
  worldTraits?: string[];
  saveVersion?: string;
  serverSettings: SaveServerSettings;
}

export interface SaveSummary extends SaveMeta {
  runtimeState: 'running' | 'starting' | 'stopping' | 'worldgen' | 'stopped';
  isActive: boolean;
  onlinePlayers: number;
  lastFps: number | null;
  lastWorkingSetMb: number | null;
  errorCountSession: number;
  warnCountSession: number;
  saveFileBytes: number;
  backupCount: number;
  checkpointCount: number;
}

export interface BackupItem {
  relPath: string;
  fileName: string;
  kind: 'active' | 'autosave' | 'backup' | 'checkpoint_auto' | 'checkpoint_manual' | 'checkpoint_prereload' | 'checkpoint';
  sizeBytes: number;
  mtimeIso: string;
  folderName?: string;
  cycle?: number;
  cyclePercent?: number;
  tag?: string;
  worlds?: Array<{
    worldId: number;
    worldName: string;
    ownerName: string;
    activeCycle: number;
    activeCyclePercent: number;
    isPaused: boolean;
  }>;
}

export interface TelemetryPlayer {
  connId: string;
  playerKey: string;
  name: string;
  pingMs: number;
  packetLossPct: number;
  txKbps: number;
  rxKbps: number;
  viewingWorldId: number | null;
  viewingWorldName: string;
  homeWorldId: number | null;
  homeWorldName: string;
  isOp: boolean;
  speedVote: number | null;
  connectedSeconds: number;
  state: string;
}

export interface TelemetryWorld {
  worldId: number;
  name: string;
  worldType: string;
  isModuleInterior: boolean;
  isDiscovered: boolean;
  ownerKey: string;
  ownerName: string;
  status: 'running' | 'paused' | 'frozen' | 'rocket';
  isPaused: boolean;
  localCycle: number;
  localCyclePercent: number;
  dupes: number;
  critters: number;
  plantsHealthy: number;
  plantsWilting: number;
  buildings: number;
  pickupables: number;
}

export interface TelemetryNetworkBreakdown {
  txKbps: number;
  rxKbps: number;
  cellDeltaKbps: number;
  oxySyncKbps: number;
  animKbps: number;
  conduitKbps: number;
  storageKbps: number;
  choresKbps: number;
  commandsKbps: number;
}

export interface TelemetrySyncHealth {
  storageMismatches: number;
  storageBackoffs: number;
  oxySyncDirtyQueue: number;
  pendingCommands: number;
  hotJoinSessions: number;
}

export interface TelemetryEntities {
  dupes: number;
  critters: number;
  plantsTotal: number;
  plantsHealthy: number;
  plantsWilting: number;
  buildings: number;
  pickupables: number;
  rockets: number;
}

export interface HostMetricsSnapshot {
  ts: number;
  cpuPct: number;
  ramPct: number;
  ramUsedMb: number;
  ramTotalMb: number;
  loadAvg1m: number;
  uptimeSec: number;
}

export interface TelemetrySnapshot {
  ts: number;
  saveId: string | null;
  state: string;
  colonyName: string;
  protocolVersion: number;
  uptimeSec: number;
  cycle: number;
  cyclePercent: number;
  effectiveSpeed: number;
  speedLimiter: string;
  globalPaused: boolean;
  fps: number;
  targetFps: number;
  activeTickRate: number;
  frameMsAvg: number;
  frameMsP95: number;
  sim200Ms: number;
  workingSetMb: number;
  managedHeapMb: number;
  gcGen0: number;
  gcGen1: number;
  gcGen2: number;
  hostCpuPct: number;
  hostRamPct: number;
  hostRamUsedMb: number;
  hostRamTotalMb: number;
  onlinePlayers: number;
  maxPlayers: number;
  activeWorlds: number;
  pausedWorlds: number;
  errorCountSession: number;
  warnCountSession: number;
  network: TelemetryNetworkBreakdown;
  syncHealth: TelemetrySyncHealth;
  entities: TelemetryEntities;
  players: TelemetryPlayer[];
  worlds: TelemetryWorld[];
}

export interface LogEntry {
  id?: number;
  ts: number;
  sessionId: string;
  seq: number;
  level: LogLevel;
  tag: string;
  source: 'bridge' | 'player_log' | 'stdout' | 'stderr' | 'panel';
  message: string;
  detail?: string;
}

export interface EventRecord {
  id?: number;
  ts: number;
  kind: 'start' | 'stop' | 'crash' | 'join' | 'leave' | 'backup' | 'restore' | 'error' | 'command' | 'worldgen';
  severity: 'info' | 'warn' | 'error';
  summary: string;
  detail?: Record<string, unknown>;
}

export interface MetricsSeriesPoint {
  ts: number;
  fps: number;
  targetFps: number;
  frameMsAvg: number;
  frameMsP95: number;
  sim200Ms: number;
  workingSetMb: number;
  managedHeapMb: number;
  hostCpuPct: number;
  hostRamPct: number;
  onlinePlayers: number;
  netTxKbps: number;
  netRxKbps: number;
  netCellDeltaKbps: number;
  netOxySyncKbps: number;
  netAnimKbps: number;
  netConduitKbps: number;
  netStorageKbps: number;
  netChoresKbps: number;
  netCommandsKbps: number;
  storageMismatch: number;
  storageBackoff: number;
  oxySyncDirty: number;
  plantsWilting: number;
  activeWorlds: number;
  pausedWorlds: number;
  cycle: number;
}

export interface CatalogDlcInfo {
  id: string;
  name: string;
  shortName: string;
  installed: boolean;
  enabled: boolean;
}

export interface CatalogCluster {
  id: string;
  prefix: string;
  name: string;
  description: string;
  category: 'shared_universe' | 'spaced_out' | 'classic' | 'base_special';
  difficulty: number;
  planetCount: number;
  homeCount: number;
  startStyle?: 'moonlet' | 'classic' | 'mixed';
  scale?: 'standard' | 'large_classic' | 'large';
  requiredDlcs: string[];
  forbiddenDlcs?: string[];
  memoryHint?: string;
  genTimeHint?: string;
  worlds?: Array<{
    worldId: string;
    name: string;
    role: 'start' | 'home' | 'outer';
    sizeLabel: string;
    ringRange: string;
    biome?: string;
    dlcId?: string;
  }>;
}

export interface CatalogStoryTrait {
  id: string;
  name: string;
  description: string;
  defaultState: 'Off' | 'Guaranteed';
}

export interface CatalogMixingOption {
  id: string;
  group: 'dlc' | 'subworld' | 'world';
  name: string;
  description: string;
  dlcId?: string;
  levels: Array<{ id: string; label: string; description?: string }>;
  defaultLevel: string;
  conflictsWith?: string[];
}

export interface CatalogGameSetting {
  id: string;
  name: string;
  description: string;
  category: 'survival' | 'world' | 'advanced';
  defaultSurvival: string;
  defaultNoSweat: string;
  levels: Array<{ id: string; label: string; description?: string }>;
}

export interface CatalogData {
  source: 'engine_live' | 'cached' | 'builtin_fallback';
  fetchedAt: string;
  gameVersion?: string;
  protocolVersion?: number;
  dlcs: CatalogDlcInfo[];
  clusters: CatalogCluster[];
  storyTraits: CatalogStoryTrait[];
  mixingOptions: CatalogMixingOption[];
  gameSettings: CatalogGameSetting[];
}

export interface PreviewTrait {
  id: string;
  name: string;
  description: string;
  color: string;
}

export interface PreviewPlanet {
  index: number;
  worldId: string;
  name: string;
  role: 'start' | 'home' | 'outer';
  sizeLabel: string;
  width: number;
  height: number;
  ringMin: number;
  ringMax: number;
  traits: PreviewTrait[];
  meteorSeasons: string[];
  biomes: string[];
  geyserHints?: string[];
  mixingApplied: string[];
  dlcId?: string;
}

export interface PreviewRequest {
  clusterId?: string;
  seed?: number;
  coordinate?: string;
  gameMode?: 'survival' | 'no_sweat';
  storyTraits?: Record<string, string>;
  mixing?: Record<string, string>;
  gameSettings?: Record<string, string>;
  autoBootStandby?: boolean;
}

export interface PreviewResponse {
  source: 'engine_live' | 'offline_estimate';
  clusterId: string;
  clusterName: string;
  seed: number;
  coordinate: string;
  fixedCoordinate?: number;
  appliedQualitySettings?: Record<string, string>;
  appliedStorySettings?: Record<string, string>;
  appliedMixingSettings?: Record<string, string>;
  conflictsCleared: Array<{ optionId: string; reason: string }>;
  planets: PreviewPlanet[];
  warnings: string[];
}

export interface WorldgenCreateRequest {
  colonyName: string;
  notes?: string;
  clusterId: string;
  seed?: number;
  coordinate?: string;
  gameMode?: 'survival' | 'no_sweat';
  storyTraits?: Record<string, string>;
  mixing?: Record<string, string>;
  gameSettings?: Record<string, string>;
  sharedUniverse?: {
    perWorldImmigration: boolean;
    perPlayerResearch: boolean;
    perPlayerSchedules: boolean;
    podMail: boolean;
    podMailTransitCycles: number;
    singleWorldPause: boolean;
  };
  serverSettings?: SaveServerSettings;
  stopCurrentIfRunning?: boolean;
}

export interface WorldgenStatus {
  active: boolean;
  saveId: string | null;
  phase:
    | 'idle'
    | 'booting_standby'
    | 'applying_config'
    | 'generating'
    | 'retrying_seed'
    | 'embarking'
    | 'starting_host'
    | 'completed'
    | 'failed';
  progressPct: number;
  currentStep: string;
  seed: number | null;
  attempt: number;
  coordinate?: string;
  savePath?: string;
  error?: string;
  logs: string[];
  updatedAt: number;
}

export interface SupervisorStatus {
  mode: EngineMode;
  activeSaveId: string | null;
  activeSaveName: string | null;
  pid: number | null;
  startedAt: string | null;
  bridgeReachable: boolean;
  bridgeState: string | null;
  protocolVersion: number;
  gamePort: number;
  tcpTransferPort: number;
  lanAddress: string;
  tailscaleAddress: string;
  hostMetrics: HostMetricsSnapshot;
  worldgen: WorldgenStatus;
  lastError: string | null;
}

export type WsServerMessage =
  | { type: 'status'; payload: SupervisorStatus }
  | { type: 'telemetry'; saveId: string; payload: TelemetrySnapshot }
  | { type: 'logs'; saveId: string; payload: LogEntry[] }
  | { type: 'worldgen'; payload: WorldgenStatus }
  | { type: 'saves_changed'; reason: string };
