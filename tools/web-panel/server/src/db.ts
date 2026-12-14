import fs from 'node:fs';
import path from 'node:path';
import { DatabaseSync } from 'node:sqlite';
import type {
  EventRecord,
  LogEntry,
  LogLevel,
  MetricsSeriesPoint,
  TelemetrySnapshot,
} from './types.js';

export type MetricsRange = '15m' | '1h' | '6h' | '24h' | '7d';

const RANGE_MS: Record<MetricsRange, number> = {
  '15m': 15 * 60 * 1000,
  '1h': 60 * 60 * 1000,
  '6h': 6 * 60 * 60 * 1000,
  '24h': 24 * 60 * 60 * 1000,
  '7d': 7 * 24 * 60 * 60 * 1000,
};

export interface LogQueryParams {
  level?: string;
  tag?: string;
  q?: string;
  regex?: boolean;
  from?: number;
  to?: number;
  limit?: number;
  offset?: number;
}

export interface LogQueryResult {
  entries: LogEntry[];
  total: number;
  tags: string[];
  countsByLevel: Record<string, number>;
}

function toPlain<T>(row: unknown): T {
  if (!row || typeof row !== 'object') return row as T;
  return { ...(row as Record<string, unknown>) } as T;
}

export class SaveDatabase {
  public readonly dbPath: string;
  private readonly db: DatabaseSync;
  private closed = false;
  private lastPruneAt = 0;
  private lastInsertedSampleTs = 0;

  constructor(dbPath: string) {
    this.dbPath = dbPath;
    fs.mkdirSync(path.dirname(dbPath), { recursive: true });
    this.db = new DatabaseSync(dbPath);
    this.initSchema();
  }

  private initSchema(): void {
    this.db.exec(`
      PRAGMA journal_mode = WAL;
      PRAGMA synchronous = NORMAL;
      PRAGMA busy_timeout = 5000;

      CREATE TABLE IF NOT EXISTS samples_raw (
        ts INTEGER PRIMARY KEY,
        fps REAL NOT NULL,
        target_fps REAL NOT NULL,
        frame_ms_avg REAL NOT NULL,
        frame_ms_p95 REAL NOT NULL,
        sim200_ms REAL NOT NULL,
        working_set_mb REAL NOT NULL,
        managed_heap_mb REAL NOT NULL,
        host_cpu_pct REAL NOT NULL,
        host_ram_pct REAL NOT NULL,
        online_players INTEGER NOT NULL,
        net_tx_kbps REAL NOT NULL,
        net_rx_kbps REAL NOT NULL,
        net_cell_delta_kbps REAL NOT NULL,
        net_oxysync_kbps REAL NOT NULL,
        net_anim_kbps REAL NOT NULL,
        net_conduit_kbps REAL NOT NULL,
        net_storage_kbps REAL NOT NULL,
        net_chores_kbps REAL NOT NULL,
        net_commands_kbps REAL NOT NULL,
        storage_mismatch INTEGER NOT NULL,
        storage_backoff INTEGER NOT NULL,
        oxysync_dirty INTEGER NOT NULL,
        plants_wilting INTEGER NOT NULL,
        active_worlds INTEGER NOT NULL,
        paused_worlds INTEGER NOT NULL,
        cycle INTEGER NOT NULL,
        payload_json TEXT NOT NULL
      );

      CREATE TABLE IF NOT EXISTS samples_1m (
        bucket_ts INTEGER PRIMARY KEY,
        sample_count INTEGER NOT NULL,
        fps_sum REAL NOT NULL,
        target_fps_sum REAL NOT NULL,
        frame_ms_avg_sum REAL NOT NULL,
        frame_ms_p95_max REAL NOT NULL,
        sim200_ms_max REAL NOT NULL,
        working_set_mb_sum REAL NOT NULL,
        managed_heap_mb_sum REAL NOT NULL,
        host_cpu_pct_sum REAL NOT NULL,
        host_ram_pct_sum REAL NOT NULL,
        online_players_max INTEGER NOT NULL,
        net_tx_kbps_sum REAL NOT NULL,
        net_rx_kbps_sum REAL NOT NULL,
        net_cell_delta_kbps_sum REAL NOT NULL,
        net_oxysync_kbps_sum REAL NOT NULL,
        net_anim_kbps_sum REAL NOT NULL,
        net_conduit_kbps_sum REAL NOT NULL,
        net_storage_kbps_sum REAL NOT NULL,
        net_chores_kbps_sum REAL NOT NULL,
        net_commands_kbps_sum REAL NOT NULL,
        storage_mismatch_max INTEGER NOT NULL,
        storage_backoff_max INTEGER NOT NULL,
        oxysync_dirty_max INTEGER NOT NULL,
        plants_wilting_max INTEGER NOT NULL,
        active_worlds_last INTEGER NOT NULL,
        paused_worlds_last INTEGER NOT NULL,
        cycle_last INTEGER NOT NULL
      );

      CREATE TABLE IF NOT EXISTS events (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        ts INTEGER NOT NULL,
        kind TEXT NOT NULL,
        severity TEXT NOT NULL,
        summary TEXT NOT NULL,
        detail_json TEXT
      );
      CREATE INDEX IF NOT EXISTS idx_events_ts ON events(ts DESC);

      CREATE TABLE IF NOT EXISTS log_entries (
        id INTEGER PRIMARY KEY AUTOINCREMENT,
        ts INTEGER NOT NULL,
        session_id TEXT NOT NULL,
        seq INTEGER NOT NULL,
        level TEXT NOT NULL,
        tag TEXT NOT NULL,
        source TEXT NOT NULL,
        message TEXT NOT NULL,
        detail TEXT
      );
      CREATE INDEX IF NOT EXISTS idx_logs_ts ON log_entries(ts DESC, id DESC);
      CREATE INDEX IF NOT EXISTS idx_logs_level_ts ON log_entries(level, ts DESC);
      CREATE INDEX IF NOT EXISTS idx_logs_tag_ts ON log_entries(tag, ts DESC);
    `);
  }

