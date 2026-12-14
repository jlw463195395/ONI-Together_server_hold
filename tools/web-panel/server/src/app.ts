import fs from 'node:fs';
import http from 'node:http';
import path from 'node:path';
import type { AddressInfo } from 'node:net';
import express from 'express';
import { WebSocketServer, WebSocket } from 'ws';
import type { PanelConfig, WsServerMessage } from './types.js';
import { AuthService } from './auth.js';
import { loadOrCreatePanelConfig, PANEL_ROOT_DIR } from './config.js';
import { SaveDbPool } from './db.js';
import { createApiRouter } from './routes.js';
import { SaveLibrary } from './saveLibrary.js';
import { ServerSupervisor } from './supervisor.js';

export interface CreatePanelAppOptions {
  dataDir?: string;
  clientDistDir?: string;
  pollIntervalMs?: number;
  gracefulStopTimeoutMs?: number;
  bridgeBaseUrlOverride?: string;
  authRateLimit?: { maxFailures?: number; windowMs?: number; lockoutMs?: number; trustProxy?: boolean };
  disableBackgroundLoop?: boolean;
  spawnProcess?: ConstructorParameters<typeof ServerSupervisor>[0]['spawnProcess'];
}

export interface PanelAppInstance {
  app: express.Express;
  server: http.Server;
  wss: WebSocketServer;
  auth: AuthService;
  saveLibrary: SaveLibrary;
  supervisor: ServerSupervisor;
  dbPool: SaveDbPool;
  dataDir: string;
  configPath: string;
  initialPasswordPath: string;
  generatedInitialPassword: string | null;
  getConfig: () => PanelConfig;
  listen: (port?: number, host?: string) => Promise<{ host: string; port: number }>;
  close: () => Promise<void>;
}

export function createPanelApp(opts: CreatePanelAppOptions = {}): PanelAppInstance {
  const loaded = loadOrCreatePanelConfig(opts.dataDir);
  let currentConfig: PanelConfig = loaded.config;
  const getConfig = () => currentConfig;
  const setConfig = (next: PanelConfig) => {
    currentConfig = next;
  };

  const auth = new AuthService(getConfig, opts.authRateLimit);
  const dbPool = new SaveDbPool();
  const saveLibrary = new SaveLibrary(loaded.dataDir, dbPool);

  const wss = new WebSocketServer({ noServer: true });
  const broadcast = (msg: WsServerMessage) => {
    if (wss.clients.size === 0) return;
    const raw = JSON.stringify(msg);
    for (const client of wss.clients) {
      if (client.readyState === WebSocket.OPEN) {
        try {
          client.send(raw);
        } catch {
          // ignore broken pipe
        }
      }
    }
  };

  const supervisor = new ServerSupervisor({
    dataDir: loaded.dataDir,
    getConfig,
    saveLibrary,
    onBroadcast: broadcast,
    pollIntervalMs: opts.pollIntervalMs ?? 2000,
    gracefulStopTimeoutMs: opts.gracefulStopTimeoutMs ?? 45_000,
    bridgeBaseUrlOverride: opts.bridgeBaseUrlOverride,
    spawnProcess: opts.spawnProcess,
  });

  const app = express();
  app.disable('x-powered-by');

  // Security headers
  app.use((_req, res, next) => {
    res.setHeader('X-Content-Type-Options', 'nosniff');
    res.setHeader('X-Frame-Options', 'SAMEORIGIN');
    res.setHeader('Referrer-Policy', 'same-origin');
    next();
  });

  const apiRouter = createApiRouter({
    getConfig,
    setConfig,
    dataDir: loaded.dataDir,
    configPath: loaded.configPath,
    initialPasswordPath: loaded.initialPasswordPath,
    auth,
    saveLibrary,
    supervisor,
    getWsClientCount: () => wss.clients.size,
    notifySavesChanged: (reason) => broadcast({ type: 'saves_changed', reason }),
  });

  app.use('/api', apiRouter);

  // Unknown API routes always return JSON 404 (never leak SPA HTML for /api/*)
  app.use('/api', (_req, res) => {
    res.status(404).json({ error: 'API 端点不存在' });
  });

  // Serve built production frontend static files
  const clientDistDir = opts.clientDistDir || path.join(PANEL_ROOT_DIR, 'client', 'dist');
  if (fs.existsSync(clientDistDir)) {
    app.use(express.static(clientDistDir, { index: false, maxAge: '1h' }));
    app.get('*', (req, res) => {
      const indexFile = path.join(clientDistDir, 'index.html');
      if (fs.existsSync(indexFile)) {
        res.sendFile(indexFile);
      } else {
        res.status(503).send('Web UI 尚未构建，请先运行 npm run build');
      }
    });
  } else {
    app.get('*', (_req, res) => {
      res
        .status(503)
        .type('text/plain; charset=utf-8')
        .send('ONI Together Web Panel 前端尚未构建（缺少 client/dist）。请执行 npm run build。');
    });
  }

  const server = http.createServer(app);

  // Strict WebSocket authentication on HTTP upgrade!
  server.on('upgrade', (req, socket, head) => {
    const reqUrl = new URL(req.url || '/', 'http://127.0.0.1');
    if (reqUrl.pathname !== '/ws') {
      socket.write('HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n');
      socket.destroy();
      return;
    }

    const session = auth.verifyRequest(req);
    if (!session) {
      socket.write('HTTP/1.1 401 Unauthorized\r\nConnection: close\r\n\r\n');
      socket.destroy();
      return;
    }

    wss.handleUpgrade(req, socket, head, (ws) => {
      wss.emit('connection', ws, req);
    });
  });

  wss.on('connection', (ws) => {
    try {
      const status = supervisor.getStatus();
      ws.send(JSON.stringify({ type: 'status', payload: status } satisfies WsServerMessage));
      if (status.activeSaveId) {
        const snap = supervisor.getLatestTelemetryForSave(status.activeSaveId);
        if (snap) {
          ws.send(
            JSON.stringify({
              type: 'telemetry',
              saveId: status.activeSaveId,
              payload: snap,
            } satisfies WsServerMessage),
          );
        }
      }
    } catch {
      // ignore initial push error
    }
  });

  if (!opts.disableBackgroundLoop) {
    supervisor.startBackgroundLoop();
  }

  return {
    app,
    server,
    wss,
    auth,
    saveLibrary,
    supervisor,
    dbPool,
    dataDir: loaded.dataDir,
    configPath: loaded.configPath,
    initialPasswordPath: loaded.initialPasswordPath,
    generatedInitialPassword: loaded.generatedInitialPassword,
    getConfig,
    listen(port?: number, host?: string) {
      const targetPort = port ?? currentConfig.port;
      const targetHost = host ?? currentConfig.host;
      return new Promise((resolve, reject) => {
        server.once('error', reject);
        server.listen(targetPort, targetHost, () => {
          server.off('error', reject);
          const addr = server.address() as AddressInfo;
          resolve({ host: addr.address, port: addr.port });
        });
      });
    },
    async close() {
      supervisor.stopBackgroundLoop();
      for (const client of wss.clients) {
        try {
          client.terminate();
        } catch {
          // ignore
        }
      }
      await new Promise<void>((resolve) => wss.close(() => resolve()));
      await new Promise<void>((resolve) => {
        if (!server.listening) {
          resolve();
          return;
        }
        server.close(() => resolve());
      });
      dbPool.closeAll();
    },
  };
}
