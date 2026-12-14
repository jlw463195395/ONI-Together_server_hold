import assert from 'node:assert/strict';
import { EventEmitter } from 'node:events';
import fs from 'node:fs';
import http from 'node:http';
import type { AddressInfo } from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { PassThrough } from 'node:stream';
import { after, describe, it } from 'node:test';
import WebSocket from 'ws';
import yauzl from 'yauzl';
import { createPanelApp, type PanelAppInstance } from '../src/app.js';
import { normalizeSnapshotList } from '../src/bridgeClient.js';
import { hashPassword, verifyPassword } from '../src/config.js';
import { SaveDatabase } from '../src/db.js';
import { normalizeRawLogLines } from '../src/logNormalizer.js';
import {
  buildSyntheticOniSaveBuffer,
  parseOniSaveHeaderFromBuffer,
  parseOniSaveHeaderFromFile,
} from '../src/savParser.js';
import type { TelemetrySnapshot } from '../src/types.js';
import { createZipBuffer, safeExtractSaveZip, validateZipEntryPath } from '../src/zipUtil.js';

function makeTempDir(prefix: string): string {
  return fs.mkdtempSync(path.join(os.tmpdir(), `oni-panel-test-${prefix}-`));
}

function extractCookieValue(setCookieHeader: string | null): string {
  if (!setCookieHeader) return '';
  return setCookieHeader.split(';')[0].trim();
}

function buildManualZipWithRawEntryName(entryName: string, content: Buffer): Buffer {
  // Minimal valid uncompressed (STORE) ZIP with exact raw entryName bytes (allows crafting '../evil.sav' for security test)
  const nameBuf = Buffer.from(entryName, 'utf8');
  const crc = 0; // CRC ignored when yauzl validates filename before reading stream
  const localHeader = Buffer.alloc(30);
  localHeader.writeUInt32LE(0x04034b50, 0); // local file header sig
  localHeader.writeUInt16LE(20, 4); // version needed
  localHeader.writeUInt16LE(0x0800, 6); // UTF-8 flag
  localHeader.writeUInt16LE(0, 8); // compression = STORE
  localHeader.writeUInt32LE(crc, 14);
  localHeader.writeUInt32LE(content.length, 18);
  localHeader.writeUInt32LE(content.length, 22);
  localHeader.writeUInt16LE(nameBuf.length, 26);
  localHeader.writeUInt16LE(0, 28);

  const centralOffset = localHeader.length + nameBuf.length + content.length;
  const centralHeader = Buffer.alloc(46);
  centralHeader.writeUInt32LE(0x02014b50, 0); // central dir sig
  centralHeader.writeUInt16LE(20, 4);
  centralHeader.writeUInt16LE(20, 6);
  centralHeader.writeUInt16LE(0x0800, 8);
  centralHeader.writeUInt16LE(0, 10);
  centralHeader.writeUInt32LE(crc, 16);
  centralHeader.writeUInt32LE(content.length, 20);
  centralHeader.writeUInt32LE(content.length, 24);
  centralHeader.writeUInt16LE(nameBuf.length, 28);
  centralHeader.writeUInt16LE(0, 30);
  centralHeader.writeUInt16LE(0, 32);
  centralHeader.writeUInt32LE(0, 42); // relative offset of local header

  const centralSize = centralHeader.length + nameBuf.length;
  const eocd = Buffer.alloc(22);
  eocd.writeUInt32LE(0x06054b50, 0);
  eocd.writeUInt16LE(1, 8);
  eocd.writeUInt16LE(1, 10);
  eocd.writeUInt32LE(centralSize, 12);
  eocd.writeUInt32LE(centralOffset, 16);
  eocd.writeUInt16LE(0, 20);

  return Buffer.concat([localHeader, nameBuf, content, centralHeader, nameBuf, eocd]);
}

async function listZipEntryNames(buf: Buffer): Promise<Map<string, Buffer>> {
  return new Promise((resolve, reject) => {
    yauzl.fromBuffer(buf, { lazyEntries: true }, (err, zipfile) => {
      if (err || !zipfile) {
        reject(err || new Error('open failed'));
        return;
      }
      const files = new Map<string, Buffer>();
      zipfile.on('error', reject);
      zipfile.on('end', () => resolve(files));
      zipfile.on('entry', (entry) => {
        if (entry.fileName.endsWith('/')) {
          zipfile.readEntry();
          return;
        }
        zipfile.openReadStream(entry, (sErr, stream) => {
          if (sErr || !stream) {
            reject(sErr || new Error('stream failed'));
            return;
          }
          const chunks: Buffer[] = [];
          stream.on('data', (c: Buffer) => chunks.push(c));
          stream.on('error', reject);
          stream.on('end', () => {
            files.set(entry.fileName, Buffer.concat(chunks));
            zipfile.readEntry();
          });
        });
      });
      zipfile.readEntry();
    });
  });
}

function connectWs(url: string, cookie?: string): Promise<{ ws?: WebSocket; statusCode?: number; firstMessage?: unknown }> {
  return new Promise((resolve) => {
    const ws = new WebSocket(url, {
      headers: cookie ? { Cookie: cookie } : undefined,
    });
    let settled = false;
    ws.once('unexpected-response', (_req, res) => {
      if (settled) return;
      settled = true;
      resolve({ statusCode: res.statusCode });
    });
    ws.once('message', (data) => {
      if (settled) return;
      settled = true;
      resolve({ ws, statusCode: 101, firstMessage: JSON.parse(String(data)) });
    });
    ws.once('error', () => {
      if (settled) return;
      settled = true;
      resolve({ statusCode: 0 });
    });
  });
}

function makeSampleTelemetry(ts: number, overrides?: Partial<TelemetrySnapshot>): TelemetrySnapshot {
  return {
    ts,
    saveId: 'test-save',
    state: 'running',
    colonyName: '星港基地',
    protocolVersion: 30,
    uptimeSec: 120,
    cycle: 42,
    cyclePercent: 55,
    effectiveSpeed: 1,
    speedLimiter: 'Alice',
    globalPaused: false,
    fps: 60.5,
    targetFps: 64,
    activeTickRate: 20,
    frameMsAvg: 8.4,
    frameMsP95: 14.2,
    sim200Ms: 11.5,
    workingSetMb: 4820,
    managedHeapMb: 1240,
    gcGen0: 120,
    gcGen1: 15,
    gcGen2: 3,
    hostCpuPct: 24.5,
    hostRamPct: 41.2,
    hostRamUsedMb: 13200,
    hostRamTotalMb: 32768,
    onlinePlayers: 2,
    maxPlayers: 8,
    activeWorlds: 3,
    pausedWorlds: 1,
    errorCountSession: 0,
    warnCountSession: 1,
    network: {
      txKbps: 82.4,
      rxKbps: 14.1,
      cellDeltaKbps: 28.0,
      oxySyncKbps: 18.2,
      animKbps: 12.1,
      conduitKbps: 9.4,
      storageKbps: 6.2,
      choresKbps: 4.5,
      commandsKbps: 4.0,
    },
    syncHealth: {
      storageMismatches: 1,
      storageBackoffs: 0,
      oxySyncDirtyQueue: 14,
      pendingCommands: 2,
      hotJoinSessions: 0,
    },
    entities: {
      dupes: 12,
      critters: 35,
      plantsTotal: 90,
      plantsHealthy: 86,
      plantsWilting: 4,
      buildings: 640,
      pickupables: 1250,
      rockets: 1,
    },
    players: [],
    worlds: [],
    ...overrides,
  };
}

// =========================================================================
// 1. Unit Tests: Password Hashing, ONI .sav Header Parser, SQLite DB, ZIP
// =========================================================================

describe('Unit: Password hashing (scrypt)', () => {
  it('generates distinct salts and verifies matching vs wrong passwords', () => {
    const a = hashPassword('MyStr0ng!Pass#188');
    const b = hashPassword('MyStr0ng!Pass#188');
    assert.notEqual(a.salt, b.salt);
    assert.notEqual(a.hash, b.hash);
    assert.equal(verifyPassword('MyStr0ng!Pass#188', a.salt, a.hash), true);
    assert.equal(verifyPassword('WrongPassword', a.salt, a.hash), false);
    assert.equal(verifyPassword('', a.salt, a.hash), false);
    assert.equal(verifyPassword('MyStr0ng!Pass#188', a.salt, 'not-hex'), false);
  });
});