  public insertTelemetrySample(sample: TelemetrySnapshot): void {
    if (this.closed) return;
    let ts = Math.floor(sample.ts);
    if (ts <= this.lastInsertedSampleTs) {
      ts = this.lastInsertedSampleTs + 1;
    }
    this.lastInsertedSampleTs = ts;
    const bucketTs = Math.floor(ts / 60_000) * 60_000;

    const net = sample.network;
    const sync = sample.syncHealth;
    const ents = sample.entities;
    const payloadJson = JSON.stringify(sample);

    this.db.exec('BEGIN');
    try {
      this.db
        .prepare(
          `INSERT OR REPLACE INTO samples_raw (
            ts, fps, target_fps, frame_ms_avg, frame_ms_p95, sim200_ms,
            working_set_mb, managed_heap_mb, host_cpu_pct, host_ram_pct,
            online_players, net_tx_kbps, net_rx_kbps,
            net_cell_delta_kbps, net_oxysync_kbps, net_anim_kbps, net_conduit_kbps,
            net_storage_kbps, net_chores_kbps, net_commands_kbps,
            storage_mismatch, storage_backoff, oxysync_dirty, plants_wilting,
            active_worlds, paused_worlds, cycle, payload_json
          ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)`,
        )
        .run(
          ts,
          sample.fps,
          sample.targetFps,
          sample.frameMsAvg,
          sample.frameMsP95,
          sample.sim200Ms,
          sample.workingSetMb,
          sample.managedHeapMb,
          sample.hostCpuPct,
          sample.hostRamPct,
          sample.onlinePlayers,
          net.txKbps,
          net.rxKbps,
          net.cellDeltaKbps,
          net.oxySyncKbps,
          net.animKbps,
          net.conduitKbps,
          net.storageKbps,
          net.choresKbps,
          net.commandsKbps,
          sync.storageMismatches,
          sync.storageBackoffs,
          sync.oxySyncDirtyQueue,
          ents.plantsWilting,
          sample.activeWorlds,
          sample.pausedWorlds,
          sample.cycle,
          payloadJson,
        );

      this.db
        .prepare(
          `INSERT INTO samples_1m (
            bucket_ts, sample_count,
            fps_sum, target_fps_sum, frame_ms_avg_sum, frame_ms_p95_max, sim200_ms_max,
            working_set_mb_sum, managed_heap_mb_sum, host_cpu_pct_sum, host_ram_pct_sum,
            online_players_max, net_tx_kbps_sum, net_rx_kbps_sum,
            net_cell_delta_kbps_sum, net_oxysync_kbps_sum, net_anim_kbps_sum, net_conduit_kbps_sum,
            net_storage_kbps_sum, net_chores_kbps_sum, net_commands_kbps_sum,
            storage_mismatch_max, storage_backoff_max, oxysync_dirty_max, plants_wilting_max,
            active_worlds_last, paused_worlds_last, cycle_last
          ) VALUES (?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)
          ON CONFLICT(bucket_ts) DO UPDATE SET
            sample_count = sample_count + 1,
            fps_sum = fps_sum + excluded.fps_sum,
            target_fps_sum = target_fps_sum + excluded.target_fps_sum,
            frame_ms_avg_sum = frame_ms_avg_sum + excluded.frame_ms_avg_sum,
            frame_ms_p95_max = MAX(frame_ms_p95_max, excluded.frame_ms_p95_max),
            sim200_ms_max = MAX(sim200_ms_max, excluded.sim200_ms_max),
            working_set_mb_sum = working_set_mb_sum + excluded.working_set_mb_sum,
            managed_heap_mb_sum = managed_heap_mb_sum + excluded.managed_heap_mb_sum,
            host_cpu_pct_sum = host_cpu_pct_sum + excluded.host_cpu_pct_sum,
            host_ram_pct_sum = host_ram_pct_sum + excluded.host_ram_pct_sum,
            online_players_max = MAX(online_players_max, excluded.online_players_max),
            net_tx_kbps_sum = net_tx_kbps_sum + excluded.net_tx_kbps_sum,
            net_rx_kbps_sum = net_rx_kbps_sum + excluded.net_rx_kbps_sum,
            net_cell_delta_kbps_sum = net_cell_delta_kbps_sum + excluded.net_cell_delta_kbps_sum,
            net_oxysync_kbps_sum = net_oxysync_kbps_sum + excluded.net_oxysync_kbps_sum,
            net_anim_kbps_sum = net_anim_kbps_sum + excluded.net_anim_kbps_sum,
            net_conduit_kbps_sum = net_conduit_kbps_sum + excluded.net_conduit_kbps_sum,
            net_storage_kbps_sum = net_storage_kbps_sum + excluded.net_storage_kbps_sum,
            net_chores_kbps_sum = net_chores_kbps_sum + excluded.net_chores_kbps_sum,
            net_commands_kbps_sum = net_commands_kbps_sum + excluded.net_commands_kbps_sum,
            storage_mismatch_max = MAX(storage_mismatch_max, excluded.storage_mismatch_max),
            storage_backoff_max = MAX(storage_backoff_max, excluded.storage_backoff_max),
            oxysync_dirty_max = MAX(oxysync_dirty_max, excluded.oxysync_dirty_max),
            plants_wilting_max = MAX(plants_wilting_max, excluded.plants_wilting_max),
            active_worlds_last = excluded.active_worlds_last,
            paused_worlds_last = excluded.paused_worlds_last,
            cycle_last = excluded.cycle_last`,
        )
        .run(
          bucketTs,
          1,
          sample.fps,
          sample.targetFps,
          sample.frameMsAvg,
          sample.frameMsP95,
          sample.sim200Ms,
          sample.workingSetMb,
          sample.managedHeapMb,
          sample.hostCpuPct,
          sample.hostRamPct,
          sample.onlinePlayers,
          net.txKbps,
          net.rxKbps,
          net.cellDeltaKbps,
          net.oxySyncKbps,
          net.animKbps,
          net.conduitKbps,
          net.storageKbps,
          net.choresKbps,
          net.commandsKbps,
          sync.storageMismatches,
          sync.storageBackoffs,
          sync.oxySyncDirtyQueue,
          ents.plantsWilting,
          sample.activeWorlds,
          sample.pausedWorlds,
          sample.cycle,
        );

      this.db.exec('COMMIT');
    } catch (err) {
      this.db.exec('ROLLBACK');
      throw err;
    }

    // Periodically prune very old raw samples (> 72h) and rollups (> 30d)
    if (ts - this.lastPruneAt > 10 * 60_000) {
      this.lastPruneAt = ts;
      try {
        this.db.prepare('DELETE FROM samples_raw WHERE ts < ?').run(ts - 72 * 3600 * 1000);
        this.db.prepare('DELETE FROM samples_1m WHERE bucket_ts < ?').run(ts - 30 * 24 * 3600 * 1000);
      } catch {
        // best effort
      }
    }
  }

