import crypto from 'node:crypto';
import fs from 'node:fs';
import os from 'node:os';
import path from 'node:path';
import { fileURLToPath } from 'node:url';
import type { PanelConfig, PublicPanelConfig } from './types.js';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);

function findPanelRootDir(startDir: string): string {
  let cur = path.resolve(startDir);
  for (let i = 0; i < 6; i++) {
    const pkgPath = path.join(cur, 'package.json');
    if (fs.existsSync(pkgPath)) {
      try {
        const pkg = JSON.parse(fs.readFileSync(pkgPath, 'utf8')) as { name?: string };
        if (pkg.name === 'oni-together-web-panel') {
          return cur;
        }
      } catch {
        // ignore
      }
    }
    const parent = path.dirname(cur);
    if (parent === cur) break;
    cur = parent;
  }
  return path.resolve(startDir, '..', '..');
}

export const PANEL_ROOT_DIR = findPanelRootDir(__dirname);

const SCRYPT_PARAMS = { N: 16384, r: 8, p: 1 };
const SCRYPT_KEYLEN = 64;

export function resolveDataDir(explicitDir?: string): string {
  const fromEnv = explicitDir || process.env.PANEL_DATA_DIR || process.env.DATA_DIR;
  if (fromEnv && fromEnv.trim()) {
    return path.resolve(fromEnv.trim());
  }
  if (process.platform === 'win32' && process.env.NODE_ENV === 'production' && fs.existsSync('D:\\oni-dedicated')) {
    return 'D:\\oni-dedicated\\panel-data';
  }
  return path.resolve(PANEL_ROOT_DIR, 'data');
}

export function detectNetworkAddresses(): { lanAddress: string; tailscaleAddress: string } {
  let lanAddress = '';
  let tailscaleAddress = '';
  const ifaces = os.networkInterfaces();
  for (const entries of Object.values(ifaces)) {
    if (!entries) continue;
    for (const info of entries) {
      if (info.family !== 'IPv4' || info.internal) continue;
      const ip = info.address;
      const parts = ip.split('.').map(Number);
      if (parts.length !== 4) continue;
      // Tailscale CGNAT range: 100.64.0.0/10
      if (parts[0] === 100 && parts[1] >= 64 && parts[1] <= 127) {
        if (!tailscaleAddress) tailscaleAddress = ip;
      } else if (
        parts[0] === 192 && parts[1] === 168 ||
        parts[0] === 10 ||
        (parts[0] === 172 && parts[1] >= 16 && parts[1] <= 31)
      ) {
        if (!lanAddress) lanAddress = ip;
      }
    }
  }
  return {
    lanAddress: lanAddress || '192.168.0.188',
    tailscaleAddress: tailscaleAddress || '100.76.148.124',
  };
}

export function hashPassword(password: string, salt?: string): { salt: string; hash: string } {
  const useSalt = salt || crypto.randomBytes(16).toString('hex');
  const derived = crypto.scryptSync(password, useSalt, SCRYPT_KEYLEN, SCRYPT_PARAMS);
  return { salt: useSalt, hash: derived.toString('hex') };
}

export function verifyPassword(password: string, salt: string, expectedHashHex: string): boolean {
  if (!password || !salt || !expectedHashHex) return false;
  try {
    const derived = crypto.scryptSync(password, salt, SCRYPT_KEYLEN, SCRYPT_PARAMS);
    const expected = Buffer.from(expectedHashHex, 'hex');
    if (derived.length !== expected.length) return false;
    return crypto.timingSafeEqual(derived, expected);
  } catch {
    return false;
  }
}

export function generateStrongPassword(length = 20): string {
  const alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@#$%^&*';
  const bytes = crypto.randomBytes(length);
  let out = '';
  for (let i = 0; i < length; i++) {
    out += alphabet[bytes[i] % alphabet.length];
  }
  return out;
}

export function writeFileAtomic(filePath: string, content: string | Buffer, mode?: number): void {
  const dir = path.dirname(filePath);
  fs.mkdirSync(dir, { recursive: true });
  const suffix = crypto.randomBytes(4).toString('hex');
  const tmpPath = `${filePath}.${process.pid}.${Date.now()}.${suffix}.tmp`;
  fs.writeFileSync(tmpPath, content, mode !== undefined ? { mode } : undefined);
  fs.renameSync(tmpPath, filePath);
}

export function assertSafeRunHome(runHomeDir: string): void {
  if (!runHomeDir || !runHomeDir.trim()) {
    throw new Error('serverRunHome 不能为空');
  }
  const resolved = path.resolve(runHomeDir);
  const home = os.homedir();
  if (home) {
    const personalKlei = path.resolve(home, 'Documents', 'Klei', 'OxygenNotIncluded');
    const a = resolved.toLowerCase();
    const b = personalKlei.toLowerCase();
    if (a === b || a.startsWith(b + path.sep)) {
      throw new Error(`安全保护：禁止将个人存档目录 '${personalKlei}' 用作专用服务器 run-home`);
    }
  }
}

export interface LoadedConfigResult {
  config: PanelConfig;
  dataDir: string;
  configPath: string;
  initialPasswordPath: string;
  generatedInitialPassword: string | null;
}

