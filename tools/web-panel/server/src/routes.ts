import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import Busboy from 'busboy';
import express, { type Request, type Response, type Router } from 'express';
import type { PanelConfig, PreviewRequest, WorldgenCreateRequest } from './types.js';
import type { AuthService } from './auth.js';
import {
  assertSafeRunHome,
  hashPassword,
  savePanelConfig,
  toPublicConfig,
  verifyPassword,
} from './config.js';
import type { MetricsRange } from './db.js';
import type { SaveLibrary } from './saveLibrary.js';
import { ConflictError, type ServerSupervisor } from './supervisor.js';
import { createZipStream, type ZipWriteEntry } from './zipUtil.js';

const MAX_UPLOAD_BYTES = 250 * 1024 * 1024; // 250 MB

export interface RouteDeps {
  getConfig: () => PanelConfig;
  setConfig: (next: PanelConfig) => void;
  dataDir: string;
  configPath: string;
  initialPasswordPath: string;
  auth: AuthService;
  saveLibrary: SaveLibrary;
  supervisor: ServerSupervisor;
  getWsClientCount: () => number;
  notifySavesChanged: (reason: string) => void;
}

function sendError(res: Response, err: unknown, fallbackStatus = 400): void {
  if (err instanceof ConflictError) {
    res.status(409).json({ error: err.message, code: 'CONFLICT' });
    return;
  }
  const msg = err instanceof Error ? err.message : String(err);
  const status = msg.includes('不存在') ? 404 : fallbackStatus;
  res.status(status).json({ error: msg });
}

function sanitizeDownloadFilename(name: string): string {
  return name.replace(/[^a-zA-Z0-9._\-\u4e00-\u9fa5]/g, '_') || 'download';
}