  public getLatestTelemetry(): TelemetrySnapshot | null {
    if (this.closed) return null;
    const row = this.db
      .prepare('SELECT payload_json FROM samples_raw ORDER BY ts DESC LIMIT 1')
      .get() as { payload_json?: string } | undefined;
    if (!row?.payload_json) return null;
    try {
      return JSON.parse(row.payload_json) as TelemetrySnapshot;
    } catch {
      return null;
    }
  }

  public queryMetrics(
    range: MetricsRange,
    nowMs = Date.now(),
  ): { range: MetricsRange; resolution: 'raw' | '1m'; points: MetricsSeriesPoint[] } {
    if (this.closed) return { range, resolution: 'raw', points: [] };

    const spanMs = RANGE_MS[range] ?? RANGE_MS['15m'];
    // If save is stopped and has no data in [now - span, now], anchor the window to its latest sample
    // so historical offline dashboards still render meaningful curves!
    let endMs = nowMs;
    const latestRow = this.db
      .prepare('SELECT MAX(ts) AS max_ts FROM samples_raw')
      .get() as { max_ts?: number | null } | undefined;
    const latest1mRow = this.db
      .prepare('SELECT MAX(bucket_ts) AS max_ts FROM samples_1m')
      .get() as { max_ts?: number | null } | undefined;
    const latestTs = Math.max(Number(latestRow?.max_ts || 0), Number(latest1mRow?.max_ts || 0));

    if (latestTs > 0 && nowMs - latestTs > spanMs) {
      endMs = latestTs;
    }
    const startMs = endMs - spanMs;

    const useRollup = range === '6h' || range === '24h' || range === '7d';
    if (!useRollup) {
      const rows = this.db
        .prepare(
          `SELECT ts, fps, target_fps, frame_ms_avg, frame_ms_p95, sim200_ms,
                  working_set_mb, managed_heap_mb, host_cpu_pct, host_ram_pct,
                  online_players, net_tx_kbps, net_rx_kbps,
                  net_cell_delta_kbps, net_oxysync_kbps, net_anim_kbps, net_conduit_kbps,
                  net_storage_kbps, net_chores_kbps, net_commands_kbps,
                  storage_mismatch, storage_backoff, oxysync_dirty, plants_wilting,
                  active_worlds, paused_worlds, cycle
             FROM samples_raw
            WHERE ts >= ? AND ts <= ?
            ORDER BY ts ASC`,
        )
        .all(startMs, endMs);

      const points: MetricsSeriesPoint[] = rows.map((r) => {
        const row = toPlain<Record<string, number>>(r);
        return {
          ts: row.ts,
          fps: row.fps,
          targetFps: row.target_fps,
          frameMsAvg: row.frame_ms_avg,
          frameMsP95: row.frame_ms_p95,
          sim200Ms: row.sim200_ms,
          workingSetMb: row.working_set_mb,
          managedHeapMb: row.managed_heap_mb,
          hostCpuPct: row.host_cpu_pct,
          hostRamPct: row.host_ram_pct,
          onlinePlayers: row.online_players,
          netTxKbps: row.net_tx_kbps,
          netRxKbps: row.net_rx_kbps,
          netCellDeltaKbps: row.net_cell_delta_kbps,
          netOxySyncKbps: row.net_oxysync_kbps,
          netAnimKbps: row.net_anim_kbps,
          netConduitKbps: row.net_conduit_kbps,
          netStorageKbps: row.net_storage_kbps,
          netChoresKbps: row.net_chores_kbps,
          netCommandsKbps: row.net_commands_kbps,
          storageMismatch: row.storage_mismatch,
          storageBackoff: row.storage_backoff,
          oxySyncDirty: row.oxysync_dirty,
          plantsWilting: row.plants_wilting,
          activeWorlds: row.active_worlds,
          pausedWorlds: row.paused_worlds,
          cycle: row.cycle,
        };
      });
      return { range, resolution: 'raw', points };
    }

    const rows = this.db
      .prepare(
        `SELECT bucket_ts, sample_count,
                fps_sum, target_fps_sum, frame_ms_avg_sum, frame_ms_p95_max, sim200_ms_max,
                working_set_mb_sum, managed_heap_mb_sum, host_cpu_pct_sum, host_ram_pct_sum,
                online_players_max, net_tx_kbps_sum, net_rx_kbps_sum,
                net_cell_delta_kbps_sum, net_oxysync_kbps_sum, net_anim_kbps_sum, net_conduit_kbps_sum,
                net_storage_kbps_sum, net_chores_kbps_sum, net_commands_kbps_sum,
                storage_mismatch_max, storage_backoff_max, oxysync_dirty_max, plants_wilting_max,
                active_worlds_last, paused_worlds_last, cycle_last
           FROM samples_1m
          WHERE bucket_ts >= ? AND bucket_ts <= ?
          ORDER BY bucket_ts ASC`,
      )
      .all(Math.floor(startMs / 60_000) * 60_000, endMs);

    const points: MetricsSeriesPoint[] = rows.map((r) => {
      const row = toPlain<Record<string, number>>(r);
      const n = Math.max(1, row.sample_count);
      const round1 = (v: number) => Math.round(v * 10) / 10;
      return {
        ts: row.bucket_ts,
        fps: round1(row.fps_sum / n),
        targetFps: round1(row.target_fps_sum / n),
        frameMsAvg: round1(row.frame_ms_avg_sum / n),
        frameMsP95: round1(row.frame_ms_p95_max),
        sim200Ms: round1(row.sim200_ms_max),
        workingSetMb: round1(row.working_set_mb_sum / n),
        managedHeapMb: round1(row.managed_heap_mb_sum / n),
        hostCpuPct: round1(row.host_cpu_pct_sum / n),
        hostRamPct: round1(row.host_ram_pct_sum / n),
        onlinePlayers: row.online_players_max,
        netTxKbps: round1(row.net_tx_kbps_sum / n),
        netRxKbps: round1(row.net_rx_kbps_sum / n),
        netCellDeltaKbps: round1(row.net_cell_delta_kbps_sum / n),
        netOxySyncKbps: round1(row.net_oxysync_kbps_sum / n),
        netAnimKbps: round1(row.net_anim_kbps_sum / n),
        netConduitKbps: round1(row.net_conduit_kbps_sum / n),
        netStorageKbps: round1(row.net_storage_kbps_sum / n),
        netChoresKbps: round1(row.net_chores_kbps_sum / n),
        netCommandsKbps: round1(row.net_commands_kbps_sum / n),
        storageMismatch: row.storage_mismatch_max,
        storageBackoff: row.storage_backoff_max,
        oxySyncDirty: row.oxysync_dirty_max,
        plantsWilting: row.plants_wilting_max,
        activeWorlds: row.active_worlds_last,
        pausedWorlds: row.paused_worlds_last,
        cycle: row.cycle_last,
      };
    });

    return { range, resolution: '1m', points };
  }

