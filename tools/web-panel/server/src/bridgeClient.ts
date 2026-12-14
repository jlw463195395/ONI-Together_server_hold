import type {
  CatalogCluster,
  CatalogData,
  CatalogGameSetting,
  CatalogMixingOption,
  CatalogStoryTrait,
  HostMetricsSnapshot,
  LogEntry,
  PreviewPlanet,
  PreviewRequest,
  PreviewResponse,
  PreviewTrait,
  TelemetryPlayer,
  TelemetrySnapshot,
  TelemetryWorld,
  WorldgenCreateRequest,
  WorldgenStatus,
} from './types.js';
import { DEFAULT_DLCS } from './defaultCatalog.js';
import { normalizeBridgeLogEntry } from './logNormalizer.js';

export interface BridgeHealth {
  ok: boolean;
  state: string;
  protocolVersion: number;
  gameVersion?: string;
  activeSavePath?: string;
  colonyName?: string;
  dlcs?: Array<{ id: string; name: string; enabled: boolean }>;
}

export interface BridgeCommandResult {
  ok: boolean;
  command: string;
  output: string;
  error?: string;
}

/** One sync snapshot tag on the dedicated server (GET /api/bridge/snapshots). */
export interface SnapshotSummary {
  tag: string;
  createdUtc: string;
  phase: string;
  result: string;
  summary: string[];
  clients: Array<{ id: string; name: string; ready: boolean; captured: boolean; uploaded: boolean; failed: string | null }>;
  files: Array<{ name: string; bytes: number }>;
}

export interface SnapshotList {
  root: string;
  running: string;
  snapshots: SnapshotSummary[];
}

/** Normalizes the bridge's snapshot list (tolerates missing status files and PascalCase keys). */
export function normalizeSnapshotList(raw: Record<string, unknown>): SnapshotList {
  const list = getProp<unknown[]>(raw, 'snapshots', 'Snapshots') || [];
  const snapshots: SnapshotSummary[] = [];
  for (const item of list) {
    if (!item || typeof item !== 'object') continue;
    const rec = item as Record<string, unknown>;
    const status = (getProp<Record<string, unknown>>(rec, 'status', 'Status') || {}) as Record<string, unknown>;
    const clientsRaw = getProp<unknown[]>(status, 'clients', 'Clients') || [];
    const filesRaw = getProp<unknown[]>(rec, 'files', 'Files') || [];
    snapshots.push({
      tag: str(rec, '', 'tag', 'Tag'),
      createdUtc: str(rec, '', 'createdUtc', 'CreatedUtc'),
      phase: str(status, 'unknown', 'phase', 'Phase'),
      result: str(status, '', 'result', 'Result'),
      summary: str(rec, '', 'summary', 'Summary')
        .split(/\r?\n/)
        .map((l) => l.trim())
        .filter((l) => l.length > 0),
      clients: clientsRaw
        .filter((c): c is Record<string, unknown> => Boolean(c) && typeof c === 'object')
        .map((c) => ({
          id: str(c, '', 'id', 'Id'),
          name: str(c, '', 'name', 'Name'),
          ready: bool(c, false, 'ready', 'Ready'),
          captured: bool(c, false, 'captured', 'Captured'),
          uploaded: bool(c, false, 'uploaded', 'Uploaded'),
          failed: str(c, '', 'failed', 'Failed') || null,
        })),
      files: filesRaw
        .filter((f): f is Record<string, unknown> => Boolean(f) && typeof f === 'object')
        .map((f) => ({ name: str(f, '', 'name', 'Name'), bytes: num(f, 0, 'bytes', 'Bytes') })),
    });
  }
  return { root: str(raw, '', 'root', 'Root'), running: str(raw, 'idle', 'running', 'Running'), snapshots };
}

function getProp<T>(obj: Record<string, unknown> | undefined | null, ...keys: string[]): T | undefined {
  if (!obj || typeof obj !== 'object') return undefined;
  for (const k of keys) {
    if (Object.prototype.hasOwnProperty.call(obj, k) && obj[k] !== undefined && obj[k] !== null) {
      return obj[k] as T;
    }
  }
  return undefined;
}

function num(obj: Record<string, unknown> | undefined | null, fallback: number, ...keys: string[]): number {
  const v = getProp<unknown>(obj, ...keys);
  if (typeof v === 'number' && Number.isFinite(v)) return v;
  if (typeof v === 'string' && v.trim() !== '') {
    const parsed = Number(v);
    if (Number.isFinite(parsed)) return parsed;
  }
  return fallback;
}

function str(obj: Record<string, unknown> | undefined | null, fallback: string, ...keys: string[]): string {
  const v = getProp<unknown>(obj, ...keys);
  return v !== undefined && v !== null ? String(v) : fallback;
}

function bool(obj: Record<string, unknown> | undefined | null, fallback: boolean, ...keys: string[]): boolean {
  const v = getProp<unknown>(obj, ...keys);
  if (typeof v === 'boolean') return v;
  if (typeof v === 'number') return v !== 0;
  if (typeof v === 'string') return v.toLowerCase() === 'true' || v === '1';
  return fallback;
}