function buildContentDisposition(rawFileName: string): string {
  const safeUnicode = sanitizeDownloadFilename(rawFileName);
  const asciiFallback = safeUnicode.replace(/[^\x20-\x7e]/g, '_').replace(/["\\]/g, '_') || 'download';
  return `attachment; filename="${asciiFallback}"; filename*=UTF-8''${encodeURIComponent(safeUnicode)}`;
}

function safeDecodeHeader(raw: string): string {
  try {
    return decodeURIComponent(raw.trim());
  } catch {
    return raw.trim();
  }
}

export function createApiRouter(deps: RouteDeps): Router {
  const router = express.Router();

  // ---- Public Auth Routes (ONLY these two are accessible without session cookie) ----

  router.get('/auth/status', (req: Request, res: Response) => {
    const session = deps.auth.verifyRequest(req);
    res.json({
      authenticated: Boolean(session),
      hostName: os.hostname(),
      needsPasswordChange: session ? fs.existsSync(deps.initialPasswordPath) : false,
    });
  });

  router.post('/auth/login', express.json({ limit: '64kb' }), (req: Request, res: Response) => {
    const password = typeof req.body?.password === 'string' ? req.body.password : '';
    if (!password) {
      res.status(400).json({ error: '请输入管理员密码' });
      return;
    }
    const ip = deps.auth.getClientIp(req);
    const result = deps.auth.attemptLogin(ip, password);
    if (!result.ok) {
      if (result.retryAfterSec) {
        res.setHeader('Retry-After', String(result.retryAfterSec));
      }
      res.status(result.status).json({ error: result.error, retryAfterSec: result.retryAfterSec });
      return;
    }

    deps.auth.setSessionCookie(req, res, result.token);
    res.json({
      authenticated: true,
      hostName: os.hostname(),
      needsPasswordChange: fs.existsSync(deps.initialPasswordPath),
    });
  });

  // ---- STRICT FULL-SITE AUTH GATE FOR ALL REMAINING /api/* ENDPOINTS ----
  router.use(deps.auth.requireAuthMiddleware);

  router.post('/auth/logout', (req: Request, res: Response) => {
    deps.auth.revokeFromRequest(req);
    deps.auth.clearSessionCookie(res);
    res.json({ ok: true });
  });

  router.post('/auth/change-password', express.json({ limit: '64kb' }), (req: Request, res: Response) => {
    const currentPassword = typeof req.body?.currentPassword === 'string' ? req.body.currentPassword : '';
    const newPassword = typeof req.body?.newPassword === 'string' ? req.body.newPassword : '';
    if (!currentPassword || !newPassword) {
      res.status(400).json({ error: '请填写当前密码与新密码' });
      return;
    }
    if (newPassword.length < 8) {
      res.status(400).json({ error: '新密码长度至少为 8 位' });
      return;
    }
    const cfg = deps.getConfig();
    if (!verifyPassword(currentPassword, cfg.passwordSalt, cfg.passwordHash)) {
      res.status(401).json({ error: '当前密码不正确' });
      return;
    }

    const hashed = hashPassword(newPassword);
    const updated: PanelConfig = {
      ...cfg,
      passwordSalt: hashed.salt,
      passwordHash: hashed.hash,
      passwordVersion: (cfg.passwordVersion || 1) + 1,
    };
    deps.setConfig(updated);
    savePanelConfig(deps.configPath, updated);

    try {
      if (fs.existsSync(deps.initialPasswordPath)) {
        fs.unlinkSync(deps.initialPasswordPath);
      }
    } catch {
      // best effort
    }

    const { token } = deps.auth.signSession();
    deps.auth.setSessionCookie(req, res, token);
    res.json({ ok: true, message: '管理员密码已更新，其余旧会话已自动失效' });
  });

  // ---- Global Server & Engine Control ----

  router.get('/server/status', (_req: Request, res: Response) => {
    res.json(deps.supervisor.getStatus());
  });

  router.post('/server/stop', async (_req: Request, res: Response) => {
    try {
      const status = await deps.supervisor.stopActiveServer('panel-global-stop');
      res.json({ ok: true, status });
    } catch (err) {
      sendError(res, err, 500);
    }
  });

  router.post('/server/command', express.json({ limit: '64kb' }), async (req: Request, res: Response) => {
    try {
      const command = typeof req.body?.command === 'string' ? req.body.command : '';
      const result = await deps.supervisor.executeCommand(command);
      res.json(result);
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  // ---- Sync snapshots (synchronized host/client dump + diff, see docs/progress/2026-12-14-sync-snapshot.md) ----

  router.get('/snapshots', async (_req: Request, res: Response) => {
    try {
      res.json(await deps.supervisor.bridge.snapshots());
    } catch (err) {
      sendError(res, err, 502);
    }
  });

  router.post('/snapshots', express.json({ limit: '16kb' }), async (req: Request, res: Response) => {
    try {
      const rawTag = typeof req.body?.tag === 'string'
        ? req.body.tag.trim().replace(/[ .]/g, '_').replace(/[^A-Za-z0-9_-]/g, '').slice(0, 40).replace(/^[_-]+|[_-]+$/g, '')
        : '';
      const isWinReserved = /^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$/i.test(rawTag);
      const tag = isWinReserved ? '' : rawTag;
      const rate = Number(req.body?.rateKB);
      const parts = ['/snapshot', 'start'];
      if (tag) parts.push(`tag=${tag}`);
      if (Number.isFinite(rate) && rate > 0) parts.push(`rate=${Math.round(rate)}`);
      if (req.body?.hold === true) parts.push('hold');
      res.json(await deps.supervisor.executeCommand(parts.join(' ')));
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.post('/snapshots/cancel', async (_req: Request, res: Response) => {
    try {
      res.json(await deps.supervisor.executeCommand('/snapshot cancel'));
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/snapshots/:tag/report', async (req: Request, res: Response) => {
    try {
      res.json(await deps.supervisor.bridge.snapshotReport(String(req.params.tag || '')));
    } catch (err) {
      const msg = err instanceof Error ? err.message : String(err);
      sendError(res, err, msg.includes('snapshot_not_found') ? 404 : 502);
    }
  });

  // ---- Game Catalog & Authentic World Preview ----

  router.get('/catalog', async (_req: Request, res: Response) => {
    try {
      const catalog = await deps.supervisor.getCatalog();
      res.json(catalog);
    } catch (err) {
      sendError(res, err, 500);
    }
  });

  router.post('/catalog/refresh', async (_req: Request, res: Response) => {
    try {
      const catalog = await deps.supervisor.refreshCatalog();
      res.json(catalog);
    } catch (err) {
      sendError(res, err, 502);
    }
  });

  router.post('/preview', express.json({ limit: '256kb' }), async (req: Request, res: Response) => {
    try {
      const body = (req.body || {}) as PreviewRequest;
      if (!body.clusterId && !body.coordinate) {
        res.status(400).json({ error: '缺少 clusterId 或 coordinate 参数' });
        return;
      }
      const preview = await deps.supervisor.previewWorld(body);
      res.json(preview);
    } catch (err) {
      sendError(res, err, 500);
    }
  });

  router.get('/worldgen/status', (_req: Request, res: Response) => {
    res.json(deps.supervisor.getWorldgenStatus());
  });

  // ---- Save Library CRUD & Lifecycle ----

  router.get('/saves', (_req: Request, res: Response) => {
    try {
      res.json({
        saves: deps.supervisor.listSaveSummaries(),
        status: deps.supervisor.getStatus(),
      });
    } catch (err) {
      sendError(res, err, 500);
    }
  });

  router.post('/saves/create', express.json({ limit: '512kb' }), async (req: Request, res: Response) => {
    try {
      const body = (req.body || {}) as WorldgenCreateRequest;
      const result = await deps.supervisor.createNewSave(body);
      res.status(201).json(result);
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  // Streaming upload for .sav or .zip up to 250 MB (multipart/form-data OR raw application/octet-stream)
  router.post('/saves/import', async (req: Request, res: Response) => {
    const tmpDir = path.join(deps.dataDir, '.uploads');
    fs.mkdirSync(tmpDir, { recursive: true });
    const tmpFile = path.join(tmpDir, `upload_${Date.now()}_${crypto.randomBytes(6).toString('hex')}.tmp`);

    const cleanup = () => {
      try {
        if (fs.existsSync(tmpFile)) fs.unlinkSync(tmpFile);
      } catch {
        // ignore
      }
    };

    try {
      const catalog = await deps.supervisor.getCatalog();
      const clusterNameLookup = (clusterId: string) =>
        catalog.clusters.find((c) => c.id === clusterId)?.name || clusterId || '未知星群';

      const contentType = (req.headers['content-type'] || '').toLowerCase();
      let originalFileName = '';
      let customName = '';
      let customNotes = '';

      if (contentType.includes('multipart/form-data')) {
        await new Promise<void>((resolve, reject) => {
          const bb = Busboy({
            headers: req.headers,
            defParamCharset: 'utf8',
            limits: { fileSize: MAX_UPLOAD_BYTES, files: 1, fields: 10 },
          });
          let fileSeen = false;
          let limitExceeded = false;
          let writeDone: Promise<void> | null = null;

          bb.on('field', (name, val) => {
            if (name === 'name') customName = val;
            else if (name === 'notes') customNotes = val;
          });

          bb.on('file', (_fieldName, fileStream, info) => {
            fileSeen = true;
            originalFileName = info.filename || 'upload.sav';
            const out = fs.createWriteStream(tmpFile);
            fileStream.on('limit', () => {
              limitExceeded = true;
              out.destroy(new Error('上传文件超过 250 MB 上限'));
            });
            writeDone = new Promise<void>((resWrite, rejWrite) => {
              out.on('finish', () => resWrite());
              out.on('error', (err) => rejWrite(err));
              fileStream.on('error', (err) => rejWrite(err));
            });
            fileStream.pipe(out);
          });

          bb.on('error', (err) => reject(err));
          bb.on('close', async () => {
            try {
              if (!fileSeen) {
                reject(new Error('未收到上传文件字段'));
                return;
              }
              if (writeDone) await writeDone;
              if (limitExceeded) {
                reject(new Error('上传文件超过 250 MB 上限'));
                return;
              }
              resolve();
            } catch (err) {
              reject(err);
            }
          });

          req.pipe(bb);
        });
      } else {
        // Raw binary stream upload (e.g. X-Filename header)
        const headerName = req.headers['x-filename'];
        originalFileName = typeof headerName === 'string' && headerName.trim()
          ? safeDecodeHeader(headerName)
          : 'upload.sav';
        customName = typeof req.headers['x-save-name'] === 'string'
          ? safeDecodeHeader(req.headers['x-save-name'])
          : '';
        customNotes = typeof req.headers['x-save-notes'] === 'string'
          ? safeDecodeHeader(req.headers['x-save-notes'])
          : '';

        await new Promise<void>((resolve, reject) => {
          let received = 0;
          const out = fs.createWriteStream(tmpFile);
          req.on('data', (chunk: Buffer) => {
            received += chunk.length;
            if (received > MAX_UPLOAD_BYTES) {
              req.pause();
              out.destroy(new Error('上传文件超过 250 MB 上限'));
            }
          });
          out.on('finish', () => {
            if (received === 0) reject(new Error('上传内容为空'));
            else resolve();
          });
          out.on('error', reject);
          req.on('error', reject);
          req.pipe(out);
        });
      }

      const imported = await deps.saveLibrary.importSaveFromUploadedFile(tmpFile, originalFileName, {
        name: customName || undefined,
        notes: customNotes || undefined,
        clusterNameLookup,
      });
      deps.notifySavesChanged('save_imported');
      res.status(201).json(imported);
    } catch (err) {
      sendError(res, err, 400);
    } finally {
      cleanup();
    }
  });

  router.post('/saves/import-local', express.json({ limit: '64kb' }), async (req: Request, res: Response) => {
    try {
      const filePath = typeof req.body?.filePath === 'string' ? req.body.filePath : '';
      const name = typeof req.body?.name === 'string' ? req.body.name : undefined;
      const notes = typeof req.body?.notes === 'string' ? req.body.notes : undefined;
      const catalog = await deps.supervisor.getCatalog();
      const imported = await deps.saveLibrary.importSaveFromLocalPath(filePath, {
        name,
        notes,
        clusterNameLookup: (clusterId) =>
          catalog.clusters.find((c) => c.id === clusterId)?.name || clusterId || '未知星群',
      });
      deps.notifySavesChanged('save_imported');
      res.status(201).json(imported);
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/saves/:id', (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      const meta = deps.saveLibrary.getSaveMeta(saveId);
      if (!meta) {
        res.status(404).json({ error: `存档 '${saveId}' 不存在` });
        return;
      }
      const status = deps.supervisor.getStatus();
      const isActive = status.activeSaveId === saveId;
      const latestTelemetry = deps.supervisor.getLatestTelemetryForSave(saveId);
      const events = deps.saveLibrary.openDb(saveId).queryEvents(50);
      res.json({
        save: meta,
        isActive,
        runtimeState: isActive ? status.mode : 'stopped',
        latestTelemetry,
        events,
      });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.patch('/saves/:id', express.json({ limit: '128kb' }), (req: Request, res: Response) => {
    try {
      const updated = deps.saveLibrary.updateSaveMeta(req.params.id, {
        name: req.body?.name,
        notes: req.body?.notes,
        serverSettings: req.body?.serverSettings,
      });
      deps.notifySavesChanged('save_updated');
      res.json({ save: updated });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.delete('/saves/:id', (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      const status = deps.supervisor.getStatus();
      if (status.activeSaveId === saveId && status.mode !== 'stopped') {
        res.status(409).json({ error: '该存档正在运行中，请先停止服务器后再删除' });
        return;
      }
      deps.saveLibrary.deleteSave(saveId);
      deps.notifySavesChanged('save_deleted');
      res.json({ ok: true });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.post('/saves/:id/start', express.json({ limit: '32kb' }), async (req: Request, res: Response) => {
    try {
      const switchIfRunning = Boolean(req.body?.switchIfRunning);
      const status = await deps.supervisor.startSave(req.params.id, { switchIfRunning });
      res.json({ ok: true, status });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.post('/saves/:id/stop', async (req: Request, res: Response) => {
    try {
      const status = deps.supervisor.getStatus();
      if (status.activeSaveId !== req.params.id) {
        res.json({ ok: true, status, message: '该存档当前未在运行' });
        return;
      }
      const next = await deps.supervisor.stopActiveServer('panel-save-stop');
      res.json({ ok: true, status: next });
    } catch (err) {
      sendError(res, err, 500);
    }
  });

  // ---- Per-Save Backups & Checkpoints ----

  router.post('/saves/:id/backup', express.json({ limit: '32kb' }), async (req: Request, res: Response) => {
    try {
      const tag = typeof req.body?.tag === 'string' ? req.body.tag : undefined;
      const result = await deps.supervisor.triggerBackupForSave(req.params.id, tag);
      deps.notifySavesChanged('save_backed_up');
      res.json(result);
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/saves/:id/backups', async (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      await deps.supervisor.syncActiveSaveArtifacts(saveId);
      const backups = deps.saveLibrary.listBackups(saveId);
      res.json({ backups });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/saves/:id/backups/download', async (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      const relFile = typeof req.query.file === 'string' ? req.query.file : '';
      await deps.supervisor.syncActiveSaveArtifacts(saveId);
      const absPath = deps.saveLibrary.resolveSafeDownloadPath(saveId, relFile);
      res.setHeader('Content-Disposition', buildContentDisposition(path.basename(absPath)));
      res.setHeader('Content-Type', 'application/octet-stream');
      const stream = fs.createReadStream(absPath);
      stream.on('error', (err) => {
        if (!res.headersSent) {
          sendError(res, err, 500);
        } else {
          res.destroy(err);
        }
      });
      stream.pipe(res);
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.post('/saves/:id/backups/restore', express.json({ limit: '32kb' }), async (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      const relFile = typeof req.body?.file === 'string' ? req.body.file : '';
      const autoRestart = Boolean(req.body?.autoRestart);
      if (!relFile) {
        res.status(400).json({ error: '缺少要恢复的备份文件路径 file' });
        return;
      }

      const st = deps.supervisor.getStatus();
      const wasRunningThisSave = st.activeSaveId === saveId && st.mode !== 'stopped';
      if (wasRunningThisSave) {
        await deps.supervisor.stopActiveServer('restore-backup');
      }

      const restored = await deps.saveLibrary.restoreBackup(saveId, relFile);
      deps.notifySavesChanged('backup_restored');

      let restarted = false;
      let restartWarning: string | undefined;
      if (autoRestart || wasRunningThisSave) {
        try {
          await deps.supervisor.startSave(saveId, { switchIfRunning: false });
          restarted = true;
        } catch (startErr) {
          restartWarning = startErr instanceof Error ? startErr.message : String(startErr);
        }
      }
      res.json({
        ok: true,
        ...restored,
        restarted,
        warning: restartWarning,
      });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  // ---- Per-Save Telemetry, Logs, Players & Diagnostic ZIP ----

  router.get('/saves/:id/metrics', (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      if (!deps.saveLibrary.getSaveMeta(saveId)) {
        res.status(404).json({ error: `存档 '${saveId}' 不存在` });
        return;
      }
      const rawRange = String(req.query.range || '15m');
      const validRanges: MetricsRange[] = ['15m', '1h', '6h', '24h', '7d'];
      const range: MetricsRange = validRanges.includes(rawRange as MetricsRange)
        ? (rawRange as MetricsRange)
        : '15m';
      const data = deps.saveLibrary.openDb(saveId).queryMetrics(range);
      res.json(data);
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/saves/:id/logs', (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      if (!deps.saveLibrary.getSaveMeta(saveId)) {
        res.status(404).json({ error: `存档 '${saveId}' 不存在` });
        return;
      }
      const result = deps.saveLibrary.openDb(saveId).queryLogs({
        level: typeof req.query.level === 'string' ? req.query.level : undefined,
        tag: typeof req.query.tag === 'string' ? req.query.tag : undefined,
        q: typeof req.query.q === 'string' ? req.query.q : undefined,
        regex: req.query.regex === '1' || req.query.regex === 'true',
        from: req.query.from ? Number(req.query.from) : undefined,
        to: req.query.to ? Number(req.query.to) : undefined,
        limit: req.query.limit ? Number(req.query.limit) : 200,
        offset: req.query.offset ? Number(req.query.offset) : 0,
      });
      res.json(result);
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/saves/:id/events', (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      if (!deps.saveLibrary.getSaveMeta(saveId)) {
        res.status(404).json({ error: `存档 '${saveId}' 不存在` });
        return;
      }
      const limit = req.query.limit ? Number(req.query.limit) : 100;
      res.json({ events: deps.saveLibrary.openDb(saveId).queryEvents(limit) });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/saves/:id/players', (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      if (!deps.saveLibrary.getSaveMeta(saveId)) {
        res.status(404).json({ error: `存档 '${saveId}' 不存在` });
        return;
      }
      const latest = deps.supervisor.getLatestTelemetryForSave(saveId);
      res.json({
        isLive: deps.supervisor.getStatus().activeSaveId === saveId,
        players: latest?.players || [],
      });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/saves/:id/diagnostics.zip', (req: Request, res: Response) => {
    try {
      const saveId = req.params.id;
      const meta = deps.saveLibrary.getSaveMeta(saveId);
      if (!meta) {
        res.status(404).json({ error: `存档 '${saveId}' 不存在` });
        return;
      }
      const db = deps.saveLibrary.openDb(saveId);
      const latestTelemetry = deps.supervisor.getLatestTelemetryForSave(saveId);
      const csv30m = db.exportMetricsCsv(30);
      const logs5000 = db.exportRecentLogsJsonl(5000);
      const events = db.queryEvents(500);

      const entries: ZipWriteEntry[] = [
        { name: 'meta.json', content: JSON.stringify(meta, null, 2) + '\n' },
        {
          name: 'latest_telemetry.json',
          content: JSON.stringify(latestTelemetry ?? { note: '暂无遥测数据' }, null, 2) + '\n',
        },
        { name: 'metrics_30m.csv', content: csv30m },
        { name: 'logs_recent.jsonl', content: logs5000 },
        { name: 'events_recent.json', content: JSON.stringify(events, null, 2) + '\n' },
      ];

      const isActive = deps.supervisor.getStatus().activeSaveId === saveId;
      const playerLogPath = deps.saveLibrary.getLatestArchivedPlayerLog(
        saveId,
        isActive ? deps.getConfig().serverRunHome : undefined,
      );
      if (playerLogPath && fs.existsSync(playerLogPath)) {
        const stat = fs.statSync(playerLogPath);
        // Cap Player.log inclusion to tail 25 MB to keep diagnostic bundle crisp & fast
        if (stat.size <= 25 * 1024 * 1024) {
          entries.push({ name: 'Player.log', filePath: playerLogPath });
        } else {
          const tailLen = 25 * 1024 * 1024;
          const buf = Buffer.alloc(tailLen);
          const fd = fs.openSync(playerLogPath, 'r');
          try {
            fs.readSync(fd, buf, 0, tailLen, stat.size - tailLen);
          } finally {
            fs.closeSync(fd);
          }
          entries.push({ name: 'Player.log', content: buf });
        }
      } else {
        entries.push({
          name: 'Player.log',
          content: '(尚未归档 Player.log)\n',
        });
      }

      const zipName = `diagnostics_${meta.name}_${saveId.slice(-8)}.zip`;
      res.setHeader('Content-Type', 'application/zip');
      res.setHeader('Content-Disposition', buildContentDisposition(zipName));
      const zipStream = createZipStream(entries);
      zipStream.on('error', (err) => {
        if (!res.headersSent) {
          sendError(res, err, 500);
        } else {
          res.destroy(err);
        }
      });
      zipStream.pipe(res);
    } catch (err) {
      sendError(res, err, 500);
    }
  });

  // ---- System Settings & Host Runtime Info ----

  router.get('/settings', (_req: Request, res: Response) => {
    res.json({
      config: toPublicConfig(deps.getConfig(), deps.dataDir, deps.initialPasswordPath),
    });
  });

  router.patch('/settings', express.json({ limit: '64kb' }), (req: Request, res: Response) => {
    try {
      const cur = deps.getConfig();
      const b = req.body || {};
      const next: PanelConfig = { ...cur };

      if (typeof b.moonoExe === 'string' && b.moonoExe.trim()) next.moonoExe = b.moonoExe.trim();
      if (typeof b.gameDir === 'string' && b.gameDir.trim()) next.gameDir = b.gameDir.trim();
      if (typeof b.serverRunHome === 'string' && b.serverRunHome.trim()) {
        assertSafeRunHome(b.serverRunHome.trim());
        next.serverRunHome = b.serverRunHome.trim();
      }
      if (typeof b.gamePort === 'number' && b.gamePort >= 1024 && b.gamePort <= 65534) {
        next.gamePort = Math.floor(b.gamePort);
      }
      if (typeof b.bridgePort === 'number' && b.bridgePort >= 1024 && b.bridgePort <= 65535) {
        next.bridgePort = Math.floor(b.bridgePort);
      }
      if (typeof b.defaultMaxPlayers === 'number' && b.defaultMaxPlayers >= 1 && b.defaultMaxPlayers <= 64) {
        next.defaultMaxPlayers = Math.floor(b.defaultMaxPlayers);
      }
      if (typeof b.lanAddress === 'string') next.lanAddress = b.lanAddress.trim();
      if (typeof b.tailscaleAddress === 'string') next.tailscaleAddress = b.tailscaleAddress.trim();
      if (typeof b.gcMode === 'string' && b.gcMode.trim()) next.gcMode = b.gcMode.trim();
      if (typeof b.sessionTtlHours === 'number' && b.sessionTtlHours >= 1 && b.sessionTtlHours <= 720) {
        next.sessionTtlHours = Math.floor(b.sessionTtlHours);
      }

      deps.setConfig(next);
      savePanelConfig(deps.configPath, next);
      deps.supervisor.notifyConfigChanged();
      res.json({
        ok: true,
        config: toPublicConfig(next, deps.dataDir, deps.initialPasswordPath),
      });
    } catch (err) {
      sendError(res, err, 400);
    }
  });

  router.get('/system/info', (_req: Request, res: Response) => {
    const cfg = deps.getConfig();
    res.json({
      hostName: os.hostname(),
      platform: `${os.platform()} ${os.release()} (${os.arch()})`,
      nodeVersion: process.version,
      cpuModel: os.cpus()[0]?.model || 'Unknown CPU',
      cpuCores: os.cpus().length,
      totalMemoryMb: Math.round(os.totalmem() / (1024 * 1024)),
      freeMemoryMb: Math.round(os.freemem() / (1024 * 1024)),
      uptimeSec: Math.floor(os.uptime()),
      dataDir: deps.dataDir,
      moonoExeExists: fs.existsSync(cfg.moonoExe),
      gameDirExists: fs.existsSync(cfg.gameDir),
      serverRunHomeExists: fs.existsSync(cfg.serverRunHome),
      wsClients: deps.getWsClientCount(),
      status: deps.supervisor.getStatus(),
    });
  });

  return router;
}