  public insertLogs(entries: LogEntry[]): LogEntry[] {
    if (this.closed || entries.length === 0) return [];
    const inserted: LogEntry[] = [];
    const stmt = this.db.prepare(
      `INSERT INTO log_entries (ts, session_id, seq, level, tag, source, message, detail)
       VALUES (?, ?, ?, ?, ?, ?, ?, ?)`,
    );
    this.db.exec('BEGIN');
    try {
      for (const e of entries) {
        const res = stmt.run(
          Math.floor(e.ts),
          e.sessionId,
          e.seq,
          e.level,
          e.tag || 'General',
          e.source,
          e.message,
          e.detail ?? null,
        );
        inserted.push({ ...e, id: Number(res.lastInsertRowid) });
      }
      this.db.exec('COMMIT');
    } catch (err) {
      this.db.exec('ROLLBACK');
      throw err;
    }
    return inserted;
  }

  public queryLogs(params: LogQueryParams): LogQueryResult {
    if (this.closed) {
      return { entries: [], total: 0, tags: [], countsByLevel: {} };
    }

    const limit = Math.min(Math.max(1, params.limit ?? 200), 1000);
    const offset = Math.max(0, params.offset ?? 0);

    const where: string[] = [];
    const args: Array<string | number> = [];

    if (params.level && params.level !== 'ALL') {
      where.push('level = ?');
      args.push(params.level.toUpperCase());
    }
    if (params.tag && params.tag !== 'ALL') {
      where.push('tag = ?');
      args.push(params.tag);
    }
    if (typeof params.from === 'number' && Number.isFinite(params.from)) {
      where.push('ts >= ?');
      args.push(Math.floor(params.from));
    }
    if (typeof params.to === 'number' && Number.isFinite(params.to)) {
      where.push('ts <= ?');
      args.push(Math.floor(params.to));
    }

    const keyword = params.q?.trim() || '';
    const useRegex = Boolean(params.regex && keyword);
    if (keyword && !useRegex) {
      where.push("(message LIKE ? ESCAPE '\\' OR tag LIKE ? ESCAPE '\\' OR IFNULL(detail, '') LIKE ? ESCAPE '\\')");
      const escaped = keyword.replace(/[\\%_]/g, '\\$&');
      const like = `%${escaped}%`;
      args.push(like, like, like);
    }

    const whereSql = where.length > 0 ? `WHERE ${where.join(' AND ')}` : '';

    // Tags and counts across the time window (ignoring level filter for level pills so counts stay useful!)
    const timeWhere: string[] = [];
    const timeArgs: Array<string | number> = [];
    if (typeof params.from === 'number' && Number.isFinite(params.from)) {
      timeWhere.push('ts >= ?');
      timeArgs.push(Math.floor(params.from));
    }
    if (typeof params.to === 'number' && Number.isFinite(params.to)) {
      timeWhere.push('ts <= ?');
      timeArgs.push(Math.floor(params.to));
    }
    const timeWhereSql = timeWhere.length > 0 ? `WHERE ${timeWhere.join(' AND ')}` : '';

    const countRows = this.db
      .prepare(`SELECT level, COUNT(*) AS cnt FROM log_entries ${timeWhereSql} GROUP BY level`)
      .all(...timeArgs) as Array<{ level: string; cnt: number }>;
    const countsByLevel: Record<string, number> = {
      ALL: 0,
      ERROR: 0,
      WARN: 0,
      INFO: 0,
      SYNC: 0,
      NET: 0,
      CHAT: 0,
      ENGINE: 0,
    };
    for (const r of countRows) {
      const p = toPlain<{ level: string; cnt: number }>(r);
      countsByLevel[p.level] = Number(p.cnt);
      countsByLevel.ALL += Number(p.cnt);
    }

    const tagRows = this.db
      .prepare(`SELECT DISTINCT tag FROM log_entries ORDER BY tag ASC LIMIT 120`)
      .all() as Array<{ tag: string }>;
    const tags = tagRows.map((r) => toPlain<{ tag: string }>(r).tag).filter(Boolean);

    if (useRegex) {
      let rx: RegExp;
      try {
        rx = new RegExp(keyword, 'i');
      } catch {
        return { entries: [], total: 0, tags, countsByLevel };
      }
      const scanRows = this.db
        .prepare(
          `SELECT id, ts, session_id, seq, level, tag, source, message, detail
             FROM log_entries ${whereSql}
            ORDER BY ts DESC, id DESC
            LIMIT 10000`,
        )
        .all(...args);
      const matched: LogEntry[] = [];
      for (const r of scanRows) {
        const p = toPlain<Record<string, unknown>>(r);
        const msg = String(p.message ?? '');
        const tag = String(p.tag ?? '');
        const det = p.detail ? String(p.detail) : '';
        if (rx.test(msg) || rx.test(tag) || (det && rx.test(det))) {
          matched.push(mapLogRow(p));
        }
      }
      return {
        entries: matched.slice(offset, offset + limit),
        total: matched.length,
        tags,
        countsByLevel,
      };
    }

    const totalRow = this.db
      .prepare(`SELECT COUNT(*) AS cnt FROM log_entries ${whereSql}`)
      .get(...args) as { cnt?: number } | undefined;
    const total = Number(totalRow?.cnt ?? 0);

    const rows = this.db
      .prepare(
        `SELECT id, ts, session_id, seq, level, tag, source, message, detail
           FROM log_entries ${whereSql}
          ORDER BY ts DESC, id DESC
          LIMIT ? OFFSET ?`,
      )
      .all(...args, limit, offset);

    return {
      entries: rows.map((r) => mapLogRow(toPlain<Record<string, unknown>>(r))),
      total,
      tags,
      countsByLevel,
    };
  }