export function loadOrCreatePanelConfig(explicitDataDir?: string): LoadedConfigResult {
  const dataDir = resolveDataDir(explicitDataDir);
  fs.mkdirSync(dataDir, { recursive: true });
  fs.mkdirSync(path.join(dataDir, 'saves'), { recursive: true });

  const configPath = path.join(dataDir, 'panel_config.json');
  const initialPasswordPath = path.join(dataDir, 'initial_password.txt');
  const detected = detectNetworkAddresses();

  let generatedInitialPassword: string | null = null;
  let config: PanelConfig;

  if (fs.existsSync(configPath)) {
    const raw = fs.readFileSync(configPath, 'utf8');
    const parsed = JSON.parse(raw) as Partial<PanelConfig>;
    config = {
      host: process.env.PANEL_HOST || parsed.host || '0.0.0.0',
      port: Number(process.env.PANEL_PORT || parsed.port || 18080),
      passwordSalt: parsed.passwordSalt || '',
      passwordHash: parsed.passwordHash || '',
      passwordVersion: typeof parsed.passwordVersion === 'number' ? parsed.passwordVersion : 1,
      sessionSecret: parsed.sessionSecret || crypto.randomBytes(32).toString('hex'),
      sessionTtlHours: typeof parsed.sessionTtlHours === 'number' ? parsed.sessionTtlHours : 72,
      moonoExe: parsed.moonoExe || 'D:\\oni-dedicated\\OniMoono\\OniMoono.exe',
      gameDir: parsed.gameDir || 'D:\\SteamLibrary\\steamapps\\common\\OxygenNotIncluded',
      serverRunHome: parsed.serverRunHome || path.join(dataDir, 'run-home'),
      gamePort: typeof parsed.gamePort === 'number' ? parsed.gamePort : 7877,
      bridgePort: typeof parsed.bridgePort === 'number' ? parsed.bridgePort : 18081,
      bridgeToken: parsed.bridgeToken || crypto.randomBytes(24).toString('hex'),
      defaultMaxPlayers: typeof parsed.defaultMaxPlayers === 'number' ? parsed.defaultMaxPlayers : 8,
      lanAddress: parsed.lanAddress || detected.lanAddress,
      tailscaleAddress: parsed.tailscaleAddress || detected.tailscaleAddress,
      protocolVersion: typeof parsed.protocolVersion === 'number' ? parsed.protocolVersion : 36,
      gcMode: parsed.gcMode || 'low-memory',
    };

    if (!config.passwordSalt || !config.passwordHash) {
      const pw = process.env.PANEL_ADMIN_PASSWORD?.trim() || generateStrongPassword(20);
      const hashed = hashPassword(pw);
      config.passwordSalt = hashed.salt;
      config.passwordHash = hashed.hash;
      generatedInitialPassword = pw;
      writeFileAtomic(configPath, JSON.stringify(config, null, 2) + '\n', 0o600);
      writeFileAtomic(initialPasswordPath, `${pw}\n`, 0o600);
    }
  } else {
    const envPw = process.env.PANEL_ADMIN_PASSWORD?.trim();
    const initialPw = envPw || generateStrongPassword(20);
    const hashed = hashPassword(initialPw);
    config = {
      host: process.env.PANEL_HOST || '0.0.0.0',
      port: Number(process.env.PANEL_PORT || 18080),
      passwordSalt: hashed.salt,
      passwordHash: hashed.hash,
      passwordVersion: 1,
      sessionSecret: crypto.randomBytes(32).toString('hex'),
      sessionTtlHours: 72,
      moonoExe: process.env.ONI_MOONO_EXE || 'D:\\oni-dedicated\\OniMoono\\OniMoono.exe',
      gameDir: process.env.ONI_GAME_DIR || 'D:\\SteamLibrary\\steamapps\\common\\OxygenNotIncluded',
      serverRunHome: process.env.ONI_SERVER_RUN_HOME || path.join(dataDir, 'run-home'),
      gamePort: Number(process.env.ONI_GAME_PORT || 7877),
      bridgePort: Number(process.env.ONI_BRIDGE_PORT || 18081),
      bridgeToken: process.env.ONI_BRIDGE_TOKEN || crypto.randomBytes(24).toString('hex'),
      defaultMaxPlayers: 8,
      lanAddress: process.env.PANEL_LAN_ADDRESS || detected.lanAddress,
      tailscaleAddress: process.env.PANEL_TAILSCALE_ADDRESS || detected.tailscaleAddress,
      protocolVersion: 36,
      gcMode: 'low-memory',
    };
    writeFileAtomic(configPath, JSON.stringify(config, null, 2) + '\n', 0o600);
    writeFileAtomic(initialPasswordPath, `${initialPw}\n`, 0o600);
    generatedInitialPassword = initialPw;
  }

  return {
    config,
    dataDir,
    configPath,
    initialPasswordPath,
    generatedInitialPassword,
  };
}

export function savePanelConfig(configPath: string, config: PanelConfig): void {
  writeFileAtomic(configPath, JSON.stringify(config, null, 2) + '\n', 0o600);
}

export function toPublicConfig(
  config: PanelConfig,
  dataDir: string,
  initialPasswordPath: string,
): PublicPanelConfig {
  return {
    host: config.host,
    port: config.port,
    sessionTtlHours: config.sessionTtlHours,
    moonoExe: config.moonoExe,
    gameDir: config.gameDir,
    serverRunHome: config.serverRunHome,
    gamePort: config.gamePort,
    bridgePort: config.bridgePort,
    defaultMaxPlayers: config.defaultMaxPlayers,
    lanAddress: config.lanAddress,
    tailscaleAddress: config.tailscaleAddress,
    protocolVersion: config.protocolVersion,
    gcMode: config.gcMode,
    dataDir,
    hasInitialPasswordFile: fs.existsSync(initialPasswordPath),
  };
}
