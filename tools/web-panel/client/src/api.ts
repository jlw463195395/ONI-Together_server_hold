import type {
  AuthStatus,
  BackupItem,
  CatalogData,
  EventRecord,
  LogEntry,
  MetricsRange,
  MetricsSeriesPoint,
  PreviewResponse,
  PublicPanelConfig,
  SaveMeta,
  SaveServerSettings,
  SaveSummary,
  SnapshotList,
  SupervisorStatus,
  SystemInfo,
  TelemetryPlayer,
  TelemetrySnapshot,
  WorldgenStatus,
  WsServerMessage,
} from './types';

export class ApiError extends Error {
  public readonly status: number;
  public readonly code?: string;
  public readonly retryAfterSec?: number;

  constructor(message: string, status: number, code?: string, retryAfterSec?: number) {
    super(message);
    this.status = status;
    this.code = code;
    this.retryAfterSec = retryAfterSec;
  }
}

let unauthorizedHandler: (() => void) | null = null;

export function setUnauthorizedHandler(fn: (() => void) | null): void {
  unauthorizedHandler = fn;
}

async function req<T>(url: string, init?: RequestInit): Promise<T> {
  const res = await fetch(url, {
    credentials: 'same-origin',
    ...init,
    headers: {
      ...(init?.body && !(init.body instanceof FormData) ? { 'Content-Type': 'application/json' } : {}),
      ...(init?.headers || {}),
    },
  });

  const text = await res.text();
  let data: Record<string, unknown> = {};
  if (text.trim()) {
    try {
      data = JSON.parse(text) as Record<string, unknown>;
    } catch {
      data = { error: text };
    }
  }

  if (res.status === 401 && !url.includes('/api/auth/login') && !url.includes('/api/auth/status')) {
    unauthorizedHandler?.();
  }

  if (!res.ok) {
    throw new ApiError(
      String(data.error || `请求失败 (${res.status})`),
      res.status,
      data.code ? String(data.code) : undefined,
      typeof data.retryAfterSec === 'number' ? data.retryAfterSec : undefined,
    );
  }

  return data as T;
}