  public insertEvent(event: EventRecord): EventRecord {
    if (this.closed) return event;
    const res = this.db
      .prepare(
        `INSERT INTO events (ts, kind, severity, summary, detail_json)
         VALUES (?, ?, ?, ?, ?)`,
      )
      .run(
        Math.floor(event.ts),
        event.kind,
        event.severity,
        event.summary,
        event.detail ? JSON.stringify(event.detail) : null,
      );
    return { ...event, id: Number(res.lastInsertRowid) };
  }

  public queryEvents(limit = 100): EventRecord[] {
    if (this.closed) return [];
    const rows = this.db
      .prepare(`SELECT id, ts, kind, severity, summary, detail_json FROM events ORDER BY ts DESC, id DESC LIMIT ?`)
      .all(Math.min(Math.max(1, limit), 1000));
    return rows.map((r) => {
      const p = toPlain<Record<string, unknown>>(r);
      let detail: Record<string, unknown> | undefined;
      if (typeof p.detail_json === 'string' && p.detail_json) {
        try {
          detail = JSON.parse(p.detail_json) as Record<string, unknown>;
        } catch {
          // ignore
        }
      }
      return {
        id: Number(p.id),
        ts: Number(p.ts),
        kind: String(p.kind) as EventRecord['kind'],
        severity: String(p.severity) as EventRecord['severity'],
        summary: String(p.summary),
        detail,
      };
    });
  }