describe('Unit: ONI .sav SaveGameHeader parser', () => {
  const tmpDir = makeTempDir('sav');
  after(() => fs.rmSync(tmpDir, { recursive: true, force: true }));

  it('parses modern headerVersion=1 SaveGameHeader from buffer and disk file', async () => {
    const gameInfo = {
      numberOfCycles: 128,
      numberOfDuplicants: 14,
      baseName: '星港一号',
      isAutoSave: false,
      originalSaveName: '星港一号/星港一号.sav',
      saveMajorVersion: 7,
      saveMinorVersion: 36,
      clusterId: 'clusters/OniTogetherSharedUniverse',
      worldTraits: ['traits/GeoActive', 'traits/MetalRich'],
      sandboxEnabled: false,
      colonyGuid: 'a1b2c3d4-e5f6-7890-abcd-ef0123456789',
      dlcIds: ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID'],
      dlcId: 'EXPANSION1_ID',
    };
    const bigBody = Buffer.alloc(64 * 1024, 0xab);
    const buf = buildSyntheticOniSaveBuffer(gameInfo, {
      buildVersion: 764961,
      headerVersion: 1,
      isCompressed: true,
      body: bigBody,
    });

    const parsedBuf = parseOniSaveHeaderFromBuffer(buf);
    assert.equal(parsedBuf.buildVersion, 764961);
    assert.equal(parsedBuf.headerVersion, 1);
    assert.equal(parsedBuf.isCompressed, true);
    assert.equal(parsedBuf.numberOfCycles, 128);
    assert.equal(parsedBuf.numberOfDuplicants, 14);
    assert.equal(parsedBuf.baseName, '星港一号');
    assert.equal(parsedBuf.clusterId, 'clusters/OniTogetherSharedUniverse');
    assert.deepEqual(parsedBuf.dlcIds, ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID']);
    assert.deepEqual(parsedBuf.worldTraits, ['traits/GeoActive', 'traits/MetalRich']);
    assert.equal(parsedBuf.colonyGuid, 'a1b2c3d4-e5f6-7890-abcd-ef0123456789');

    const savPath = path.join(tmpDir, 'colony.sav');
    fs.writeFileSync(savPath, buf);
    const parsedFile = await parseOniSaveHeaderFromFile(savPath);
    assert.equal(parsedFile.baseName, '星港一号');
    assert.equal(parsedFile.numberOfCycles, 128);
    assert.equal(parsedFile.saveMajorVersion, 7);
    assert.equal(parsedFile.saveMinorVersion, 36);
  });

  it('parses legacy headerVersion=0 (12-byte prefix) and rejects invalid/truncated buffers', () => {
    const legacy = buildSyntheticOniSaveBuffer(
      { numberOfCycles: 5, numberOfDuplicants: 3, baseName: 'LegacyBase', dlcId: '' },
      { headerVersion: 0 },
    );
    const parsed = parseOniSaveHeaderFromBuffer(legacy);
    assert.equal(parsed.headerVersion, 0);
    assert.equal(parsed.baseName, 'LegacyBase');
    assert.equal(parsed.numberOfCycles, 5);

    assert.throws(() => parseOniSaveHeaderFromBuffer(Buffer.from('short')), /文件长度不足/);
    const badSize = Buffer.alloc(32);
    badSize.writeInt32LE(-5, 4);
    assert.throws(() => parseOniSaveHeaderFromBuffer(badSize), /存档头长度/);
    const badJson = Buffer.alloc(24);
    badJson.writeUInt32LE(700000, 0);
    badJson.writeInt32LE(8, 4);
    badJson.writeUInt32LE(1, 8);
    badJson.writeInt32LE(1, 12);
    badJson.write('not-json', 16, 'utf8');
    assert.throws(() => parseOniSaveHeaderFromBuffer(badJson), /JSON/);
  });
});

describe('Unit: SQLite telemetry, 1m rollups & structured log search', () => {
  const tmpDir = makeTempDir('sqlite');
  after(() => fs.rmSync(tmpDir, { recursive: true, force: true }));

  it('inserts raw samples, aggregates 1m rollups, and filters logs by level/tag/keyword/regex/time', () => {
    const db = new SaveDatabase(path.join(tmpDir, 'telemetry.sqlite'));
    const baseMin = Math.floor(Date.now() / 60_000) * 60_000 - 5 * 60_000;

    // 2 samples in minute 0, 1 sample in minute 1
    db.insertTelemetrySample(makeSampleTelemetry(baseMin + 2000, { fps: 50, frameMsP95: 12, workingSetMb: 4000, onlinePlayers: 1 }));
    db.insertTelemetrySample(makeSampleTelemetry(baseMin + 4000, { fps: 60, frameMsP95: 22, workingSetMb: 4200, onlinePlayers: 3 }));
    db.insertTelemetrySample(makeSampleTelemetry(baseMin + 62_000, { fps: 64, frameMsP95: 9, workingSetMb: 4400, onlinePlayers: 2 }));

    const raw15m = db.queryMetrics('15m');
    assert.equal(raw15m.resolution, 'raw');
    assert.equal(raw15m.points.length, 3);
    assert.equal(raw15m.points[0].fps, 50);
    assert.equal(raw15m.points[2].fps, 64);

    const rollup6h = db.queryMetrics('6h');
    assert.equal(rollup6h.resolution, '1m');
    assert.equal(rollup6h.points.length, 2);
    assert.equal(rollup6h.points[0].fps, 55); // avg(50, 60)
    assert.equal(rollup6h.points[0].frameMsP95, 22); // max(12, 22)
    assert.equal(rollup6h.points[0].workingSetMb, 4100); // avg(4000, 4200)
    assert.equal(rollup6h.points[0].onlinePlayers, 3); // max(1, 3)

    // Normalize raw log lines with multi-line C# stack trace grouping
    const normalized = normalizeRawLogLines(
      [
        '[StorageReconciler] Mismatch detected on world w1 bin#42 (backoff=2)',
        '[PlantSyncer] NullReferenceException while updating wilt state',
        '  at ONI_Together.PlantSyncer.Update () [0x00012] in <abc>:0',
        '  at UnityEngine.Debug:LogException(Exception)',
        '[Chat] Alice: 大家好！',
      ],
      'player_log',
      'sess1',
      1,
      baseMin + 10_000,
    );
    assert.equal(normalized.length, 3);
    assert.equal(normalized[0].level, 'WARN');
    assert.equal(normalized[0].tag, 'StorageReconciler');
    assert.equal(normalized[1].level, 'ERROR');
    assert.match(normalized[1].detail || '', /PlantSyncer\.Update/);
    assert.equal(normalized[2].level, 'CHAT');

    db.insertLogs(normalized);

    const errLogs = db.queryLogs({ level: 'ERROR' });
    assert.equal(errLogs.total, 1);
    assert.equal(errLogs.entries[0].tag, 'PlantSyncer');
    assert.equal(errLogs.countsByLevel.ERROR, 1);
    assert.equal(errLogs.countsByLevel.WARN, 1);
    assert.equal(errLogs.countsByLevel.CHAT, 1);

    const tagLogs = db.queryLogs({ tag: 'StorageReconciler' });
    assert.equal(tagLogs.total, 1);

    const regexLogs = db.queryLogs({ q: 'bin#\\d+', regex: true });
    assert.equal(regexLogs.total, 1);
    assert.equal(regexLogs.entries[0].tag, 'StorageReconciler');

    const csv = db.exportMetricsCsv(30);
    assert.match(csv, /^timestamp_iso,ts_ms,cycle,fps/);
    assert.equal(csv.trim().split('\n').length, 4); // header + 3 samples

    db.close();
  });
});

describe('Unit: ZIP path traversal & player_key.txt stripping', () => {
  const tmpDir = makeTempDir('zip');
  after(() => fs.rmSync(tmpDir, { recursive: true, force: true }));

  it('rejects traversal paths and strips player_key.txt on extraction', async () => {
    assert.equal(validateZipEntryPath('../evil.sav').safe, false);
    assert.equal(validateZipEntryPath('foo/../../evil.sav').safe, false);
    assert.equal(validateZipEntryPath('/etc/passwd').safe, false);
    assert.equal(validateZipEntryPath('C:\\Windows\\evil.sav').safe, false);
    assert.equal(validateZipEntryPath('MyColony/MyColony.sav').safe, true);

    const evilZipPath = path.join(tmpDir, 'evil.zip');
    fs.writeFileSync(evilZipPath, buildManualZipWithRawEntryName('../escaped.sav', Buffer.from('bad')));
    const evilDest = path.join(tmpDir, 'evil_out');
    await assert.rejects(() => safeExtractSaveZip(evilZipPath, evilDest));
    assert.equal(fs.existsSync(path.join(tmpDir, 'escaped.sav')), false);

    const goodSav = buildSyntheticOniSaveBuffer({ baseName: 'SafeColony', numberOfCycles: 12, numberOfDuplicants: 6 });
    const safeZipBuf = await createZipBuffer([
      { name: 'SafeColony/SafeColony.sav', content: goodSav },
      { name: 'SafeColony/player_key.txt', content: 'guid:PERSONAL_SECRET_KEY' },
      { name: 'SafeColony/oni_together_checkpoints/player_key.txt', content: 'guid:NESTED_SECRET' },
      { name: 'SafeColony/oni_together_checkpoints/cp_manual_20261214_c12p30.sav', content: goodSav },
    ]);
    const safeZipPath = path.join(tmpDir, 'safe.zip');
    fs.writeFileSync(safeZipPath, safeZipBuf);
    const outDir = path.join(tmpDir, 'safe_out');
    const extracted = await safeExtractSaveZip(safeZipPath, outDir);
    assert.equal(extracted.savFiles.length, 1);
    assert.equal(extracted.checkpointFiles.length, 1);
    assert.equal(extracted.strippedFiles.length, 2);
    assert.equal(fs.existsSync(path.join(outDir, 'SafeColony', 'player_key.txt')), false);
    assert.equal(
      fs.existsSync(path.join(outDir, 'SafeColony', 'oni_together_checkpoints', 'player_key.txt')),
      false,
    );
  });
});

describe('Unit: sync snapshot list normalization', () => {
  it('maps the bridge snapshot list, tolerating a missing status file', () => {
    const list = normalizeSnapshotList({
      ok: true,
      root: 'D:/oni-dedicated/server/snapshots',
      running: 'idle',
      snapshots: [
        {
          tag: 'live1',
          createdUtc: '2026-12-14T10:00:00Z',
          summary: 'client=alice missingOnClient=2\nclient=bob missingOnClient=0\n',
          status: {
            phase: 'Done',
            result: 'ok',
            clients: [
              { id: '7', name: 'alice', ready: true, captured: true, uploaded: true, failed: null },
              { id: '8', name: 'bob', ready: false, captured: false, uploaded: false, failed: 'no ready reply within 20 s' },
            ],
          },
          files: [{ name: 'host.snap.gz', bytes: 1234 }],
        },
        { tag: 'old', createdUtc: '2026-12-13T10:00:00Z', files: [] },
      ],
    });
    assert.equal(list.root, 'D:/oni-dedicated/server/snapshots');
    assert.equal(list.snapshots.length, 2);
    assert.deepEqual(list.snapshots[0].summary, ['client=alice missingOnClient=2', 'client=bob missingOnClient=0']);
    assert.equal(list.snapshots[0].clients[1].failed, 'no ready reply within 20 s');
    assert.equal(list.snapshots[0].clients[0].failed, null);
    assert.equal(list.snapshots[0].files[0].bytes, 1234);
    assert.equal(list.snapshots[1].phase, 'unknown');
    assert.deepEqual(list.snapshots[1].summary, []);
  });
});

// =========================================================================
// 2. End-to-End Integration Test: Strict Auth + Import + Mock Bridge + WS
// =========================================================================

describe('Integration: Full-Site Auth, Import/Backup, Mock Bridge, WS & Diagnostics ZIP', () => {
  const tmpDir = makeTempDir('e2e');
  let panel: PanelAppInstance;
  let baseUrl = '';
  let wsUrl = '';
  let mockBridge: http.Server;
  let mockBridgeUrl = '';
  const receivedCommands: string[] = [];
  let worldgenCalls = 0;
  let mockGeneratedSavPath = '';

  after(async () => {
    await panel?.close();
    await new Promise<void>((resolve) => {
      if (!mockBridge) return resolve();
      mockBridge.close(() => resolve());
    });
    fs.rmSync(tmpDir, { recursive: true, force: true });
  });

  it('boots panel + mock engine bridge, enforces strict 401 auth & rate-limiting, then runs full lifecycle', async () => {
    const dataDir = path.join(tmpDir, 'panel-data');
    const expectedBridgeToken = 'test-bridge-secret-token-123';
    process.env.PANEL_ADMIN_PASSWORD = 'InitialPassword!99';
    process.env.ONI_BRIDGE_TOKEN = expectedBridgeToken;

    mockGeneratedSavPath = path.join(tmpDir, 'engine_generated', 'NovaColony.sav');
    fs.mkdirSync(path.dirname(mockGeneratedSavPath), { recursive: true });
    fs.writeFileSync(
      mockGeneratedSavPath,
      buildSyntheticOniSaveBuffer({
        baseName: 'NovaColony',
        numberOfCycles: 1,
        numberOfDuplicants: 3,
        clusterId: 'clusters/OniTogetherSharedUniverse',
        dlcIds: ['EXPANSION1_ID', 'DLC2_ID'],
      }),
    );

    // Start realistic Mock C# Engine Bridge
    mockBridge = http.createServer(async (req, res) => {
      // Verify bridge token header!
      const authHeader = req.headers.authorization || '';
      if (authHeader !== `Bearer ${expectedBridgeToken}`) {
        res.writeHead(401, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ error: 'unauthorized bridge token' }));
        return;
      }

      const url = new URL(req.url || '/', 'http://127.0.0.1');
      let bodyText = '';
      for await (const chunk of req) bodyText += chunk.toString('utf8');
      const body = bodyText ? JSON.parse(bodyText) : {};

      res.setHeader('Content-Type', 'application/json');

      if (url.pathname === '/api/bridge/health') {
        res.end(JSON.stringify({ ok: true, state: 'running', protocolVersion: 30, gameVersion: 'U60-764961' }));
        return;
      }
      if (url.pathname === '/api/bridge/catalog') {
        res.end(
          JSON.stringify({
            gameVersion: 'U60-764961',
            protocolVersion: 30,
            dlcs: [{ id: 'EXPANSION1_ID', name: '眼冒金星', shortName: '眼冒金星', installed: true, enabled: true }],
            clusters: [
              {
                id: 'clusters/OniTogetherSharedUniverse',
                prefix: 'OTSU-M16',
                name: '共享宇宙 · 标准 16 星（引擎实时）',
                description: '来自引擎实时目录',
                category: 'shared_universe',
                difficulty: 2,
                planetCount: 16,
                homeCount: 6,
                requiredDlcs: ['EXPANSION1_ID'],
              },
            ],
            storyTraits: [{ id: 'MegaBrainTank', name: '梦境合成仪', description: 'desc', defaultState: 'Off' }],
            mixingOptions: [
              {
                id: 'CeresSubworldMixing',
                group: 'subworld',
                name: '冰原生态混搭',
                description: 'desc',
                levels: [{ id: 'Disabled', label: '关闭' }, { id: 'GuranteeMixing', label: '必定混搭' }],
                defaultLevel: 'Disabled',
                conflictsWith: ['CeresAsteroidMixing'],
              },
              {
                id: 'CeresAsteroidMixing',
                group: 'world',
                name: '谷神星碎片星球混搭',
                description: 'desc',
                levels: [{ id: 'Disabled', label: '关闭' }, { id: 'GuranteeMixing', label: '必定替换' }],
                defaultLevel: 'Disabled',
                conflictsWith: ['CeresSubworldMixing'],
              },
            ],
            gameSettings: [],
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/preview') {
        res.end(
          JSON.stringify({
            clusterId: body.clusterId,
            clusterName: '共享宇宙 · 标准 16 星（引擎实时）',
            seed: body.seed || 777777,
            coordinate: `OTSU-M16-${body.seed || 777777}-0-0-0`,
            conflictsCleared: [],
            planets: [
              {
                index: 0,
                worldId: 'expansion1::worlds/TerraMoonlet',
                name: '泰拉小卫星',
                role: 'start',
                sizeLabel: '160×274',
                width: 160,
                height: 274,
                ringMin: 0,
                ringMax: 0,
                traits: [{ id: 'GeoActive', name: '地质活跃', description: '更多间歇泉', color: '#22c55e' }],
                meteorSeasons: ['温和流星'],
                biomes: ['砂岩'],
                mixingApplied: [],
              },
            ],
            warnings: [],
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/worldgen/create') {
        worldgenCalls = 0;
        res.end(
          JSON.stringify({
            active: true,
            phase: 'generating',
            progressPct: 35,
            currentStep: '正在生成星球 5/16...',
            seed: body.seed || 123456,
            attempt: 1,
            logs: ['[WorldGen] 开始生成共享宇宙'],
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/worldgen/status') {
        worldgenCalls++;
        if (worldgenCalls < 2) {
          res.end(
            JSON.stringify({
              active: true,
              phase: 'generating',
              progressPct: 75,
              currentStep: '正在摆放间歇泉...',
              seed: 123456,
              attempt: 1,
              logs: ['[WorldGen] 进度 75%'],
            }),
          );
        } else {
          res.end(
            JSON.stringify({
              active: false,
              phase: 'completed',
              progressPct: 100,
              currentStep: '创世完成并已开服',
              seed: 123456,
              attempt: 1,
              savePath: mockGeneratedSavPath,
              logs: ['[WorldGen] 创世成功并已首次存档'],
            }),
          );
        }
        return;
      }
      if (url.pathname === '/api/bridge/save/load') {
        res.end(JSON.stringify({ ok: true, message: `Loaded ${body.savePath}` }));
        return;
      }
      if (url.pathname === '/api/bridge/telemetry') {
        res.end(
          JSON.stringify({
            state: 'running',
            colonyName: 'NovaColony',
            protocolVersion: 30,
            uptimeSec: 360,
            cycle: 5,
            cyclePercent: 42,
            effectiveSpeed: 1,
            speedLimiter: 'Alice',
            globalPaused: false,
            fps: 63.2,
            targetFps: 64,
            activeTickRate: 20,
            frameMsAvg: 6.1,
            frameMsP95: 11.8,
            sim200Ms: 9.2,
            workingSetMb: 4650,
            managedHeapMb: 1120,
            onlinePlayers: 1,
            maxPlayers: 8,
            network: { txKbps: 42.5, rxKbps: 8.3, cellDeltaKbps: 15, oxySyncKbps: 12, animKbps: 6, conduitKbps: 4, storageKbps: 2.5, choresKbps: 2, commandsKbps: 1 },
            syncHealth: { storageMismatches: 2, storageBackoffs: 1, oxySyncDirtyQueue: 9, pendingCommands: 0, hotJoinSessions: 0 },
            entities: { dupes: 6, critters: 18, plantsTotal: 40, plantsHealthy: 38, plantsWilting: 2, buildings: 210, pickupables: 500, rockets: 0 },
            players: [
              {
                connId: '101',
                playerKey: 'guid:alice-001',
                name: 'Alice',
                pingMs: 18,
                packetLossPct: 0,
                txKbps: 42.5,
                rxKbps: 8.3,
                viewingWorldId: 0,
                viewingWorldName: '泰拉小卫星',
                homeWorldId: 0,
                homeWorldName: '泰拉小卫星',
                isOp: true,
                speedVote: 1,
                connectedSeconds: 300,
                state: 'playing',
              },
            ],
            worlds: [
              {
                worldId: 0,
                name: '泰拉小卫星',
                worldType: 'asteroid',
                isModuleInterior: false,
                isDiscovered: true,
                ownerKey: 'guid:alice-001',
                ownerName: 'Alice',
                status: 'running',
                isPaused: false,
                localCycle: 5,
                localCyclePercent: 42,
                dupes: 6,
                critters: 18,
                plantsHealthy: 38,
                plantsWilting: 2,
                buildings: 210,
                pickupables: 500,
              },
            ],
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/logs/recent') {
        const since = Number(url.searchParams.get('sinceSeq') || 0);
        if (since >= 2) {
          res.end(JSON.stringify({ entries: [], nextSeq: since }));
          return;
        }
        res.end(
          JSON.stringify({
            entries: [
              { seq: 1, ts: Date.now(), level: 'SYNC', tag: 'StorageReconciler', message: 'Reconciled 2 bins cleanly' },
              { seq: 2, ts: Date.now(), level: 'ERROR', tag: 'Operational', message: 'Simulated error for diagnostics test', detail: 'at Test.Foo()' },
            ],
            nextSeq: 2,
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/command') {
        receivedCommands.push(body.command);
        res.end(JSON.stringify({ ok: true, output: `OK:${body.command}` }));
        return;
      }
      res.writeHead(404);
      res.end(JSON.stringify({ error: 'not found' }));
    });

    await new Promise<void>((resolve) => mockBridge.listen(0, '127.0.0.1', () => resolve()));
    const mockAddr = mockBridge.address() as AddressInfo;
    mockBridgeUrl = `http://127.0.0.1:${mockAddr.port}`;

    panel = createPanelApp({
      dataDir,
      bridgeBaseUrlOverride: mockBridgeUrl,
      disableBackgroundLoop: true,
      gracefulStopTimeoutMs: 2000,
      authRateLimit: { maxFailures: 3, windowMs: 60_000, lockoutMs: 250 },
    });
    const addr = await panel.listen(0, '127.0.0.1');
    baseUrl = `http://127.0.0.1:${addr.port}`;
    wsUrl = `ws://127.0.0.1:${addr.port}/ws`;

    delete process.env.PANEL_ADMIN_PASSWORD;
    delete process.env.ONI_BRIDGE_TOKEN;

    // 1) Strict Auth: Unauthenticated checks (ALL protected endpoints & WS MUST return 401!)
    const statusUnauth = await fetch(`${baseUrl}/api/auth/status`);
    assert.equal(statusUnauth.status, 200);
    const statusJson = (await statusUnauth.json()) as { authenticated: boolean };
    assert.equal(statusJson.authenticated, false);

    for (const protectedPath of [
      '/api/saves',
      '/api/server/status',
      '/api/catalog',
      '/api/settings',
      '/api/system/info',
      '/api/saves/fake-id/metrics',
      '/api/saves/fake-id/logs',
      '/api/saves/fake-id/diagnostics.zip',
    ]) {
      const r = await fetch(`${baseUrl}${protectedPath}`);
      assert.equal(r.status, 401, `Expected 401 on unauthenticated GET ${protectedPath}`);
    }

    const wsUnauth = await connectWs(wsUrl);
    assert.equal(wsUnauth.statusCode, 401, 'Unauthenticated WS upgrade MUST return 401');

    const wsForged = await connectWs(wsUrl, 'oni_panel_session=forged.signature');
    assert.equal(wsForged.statusCode, 401, 'Forged cookie WS upgrade MUST return 401');

    // 2) Rate-limit test: rotating spoofed X-Forwarded-For headers MUST NOT bypass lockout!
    for (let i = 0; i < 2; i++) {
      const bad = await fetch(`${baseUrl}/api/auth/login`, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Forwarded-For': `10.9.9.${i + 1}` },
        body: JSON.stringify({ password: 'wrong' }),
      });
      assert.equal(bad.status, 401);
    }
    const locked = await fetch(`${baseUrl}/api/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', 'X-Forwarded-For': '10.9.9.99' },
      body: JSON.stringify({ password: 'wrong' }),
    });
    assert.equal(locked.status, 429, 'Spoofed X-Forwarded-For must NOT bypass per-IP rate limiting');

    // Wait out the short 250ms test lockout window before valid login
    await new Promise((r) => setTimeout(r, 300));

    // 3) Valid login sets HttpOnly; SameSite=Lax cookie
    const loginRes = await fetch(`${baseUrl}/api/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ password: 'InitialPassword!99' }),
    });
    assert.equal(loginRes.status, 200);
    const setCookie = loginRes.headers.get('set-cookie') || '';
    assert.match(setCookie, /HttpOnly/i);
    assert.match(setCookie, /SameSite=Lax/i);
    let cookie = extractCookieValue(setCookie);
    assert.ok(cookie.startsWith('oni_panel_session='));

    // Authenticated WS succeeds and immediately pushes status payload
    const wsAuth = await connectWs(wsUrl, cookie);
    assert.equal(wsAuth.statusCode, 101);
    assert.equal((wsAuth.firstMessage as { type: string }).type, 'status');
    wsAuth.ws?.close();

    // 4) Change password invalidates old session cookie & removes initial_password.txt
    const oldCookie = cookie;
    const chgRes = await fetch(`${baseUrl}/api/auth/change-password`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: oldCookie },
      body: JSON.stringify({ currentPassword: 'InitialPassword!99', newPassword: 'NewStrongPassword!2026' }),
    });
    assert.equal(chgRes.status, 200);
    cookie = extractCookieValue(chgRes.headers.get('set-cookie'));
    assert.equal(fs.existsSync(panel.initialPasswordPath), false);

    const oldReplay = await fetch(`${baseUrl}/api/saves`, { headers: { Cookie: oldCookie } });
    assert.equal(oldReplay.status, 401, 'Old session cookie must be invalidated after password change');

    // 5) Catalog & Preview via Mock Engine Bridge
    const catRes = await fetch(`${baseUrl}/api/catalog`, { headers: { Cookie: cookie } });
    assert.equal(catRes.status, 200);
    const cat = (await catRes.json()) as { source: string; clusters: Array<{ id: string }> };
    assert.equal(cat.source, 'engine_live');
    assert.equal(fs.existsSync(path.join(dataDir, 'catalog_cache.json')), true);

    const prevRes = await fetch(`${baseUrl}/api/preview`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({
        clusterId: 'clusters/OniTogetherSharedUniverse',
        seed: 888999,
        mixing: { CeresSubworldMixing: 'GuranteeMixing', CeresAsteroidMixing: 'GuranteeMixing' },
      }),
    });
    assert.equal(prevRes.status, 200);
    const prev = (await prevRes.json()) as { source: string; seed: number; conflictsCleared: unknown[]; planets: unknown[] };
    assert.equal(prev.source, 'engine_live');
    assert.equal(prev.seed, 888999);
    assert.equal(prev.planets.length, 1);
    assert.equal(prev.conflictsCleared.length, 1);

    // 6) Multipart ZIP import with player_key.txt stripped + evil traversal ZIP rejected
    const evilZipBuf = buildManualZipWithRawEntryName('../pwn.sav', Buffer.from('x'));
    const evilForm = new FormData();
    evilForm.append('file', new Blob([new Uint8Array(evilZipBuf)]), 'evil.zip');
    const evilImportRes = await fetch(`${baseUrl}/api/saves/import`, {
      method: 'POST',
      headers: { Cookie: cookie },
      body: evilForm,
    });
    assert.equal(evilImportRes.status, 400);

    const validSavBuf = buildSyntheticOniSaveBuffer({
      baseName: 'ImportedArk',
      numberOfCycles: 77,
      numberOfDuplicants: 9,
      clusterId: 'clusters/OniTogetherSharedUniverse',
      dlcIds: ['EXPANSION1_ID', 'DLC2_ID'],
    });
    const validZipBuf = await createZipBuffer([
      { name: 'ImportedArk/ImportedArk.sav', content: validSavBuf },
      { name: 'ImportedArk/player_key.txt', content: 'guid:MUST_BE_STRIPPED' },
      { name: 'ImportedArk/oni_together_checkpoints/cp_manual_20261214_c77p10.sav', content: validSavBuf },
      {
        name: 'ImportedArk/oni_together_checkpoints/cp_manual_20261214_c77p10.timeline.json',
        content: JSON.stringify({ GlobalCycle: 77, GlobalCyclePercent: 10, Worlds: [{ WorldId: 0, WorldName: '泰拉', OwnerName: 'Bob', ActiveCycle: 77, ActiveCyclePercent: 10, IsPaused: false }] }),
      },
    ]);
    const importForm = new FormData();
    importForm.append('file', new Blob([new Uint8Array(validZipBuf)]), 'ImportedArk.zip');
    importForm.append('notes', '测试导入');
    const importRes = await fetch(`${baseUrl}/api/saves/import`, {
      method: 'POST',
      headers: { Cookie: cookie },
      body: importForm,
    });
    assert.equal(importRes.status, 201);
    const imported = (await importRes.json()) as { save: { id: string; name: string; cycle: number; dupes: number }; strippedFiles: string[]; checkpointCount: number };
    assert.equal(imported.save.name, 'ImportedArk');
    assert.equal(imported.save.cycle, 77);
    assert.equal(imported.save.dupes, 9);
    assert.equal(imported.checkpointCount, 1);
    assert.equal(imported.strippedFiles.length, 1);

    // Path traversal download blocked
    const travDl = await fetch(
      `${baseUrl}/api/saves/${imported.save.id}/backups/download?file=../../panel_config.json`,
      { headers: { Cookie: cookie } },
    );
    assert.equal(travDl.status, 400);

    // Offline backup + list + restore
    const bkCreate = await fetch(`${baseUrl}/api/saves/${imported.save.id}/backup`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({ tag: 'unit_tag' }),
    });
    assert.equal(bkCreate.status, 200);
    const bkListRes = await fetch(`${baseUrl}/api/saves/${imported.save.id}/backups`, {
      headers: { Cookie: cookie },
    });
    const bkList = (await bkListRes.json()) as { backups: Array<{ kind: string; relPath: string; worlds?: unknown[] }> };
    assert.ok(bkList.backups.some((b) => b.kind === 'active'));
    assert.ok(bkList.backups.some((b) => b.kind === 'backup'));
    const cpItem = bkList.backups.find((b) => b.kind === 'checkpoint_manual');
    assert.ok(cpItem && cpItem.worlds && cpItem.worlds.length === 1);

    // 7) Worldgen Create Flow via Mock Bridge -> polls until completed -> telemetry + Player.log + commands + diagnostics.zip
    const createRes = await fetch(`${baseUrl}/api/saves/create`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({
        colonyName: 'NovaColony',
        clusterId: 'clusters/OniTogetherSharedUniverse',
        seed: 123456,
        gameMode: 'survival',
      }),
    });
    assert.equal(createRes.status, 201);
    const created = (await createRes.json()) as { save: { id: string } };
    const createdId = created.save.id;

    // Wait for worldgen polling (2 polls @ 1.5s) to finish
    let wgDone = false;
    for (let i = 0; i < 30; i++) {
      const wgRes = await fetch(`${baseUrl}/api/worldgen/status`, { headers: { Cookie: cookie } });
      const wg = (await wgRes.json()) as { phase: string };
      if (wg.phase === 'completed') {
        wgDone = true;
        break;
      }
      await new Promise((r) => setTimeout(r, 200));
    }
    assert.equal(wgDone, true, 'Worldgen should complete via mock bridge polling');

    // Write a sample Player.log under serverRunHome/logs/ so supervisor tails & archives it
    const runHomeLogs = path.join(panel.getConfig().serverRunHome, 'logs');
    fs.mkdirSync(runHomeLogs, { recursive: true });
    fs.writeFileSync(
      path.join(runHomeLogs, 'Player.log'),
      '[WorldTimeline] World w0 resumed cleanly\n[PlantSyncer] Warning: 2 wilting crops\n',
      'utf8',
    );

    // Trigger telemetry + log ingestion tick
    await panel.supervisor.tick();

    const metricsRes = await fetch(`${baseUrl}/api/saves/${createdId}/metrics?range=15m`, {
      headers: { Cookie: cookie },
    });
    const metricsJson = (await metricsRes.json()) as { points: Array<{ fps: number; cycle: number }> };
    assert.equal(metricsJson.points.length, 1);
    assert.equal(metricsJson.points[0].fps, 63.2);
    assert.equal(metricsJson.points[0].cycle, 5);

    const logsErrRes = await fetch(`${baseUrl}/api/saves/${createdId}/logs?level=ERROR`, {
      headers: { Cookie: cookie },
    });
    const logsErr = (await logsErrRes.json()) as { total: number; entries: Array<{ tag: string }> };
    assert.equal(logsErr.total, 1);
    assert.equal(logsErr.entries[0].tag, 'Operational');

    // Execute command including /deop alias -> /op remove
    const cmdRes = await fetch(`${baseUrl}/api/server/command`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({ command: '/deop Alice' }),
    });
    assert.equal(cmdRes.status, 200);
    assert.ok(receivedCommands.includes('/op remove Alice'));

    // Download & inspect real diagnostics.zip!
    const diagRes = await fetch(`${baseUrl}/api/saves/${createdId}/diagnostics.zip`, {
      headers: { Cookie: cookie },
    });
    assert.equal(diagRes.status, 200);
    assert.match(diagRes.headers.get('content-type') || '', /application\/zip/);
    const diagBuf = Buffer.from(await diagRes.arrayBuffer());
    const diagFiles = await listZipEntryNames(diagBuf);
    for (const requiredFile of [
      'meta.json',
      'latest_telemetry.json',
      'metrics_30m.csv',
      'logs_recent.jsonl',
      'events_recent.json',
      'Player.log',
    ]) {
      assert.ok(diagFiles.has(requiredFile), `diagnostics.zip must contain ${requiredFile}`);
    }
    assert.match(diagFiles.get('Player.log')!.toString('utf8'), /WorldTimeline/);
    assert.match(diagFiles.get('logs_recent.jsonl')!.toString('utf8'), /StorageReconciler/);

    // Graceful stop sends /stop and archives Player.log
    const stopRes = await fetch(`${baseUrl}/api/saves/${createdId}/stop`, {
      method: 'POST',
      headers: { Cookie: cookie },
    });
    assert.equal(stopRes.status, 200);
    assert.ok(receivedCommands.includes('/stop'));
    const archivedLogs = fs.readdirSync(panel.saveLibrary.getLogsDir(createdId));
    assert.ok(archivedLogs.some((f) => f.startsWith('player_') && f.endsWith('.log')));

    // Logout revokes cookie
    const logoutRes = await fetch(`${baseUrl}/api/auth/logout`, {
      method: 'POST',
      headers: { Cookie: cookie },
    });
    assert.equal(logoutRes.status, 200);
    const afterLogout = await fetch(`${baseUrl}/api/saves`, { headers: { Cookie: cookie } });
    assert.equal(afterLogout.status, 401);

    // Built SPA index.html served on / and JSON 404 on unknown /api/*
    const spaRes = await fetch(`${baseUrl}/`);
    assert.equal(spaRes.status, 200);
    const spaHtml = await spaRes.text();
    assert.match(spaHtml, /ONI Together/);

    // Re-login to test additional edge cases (save switching, restore, local & raw import, settings safety, 404)
    const unauthUnknown = await fetch(`${baseUrl}/api/does-not-exist`);
    assert.equal(unauthUnknown.status, 401);

    const login2 = await fetch(`${baseUrl}/api/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ password: 'NewStrongPassword!2026' }),
    });
    assert.equal(login2.status, 200);
    const cookie2 = extractCookieValue(login2.headers.get('set-cookie'));

    const authUnknown = await fetch(`${baseUrl}/api/does-not-exist`, { headers: { Cookie: cookie2 } });
    assert.equal(authUnknown.status, 404);
    assert.match(authUnknown.headers.get('content-type') || '', /application\/json/);

    // 8) Settings endpoint must NEVER leak passwordHash/sessionSecret/bridgeToken & must reject personal Klei dir
    const settingsRes = await fetch(`${baseUrl}/api/settings`, { headers: { Cookie: cookie2 } });
    assert.equal(settingsRes.status, 200);
    const settingsObj = (await settingsRes.json()) as { config: Record<string, unknown> };
    assert.equal(settingsObj.config.passwordHash, undefined);
    assert.equal(settingsObj.config.passwordSalt, undefined);
    assert.equal(settingsObj.config.sessionSecret, undefined);
    assert.equal(settingsObj.config.bridgeToken, undefined);

    const personalKleiDir = path.join(os.homedir(), 'Documents', 'Klei', 'OxygenNotIncluded');
    const badRunHome = await fetch(`${baseUrl}/api/settings`, {
      method: 'PATCH',
      headers: { 'Content-Type': 'application/json', Cookie: cookie2 },
      body: JSON.stringify({ serverRunHome: personalKleiDir }),
    });
    assert.equal(badRunHome.status, 400);

    // 9) Raw binary stream .sav import + Local colony folder import (with player_key.txt stripped)
    const rawSav = buildSyntheticOniSaveBuffer({
      baseName: '星港二进制档',
      numberOfCycles: 33,
      numberOfDuplicants: 7,
      clusterId: 'clusters/OniTogetherSharedUniverseClassic',
      dlcIds: ['EXPANSION1_ID'],
    });
    const rawImportRes = await fetch(`${baseUrl}/api/saves/import`, {
      method: 'POST',
      headers: {
        Cookie: cookie2,
        'Content-Type': 'application/octet-stream',
        'X-Filename': encodeURIComponent('星港二进制档.sav'),
      },
      body: new Uint8Array(rawSav),
    });
    assert.equal(rawImportRes.status, 201);
    const rawImported = (await rawImportRes.json()) as { save: { id: string; name: string; cycle: number } };
    assert.equal(rawImported.save.name, '星港二进制档');
    assert.equal(rawImported.save.cycle, 33);

    const localFolder = path.join(tmpDir, 'local_colony_src');
    fs.mkdirSync(path.join(localFolder, 'oni_together_checkpoints'), { recursive: true });
    fs.writeFileSync(
      path.join(localFolder, 'LocalColony.sav'),
      buildSyntheticOniSaveBuffer({ baseName: 'LocalColony', numberOfCycles: 19, numberOfDuplicants: 5 }),
    );
    fs.writeFileSync(path.join(localFolder, 'player_key.txt'), 'guid:LOCAL_SECRET');
    fs.writeFileSync(
      path.join(localFolder, 'oni_together_checkpoints', 'cp_auto_20261214_c18p50.sav'),
      buildSyntheticOniSaveBuffer({ baseName: 'LocalColony', numberOfCycles: 18, numberOfDuplicants: 4 }),
    );
    const localImportRes = await fetch(`${baseUrl}/api/saves/import-local`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie2 },
      body: JSON.stringify({ filePath: localFolder, notes: '本地目录导入测试' }),
    });
    assert.equal(localImportRes.status, 201);
    const localImported = (await localImportRes.json()) as { save: { id: string; cycle: number }; strippedFiles: string[]; checkpointCount: number };
    assert.equal(localImported.save.cycle, 19);
    assert.equal(localImported.checkpointCount, 1);
    assert.equal(localImported.strippedFiles.length, 1);

    // Restore backup (from cycle 18 checkpoint) -> updates meta cycle to 18 & creates pre_restore safety backup
    const localBksRes = await fetch(`${baseUrl}/api/saves/${localImported.save.id}/backups`, {
      headers: { Cookie: cookie2 },
    });
    const localBks = (await localBksRes.json()) as { backups: Array<{ kind: string; relPath: string }> };
    const autoCp = localBks.backups.find((b) => b.kind === 'checkpoint_auto');
    assert.ok(autoCp);
    const restoreRes = await fetch(`${baseUrl}/api/saves/${localImported.save.id}/backups/restore`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie2 },
      body: JSON.stringify({ file: autoCp.relPath, autoRestart: false }),
    });
    assert.equal(restoreRes.status, 200);
    const restored = (await restoreRes.json()) as { meta: { cycle: number }; safetyBackup: { tag?: string } };
    assert.equal(restored.meta.cycle, 18);
    assert.equal(restored.safetyBackup.tag, 'pre_restore');

    // 10) Single-active save switching: start A -> starting B without switchIfRunning returns 409 -> delete while running returns 409 -> switch succeeds!
    const startARes = await fetch(`${baseUrl}/api/saves/${imported.save.id}/start`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie2 },
      body: JSON.stringify({}),
    });
    assert.equal(startARes.status, 200);

    const conflictStartB = await fetch(`${baseUrl}/api/saves/${rawImported.save.id}/start`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie2 },
      body: JSON.stringify({ switchIfRunning: false }),
    });
    assert.equal(conflictStartB.status, 409);

    const conflictDeleteA = await fetch(`${baseUrl}/api/saves/${imported.save.id}`, {
      method: 'DELETE',
      headers: { Cookie: cookie2 },
    });
    assert.equal(conflictDeleteA.status, 409);

    const switchToB = await fetch(`${baseUrl}/api/saves/${rawImported.save.id}/start`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie2 },
      body: JSON.stringify({ switchIfRunning: true }),
    });
    assert.equal(switchToB.status, 200);
    const switchJson = (await switchToB.json()) as { status: { activeSaveId: string; mode: string } };
    assert.equal(switchJson.status.activeSaveId, rawImported.save.id);
    assert.equal(switchJson.status.mode, 'running');

    // Stop B, then delete B cleanly
    const stopB = await fetch(`${baseUrl}/api/saves/${rawImported.save.id}/stop`, {
      method: 'POST',
      headers: { Cookie: cookie2 },
    });
    assert.equal(stopB.status, 200);
    const delB = await fetch(`${baseUrl}/api/saves/${rawImported.save.id}`, {
      method: 'DELETE',
      headers: { Cookie: cookie2 },
    });
    assert.equal(delB.status, 200);
  });
});

describe('Integration: Exact Phase-1 C# DedicatedWebBridge.cs Wire Contract Compatibility', () => {
  let csharpMock: http.Server;
  const receivedPreviewBodies: Record<string, unknown>[] = [];
  const receivedCreateBodies: Record<string, unknown>[] = [];

  after(async () => {
    await new Promise<void>((resolve) => (csharpMock ? csharpMock.close(() => resolve()) : resolve()));
  });

  it('decodes exact C# DedicatedWebBridge payloads (nested engine/network/sync/census, qualitySettings, randomTraits colorHex, latestSeq)', async () => {
    const token = 'exact-csharp-bridge-token';
    csharpMock = http.createServer(async (req, res) => {
      // Exact C# DedicatedWebBridge checks X-Bridge-Token
      if (req.headers['x-bridge-token'] !== token) {
        res.writeHead(401, { 'Content-Type': 'application/json' });
        res.end(JSON.stringify({ ok: false, error: 'unauthorized' }));
        return;
      }
      const url = new URL(req.url || '/', 'http://127.0.0.1');
      let bodyText = '';
      for await (const c of req) bodyText += c.toString('utf8');
      const body = bodyText ? (JSON.parse(bodyText) as Record<string, unknown>) : {};
      res.setHeader('Content-Type', 'application/json');

      if (url.pathname === '/api/bridge/catalog') {
        res.end(
          JSON.stringify({
            ok: true,
            generatedAtUtc: '2026-12-14T02:00:00Z',
            gameBuild: 764961,
            protocolVersion: 30,
            clusters: [
              {
                id: 'clusters/OniTogetherSharedUniverse24Classic',
                name: '共享宇宙 · 24星经典大行星',
                description: '24星经典',
                category: 'SpacedOutVanillaStyle',
                coordinatePrefix: 'OTSU-C24',
                difficulty: 3,
                isSharedUniverse: true,
                homeCount: 8,
                sharedCount: 16,
                worldCount: 24,
                requiredDlcIds: ['EXPANSION1_ID', 'DLC2_ID'],
                worlds: [
                  {
                    index: 0,
                    worldId: 'expansion1::worlds/VanillaSandstoneDefault',
                    name: '泰拉经典',
                    locationType: 'StartWorld',
                    isClaimableHome: true,
                    width: 240,
                    height: 380,
                    ringsMin: 0,
                    ringsMax: 0,
                  },
                ],
              },
            ],
            qualitySettings: [
              {
                id: 'ImmuneSystem',
                name: '免疫系统',
                description: '疾病抗性',
                defaultLevel: 'Default',
                nosweatDefaultLevel: 'Strong',
                levels: [
                  { id: 'Default', name: '默认', description: '' },
                  { id: 'Strong', name: '强健', description: '' },
                ],
              },
            ],
            storyTraits: [{ id: 'MegaBrainTank', name: '梦境合成仪', description: 'desc', defaultState: 'Off' }],
            mixingSettings: [
              {
                id: 'DLC2_ID',
                kind: 'dlc',
                name: '寒霜混搭',
                description: '寒霜内容',
                requiredDlcId: 'DLC2_ID',
                defaultLevel: 'Disabled',
                levels: [
                  { id: 'Disabled', name: '关闭' },
                  { id: 'Enabled', name: '开启' },
                ],
              },
            ],
          }),
        );
        return;
      }

      if (url.pathname === '/api/bridge/preview') {
        receivedPreviewBodies.push(body);
        res.end(
          JSON.stringify({
            ok: true,
            error: null,
            clusterId: body.clusterId,
            clusterName: '共享宇宙 · 24星经典大行星',
            seed: body.seed,
            coordinate: `OTSU-C24-${body.seed}-0-0-0`,
            invalidMixingRemoved: ['DLC2_ID'],
            worlds: [
              {
                index: 0,
                worldId: 'expansion1::worlds/VanillaSandstoneDefault',
                name: '泰拉经典',
                locationType: 'StartWorld',
                isClaimableHome: true,
                width: 240,
                height: 380,
                ringsMin: 0,
                ringsMax: 0,
                fixedTraits: [{ id: 'SunlightHigh', name: '强光照', description: '高勒克斯', colorHex: '' }],
                randomTraits: [{ id: 'GeoActive', name: '地质活跃', description: '更多间歇泉', colorHex: '50b848' }],
                seasons: [{ id: 'ClassicStyleStartMeteorShowers', name: '温和流星雨' }],
                biomes: ['砂岩', '沼泽'],
                mixingNotes: ['Subworld Mixing eligible: 寒霜生态'],
              },
            ],
          }),
        );
        return;
      }

      if (url.pathname === '/api/bridge/worldgen/create') {
        receivedCreateBodies.push(body);
        res.end(JSON.stringify({ ok: true, error: null, started: true, jobId: 'job-abc-123' }));
        return;
      }

      if (url.pathname === '/api/bridge/worldgen/status') {
        res.end(
          JSON.stringify({
            ok: true,
            jobId: 'job-abc-123',
            running: false,
            step: 'done',
            percent: 100,
            seed: 424242,
            attempt: 2,
            maxAttempts: 10,
            elapsedSec: 65.4,
            coordinate: 'OTSU-C24-424242-0-0-0',
            savePath: 'D:\\saves\\Colony.sav',
            lastReport: '已生成并上线',
            error: null,
            completed: true,
          }),
        );
        return;
      }

      if (url.pathname === '/api/bridge/telemetry') {
        res.end(
          JSON.stringify({
            ok: true,
            timestampUtc: '2026-12-14T02:30:00.000Z',
            engine: {
              state: 'running',
              colony: 'Test24',
              cycle: 15,
              cycleProgress: 0.65,
              uptimeSec: 900,
              fps: 62.4,
              targetFps: 64,
              frameMsAvg: 5.2,
              frameMsP95: 9.8,
              sim200msMs: 8.1,
              effectiveTps: 20,
              effectiveSpeed: 1,
              paused: false,
              speedLimiter: 'Bob',
              workingSetMB: 5120,
              managedHeapMB: 1340,
              gcGen0: 40,
              gcGen1: 8,
              gcGen2: 2,
              hotJoinSessions: 1,
              protocolVersion: 30,
            },
            network: {
              txBytesPerSec: 40960,
              rxBytesPerSec: 10240,
              categories: [
                { name: 'Cells', txBytesPerSec: 20480, rxBytesPerSec: 0 },
                { name: 'Entities', txBytesPerSec: 10240, rxBytesPerSec: 2048 },
                { name: 'Conduits', txBytesPerSec: 5120, rxBytesPerSec: 0 },
                { name: 'Storage', txBytesPerSec: 3072, rxBytesPerSec: 0 },
              ],
            },
            sync: {
              storageMismatches: 3,
              storageBackoffs: 1,
              oxySyncDirty: 17,
              entityDiffs: 2,
            },
            players: [
              {
                peerId: 7,
                name: 'Bob',
                playerKey: 'guid:bob-1',
                pingMs: 22,
                packetLossPct: 0.5,
                txBytesPerSec: 20480,
                rxBytesPerSec: 4096,
                viewedWorldId: 0,
                claimedHomeWorldId: 0,
                isOp: true,
                speedVote: 1,
                connectedSec: 600,
                state: 'Ready',
              },
            ],
            worlds: [
              {
                worldId: 0,
                name: '泰拉经典',
                worldType: 'expansion1::worlds/VanillaSandstoneDefault',
                isStartWorld: true,
                isRocketInterior: false,
                isDiscovered: true,
                ownerKey: 'guid:bob-1',
                ownerName: 'Bob',
                pauseState: 'offline',
                localCycle: 14,
                localTimeSec: 8100,
                dupes: 8,
                critters: 20,
                plantsTotal: 50,
                plantsWilting: 5,
                buildings: 300,
                pickupables: 800,
              },
            ],
            census: {
              dupesTotal: 8,
              dupesAlive: 8,
              critters: 20,
              plantsTotal: 50,
              plantsWilting: 5,
              buildings: 300,
              pickupables: 800,
              rocketsLanded: 1,
              rocketsInFlight: 1,
            },
          }),
        );
        return;
      }

      if (url.pathname === '/api/bridge/logs/recent') {
        res.end(
          JSON.stringify({
            ok: true,
            latestSeq: 99,
            entries: [
              { seq: 98, timestampUtc: '2026-12-14T02:30:00Z', level: 'WARN', tag: 'StorageReconciler', message: 'reconcile warn' },
              { seq: 99, timestampUtc: '2026-12-14T02:30:01Z', level: 'INFO', tag: 'WorldTimeline', message: 'world frozen' },
            ],
          }),
        );
        return;
      }

      res.writeHead(404);
      res.end(JSON.stringify({ ok: false, error: 'not_found' }));
    });

    await new Promise<void>((resolve) => csharpMock.listen(0, '127.0.0.1', () => resolve()));
    const addr = csharpMock.address() as AddressInfo;
    const { EngineBridgeClient } = await import('../src/bridgeClient.js');
    const client = new EngineBridgeClient(() => ({ baseUrl: `http://127.0.0.1:${addr.port}`, token }));

    const cat = await client.catalog();
    assert.equal(cat.clusters[0].category, 'shared_universe');
    assert.equal(cat.clusters[0].planetCount, 24);
    assert.equal(cat.gameSettings[0].id, 'ImmuneSystem');
    assert.equal(cat.gameSettings[0].defaultNoSweat, 'Strong');
    assert.equal(cat.mixingOptions[0].group, 'dlc');
    assert.equal(cat.mixingOptions[0].levels[1].label, '开启');

    const prev = await client.preview({
      clusterId: 'clusters/OniTogetherSharedUniverse24Classic',
      seed: 424242,
      gameMode: 'no_sweat',
      gameSettings: { ImmuneSystem: 'Strong' },
      storyTraits: { MegaBrainTank: 'Guaranteed' },
      mixing: { DLC2_ID: 'Enabled' },
    });
    assert.equal(receivedPreviewBodies[0].gameMode, 'NoSweat');
    assert.deepEqual(receivedPreviewBodies[0].qualitySettings, { ImmuneSystem: 'Strong' });
    assert.deepEqual(receivedPreviewBodies[0].storySettings, { MegaBrainTank: 'Guaranteed' });
    assert.deepEqual(receivedPreviewBodies[0].mixingSettings, { DLC2_ID: 'Enabled' });
    assert.equal(prev.planets[0].traits[0].color, '#50b848');
    assert.equal(prev.planets[0].meteorSeasons[0], '温和流星雨');
    assert.equal(prev.conflictsCleared[0].optionId, 'DLC2_ID');

    const wgStart = await client.worldgenCreate(
      {
        colonyName: 'Test24',
        clusterId: 'clusters/OniTogetherSharedUniverse24Classic',
        seed: 424242,
        gameMode: 'survival',
        sharedUniverse: {
          perWorldImmigration: true,
          perPlayerResearch: true,
          perPlayerSchedules: true,
          podMail: true,
          podMailTransitCycles: 0.5,
          singleWorldPause: true,
        },
      },
      7877,
    );
    assert.equal(wgStart.phase, 'generating');
    assert.equal((receivedCreateBodies[0].sharedUniverse as Record<string, unknown>).perWorldPause, true);
    assert.equal(receivedCreateBodies[0].port, 7877);

    const wgStat = await client.worldgenStatus();
    assert.equal(wgStat.phase, 'completed');
    assert.equal(wgStat.progressPct, 100);
    assert.equal(wgStat.savePath, 'D:\\saves\\Colony.sav');

    const tel = await client.telemetry(
      'save-24',
      { ts: Date.now(), cpuPct: 18, ramPct: 40, ramUsedMb: 12000, ramTotalMb: 32000, loadAvg1m: 0.5, uptimeSec: 1000 },
      { protocolVersion: 30, maxPlayers: 8, errorCount: 0, warnCount: 0 },
    );
    assert.equal(tel.fps, 62.4);
    assert.equal(tel.sim200Ms, 8.1);
    assert.equal(tel.workingSetMb, 5120);
    assert.equal(tel.cyclePercent, 65);
    assert.equal(tel.network.txKbps, 40);
    assert.equal(tel.network.rxKbps, 10);
    assert.equal(tel.network.cellDeltaKbps, 20);
    assert.equal(tel.network.oxySyncKbps, 12);
    assert.equal(tel.network.conduitKbps, 5);
    assert.equal(tel.network.storageKbps, 3);
    assert.equal(tel.syncHealth.oxySyncDirtyQueue, 17);
    assert.equal(tel.players[0].connId, '7');
    assert.equal(tel.players[0].txKbps, 20);
    assert.equal(tel.players[0].viewingWorldName, '泰拉经典');
    assert.equal(tel.players[0].homeWorldName, '泰拉经典');
    assert.equal(tel.worlds[0].status, 'frozen');
    assert.equal(tel.worlds[0].plantsHealthy, 45);
    assert.equal(tel.entities.rockets, 2);

    const logs = await client.recentLogs(0, 50, 'sess-cs');
    assert.equal(logs.nextSeq, 99);
    assert.equal(logs.entries.length, 2);
  });
});

// =========================================================================
// 3. Hardening & Regression Suite (Step-2 Audit Fixes)
// =========================================================================

describe('Regression: First-Session Worldgen Sync, Cross-Save Backup Isolation, Coordinate Parse & Failure Recovery', () => {
  const tmpDir = makeTempDir('regress');
  let panel: PanelAppInstance;
  let mockBridge: http.Server;

  after(async () => {
    await panel?.close();
    await new Promise<void>((resolve) => (mockBridge ? mockBridge.close(() => resolve()) : resolve()));
    fs.rmSync(tmpDir, { recursive: true, force: true });
  });

  it('syncs Cycle 1 -> Cycle 25 live worldgen .sav & checkpoints on stop, isolates cross-save backups, cleans failed worldgen, and decodes pasted coordinates + C# steps', async () => {
    const dataDir = path.join(tmpDir, 'panel-data');
    const fakeMoono = path.join(tmpDir, 'FakeOniMoono.exe');
    fs.writeFileSync(fakeMoono, 'stub');

    const engineColonyDir = path.join(tmpDir, 'engine_run_home', 'save_files', 'AlphaBase');
    fs.mkdirSync(path.join(engineColonyDir, 'oni_together_checkpoints'), { recursive: true });
    const engineSavPath = path.join(engineColonyDir, 'AlphaBase.sav');
    const alphaGuid = '11111111-2222-3333-4444-555555555555';
    fs.writeFileSync(
      engineSavPath,
      buildSyntheticOniSaveBuffer({
        baseName: 'AlphaBase',
        numberOfCycles: 1,
        numberOfDuplicants: 3,
        clusterId: 'clusters/OniTogetherSharedUniverse',
        colonyGuid: alphaGuid,
      }),
    );

    let bridgeMode: 'off' | 'loading' | 'main_menu' | 'worldgen' | 'running' = 'off';
    let failNextCreate = false;
    let wgStepIdx = 0;
    const wgSteps = [
      { step: 'starting_duplicants', percent: 82, running: true, completed: false },
      { step: 'initial_save', percent: 90, running: true, completed: false },
      { step: 'transport', percent: 94, running: true, completed: false },
      { step: 'completed', percent: 100, running: false, completed: true },
    ];
    const probe: {
      lastPreviewWireBody: Record<string, unknown> | null;
      fakeChild:
        | (InstanceType<typeof EventEmitter> & {
            pid: number;
            exitCode: number | null;
            stdout: InstanceType<typeof PassThrough>;
            stderr: InstanceType<typeof PassThrough>;
            kill: () => boolean;
          })
        | null;
    } = { lastPreviewWireBody: null, fakeChild: null };
    const token = 'regress-token';

    mockBridge = http.createServer(async (req, res) => {
      if (bridgeMode === 'off') {
        res.writeHead(503);
        res.end();
        return;
      }
      if (req.headers['x-bridge-token'] !== token) {
        res.writeHead(401);
        res.end(JSON.stringify({ ok: false, error: 'unauthorized' }));
        return;
      }
      const url = new URL(req.url || '/', 'http://127.0.0.1');
      let bodyText = '';
      for await (const c of req) bodyText += c.toString('utf8');
      const body = bodyText ? (JSON.parse(bodyText) as Record<string, unknown>) : {};
      res.setHeader('Content-Type', 'application/json');

      if (url.pathname === '/api/bridge/health') {
        res.end(
          JSON.stringify({
            ok: true,
            state: bridgeMode,
            protocolVersion: 30,
            savePath: bridgeMode === 'running' ? engineSavPath : '',
            dlcs: [{ id: 'EXPANSION1_ID', name: '眼冒金星', enabled: true }],
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/catalog') {
        res.end(
          JSON.stringify({
            ok: true,
            protocolVersion: 30,
            clusters: [
              {
                id: 'clusters/OniTogetherSharedUniverse',
                name: '共享宇宙16',
                category: 'SpacedOutStyle',
                coordinatePrefix: 'ONITSU-C',
                difficulty: 2,
                isSharedUniverse: true,
                homeCount: 6,
                worldCount: 16,
                requiredDlcIds: ['EXPANSION1_ID'],
              },
            ],
            qualitySettings: [],
            storyTraits: [],
            mixingSettings: [],
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/preview') {
        probe.lastPreviewWireBody = body;
        res.end(
          JSON.stringify({
            ok: true,
            clusterId: 'clusters/OniTogetherSharedUniverse',
            clusterName: '共享宇宙16',
            seed: 555666,
            coordinate: 'ONITSU-C-555666-24-3-0',
            appliedQualitySettings: { ImmuneSystem: 'Strong', Stress: 'Optimistic' },
            appliedStorySettings: { MegaBrainTank: 'Guaranteed' },
            appliedMixingSettings: { DLC2_ID: 'Enabled' },
            invalidMixingRemoved: [],
            worlds: [
              {
                index: 0,
                worldId: 'expansion1::worlds/TerraMoonlet',
                name: '泰拉小卫星',
                locationType: 'StartWorld',
                isClaimableHome: true,
                width: 160,
                height: 274,
                ringsMin: 0,
                ringsMax: 0,
                fixedTraits: [],
                randomTraits: [{ id: 'GeoActive', name: '地质活跃', description: 'desc', colorHex: '#22c55e' }],
                seasons: [],
                biomes: ['砂岩'],
                geyserHints: ['Cool Steam Vent'],
                mixingNotes: [],
              },
            ],
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/worldgen/create') {
        if (failNextCreate) {
          failNextCreate = false;
          res.end(JSON.stringify({ ok: false, error: 'simulated_worldgen_rejection', started: false }));
          return;
        }
        bridgeMode = 'worldgen';
        wgStepIdx = 0;
        res.end(JSON.stringify({ ok: true, started: true, jobId: 'wg-1' }));
        return;
      }
      if (url.pathname === '/api/bridge/worldgen/status') {
        const cur = wgSteps[Math.min(wgStepIdx, wgSteps.length - 1)];
        wgStepIdx++;
        if (cur.completed) bridgeMode = 'running';
        res.end(
          JSON.stringify({
            ok: true,
            jobId: 'wg-1',
            running: cur.running,
            step: cur.step,
            percent: cur.percent,
            seed: 555666,
            attempt: 1,
            coordinate: 'ONITSU-C-555666-24-3-0',
            savePath: cur.completed ? engineSavPath : '',
            lastReport: `step:${cur.step}`,
            completed: cur.completed,
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/command') {
        if (body.command === '/stop') {
          setTimeout(() => {
            bridgeMode = 'off';
            if (probe.fakeChild) {
              probe.fakeChild.exitCode = 0;
              probe.fakeChild.emit('exit', 0, null);
            }
          }, 50);
          res.end(JSON.stringify({ ok: true, output: 'stopping' }));
          return;
        }
        res.end(JSON.stringify({ ok: true, output: `ok:${body.command}` }));
        return;
      }
      if (url.pathname === '/api/bridge/logs/recent') {
        res.end(
          JSON.stringify({
            ok: true,
            latestSeq: 1,
            entries: [
              { seq: 1, timestampUtc: new Date().toISOString(), level: 'ERROR', tag: 'PlantSyncer', message: 'DuplicateErrorCheck 100%_literal' },
            ],
          }),
        );
        return;
      }
      if (url.pathname === '/api/bridge/telemetry') {
        res.end(
          JSON.stringify({
            ok: true,
            engine: { state: 'running', colony: 'AlphaBase', cycle: 25, fps: 60, targetFps: 64, workingSetMB: 3000, managedHeapMB: 900, protocolVersion: 30 },
            network: { txBytesPerSec: 1024, rxBytesPerSec: 512, categories: [] },
            sync: {},
            players: [],
            worlds: [],
            census: { dupesAlive: 8 },
          }),
        );
        return;
      }
      res.writeHead(404);
      res.end(JSON.stringify({ ok: false, error: 'not_found' }));
    });

    await new Promise<void>((resolve) => mockBridge.listen(0, '127.0.0.1', () => resolve()));
    const bridgeAddr = mockBridge.address() as AddressInfo;

    // Mock ChildProcess emitter simulating real OniMoono.exe boot (loading -> main_menu)
    const mockSpawn = (() => {
      const ee = new EventEmitter() as NonNullable<typeof probe.fakeChild>;
      ee.pid = 42424;
      ee.exitCode = null;
      ee.stdout = new PassThrough();
      ee.stderr = new PassThrough();
      ee.kill = () => {
        ee.exitCode = 0;
        ee.emit('exit', 0, null);
        return true;
      };
      probe.fakeChild = ee;
      bridgeMode = 'loading';
      setTimeout(() => {
        bridgeMode = 'main_menu';
      }, 100);
      return ee;
    }) as unknown as NonNullable<Parameters<typeof createPanelApp>[0]>['spawnProcess'];

    process.env.PANEL_ADMIN_PASSWORD = 'RegressPassword!88';
    process.env.ONI_BRIDGE_TOKEN = token;
    process.env.ONI_MOONO_EXE = fakeMoono;
    process.env.ONI_BRIDGE_PORT = String(bridgeAddr.port);

    panel = createPanelApp({
      dataDir,
      disableBackgroundLoop: true,
      gracefulStopTimeoutMs: 2000,
      spawnProcess: mockSpawn,
    });
    const addr = await panel.listen(0, '127.0.0.1');
    const baseUrl = `http://127.0.0.1:${addr.port}`;
    delete process.env.PANEL_ADMIN_PASSWORD;
    delete process.env.ONI_BRIDGE_TOKEN;
    delete process.env.ONI_MOONO_EXE;
    delete process.env.ONI_BRIDGE_PORT;

    const login = await fetch(`${baseUrl}/api/auth/login`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ password: 'RegressPassword!88' }),
    });
    const cookie = extractCookieValue(login.headers.get('set-cookie'));

    // 1) Colony name validation must reject invalid C# chars ('#', '!') and >40 chars BEFORE creating save dir
    const badNameRes = await fetch(`${baseUrl}/api/saves/create`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({ colonyName: 'Bad#Name!', clusterId: 'clusters/OniTogetherSharedUniverse' }),
    });
    assert.equal(badNameRes.status, 400);
    assert.equal(panel.saveLibrary.listSaveMetas().length, 0, 'Invalid colony name must not create orphan save');

    // 2) Coordinate-only paste preview sends NO stale clusterId/seed overrides & returns applied settings + geyserHints
    bridgeMode = 'main_menu';
    const parseRes = await fetch(`${baseUrl}/api/preview`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({ coordinate: 'ONITSU-C-555666-24-3-0', gameMode: 'survival' }),
    });
    assert.equal(parseRes.status, 200);
    const parsedPrev = (await parseRes.json()) as {
      seed: number;
      appliedQualitySettings?: Record<string, string>;
      appliedStorySettings?: Record<string, string>;
      appliedMixingSettings?: Record<string, string>;
      planets: Array<{ geyserHints?: string[] }>;
    };
    assert.equal(probe.lastPreviewWireBody?.clusterId, undefined, 'Coordinate-only preview must not send stale clusterId');
    assert.equal(probe.lastPreviewWireBody?.seed, undefined, 'Coordinate-only preview must not send stale seed');
    assert.equal(parsedPrev.seed, 555666);
    assert.equal(parsedPrev.appliedQualitySettings?.ImmuneSystem, 'Strong');
    assert.equal(parsedPrev.appliedStorySettings?.MegaBrainTank, 'Guaranteed');
    assert.equal(parsedPrev.appliedMixingSettings?.DLC2_ID, 'Enabled');
    assert.deepEqual(parsedPrev.planets[0].geyserHints, ['Cool Steam Vent']);

    // 3) Failed worldgenCreate must unlock supervisor (not stuck in 'worldgen') and delete empty orphan save!
    bridgeMode = 'off';
    failNextCreate = true;
    const failedCreate = await fetch(`${baseUrl}/api/saves/create`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({ colonyName: 'AlphaBase', clusterId: 'clusters/OniTogetherSharedUniverse', seed: 555666 }),
    });
    assert.equal(failedCreate.status, 400);
    assert.notEqual(panel.supervisor.getStatus().mode, 'worldgen', 'Failed worldgen must unlock supervisor');
    assert.equal(panel.supervisor.getWorldgenStatus().active, false);
    assert.equal(panel.saveLibrary.listSaveMetas().length, 0, 'Failed worldgen must clean up empty orphan save');

    // 4) Real C# step mapping (starting_duplicants / initial_save / transport -> embarking / starting_host)
    //    AND standby-boot -> worldgen must preserve mode='worldgen' & activeSaveId!
    bridgeMode = 'off';
    if (probe.fakeChild) probe.fakeChild.exitCode = 0;
    const okCreate = await fetch(`${baseUrl}/api/saves/create`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({ colonyName: 'AlphaBase', clusterId: 'clusters/OniTogetherSharedUniverse', seed: 555666 }),
    });
    assert.equal(okCreate.status, 201);
    const createdObj = (await okCreate.json()) as { save: { id: string } };
    const alphaId = createdObj.save.id;
    assert.equal(panel.supervisor.getStatus().activeSaveId, alphaId, 'ensureStandbyEngine must preserve activeSaveId');

    // Poll until worldgen finishes through all 4 steps
    const seenPhases = new Set<string>();
    for (let i = 0; i < 60; i++) {
      const wg = panel.supervisor.getWorldgenStatus();
      seenPhases.add(wg.phase);
      if (wg.phase === 'completed') break;
      await new Promise((r) => setTimeout(r, 150));
    }
    assert.equal(panel.supervisor.getWorldgenStatus().phase, 'completed');
    assert.ok(seenPhases.has('embarking'), `Expected embarking phase for starting_duplicants/initial_save, saw: ${[...seenPhases]}`);

    // 5) Simulate 24 cycles of progress + a new checkpoint written in-place by ONI inside engineColonyDir during first session!
    fs.writeFileSync(
      engineSavPath,
      buildSyntheticOniSaveBuffer({
        baseName: 'AlphaBase',
        numberOfCycles: 25,
        numberOfDuplicants: 8,
        clusterId: 'clusters/OniTogetherSharedUniverse',
        colonyGuid: alphaGuid,
      }),
    );
    fs.writeFileSync(
      path.join(engineColonyDir, 'oni_together_checkpoints', 'cp_manual_20261214_c25p10.sav'),
      buildSyntheticOniSaveBuffer({ baseName: 'AlphaBase', numberOfCycles: 25, numberOfDuplicants: 8, colonyGuid: alphaGuid }),
    );

    // Also test log deduplication (same error in bridge AND Player.log) + SQLite LIKE escaping ('100%_literal')
    const runHomeLogs = path.join(panel.getConfig().serverRunHome, 'logs');
    fs.mkdirSync(runHomeLogs, { recursive: true });
    fs.writeFileSync(
      path.join(runHomeLogs, 'Player.log'),
      '[PlantSyncer] DuplicateErrorCheck 100%_literal\n[Moono] UniqueEngineLine_中国\n',
      'utf8',
    );
    await panel.supervisor.tick();

    const litLogs = panel.saveLibrary.openDb(alphaId).queryLogs({ q: '100%_literal' });
    assert.equal(litLogs.total, 1, 'Duplicate bridge+Player.log error must be deduplicated & literal %/_ matched');
    const falseWildcard = panel.saveLibrary.openDb(alphaId).queryLogs({ q: '100X_literal' });
    assert.equal(falseWildcard.total, 0, 'Escaped LIKE query must not treat % or _ as wildcard');

    // Console /stop delegates cleanly to stopActiveServer -> reverse-syncs Cycle 25 .sav & checkpoint into saves/<alphaId>/save_files/!
    const stopViaConsole = await fetch(`${baseUrl}/api/server/command`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json', Cookie: cookie },
      body: JSON.stringify({ command: '/stop' }),
    });
    assert.equal(stopViaConsole.status, 200);
    assert.equal(panel.supervisor.getStatus().mode, 'stopped');

    const alphaMetaAfterStop = panel.saveLibrary.getSaveMeta(alphaId)!;
    const syncedActiveSav = panel.saveLibrary.getActiveSaveAbsolutePath(alphaMetaAfterStop);
    const parsedAfterStop = await parseOniSaveHeaderFromFile(syncedActiveSav);
    assert.equal(parsedAfterStop.numberOfCycles, 25, 'First-session Cycle 25 progress MUST be preserved in library on stop!');
    const alphaBks = panel.saveLibrary.listBackups(alphaId);
    assert.ok(alphaBks.some((b) => b.fileName === 'cp_manual_20261214_c25p10.sav'), 'First-session checkpoints must be synced');

    // 6) Cross-save backup isolation: put Save A backup in shared <runHome>/backups/, verify Save B NEVER pulls Save A's backup!
    const sharedBackups = path.join(panel.getConfig().serverRunHome, 'backups');
    const alphaExtDir = path.join(sharedBackups, 'AlphaBase_20261214_120000_tagA');
    fs.mkdirSync(alphaExtDir, { recursive: true });
    fs.writeFileSync(
      path.join(alphaExtDir, 'AlphaBase.sav'),
      buildSyntheticOniSaveBuffer({ baseName: 'AlphaBase', numberOfCycles: 25, numberOfDuplicants: 8, colonyGuid: alphaGuid }),
    );

    const betaMeta = panel.saveLibrary.createSaveRecord({
      name: 'BetaBase',
      clusterId: 'clusters/OniTogetherSharedUniverse',
      clusterName: '共享宇宙16',
      source: 'imported',
      activeSaveRelPath: 'BetaBase/BetaBase.sav',
    });
    betaMeta.colonyGuid = '99999999-8888-7777-6666-555555555555';
    panel.saveLibrary.saveMeta(betaMeta);
    const betaSavDir = path.join(panel.saveLibrary.getSaveFilesDir(betaMeta.id), 'BetaBase');
    fs.mkdirSync(betaSavDir, { recursive: true });
    fs.writeFileSync(
      path.join(betaSavDir, 'BetaBase.sav'),
      buildSyntheticOniSaveBuffer({ baseName: 'BetaBase', numberOfCycles: 5, numberOfDuplicants: 4, colonyGuid: betaMeta.colonyGuid }),
    );

    const syncedIntoBeta = panel.saveLibrary.syncExternalBackupsIntoSave(betaMeta.id, sharedBackups);
    assert.equal(syncedIntoBeta, 0, 'Save A external backup MUST NOT contaminate Save B!');
    const syncedIntoAlpha = panel.saveLibrary.syncExternalBackupsIntoSave(alphaId, sharedBackups);
    assert.equal(syncedIntoAlpha, 1, 'Save A external backup MUST sync into Save A!');
  });
});