export const api = {
  authStatus: () => req<AuthStatus>('/api/auth/status'),
  login: (password: string) =>
    req<AuthStatus>('/api/auth/login', { method: 'POST', body: JSON.stringify({ password }) }),
  logout: () => req<{ ok: boolean }>('/api/auth/logout', { method: 'POST' }),
  changePassword: (currentPassword: string, newPassword: string) =>
    req<{ ok: boolean; message: string }>('/api/auth/change-password', {
      method: 'POST',
      body: JSON.stringify({ currentPassword, newPassword }),
    }),

  serverStatus: () => req<SupervisorStatus>('/api/server/status'),
  serverStop: () => req<{ ok: boolean; status: SupervisorStatus }>('/api/server/stop', { method: 'POST' }),
  sendCommand: (command: string) =>
    req<{ ok: boolean; output: string; via: string }>('/api/server/command', {
      method: 'POST',
      body: JSON.stringify({ command }),
    }),

  listSnapshots: () => req<SnapshotList>('/api/snapshots'),
  startSnapshot: (payload: { tag?: string; rateKB?: number; hold?: boolean }) =>
    req<{ ok: boolean; output: string; via: string }>('/api/snapshots', { method: 'POST', body: JSON.stringify(payload) }),
  cancelSnapshot: () => req<{ ok: boolean; output: string; via: string }>('/api/snapshots/cancel', { method: 'POST' }),
  snapshotReport: (tag: string) =>
    req<{ tag: string; summary: string; report: string }>(`/api/snapshots/${encodeURIComponent(tag)}/report`),

  getCatalog: () => req<CatalogData>('/api/catalog'),
  refreshCatalog: () => req<CatalogData>('/api/catalog/refresh', { method: 'POST' }),
  previewWorld: (payload: Record<string, unknown>) =>
    req<PreviewResponse>('/api/preview', { method: 'POST', body: JSON.stringify(payload) }),
  worldgenStatus: () => req<WorldgenStatus>('/api/worldgen/status'),

  listSaves: () => req<{ saves: SaveSummary[]; status: SupervisorStatus }>('/api/saves'),
  getSave: (id: string) =>
    req<{
      save: SaveMeta;
      isActive: boolean;
      runtimeState: string;
      latestTelemetry: TelemetrySnapshot | null;
      events: EventRecord[];
    }>(`/api/saves/${encodeURIComponent(id)}`),
  createSave: (payload: Record<string, unknown>) =>
    req<{ save: SaveMeta; worldgen: WorldgenStatus }>('/api/saves/create', {
      method: 'POST',
      body: JSON.stringify(payload),
    }),
  updateSave: (id: string, patch: { name?: string; notes?: string; serverSettings?: Partial<SaveServerSettings> }) =>
    req<{ save: SaveMeta }>(`/api/saves/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify(patch),
    }),
  deleteSave: (id: string) =>
    req<{ ok: boolean }>(`/api/saves/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  startSave: (id: string, switchIfRunning = false) =>
    req<{ ok: boolean; status: SupervisorStatus }>(`/api/saves/${encodeURIComponent(id)}/start`, {
      method: 'POST',
      body: JSON.stringify({ switchIfRunning }),
    }),
  stopSave: (id: string) =>
    req<{ ok: boolean; status: SupervisorStatus }>(`/api/saves/${encodeURIComponent(id)}/stop`, {
      method: 'POST',
    }),
  backupSave: (id: string, tag?: string) =>
    req<{ ok: boolean; message: string }>(`/api/saves/${encodeURIComponent(id)}/backup`, {
      method: 'POST',
      body: JSON.stringify({ tag }),
    }),
  listBackups: (id: string) =>
    req<{ backups: BackupItem[] }>(`/api/saves/${encodeURIComponent(id)}/backups`),
  restoreBackup: (id: string, file: string, autoRestart = false) =>
    req<{ ok: boolean; meta: SaveMeta; restarted: boolean; warning?: string }>(`/api/saves/${encodeURIComponent(id)}/backups/restore`, {
      method: 'POST',
      body: JSON.stringify({ file, autoRestart }),
    }),
  getMetrics: (id: string, range: MetricsRange) =>
    req<{ range: MetricsRange; resolution: 'raw' | '1m'; points: MetricsSeriesPoint[] }>(
      `/api/saves/${encodeURIComponent(id)}/metrics?range=${encodeURIComponent(range)}`,
    ),
  getLogs: (
    id: string,
    params: { level?: string; tag?: string; q?: string; regex?: boolean; from?: number; to?: number; limit?: number; offset?: number },
  ) => {
    const sp = new URLSearchParams();
    if (params.level && params.level !== 'ALL') sp.set('level', params.level);
    if (params.tag && params.tag !== 'ALL') sp.set('tag', params.tag);
    if (params.q) sp.set('q', params.q);
    if (params.regex) sp.set('regex', '1');
    if (params.from) sp.set('from', String(Math.floor(params.from)));
    if (params.to) sp.set('to', String(Math.floor(params.to)));
    if (params.limit) sp.set('limit', String(params.limit));
    if (params.offset) sp.set('offset', String(params.offset));
    return req<{ entries: LogEntry[]; total: number; tags: string[]; countsByLevel: Record<string, number> }>(
      `/api/saves/${encodeURIComponent(id)}/logs?${sp.toString()}`,
    );
  },
  getPlayers: (id: string) =>
    req<{ isLive: boolean; players: TelemetryPlayer[] }>(`/api/saves/${encodeURIComponent(id)}/players`),
  importLocalSave: (filePath: string, name?: string, notes?: string) =>
    req<{ save: SaveMeta; warnings: string[]; checkpointCount: number; strippedFiles: string[] }>(
      '/api/saves/import-local',
      { method: 'POST', body: JSON.stringify({ filePath, name, notes }) },
    ),
  importUploadSave: (
    file: File,
    opts: { name?: string; notes?: string; onProgress?: (pct: number) => void },
  ) =>
    new Promise<{ save: SaveMeta; warnings: string[]; checkpointCount: number; strippedFiles: string[] }>(
      (resolve, reject) => {
        const xhr = new XMLHttpRequest();
        xhr.open('POST', '/api/saves/import');
        xhr.withCredentials = true;
        xhr.upload.onprogress = (ev) => {
          if (ev.lengthComputable && opts.onProgress) {
            opts.onProgress(Math.round((ev.loaded / ev.total) * 100));
          }
        };
        xhr.onload = () => {
          if (xhr.status === 401) {
            unauthorizedHandler?.();
          }
          try {
            const parsed = JSON.parse(xhr.responseText || '{}');
            if (xhr.status >= 200 && xhr.status < 300) {
              resolve(parsed);
            } else {
              reject(new ApiError(parsed.error || `上传失败 (${xhr.status})`, xhr.status));
            }
          } catch {
            reject(new ApiError(`上传失败 (${xhr.status})`, xhr.status));
          }
        };
        xhr.onerror = () => reject(new ApiError('网络传输中断，请重试', 0));
        const form = new FormData();
        if (opts.name) form.append('name', opts.name);
        if (opts.notes) form.append('notes', opts.notes);
        form.append('file', file, file.name);
        xhr.send(form);
      },
    ),

  getSettings: () => req<{ config: PublicPanelConfig }>('/api/settings'),
  updateSettings: (patch: Partial<PublicPanelConfig>) =>
    req<{ ok: boolean; config: PublicPanelConfig }>('/api/settings', {
      method: 'PATCH',
      body: JSON.stringify(patch),
    }),
  getSystemInfo: () => req<SystemInfo>('/api/system/info'),
};

export type WsListener = (msg: WsServerMessage) => void;

export class PanelWsClient {
  private ws: WebSocket | null = null;
  private listeners = new Set<WsListener>();
  private stateListeners = new Set<(connected: boolean) => void>();
  private shouldRun = false;
  private retryMs = 1000;
  private timer: number | null = null;

  public start(): void {
    if (this.shouldRun) return;
    this.shouldRun = true;
    this.connect();
  }

  public stop(): void {
    this.shouldRun = false;
    if (this.timer !== null) {
      window.clearTimeout(this.timer);
      this.timer = null;
    }
    if (this.ws) {
      try {
        this.ws.close();
      } catch {
        // ignore
      }
      this.ws = null;
    }
    this.emitState(false);
  }

  public subscribe(fn: WsListener): () => void {
    this.listeners.add(fn);
    return () => this.listeners.delete(fn);
  }

  public subscribeState(fn: (connected: boolean) => void): () => void {
    this.stateListeners.add(fn);
    fn(this.ws?.readyState === WebSocket.OPEN);
    return () => this.stateListeners.delete(fn);
  }

  private emitState(connected: boolean): void {
    for (const fn of this.stateListeners) fn(connected);
  }

  private connect(): void {
    if (!this.shouldRun) return;
    const proto = window.location.protocol === 'https:' ? 'wss:' : 'ws:';
    const url = `${proto}//${window.location.host}/ws`;
    const ws = new WebSocket(url);
    this.ws = ws;

    ws.onopen = () => {
      this.retryMs = 1000;
      this.emitState(true);
    };

    ws.onmessage = (ev) => {
      try {
        const msg = JSON.parse(String(ev.data)) as WsServerMessage;
        for (const fn of this.listeners) fn(msg);
      } catch {
        // ignore malformed message
      }
    };

    ws.onclose = () => {
      this.emitState(false);
      this.ws = null;
      if (this.shouldRun) {
        const wait = this.retryMs;
        this.retryMs = Math.min(10_000, Math.round(this.retryMs * 1.5));
        this.timer = window.setTimeout(() => this.connect(), wait);
      }
    };

    ws.onerror = () => {
      try {
        ws.close();
      } catch {
        // ignore
      }
    };
  }
}

export const panelWs = new PanelWsClient();