  public exportMetricsCsv(minutes = 30, nowMs = Date.now()): string {
    const startMs = nowMs - minutes * 60_000;
    const latestRow = this.db
      .prepare('SELECT MAX(ts) AS max_ts FROM samples_raw')
      .get() as { max_ts?: number | null } | undefined;
    const maxTs = Number(latestRow?.max_ts || 0);
    const effectiveEnd = maxTs > 0 && nowMs - maxTs > minutes * 60_000 ? maxTs : nowMs;
    const effectiveStart = effectiveEnd - minutes * 60_000;

    const rows = this.db
      .prepare(
        `SELECT ts, cycle, fps, target_fps, frame_ms_avg, frame_ms_p95, sim200_ms,
                working_set_mb, managed_heap_mb, host_cpu_pct, host_ram_pct,
                online_players, net_tx_kbps, net_rx_kbps,
                net_cell_delta_kbps, net_oxysync_kbps, net_anim_kbps, net_conduit_kbps,
                net_storage_kbps, net_chores_kbps, net_commands_kbps,
                storage_mismatch, storage_backoff, oxysync_dirty, plants_wilting,
                active_worlds, paused_worlds
           FROM samples_raw
          WHERE ts >= ? AND ts <= ?
          ORDER BY ts ASC`,
      )
      .all(effectiveStart, effectiveEnd);

    const header = [
      'timestamp_iso',
      'ts_ms',
      'cycle',
      'fps',
      'target_fps',
      'frame_ms_avg',
      'frame_ms_p95',
      'sim200_ms',
      'working_set_mb',
      'managed_heap_mb',
      'host_cpu_pct',
      'host_ram_pct',
      'online_players',
      'net_tx_kbps',
      'net_rx_kbps',
      'net_cell_delta_kbps',
      'net_oxysync_kbps',
      'net_anim_kbps',
      'net_conduit_kbps',
      'net_storage_kbps',
      'net_chores_kbps',
      'net_commands_kbps',
      'storage_mismatch',
      'storage_backoff',
      'oxysync_dirty',
      'plants_wilting',
      'active_worlds',
      'paused_worlds',
    ].join(',');

    const lines = [header];
    for (const r of rows) {
      const p = toPlain<Record<string, number>>(r);
      lines.push(
        [
          new Date(p.ts).toISOString(),
          p.ts,
          p.cycle,
          p.fps,
          p.target_fps,
          p.frame_ms_avg,
          p.frame_ms_p95,
          p.sim200_ms,
          p.working_set_mb,
          p.managed_heap_mb,
          p.host_cpu_pct,
          p.host_ram_pct,
          p.online_players,
          p.net_tx_kbps,
          p.net_rx_kbps,
          p.net_cell_delta_kbps,
          p.net_oxysync_kbps,
          p.net_anim_kbps,
          p.net_conduit_kbps,
          p.net_storage_kbps,
          p.net_chores_kbps,
          p.net_commands_kbps,
          p.storage_mismatch,
          p.storage_backoff,
          p.oxysync_dirty,
          p.plants_wilting,
          p.active_worlds,
          p.paused_worlds,
        ].join(','),
      );
    }
    return lines.join('\n') + '\n';
  }