function normalizeColorHex(raw: string | undefined, fallback = '#38bdf8'): string {
  if (!raw || !raw.trim()) return fallback;
  const cleaned = raw.trim().replace(/^#/, '');
  if (/^[0-9a-fA-F]{6}$/.test(cleaned)) return `#${cleaned}`;
  if (/^[0-9a-fA-F]{8}$/.test(cleaned)) return `#${cleaned.slice(0, 6)}`;
  return fallback;
}

function mapClusterCategory(rawCategory: string, isShared: boolean): CatalogCluster['category'] {
  if (isShared) return 'shared_universe';
  const low = rawCategory.toLowerCase();
  if (low === 'shared_universe') return 'shared_universe';
  if (low === 'spacedoutstyle' || low === 'spaced_out') return 'spaced_out';
  if (low === 'spacedoutvanillastyle' || low === 'classic') return 'classic';
  return 'base_special';
}

function mapGameModeToBridge(mode?: string): string {
  if (!mode) return 'Survival';
  return mode.toLowerCase().includes('no') ? 'NoSweat' : 'Survival';
}

function inferSettingCategory(id: string): CatalogGameSetting['category'] {
  const low = id.toLowerCase();
  if (low.includes('sandbox') || low.includes('fastworker') || low.includes('cloud')) return 'advanced';
  if (low.includes('meteor') || low.includes('radiation') || low.includes('teleport') || low.includes('carepackage') || low.includes('demolior')) {
    return 'world';
  }
  return 'survival';
}

export class EngineBridgeClient {
  private readonly getEndpoint: () => { baseUrl: string; token: string };

  constructor(getEndpoint: () => { baseUrl: string; token: string }) {
    this.getEndpoint = getEndpoint;
  }

  private async requestJson<T>(
    method: 'GET' | 'POST',
    routePath: string,
    body?: unknown,
    timeoutMs = 8000,
  ): Promise<T> {
    const { baseUrl, token } = this.getEndpoint();
    const url = `${baseUrl.replace(/\/+$/, '')}${routePath}`;
    const controller = new AbortController();
    const timer = setTimeout(() => controller.abort(), timeoutMs);

    try {
      const headers: Record<string, string> = {
        Accept: 'application/json',
      };
      if (token) {
        headers.Authorization = `Bearer ${token}`;
        headers['X-Bridge-Token'] = token;
      }
      if (body !== undefined) {
        headers['Content-Type'] = 'application/json';
      }

      const res = await fetch(url, {
        method,
        headers,
        body: body !== undefined ? JSON.stringify(body) : undefined,
        signal: controller.signal,
      });

      const contentLength = Number(res.headers.get('content-length') || '0');
      if (Number.isFinite(contentLength) && contentLength > 8 * 1024 * 1024) {
        throw new Error(`Bridge response too large (${contentLength} bytes)`);
      }

      const text = await res.text();
      if (text.length > 8 * 1024 * 1024) {
        throw new Error(`Bridge response exceeded 8 MB cap (${text.length} chars)`);
      }
      let parsed: unknown = {};
      if (text.trim()) {
        try {
          parsed = JSON.parse(text);
        } catch {
          parsed = { raw: text };
        }
      }

      if (!res.ok) {
        const msg =
          (parsed && typeof parsed === 'object'
            ? str(parsed as Record<string, unknown>, '', 'error', 'Error', 'message', 'Message')
            : '') || `Bridge HTTP ${res.status}`;
        throw new Error(msg);
      }

      return parsed as T;
    } finally {
      clearTimeout(timer);
    }
  }

  public async health(timeoutMs = 2500): Promise<BridgeHealth> {
    const raw = await this.requestJson<Record<string, unknown>>('GET', '/api/bridge/health', undefined, timeoutMs);
    const dlcsRaw = getProp<Array<Record<string, unknown>>>(raw, 'dlcs', 'Dlcs');
    return {
      ok: bool(raw, true, 'ok', 'Ok', 'healthy', 'Healthy'),
      state: str(raw, 'unknown', 'state', 'State', 'scene', 'Scene'),
      protocolVersion: num(raw, 32, 'protocolVersion', 'ProtocolVersion'),
      gameVersion: str(raw, '', 'gameVersion', 'GameVersion', 'gameBuild', 'GameBuild') || undefined,
      activeSavePath: str(raw, '', 'activeSavePath', 'ActiveSavePath', 'savePath', 'SavePath') || undefined,
      colonyName: str(raw, '', 'colonyName', 'ColonyName', 'colony', 'Colony') || undefined,
      dlcs: Array.isArray(dlcsRaw)
        ? dlcsRaw.map((d) => ({
            id: str(d, '', 'id', 'Id'),
            name: str(d, '', 'name', 'Name'),
            enabled: bool(d, true, 'enabled', 'Enabled'),
          }))
        : undefined,
    };
  }

  public async catalog(
    timeoutMs = 15000,
    healthDlcs?: Array<{ id: string; name: string; enabled: boolean }>,
  ): Promise<CatalogData> {
    const raw = await this.requestJson<Record<string, unknown>>('GET', '/api/bridge/catalog', undefined, timeoutMs);
    if (getProp<boolean>(raw, 'ok') === false) {
      throw new Error(str(raw, 'bridge_catalog_failed', 'error', 'Error'));
    }

    const clustersRaw = getProp<unknown[]>(raw, 'clusters', 'Clusters') || [];
    const clusters: CatalogCluster[] = clustersRaw.map((item) => {
      const c = (item || {}) as Record<string, unknown>;
      const id = str(c, '', 'id', 'Id');
      const isShared = bool(c, id.toLowerCase().includes('onitogethershareduniverse'), 'isSharedUniverse', 'IsSharedUniverse');
      const worldsRaw = getProp<unknown[]>(c, 'worlds', 'Worlds');
      return {
        id,
        prefix: str(c, '', 'coordinatePrefix', 'CoordinatePrefix', 'prefix', 'Prefix'),
        name: str(c, id, 'name', 'Name'),
        description: str(c, '', 'description', 'Description'),
        category: mapClusterCategory(str(c, '', 'category', 'Category'), isShared),
        difficulty: Math.max(1, Math.min(5, num(c, 2, 'difficulty', 'Difficulty'))),
        planetCount: num(c, Array.isArray(worldsRaw) ? worldsRaw.length : 1, 'worldCount', 'WorldCount', 'planetCount', 'PlanetCount'),
        homeCount: Math.max(1, num(c, 1, 'homeCount', 'HomeCount')),
        requiredDlcs: (getProp<string[]>(c, 'requiredDlcIds', 'RequiredDlcIds', 'requiredDlcs', 'RequiredDlcs') || []).map(String),
        forbiddenDlcs: (getProp<string[]>(c, 'forbiddenDlcIds', 'ForbiddenDlcIds', 'forbiddenDlcs', 'ForbiddenDlcs') || []).map(String),
        memoryHint: str(c, '', 'memoryHint', 'MemoryHint') || undefined,
        genTimeHint: str(c, '', 'genTimeHint', 'GenTimeHint') || undefined,
        worlds: Array.isArray(worldsRaw)
          ? worldsRaw.map((wItem, idx) => {
              const w = (wItem || {}) as Record<string, unknown>;
              const loc = str(w, '', 'locationType', 'LocationType').toLowerCase();
              const isHome = bool(w, false, 'isClaimableHome', 'IsClaimableHome');
              const role: 'start' | 'home' | 'outer' =
                loc === 'startworld' || idx === 0
                  ? 'start'
                  : isHome
                    ? 'home'
                    : (str(w, 'outer', 'role', 'Role') as 'start' | 'home' | 'outer');
              const width = num(w, 160, 'width', 'Width');
              const height = num(w, 274, 'height', 'Height');
              const rMin = num(w, 0, 'ringsMin', 'RingsMin', 'ringMin');
              const rMax = num(w, rMin, 'ringsMax', 'RingsMax', 'ringMax');
              return {
                worldId: str(w, `world_${idx}`, 'worldId', 'WorldId'),
                name: str(w, `星球 #${idx + 1}`, 'name', 'Name'),
                role,
                sizeLabel: str(w, `${width}×${height}`, 'sizeLabel', 'SizeLabel'),
                ringRange: str(w, rMin === rMax ? `环 ${rMin}` : `环 ${rMin}-${rMax}`, 'ringRange', 'RingRange'),
                biome: str(w, '', 'biome', 'Biome', 'worldType', 'WorldType') || undefined,
                dlcId: str(w, '', 'dlcId', 'DlcId') || undefined,
              };
            })
          : undefined,
      };
    });

    const storiesRaw = getProp<unknown[]>(raw, 'storyTraits', 'StoryTraits') || [];
    const storyTraits: CatalogStoryTrait[] = storiesRaw.map((item) => {
      const s = (item || {}) as Record<string, unknown>;
      const defState = str(s, 'Off', 'defaultState', 'DefaultState');
      return {
        id: str(s, '', 'id', 'Id'),
        name: str(s, str(s, '', 'id', 'Id'), 'name', 'Name'),
        description: str(s, '', 'description', 'Description'),
        defaultState: defState.toLowerCase() === 'guaranteed' ? 'Guaranteed' : 'Off',
      };
    });

    const mixRaw = getProp<unknown[]>(raw, 'mixingSettings', 'MixingSettings', 'mixingOptions', 'MixingOptions') || [];
    const mixingOptions: CatalogMixingOption[] = mixRaw.map((item) => {
      const m = (item || {}) as Record<string, unknown>;
      const rawKind = str(m, 'subworld', 'kind', 'Kind', 'group', 'Group').toLowerCase();
      const group: CatalogMixingOption['group'] =
        rawKind === 'dlc' ? 'dlc' : rawKind === 'world' ? 'world' : 'subworld';
      const levelsRaw = getProp<unknown[]>(m, 'levels', 'Levels') || [];
      return {
        id: str(m, '', 'id', 'Id'),
        group,
        name: str(m, str(m, '', 'id', 'Id'), 'name', 'Name'),
        description: str(m, '', 'description', 'Description'),
        dlcId: str(m, '', 'requiredDlcId', 'RequiredDlcId', 'dlcId', 'DlcId') || undefined,
        defaultLevel: str(m, 'Disabled', 'defaultLevel', 'DefaultLevel'),
        conflictsWith: getProp<string[]>(m, 'conflictsWith', 'ConflictsWith'),
        levels: levelsRaw.map((lItem) => {
          const l = (lItem || {}) as Record<string, unknown>;
          return {
            id: str(l, '', 'id', 'Id'),
            label: str(l, str(l, '', 'id', 'Id'), 'label', 'Label', 'name', 'Name'),
            description: str(l, '', 'description', 'Description') || undefined,
          };
        }),
      };
    });

    const settingsRaw = getProp<unknown[]>(raw, 'qualitySettings', 'QualitySettings', 'gameSettings', 'GameSettings') || [];
    const gameSettings: CatalogGameSetting[] = settingsRaw.map((item) => {
      const g = (item || {}) as Record<string, unknown>;
      const id = str(g, '', 'id', 'Id');
      const levelsRaw = getProp<unknown[]>(g, 'levels', 'Levels') || [];
      return {
        id,
        name: str(g, id, 'name', 'Name'),
        description: str(g, '', 'description', 'Description'),
        category: (str(g, '', 'category', 'Category') as CatalogGameSetting['category']) || inferSettingCategory(id),
        defaultSurvival: str(g, 'Default', 'defaultSurvival', 'DefaultSurvival', 'defaultLevel', 'DefaultLevel'),
        defaultNoSweat: str(g, 'Default', 'defaultNoSweat', 'DefaultNoSweat', 'nosweatDefaultLevel', 'NosweatDefaultLevel'),
        levels: levelsRaw.map((lItem) => {
          const l = (lItem || {}) as Record<string, unknown>;
          return {
            id: str(l, '', 'id', 'Id'),
            label: str(l, str(l, '', 'id', 'Id'), 'label', 'Label', 'name', 'Name'),
            description: str(l, '', 'description', 'Description') || undefined,
          };
        }),
      };
    });

    const dlcsRaw = getProp<CatalogData['dlcs']>(raw, 'dlcs', 'Dlcs');
    const resolvedDlcs: CatalogData['dlcs'] =
      Array.isArray(dlcsRaw) && dlcsRaw.length > 0
        ? dlcsRaw
        : Array.isArray(healthDlcs) && healthDlcs.length > 0
          ? healthDlcs.map((d) => {
              const def = DEFAULT_DLCS.find((x) => x.id === d.id);
              return {
                id: d.id,
                name: d.name || def?.name || d.id,
                shortName: def?.shortName || d.name || d.id,
                installed: d.enabled,
                enabled: d.enabled,
              };
            })
          : DEFAULT_DLCS;
    return {
      source: 'engine_live',
      fetchedAt: str(raw, new Date().toISOString(), 'generatedAtUtc', 'fetchedAt'),
      gameVersion: str(raw, '', 'gameVersion', 'GameVersion', 'gameBuild', 'GameBuild') || undefined,
      protocolVersion: num(raw, 32, 'protocolVersion', 'ProtocolVersion'),
      dlcs: resolvedDlcs,
      clusters,
      storyTraits,
      mixingOptions,
      gameSettings,
    };
  }

  public async preview(req: PreviewRequest, timeoutMs = 15000): Promise<PreviewResponse> {
    // Match DedicatedWebBridge.PreviewRequestDto exact field names.
    // When parsing a pasted coordinate alone (clusterId omitted), omit seed/settings overrides
    // so DedicatedWebBridge.HandlePreview decodes the coordinate verbatim without overwriting it!
    const wireBody: Record<string, unknown> = {
      gameMode: mapGameModeToBridge(req.gameMode),
    };
    if (req.coordinate && req.coordinate.trim()) wireBody.coordinate = req.coordinate.trim();
    if (req.clusterId) wireBody.clusterId = req.clusterId;
    if (typeof req.seed === 'number' && Number.isFinite(req.seed)) wireBody.seed = req.seed;
    if (req.gameSettings) wireBody.qualitySettings = req.gameSettings;
    if (req.storyTraits) wireBody.storySettings = req.storyTraits;
    if (req.mixing) wireBody.mixingSettings = req.mixing;

    const raw = await this.requestJson<Record<string, unknown>>('POST', '/api/bridge/preview', wireBody, timeoutMs);
    if (getProp<boolean>(raw, 'ok') === false) {
      throw new Error(str(raw, 'preview_failed', 'error', 'Error'));
    }

    const planetsRaw = getProp<unknown[]>(raw, 'worlds', 'Worlds', 'planets', 'Planets') || [];
    const planets: PreviewPlanet[] = planetsRaw.map((item, idx) => {
      const p = (item || {}) as Record<string, unknown>;
      const width = num(p, 160, 'width', 'Width');
      const height = num(p, 274, 'height', 'Height');
      const loc = str(p, '', 'locationType', 'LocationType').toLowerCase();
      const isHome = bool(p, false, 'isClaimableHome', 'IsClaimableHome');
      const explicitRole = str(p, '', 'role', 'Role') as PreviewPlanet['role'] | '';
      const role: PreviewPlanet['role'] =
        explicitRole || (loc === 'startworld' || idx === 0 ? 'start' : isHome ? 'home' : 'outer');

      const mapTrait = (t: unknown): PreviewTrait => {
        const tr = (t || {}) as Record<string, unknown>;
        return {
          id: str(tr, '', 'id', 'Id'),
          name: str(tr, str(tr, '特质', 'id', 'Id'), 'name', 'Name'),
          description: str(tr, '', 'description', 'Description'),
          color: normalizeColorHex(str(tr, '', 'colorHex', 'ColorHex', 'color', 'Color'), '#38bdf8'),
        };
      };

      const directTraits = getProp<unknown[]>(p, 'traits', 'Traits');
      const randomTraits = getProp<unknown[]>(p, 'randomTraits', 'RandomTraits') || [];
      const fixedTraits = getProp<unknown[]>(p, 'fixedTraits', 'FixedTraits') || [];
      const traits: PreviewTrait[] = Array.isArray(directTraits)
        ? directTraits.map(mapTrait)
        : [...randomTraits.map(mapTrait), ...fixedTraits.map(mapTrait)];

      const seasonsRaw = getProp<unknown[]>(p, 'meteorSeasons', 'MeteorSeasons', 'seasons', 'Seasons') || [];
      const meteorSeasons = seasonsRaw
        .map((s) => (typeof s === 'string' ? s : str(s as Record<string, unknown>, '', 'name', 'Name', 'id', 'Id')))
        .filter(Boolean);

      const mixingRaw = getProp<unknown[]>(p, 'mixingApplied', 'MixingApplied', 'mixingNotes', 'MixingNotes') || [];
      const mixingApplied = mixingRaw.map(String).filter(Boolean);

      return {
        index: num(p, idx, 'index', 'Index'),
        worldId: str(p, `world_${idx}`, 'worldId', 'WorldId', 'id', 'Id'),
        name: str(p, `星球 #${idx + 1}`, 'name', 'Name', 'displayName', 'DisplayName'),
        role,
        sizeLabel: str(p, `${width}×${height}`, 'sizeLabel', 'SizeLabel'),
        width,
        height,
        ringMin: num(p, 0, 'ringsMin', 'RingsMin', 'ringMin', 'RingMin'),
        ringMax: num(p, 0, 'ringsMax', 'RingsMax', 'ringMax', 'RingMax'),
        traits,
        meteorSeasons,
        biomes: (getProp<string[]>(p, 'biomes', 'Biomes') || []).map(String),
        geyserHints: (getProp<string[]>(p, 'geyserHints', 'GeyserHints') || []).map(String),
        mixingApplied,
        dlcId: str(p, '', 'dlcId', 'DlcId') || undefined,
      };
    });

    const invalidMixingRaw = getProp<unknown[]>(raw, 'invalidMixingRemoved', 'InvalidMixingRemoved');
    const explicitConflicts = getProp<PreviewResponse['conflictsCleared']>(raw, 'conflictsCleared', 'ConflictsCleared');
    const conflictsCleared: PreviewResponse['conflictsCleared'] =
      Array.isArray(explicitConflicts) && explicitConflicts.length > 0
        ? explicitConflicts
        : Array.isArray(invalidMixingRaw)
          ? invalidMixingRaw.map((id) => ({
              optionId: String(id),
              reason: `混搭选项「${String(id)}」与当前星群或 DLC 规则冲突，已由游戏引擎自动禁用`,
            }))
          : [];

    const toStringMap = (v: unknown): Record<string, string> | undefined => {
      if (!v || typeof v !== 'object' || Array.isArray(v)) return undefined;
      const out: Record<string, string> = {};
      for (const [k, val] of Object.entries(v as Record<string, unknown>)) {
        if (val !== undefined && val !== null) out[k] = String(val);
      }
      return out;
    };

    return {
      source: 'engine_live',
      clusterId: str(raw, req.clusterId || '', 'clusterId', 'ClusterId'),
      clusterName: str(raw, req.clusterId || '', 'clusterName', 'ClusterName'),
      seed: num(raw, req.seed ?? 0, 'seed', 'Seed'),
      coordinate: str(raw, req.coordinate || '', 'coordinate', 'Coordinate'),
      fixedCoordinate: getProp<number>(raw, 'fixedCoordinate', 'FixedCoordinate'),
      appliedQualitySettings: toStringMap(getProp(raw, 'appliedQualitySettings', 'AppliedQualitySettings')),
      appliedStorySettings: toStringMap(getProp(raw, 'appliedStorySettings', 'AppliedStorySettings')),
      appliedMixingSettings: toStringMap(getProp(raw, 'appliedMixingSettings', 'AppliedMixingSettings')),
      conflictsCleared,
      planets,
      warnings: (getProp<string[]>(raw, 'warnings', 'Warnings') || []).map(String),
    };
  }

  public async worldgenCreate(
    req: WorldgenCreateRequest,
    port?: number,
    timeoutMs = 20000,
  ): Promise<WorldgenStatus> {
    // Match DedicatedWebBridge.WorldGenCreateRequestDto exact field names
    const wireBody = {
      colonyName: req.colonyName,
      clusterId: req.clusterId,
      seed: req.seed,
      coordinate: req.coordinate || undefined,
      gameMode: mapGameModeToBridge(req.gameMode),
      qualitySettings: req.gameSettings,
      storySettings: req.storyTraits,
      mixingSettings: req.mixing,
      sharedUniverse: req.sharedUniverse
        ? {
            perWorldImmigration: req.sharedUniverse.perWorldImmigration,
            perPlayerResearch: req.sharedUniverse.perPlayerResearch,
            perPlayerSchedules: req.sharedUniverse.perPlayerSchedules,
            perWorldPause: req.sharedUniverse.singleWorldPause,
            podMail: req.sharedUniverse.podMail,
            podMailTransitCycles: req.sharedUniverse.podMailTransitCycles,
          }
        : undefined,
      port: port,
      maxPlayers: req.serverSettings?.maxPlayers,
    };

    const raw = await this.requestJson<Record<string, unknown>>('POST', '/api/bridge/worldgen/create', wireBody, timeoutMs);
    if (getProp<boolean>(raw, 'ok') === false || getProp<boolean>(raw, 'started') === false) {
      throw new Error(str(raw, 'worldgen_create_rejected', 'error', 'Error'));
    }
    return this.normalizeWorldgenStatus(raw, req.seed ?? null);
  }

  public async worldgenStatus(timeoutMs = 5000): Promise<WorldgenStatus> {
    const raw = await this.requestJson<Record<string, unknown>>('GET', '/api/bridge/worldgen/status', undefined, timeoutMs);
    return this.normalizeWorldgenStatus(raw);
  }

  public async saveLoad(
    savePath: string,
    opts?: { port?: number; maxPlayers?: number; autoStartHost?: boolean },
    timeoutMs = 15000,
  ): Promise<{ ok: boolean; message: string }> {
    const raw = await this.requestJson<Record<string, unknown>>(
      'POST',
      '/api/bridge/save/load',
      {
        savePath,
        port: opts?.port,
        maxPlayers: opts?.maxPlayers,
        autoStartHost: opts?.autoStartHost ?? true,
      },
      timeoutMs,
    );
    const ok = bool(raw, true, 'ok', 'Ok', 'accepted', 'Accepted');
    if (!ok) {
      throw new Error(str(raw, 'save_load_failed', 'error', 'Error'));
    }
    return {
      ok,
      message: str(raw, '已发送读档指令', 'message', 'Message', 'state', 'State'),
    };
  }

  public async telemetry(
    saveId: string | null,
    host: HostMetricsSnapshot,
    defaults: { protocolVersion: number; maxPlayers: number; errorCount: number; warnCount: number },
    timeoutMs = 4000,
  ): Promise<TelemetrySnapshot> {
    const raw = await this.requestJson<Record<string, unknown>>('GET', '/api/bridge/telemetry', undefined, timeoutMs);
    // DedicatedWebBridge.cs nests engine metrics inside raw.engine; also support flat shape cleanly!
    const eng = getProp<Record<string, unknown>>(raw, 'engine', 'Engine') || raw;
    const netRaw = getProp<Record<string, unknown>>(raw, 'network', 'Network') || {};
    const syncRaw = getProp<Record<string, unknown>>(raw, 'sync', 'Sync', 'syncHealth', 'SyncHealth') || {};
    const censusRaw = getProp<Record<string, unknown>>(raw, 'census', 'Census', 'entities', 'Entities') || {};
    const playersRaw = getProp<unknown[]>(raw, 'players', 'Players') || [];
    const worldsRaw = getProp<unknown[]>(raw, 'worlds', 'Worlds') || [];

    const worlds: TelemetryWorld[] = worldsRaw.map((item, idx) => {
      const w = (item || {}) as Record<string, unknown>;
      const isRocket = bool(w, false, 'isRocketInterior', 'IsRocketInterior', 'isModuleInterior', 'IsModuleInterior');
      const pauseState = str(w, '', 'pauseState', 'PauseState', 'status', 'Status').toLowerCase();
      const isPaused =
        pauseState !== ''
          ? pauseState !== 'running'
          : bool(w, false, 'isPaused', 'IsPaused');
      const status: TelemetryWorld['status'] = isRocket
        ? 'rocket'
        : pauseState === 'offline' || pauseState === 'frozen'
          ? 'frozen'
          : isPaused
            ? 'paused'
            : 'running';

      const plantsTotal = num(w, -1, 'plantsTotal', 'PlantsTotal');
      const plantsWilting = num(w, 0, 'plantsWilting', 'PlantsWilting');
      const plantsHealthy =
        num(w, -1, 'plantsHealthy', 'PlantsHealthy') >= 0
          ? num(w, 0, 'plantsHealthy', 'PlantsHealthy')
          : Math.max(0, (plantsTotal >= 0 ? plantsTotal : 0) - plantsWilting);

      const localTimeSec = num(w, -1, 'localTimeSec', 'LocalTimeSec');
      const localCyclePercent =
        num(w, -1, 'localCyclePercent', 'LocalCyclePercent') >= 0
          ? num(w, 0, 'localCyclePercent', 'LocalCyclePercent')
          : localTimeSec >= 0
            ? Math.floor(((localTimeSec % 600) / 600) * 100)
            : 0;

      return {
        worldId: num(w, idx, 'worldId', 'WorldId', 'id', 'Id'),
        name: str(w, `星球 w${idx}`, 'name', 'Name', 'worldName', 'WorldName'),
        worldType: str(w, 'asteroid', 'worldType', 'WorldType'),
        isModuleInterior: isRocket,
        isDiscovered: bool(w, true, 'isDiscovered', 'IsDiscovered'),
        ownerKey: str(w, '', 'ownerKey', 'OwnerKey'),
        ownerName: str(w, '', 'ownerName', 'OwnerName'),
        status,
        isPaused,
        localCycle: num(w, 0, 'localCycle', 'LocalCycle', 'activeCycle', 'ActiveCycle'),
        localCyclePercent,
        dupes: num(w, 0, 'dupes', 'Dupes', 'duplicants', 'Duplicants'),
        critters: num(w, 0, 'critters', 'Critters'),
        plantsHealthy,
        plantsWilting,
        buildings: num(w, 0, 'buildings', 'Buildings'),
        pickupables: num(w, 0, 'pickupables', 'Pickupables'),
      };
    });

    const worldNameById = new Map<number, string>(worlds.map((w) => [w.worldId, w.name]));

    const players: TelemetryPlayer[] = playersRaw.map((item, idx) => {
      const p = (item || {}) as Record<string, unknown>;
      const viewingWorldId = getProp<number>(p, 'viewedWorldId', 'ViewedWorldId', 'viewingWorldId', 'ViewingWorldId') ?? null;
      const rawHomeId = getProp<number>(p, 'claimedHomeWorldId', 'ClaimedHomeWorldId', 'homeWorldId', 'HomeWorldId');
      const homeWorldId = typeof rawHomeId === 'number' && rawHomeId >= 0 ? rawHomeId : null;
      const txKbps =
        getProp<number>(p, 'txKbps', 'TxKbps') ??
        Math.round((num(p, 0, 'txBytesPerSec', 'TxBytesPerSec') / 1024) * 10) / 10;
      const rxKbps =
        getProp<number>(p, 'rxKbps', 'RxKbps') ??
        Math.round((num(p, 0, 'rxBytesPerSec', 'RxBytesPerSec') / 1024) * 10) / 10;

      return {
        connId: str(p, String(idx + 1), 'peerId', 'PeerId', 'connId', 'ConnId', 'id', 'Id'),
        playerKey: str(p, '', 'playerKey', 'PlayerKey', 'key', 'Key'),
        name: str(p, `玩家 #${idx + 1}`, 'name', 'Name', 'playerName', 'PlayerName'),
        pingMs: Math.max(0, num(p, 0, 'pingMs', 'PingMs', 'ping', 'Ping')),
        packetLossPct: num(p, 0, 'packetLossPct', 'PacketLossPct', 'lossPct', 'LossPct'),
        txKbps,
        rxKbps,
        viewingWorldId,
        viewingWorldName:
          str(p, '', 'viewingWorldName', 'ViewingWorldName') ||
          (viewingWorldId !== null && viewingWorldId >= 0 ? worldNameById.get(viewingWorldId) || `w${viewingWorldId}` : '-'),
        homeWorldId,
        homeWorldName:
          str(p, '', 'homeWorldName', 'HomeWorldName') ||
          (homeWorldId !== null ? worldNameById.get(homeWorldId) || `w${homeWorldId}` : '未认领'),
        isOp: bool(p, false, 'isOp', 'IsOp', 'isAdmin', 'IsAdmin'),
        speedVote: getProp<number>(p, 'speedVote', 'SpeedVote') ?? null,
        connectedSeconds: num(p, 0, 'connectedSec', 'ConnectedSec', 'connectedSeconds', 'ConnectedSeconds'),
        state: str(p, 'playing', 'state', 'State'),
      };
    });

    // Map DedicatedWebBridge.cs network.categories[] (bytes/sec) into KB/s chart channels
    const catRates = new Map<string, number>();
    const catsRaw = getProp<unknown[]>(netRaw, 'categories', 'Categories');
    if (Array.isArray(catsRaw)) {
      for (const cItem of catsRaw) {
        const c = (cItem || {}) as Record<string, unknown>;
        const name = str(c, '', 'name', 'Name').toLowerCase();
        const kbps = Math.round(((num(c, 0, 'txBytesPerSec') + num(c, 0, 'rxBytesPerSec')) / 1024) * 10) / 10;
        if (name) catRates.set(name, (catRates.get(name) || 0) + kbps);
      }
    }

    const totalTxKbps =
      getProp<number>(netRaw, 'txKbps', 'TxKbps') ??
      Math.round((num(netRaw, 0, 'txBytesPerSec', 'TxBytesPerSec') / 1024) * 10) / 10;
    const totalRxKbps =
      getProp<number>(netRaw, 'rxKbps', 'RxKbps') ??
      Math.round((num(netRaw, 0, 'rxBytesPerSec', 'RxBytesPerSec') / 1024) * 10) / 10;

    const activeWorldsCount =
      num(eng, -1, 'activeWorlds', 'ActiveWorlds') >= 0
        ? num(eng, 0, 'activeWorlds', 'ActiveWorlds')
        : worlds.filter((w) => !w.isModuleInterior && w.isDiscovered && !w.isPaused).length;
    const pausedWorldsCount =
      num(eng, -1, 'pausedWorlds', 'PausedWorlds') >= 0
        ? num(eng, 0, 'pausedWorlds', 'PausedWorlds')
        : worlds.filter((w) => !w.isModuleInterior && w.isDiscovered && w.isPaused).length;

    const plantsTotal =
      num(censusRaw, -1, 'plantsTotal', 'PlantsTotal') >= 0
        ? num(censusRaw, 0, 'plantsTotal', 'PlantsTotal')
        : worlds.reduce((a, w) => a + w.plantsHealthy + w.plantsWilting, 0);
    const plantsWilting =
      num(censusRaw, -1, 'plantsWilting', 'PlantsWilting') >= 0
        ? num(censusRaw, 0, 'plantsWilting', 'PlantsWilting')
        : worlds.reduce((a, w) => a + w.plantsWilting, 0);
    const plantsHealthy =
      num(censusRaw, -1, 'plantsHealthy', 'PlantsHealthy') >= 0
        ? num(censusRaw, 0, 'plantsHealthy', 'PlantsHealthy')
        : Math.max(0, plantsTotal - plantsWilting);

    const rawCycleProgress = getProp<number>(eng, 'cycleProgress', 'CycleProgress');
    const cyclePercent =
      getProp<number>(eng, 'cyclePercent', 'CyclePercent') ??
      (typeof rawCycleProgress === 'number' ? Math.round(rawCycleProgress * 100) : 0);

    const rocketsCount =
      getProp<number>(censusRaw, 'rockets', 'Rockets') ??
      (num(censusRaw, 0, 'rocketsLanded') + num(censusRaw, 0, 'rocketsInFlight') ||
        worlds.filter((w) => w.isModuleInterior).length);

    return {
      ts: Date.now(),
      saveId,
      state: str(eng, 'running', 'state', 'State'),
      colonyName: str(eng, '', 'colony', 'Colony', 'colonyName', 'ColonyName'),
      protocolVersion: num(eng, defaults.protocolVersion, 'protocolVersion', 'ProtocolVersion'),
      uptimeSec: num(eng, 0, 'uptimeSec', 'UptimeSec'),
      cycle: num(eng, 1, 'cycle', 'Cycle'),
      cyclePercent,
      effectiveSpeed: num(eng, 0, 'effectiveSpeed', 'EffectiveSpeed'),
      speedLimiter: str(eng, '', 'speedLimiter', 'SpeedLimiter'),
      globalPaused: bool(eng, false, 'paused', 'Paused', 'globalPaused', 'GlobalPaused', 'isPaused', 'IsPaused'),
      fps: num(eng, 0, 'fps', 'Fps'),
      targetFps: num(eng, 64, 'targetFps', 'TargetFps'),
      activeTickRate: num(eng, 20, 'effectiveTps', 'EffectiveTps', 'activeTickRate', 'ActiveTickRate', 'tps', 'Tps'),
      frameMsAvg: num(eng, 0, 'frameMsAvg', 'FrameMsAvg'),
      frameMsP95: num(eng, 0, 'frameMsP95', 'FrameMsP95'),
      sim200Ms: num(eng, 0, 'sim200msMs', 'Sim200msMs', 'sim200Ms', 'Sim200Ms', 'sim200ms', 'Sim200ms'),
      workingSetMb: num(eng, 0, 'workingSetMB', 'WorkingSetMB', 'workingSetMb', 'WorkingSetMb', 'memoryMB', 'MemoryMB'),
      managedHeapMb: num(eng, 0, 'managedHeapMB', 'ManagedHeapMB', 'managedHeapMb', 'ManagedHeapMb', 'gcHeapMb'),
      gcGen0: num(eng, 0, 'gcGen0', 'GcGen0'),
      gcGen1: num(eng, 0, 'gcGen1', 'GcGen1'),
      gcGen2: num(eng, 0, 'gcGen2', 'GcGen2'),
      hostCpuPct: host.cpuPct,
      hostRamPct: host.ramPct,
      hostRamUsedMb: host.ramUsedMb,
      hostRamTotalMb: host.ramTotalMb,
      onlinePlayers: num(eng, players.length, 'onlinePlayers', 'OnlinePlayers'),
      maxPlayers: num(eng, defaults.maxPlayers, 'maxPlayers', 'MaxPlayers'),
      activeWorlds: activeWorldsCount,
      pausedWorlds: pausedWorldsCount,
      errorCountSession: num(eng, defaults.errorCount, 'errorCountSession', 'ErrorCountSession'),
      warnCountSession: num(eng, defaults.warnCount, 'warnCountSession', 'WarnCountSession'),
      network: {
        txKbps: totalTxKbps,
        rxKbps: totalRxKbps,
        cellDeltaKbps: num(netRaw, catRates.get('cells') || 0, 'cellDeltaKbps', 'CellDeltaKbps'),
        oxySyncKbps: num(netRaw, catRates.get('entities') || 0, 'oxySyncKbps', 'OxySyncKbps'),
        animKbps: num(netRaw, catRates.get('duplicants') || 0, 'animKbps', 'AnimKbps'),
        conduitKbps: num(netRaw, catRates.get('conduits') || 0, 'conduitKbps', 'ConduitKbps'),
        storageKbps: num(netRaw, catRates.get('storage') || 0, 'storageKbps', 'StorageKbps'),
        choresKbps: num(netRaw, catRates.get('logic') || 0, 'choresKbps', 'ChoresKbps'),
        commandsKbps: num(netRaw, catRates.get('buildings') || 0, 'commandsKbps', 'CommandsKbps'),
      },
      syncHealth: {
        storageMismatches: num(syncRaw, 0, 'storageMismatches', 'StorageMismatches'),
        storageBackoffs: num(syncRaw, 0, 'storageBackoffs', 'StorageBackoffs'),
        oxySyncDirtyQueue: num(syncRaw, 0, 'oxySyncDirty', 'OxySyncDirty', 'oxySyncDirtyQueue', 'OxySyncDirtyQueue'),
        pendingCommands: num(syncRaw, 0, 'pendingCommands', 'PendingCommands', 'entityDiffs'),
        hotJoinSessions: num(eng, num(syncRaw, 0, 'hotJoinSessions'), 'hotJoinSessions', 'HotJoinSessions'),
      },
      entities: {
        dupes: num(censusRaw, worlds.reduce((a, w) => a + w.dupes, 0), 'dupesAlive', 'dupesTotal', 'dupes', 'Dupes'),
        critters: num(censusRaw, worlds.reduce((a, w) => a + w.critters, 0), 'critters', 'Critters'),
        plantsTotal,
        plantsHealthy,
        plantsWilting,
        buildings: num(censusRaw, worlds.reduce((a, w) => a + w.buildings, 0), 'buildings', 'Buildings'),
        pickupables: num(censusRaw, worlds.reduce((a, w) => a + w.pickupables, 0), 'pickupables', 'Pickupables'),
        rockets: rocketsCount,
      },
      players,
      worlds,
    };
  }

  public async command(command: string, timeoutMs = 10000): Promise<BridgeCommandResult> {
    const raw = await this.requestJson<Record<string, unknown>>(
      'POST',
      '/api/bridge/command',
      { command },
      timeoutMs,
    );
    return {
      ok: bool(raw, true, 'ok', 'Ok', 'success', 'Success'),
      command,
      output: str(raw, '', 'output', 'Output', 'reply', 'Reply', 'message', 'Message'),
      error: str(raw, '', 'error', 'Error') || undefined,
    };
  }

  public async snapshots(timeoutMs = 8000): Promise<SnapshotList> {
    const raw = await this.requestJson<Record<string, unknown>>('GET', '/api/bridge/snapshots', undefined, timeoutMs);
    return normalizeSnapshotList(raw);
  }

  public async snapshotReport(tag: string, timeoutMs = 10000): Promise<{ tag: string; summary: string; report: string }> {
    const raw = await this.requestJson<Record<string, unknown>>(
      'GET',
      `/api/bridge/snapshots/report?tag=${encodeURIComponent(tag)}`,
      undefined,
      timeoutMs,
    );
    return {
      tag: str(raw, tag, 'tag', 'Tag'),
      summary: str(raw, '', 'summary', 'Summary'),
      report: str(raw, '', 'report', 'Report'),
    };
  }

  public async recentLogs(
    sinceSeq: number,
    limit: number,
    sessionId: string,
    timeoutMs = 4000,
  ): Promise<{ entries: LogEntry[]; nextSeq: number }> {
    const raw = await this.requestJson<Record<string, unknown> | unknown[]>(
      'GET',
      `/api/bridge/logs/recent?sinceSeq=${encodeURIComponent(String(sinceSeq))}&limit=${encodeURIComponent(String(limit))}`,
      undefined,
      timeoutMs,
    );

    const list = Array.isArray(raw)
      ? raw
      : (getProp<unknown[]>(raw, 'entries', 'Entries', 'logs', 'Logs', 'items', 'Items') || []);

    let maxSeq = sinceSeq;
    const entries: LogEntry[] = [];
    for (let i = 0; i < list.length; i++) {
      const item = list[i];
      if (!item || typeof item !== 'object') continue;
      const entry = normalizeBridgeLogEntry(item as Record<string, unknown>, sessionId, sinceSeq + i + 1);
      if (entry.seq > maxSeq) maxSeq = entry.seq;
      entries.push(entry);
    }

    const explicitNext = !Array.isArray(raw)
      ? num(raw, maxSeq, 'latestSeq', 'LatestSeq', 'nextSeq', 'NextSeq', 'lastSeq', 'LastSeq')
      : maxSeq;
    return { entries, nextSeq: Math.max(maxSeq, explicitNext) };
  }

  private normalizeWorldgenStatus(raw: Record<string, unknown>, fallbackSeed: number | null = null): WorldgenStatus {
    const completed = bool(raw, false, 'completed', 'Completed');
    const errorMsg = str(raw, '', 'error', 'Error') || undefined;
    const running = bool(raw, false, 'running', 'Running', 'active', 'Active');
    const stepRaw = str(raw, '', 'phase', 'Phase', 'step', 'Step', 'state', 'State').toLowerCase();

    let phase: WorldgenStatus['phase'] = 'applying_config';
    if (errorMsg) {
      phase = 'failed';
    } else if (completed || stepRaw === 'completed' || stepRaw === 'done' || stepRaw === 'hosted') {
      phase = 'completed';
    } else if (stepRaw.includes('retry')) {
      phase = 'retrying_seed';
    } else if (
      stepRaw.includes('embark') ||
      stepRaw.includes('crew') ||
      stepRaw.includes('load') ||
      stepRaw.includes('starting_duplicant') ||
      stepRaw.includes('duplicant') ||
      stepRaw.includes('new_base') ||
      stepRaw.includes('initial_save')
    ) {
      phase = 'embarking';
    } else if (
      stepRaw.includes('host') ||
      stepRaw.includes('transport') ||
      stepRaw.includes('start_server')
    ) {
      phase = 'starting_host';
    } else if (stepRaw.includes('gen') || stepRaw.includes('world') || bool(raw, false, 'started')) {
      phase = 'generating';
    } else if (!running && stepRaw === 'idle') {
      phase = 'idle';
    }

    const lastReport = str(raw, '', 'lastReport', 'LastReport', 'currentStep', 'CurrentStep', 'message', 'Message');
    const explicitLogs = (getProp<string[]>(raw, 'logs', 'Logs') || []).map(String);
    const logs = explicitLogs.length > 0 ? explicitLogs : lastReport ? [lastReport] : [];

    return {
      active: running || (phase !== 'idle' && phase !== 'completed' && phase !== 'failed'),
      saveId: str(raw, '', 'saveId', 'SaveId') || null,
      phase,
      progressPct: Math.max(
        0,
        Math.min(100, num(raw, phase === 'completed' ? 100 : 0, 'percent', 'Percent', 'progressPct', 'ProgressPct', 'progress', 'Progress')),
      ),
      currentStep: lastReport || stepRaw || (phase === 'completed' ? '创世完成' : '正在生成世界...'),
      seed: getProp<number>(raw, 'seed', 'Seed') ?? fallbackSeed,
      attempt: num(raw, 1, 'attempt', 'Attempt'),
      coordinate: str(raw, '', 'coordinate', 'Coordinate') || undefined,
      savePath: str(raw, '', 'savePath', 'SavePath') || undefined,
      error: errorMsg,
      logs,
      updatedAt: Date.now(),
    };
  }
}