  public exportRecentLogsJsonl(limit = 5000): string {
    if (this.closed) return '';
    const rows = this.db
      .prepare(
        `SELECT id, ts, session_id, seq, level, tag, source, message, detail
           FROM log_entries
          ORDER BY ts DESC, id DESC
          LIMIT ?`,
      )
      .all(limit)
      .reverse();
    return rows.map((r) => JSON.stringify(mapLogRow(toPlain<Record<string, unknown>>(r)))).join('\n') + '\n';
  }

  public close(): void {
    if (this.closed) return;
    this.closed = true;
    try {
      this.db.close();
    } catch {
      // ignore
    }
  }
}

function mapLogRow(p: Record<string, unknown>): LogEntry {
  return {
    id: Number(p.id),
    ts: Number(p.ts),
    sessionId: String(p.session_id ?? ''),
    seq: Number(p.seq ?? 0),
    level: String(p.level ?? 'INFO') as LogLevel,
    tag: String(p.tag ?? 'General'),
    source: String(p.source ?? 'bridge') as LogEntry['source'],
    message: String(p.message ?? ''),
    detail: p.detail ? String(p.detail) : undefined,
  };
}

export class SaveDbPool {
  private readonly map = new Map<string, SaveDatabase>();

  public open(saveId: string, dbPath: string): SaveDatabase {
    const existing = this.map.get(saveId);
    if (existing) return existing;
    const db = new SaveDatabase(dbPath);
    this.map.set(saveId, db);
    return db;
  }

  public close(saveId: string): void {
    const existing = this.map.get(saveId);
    if (existing) {
      existing.close();
      this.map.delete(saveId);
    }
  }

  public closeAll(): void {
    for (const db of this.map.values()) {
      db.close();
    }
    this.map.clear();
  }
}
