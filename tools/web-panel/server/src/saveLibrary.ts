import crypto from 'node:crypto';
import fs from 'node:fs';
import fsp from 'node:fs/promises';
import path from 'node:path';
import type { BackupItem, SaveMeta, SaveServerSettings } from './types.js';
import { writeFileAtomic } from './config.js';
import { SaveDbPool } from './db.js';
import { parseOniSaveHeaderFromBuffer, parseOniSaveHeaderFromFile, type ParsedSaveHeader } from './savParser.js';
import { isForbiddenIdentityFile, safeExtractSaveZip } from './zipUtil.js';

export const MAX_COLONY_NAME_LENGTH = 40;

/**
 * Matches C# Shared.SharedUniverse.NewUniverseRequest.IsValidColonyName:
 * 1..40 trimmed Unicode letters/digits, spaces, '-' or '_'.
 */
export function isValidColonyName(name: string): boolean {
  if (!name || name.length > MAX_COLONY_NAME_LENGTH || name.trim() !== name) {
    return false;
  }
  return /^[\p{L}\p{N} _-]+$/u.test(name);
}

export function sanitizeSlug(raw: string, fallback = 'colony'): string {
  const cleaned = (raw || '')
    .trim()
    .replace(/[^a-zA-Z0-9\u4e00-\u9fa5_-]+/g, '_')
    .replace(/^_+|_+$/g, '')
    .slice(0, 40);
  return cleaned || fallback;
}

export function sanitizeFolderName(raw: string, fallback = 'Colony'): string {
  const cleaned = (raw || '')
    .trim()
    .replace(/[<>:"/\\|?*\x00-\x1f]/g, '_')
    .replace(/\.+$/g, '')
    .trim()
    .slice(0, 48);
  return cleaned || fallback;
}

export function formatStamp(date = new Date()): string {
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${date.getFullYear()}${pad(date.getMonth() + 1)}${pad(date.getDate())}_${pad(date.getHours())}${pad(date.getMinutes())}${pad(date.getSeconds())}`;
}

export interface ImportResult {
  save: SaveMeta;
  header: ParsedSaveHeader;
  strippedFiles: string[];
  checkpointCount: number;
  warnings: string[];
}

export class SaveLibrary {
  public readonly savesRoot: string;
  private readonly dbPool: SaveDbPool;

  constructor(dataDir: string, dbPool: SaveDbPool) {
    this.savesRoot = path.join(dataDir, 'saves');
    this.dbPool = dbPool;
    fs.mkdirSync(this.savesRoot, { recursive: true });
  }

  public getSaveDir(saveId: string): string {
    if (!saveId || !/^[a-zA-Z0-9_-]{3,80}$/.test(saveId)) {
      throw new Error(`无效的存档 ID: ${saveId}`);
    }
    const dir = path.resolve(this.savesRoot, saveId);
    if (!dir.startsWith(path.resolve(this.savesRoot) + path.sep)) {
      throw new Error('非法存档路径');
    }
    return dir;
  }

  public getMetaPath(saveId: string): string {
    return path.join(this.getSaveDir(saveId), 'meta.json');
  }

  public getSaveFilesDir(saveId: string): string {
    return path.join(this.getSaveDir(saveId), 'save_files');
  }

  public getLogsDir(saveId: string): string {
    return path.join(this.getSaveDir(saveId), 'logs');
  }

  public getDbPath(saveId: string): string {
    return path.join(this.getSaveDir(saveId), 'telemetry.sqlite');
  }

  public openDb(saveId: string) {
    return this.dbPool.open(saveId, this.getDbPath(saveId));
  }

  public getActiveSaveAbsolutePath(meta: SaveMeta): string {
    if (!meta.activeSaveRelPath) return '';
    const saveFilesRoot = path.resolve(this.getSaveFilesDir(meta.id));
    const resolved = path.resolve(saveFilesRoot, ...meta.activeSaveRelPath.replace(/\\/g, '/').split('/'));
    if (!resolved.startsWith(saveFilesRoot + path.sep)) {
      throw new Error('存档 activeSaveRelPath 越界');
    }
    return resolved;
  }

  public generateSaveId(baseName: string): string {
    const asciiSlug = baseName
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, '-')
      .replace(/^-+|-+$/g, '')
      .slice(0, 24);
    const shortId = crypto.randomBytes(4).toString('hex');
    const stamp = formatStamp().slice(2, 8);
    return `${asciiSlug || 'colony'}-${stamp}-${shortId}`;
  }

  public listSaveMetas(): SaveMeta[] {
    if (!fs.existsSync(this.savesRoot)) return [];
    const dirs = fs.readdirSync(this.savesRoot, { withFileTypes: true });
    const metas: SaveMeta[] = [];
    for (const d of dirs) {
      if (!d.isDirectory()) continue;
      const metaPath = path.join(this.savesRoot, d.name, 'meta.json');
      if (!fs.existsSync(metaPath)) continue;
      try {
        const parsed = JSON.parse(fs.readFileSync(metaPath, 'utf8')) as SaveMeta;
        if (parsed && parsed.id) {
          metas.push(parsed);
        }
      } catch {
        // skip corrupt folder
      }
    }
    metas.sort((a, b) => {
      const ta = Date.parse(a.lastStartedAt || a.createdAt || '') || 0;
      const tb = Date.parse(b.lastStartedAt || b.createdAt || '') || 0;
      return tb - ta;
    });
    return metas;
  }

  public getSaveMeta(saveId: string): SaveMeta | null {
    try {
      const metaPath = this.getMetaPath(saveId);
      if (!fs.existsSync(metaPath)) return null;
      return JSON.parse(fs.readFileSync(metaPath, 'utf8')) as SaveMeta;
    } catch {
      return null;
    }
  }

  public saveMeta(meta: SaveMeta): void {
    const dir = this.getSaveDir(meta.id);
    fs.mkdirSync(dir, { recursive: true });
    fs.mkdirSync(this.getSaveFilesDir(meta.id), { recursive: true });
    fs.mkdirSync(this.getLogsDir(meta.id), { recursive: true });
    writeFileAtomic(this.getMetaPath(meta.id), JSON.stringify(meta, null, 2) + '\n');
  }

  public createSaveRecord(params: {
    name: string;
    notes?: string;
    clusterId: string;
    clusterName: string;
    coordinate?: string;
    seed?: number | null;
    dlcs?: string[];
    source: 'created' | 'imported';
    creationConfig?: Record<string, unknown> | null;
    serverSettings?: SaveServerSettings;
    activeSaveRelPath?: string;
  }): SaveMeta {
    const id = this.generateSaveId(params.name);
    const meta: SaveMeta = {
      id,
      name: params.name.trim() || '未命名殖民地',
      notes: (params.notes || '').trim(),
      clusterId: params.clusterId || '',
      clusterName: params.clusterName || params.clusterId || '未知星群',
      coordinate: params.coordinate || '',
      seed: typeof params.seed === 'number' ? params.seed : null,
      cycle: 1,
      dupes: 3,
      dlcs: params.dlcs || [],
      source: params.source,
      createdAt: new Date().toISOString(),
      lastStartedAt: null,
      lastStoppedAt: null,
      creationConfig: params.creationConfig ?? null,
      activeSaveRelPath: params.activeSaveRelPath || '',
      serverSettings: params.serverSettings || {},
    };
    this.saveMeta(meta);
    // Initialize SQLite immediately
    this.openDb(meta.id);
    return meta;
  }

  public updateSaveMeta(
    saveId: string,
    patch: { name?: string; notes?: string; serverSettings?: Partial<SaveServerSettings> },
  ): SaveMeta {
    const meta = this.getSaveMeta(saveId);
    if (!meta) throw new Error(`存档 '${saveId}' 不存在`);
    if (typeof patch.name === 'string' && patch.name.trim()) {
      meta.name = patch.name.trim().slice(0, 64);
    }
    if (typeof patch.notes === 'string') {
      meta.notes = patch.notes.trim().slice(0, 1000);
    }
    if (patch.serverSettings && typeof patch.serverSettings === 'object') {
      meta.serverSettings = { ...meta.serverSettings, ...patch.serverSettings };
    }
    this.saveMeta(meta);
    return meta;
  }

  public deleteSave(saveId: string): void {
    const dir = this.getSaveDir(saveId);
    if (!fs.existsSync(dir)) {
      throw new Error(`存档 '${saveId}' 不存在`);
    }
    this.dbPool.close(saveId);
    fs.rmSync(dir, { recursive: true, force: true });
  }

  public async importSaveFromUploadedFile(
    tempFilePath: string,
    originalFileName: string,
    opts?: { name?: string; notes?: string; clusterNameLookup?: (clusterId: string) => string },
  ): Promise<ImportResult> {
    const ext = path.extname(originalFileName || tempFilePath).toLowerCase();
    if (ext !== '.sav' && ext !== '.zip') {
      throw new Error('仅支持导入 .sav 单个存档或 .zip 存档压缩包');
    }

    const stagingId = `import_${crypto.randomBytes(6).toString('hex')}`;
    const stagingDir = path.join(this.savesRoot, `.staging_${stagingId}`);
    fs.mkdirSync(stagingDir, { recursive: true });

    try {
      const strippedFiles: string[] = [];
      const warnings: string[] = [];
      let primarySavPath = '';
      let checkpointCount = 0;

      if (ext === '.sav') {
        const header = await parseOniSaveHeaderFromFile(tempFilePath);
        const colonyFolder = sanitizeFolderName(
          header.baseName || path.basename(originalFileName, '.sav'),
          'ImportedColony',
        );
        const destFolder = path.join(stagingDir, colonyFolder);
        fs.mkdirSync(destFolder, { recursive: true });
        primarySavPath = path.join(destFolder, `${colonyFolder}.sav`);
        await fsp.copyFile(tempFilePath, primarySavPath);
        return this.finalizeImport(stagingDir, primarySavPath, header, strippedFiles, checkpointCount, warnings, opts);
      }

      // ZIP archive import
      const extracted = await safeExtractSaveZip(tempFilePath, stagingDir);
      strippedFiles.push(...extracted.strippedFiles);
      checkpointCount = extracted.checkpointFiles.length;
      if (strippedFiles.length > 0) {
        warnings.push(`出于安全隔离考虑，已自动剔除个人身份文件: ${strippedFiles.join(', ')}`);
      }

      const candidateSavs = extracted.savFiles.filter(
        (rel) =>
          !rel.toLowerCase().includes('backups/') &&
          !rel.toLowerCase().includes('oni_together_checkpoints/') &&
          !rel.toLowerCase().endsWith('.tmp.sav'),
      );

      if (candidateSavs.length === 0) {
        throw new Error('ZIP 压缩包中未找到有效的殖民地 .sav 存档文件');
      }

      // Pick the newest/top-level primary .sav
      let bestRel = candidateSavs[0];
      let bestScore = -1;
      for (const rel of candidateSavs) {
        const full = path.join(stagingDir, ...rel.split('/'));
        const stat = fs.statSync(full);
        const isAuto = rel.toLowerCase().includes('auto_save/');
        const score = (isAuto ? 0 : 1e15) + stat.mtimeMs;
        if (score > bestScore) {
          bestScore = score;
          bestRel = rel;
        }
      }

      primarySavPath = path.join(stagingDir, ...bestRel.split('/'));
      const header = await parseOniSaveHeaderFromFile(primarySavPath);

      return this.finalizeImport(stagingDir, primarySavPath, header, strippedFiles, checkpointCount, warnings, opts);
    } catch (err) {
      fs.rmSync(stagingDir, { recursive: true, force: true });
      throw err;
    }
  }

  public async importSaveFromLocalPath(
    localPath: string,
    opts?: { name?: string; notes?: string; clusterNameLookup?: (clusterId: string) => string },
  ): Promise<ImportResult> {
    if (!localPath || !localPath.trim()) {
      throw new Error('本地路径不能为空');
    }
    const resolved = path.resolve(localPath.trim());
    if (!fs.existsSync(resolved)) {
      throw new Error(`找不到本地路径: ${resolved}`);
    }

    const stat = fs.statSync(resolved);
    if (stat.isFile()) {
      return this.importSaveFromUploadedFile(resolved, path.basename(resolved), opts);
    }

    if (!stat.isDirectory()) {
      throw new Error('本地路径既不是文件也不是文件夹');
    }

    // Colony folder import: copy .sav, .png, auto_save/, oni_together_checkpoints/ while excluding player_key.txt!
    const stagingId = `local_${crypto.randomBytes(6).toString('hex')}`;
    const stagingDir = path.join(this.savesRoot, `.staging_${stagingId}`);
    fs.mkdirSync(stagingDir, { recursive: true });

    try {
      const entries = fs.readdirSync(resolved, { withFileTypes: true });
      const topSavs = entries
        .filter((e) => e.isFile() && e.name.toLowerCase().endsWith('.sav') && !e.name.toLowerCase().endsWith('.tmp.sav'))
        .map((e) => ({
          name: e.name,
          full: path.join(resolved, e.name),
          mtime: fs.statSync(path.join(resolved, e.name)).mtimeMs,
        }))
        .sort((a, b) => b.mtime - a.mtime);

      if (topSavs.length === 0) {
        throw new Error(`目录 '${resolved}' 下未找到顶层 .sav 存档文件`);
      }

      const header = await parseOniSaveHeaderFromFile(topSavs[0].full);
      const colonyFolder = sanitizeFolderName(
        header.baseName || path.basename(topSavs[0].name, '.sav'),
        'ImportedColony',
      );
      const targetColonyDir = path.join(stagingDir, colonyFolder);
      fs.mkdirSync(targetColonyDir, { recursive: true });

      const strippedFiles: string[] = [];
      const warnings: string[] = [];
      let checkpointCount = 0;

      const copyRecursiveFiltered = (src: string, dst: string, relPrefix: string) => {
        fs.mkdirSync(dst, { recursive: true });
        for (const entry of fs.readdirSync(src, { withFileTypes: true })) {
          const rel = relPrefix ? `${relPrefix}/${entry.name}` : entry.name;
          if (isForbiddenIdentityFile(rel)) {
            strippedFiles.push(rel);
            continue;
          }
          const srcPath = path.join(src, entry.name);
          const dstPath = path.join(dst, entry.name);
          if (entry.isDirectory()) {
            copyRecursiveFiltered(srcPath, dstPath, rel);
          } else if (entry.isFile()) {
            const ext = path.extname(entry.name).toLowerCase();
            if (ext === '.sav' || ext === '.png' || ext === '.json') {
              fs.copyFileSync(srcPath, dstPath);
              if (ext === '.sav' && rel.toLowerCase().includes('oni_together_checkpoints/')) {
                checkpointCount++;
              }
            }
          }
        }
      };

      copyRecursiveFiltered(resolved, targetColonyDir, '');
      if (strippedFiles.length > 0) {
        warnings.push(`已自动跳过个人身份文件: ${strippedFiles.join(', ')}`);
      }

      const primarySavPath = path.join(targetColonyDir, topSavs[0].name);
      return this.finalizeImport(stagingDir, primarySavPath, header, strippedFiles, checkpointCount, warnings, opts);
    } catch (err) {
      fs.rmSync(stagingDir, { recursive: true, force: true });
      throw err;
    }
  }

  private finalizeImport(
    stagingDir: string,
    primarySavPath: string,
    header: ParsedSaveHeader,
    strippedFiles: string[],
    checkpointCount: number,
    warnings: string[],
    opts?: { name?: string; notes?: string; clusterNameLookup?: (clusterId: string) => string },
  ): ImportResult {
    const displayName = (opts?.name || header.baseName || path.basename(primarySavPath, '.sav')).trim();
    const saveId = this.generateSaveId(displayName);
    const saveDir = this.getSaveDir(saveId);
    const saveFilesDir = this.getSaveFilesDir(saveId);
    const logsDir = this.getLogsDir(saveId);

    fs.mkdirSync(saveDir, { recursive: true });
    fs.mkdirSync(logsDir, { recursive: true });
    fs.renameSync(stagingDir, saveFilesDir);

    // Compute relative activeSaveRelPath inside save_files/
    const relFromStaging = path.relative(stagingDir, primarySavPath).replace(/\\/g, '/');
    const clusterName =
      opts?.clusterNameLookup?.(header.clusterId) || header.clusterId || '未知星群';

    const meta: SaveMeta = {
      id: saveId,
      name: displayName || '导入殖民地',
      notes: (opts?.notes || '').trim(),
      clusterId: header.clusterId || '',
      clusterName,
      coordinate: '',
      seed: null,
      cycle: Math.max(1, header.numberOfCycles || 1),
      dupes: Math.max(0, header.numberOfDuplicants || 0),
      dlcs: header.dlcIds.length > 0 ? header.dlcIds : header.dlcId ? [header.dlcId] : [],
      source: 'imported',
      createdAt: new Date().toISOString(),
      lastStartedAt: null,
      lastStoppedAt: null,
      creationConfig: null,
      activeSaveRelPath: relFromStaging,
      colonyGuid: header.colonyGuid || undefined,
      sandboxEnabled: header.sandboxEnabled,
      worldTraits: header.worldTraits,
      saveVersion: header.saveMajorVersion ? `${header.saveMajorVersion}.${header.saveMinorVersion}` : undefined,
      serverSettings: {},
    };

    this.saveMeta(meta);
    const db = this.openDb(saveId);
    db.insertEvent({
      ts: Date.now(),
      kind: 'backup',
      severity: 'info',
      summary: `已导入存档「${meta.name}」（周期 ${meta.cycle}，复制人 ${meta.dupes}）`,
      detail: {
        activeSaveRelPath: meta.activeSaveRelPath,
        checkpointCount,
        strippedFiles,
      },
    });

    return {
      save: meta,
      header,
      strippedFiles,
      checkpointCount,
      warnings,
    };
  }

  public listBackups(saveId: string): BackupItem[] {
    const meta = this.getSaveMeta(saveId);
    if (!meta) throw new Error(`存档 '${saveId}' 不存在`);
    const saveFilesRoot = path.resolve(this.getSaveFilesDir(saveId));
    if (!fs.existsSync(saveFilesRoot)) return [];

    const activeNorm = (meta.activeSaveRelPath || '').replace(/\\/g, '/').toLowerCase();
    const items: BackupItem[] = [];

    const walk = (dir: string, relBase: string) => {
      for (const entry of fs.readdirSync(dir, { withFileTypes: true })) {
        const full = path.join(dir, entry.name);
        const rel = relBase ? `${relBase}/${entry.name}` : entry.name;
        if (entry.isDirectory()) {
          walk(full, rel);
        } else if (entry.isFile() && entry.name.toLowerCase().endsWith('.sav') && !entry.name.toLowerCase().endsWith('.tmp.sav')) {
          const stat = fs.statSync(full);
          const relLower = rel.toLowerCase();
          let kind: BackupItem['kind'] = 'backup';
          let folderName: string | undefined;
          let cycle: number | undefined;
          let cyclePercent: number | undefined;
          let tag: string | undefined;
          let worlds: BackupItem['worlds'];

          if (relLower === activeNorm) {
            kind = 'active';
          } else if (relLower.includes('oni_together_checkpoints/')) {
            const lowerFile = entry.name.toLowerCase();
            if (lowerFile.startsWith('cp_auto_')) kind = 'checkpoint_auto';
            else if (lowerFile.startsWith('cp_manual_')) kind = 'checkpoint_manual';
            else if (lowerFile.startsWith('cp_prereload_')) kind = 'checkpoint_prereload';
            else kind = 'checkpoint';

            const cpMatch = entry.name.match(/c(\d+)(?:p(\d+))?/i);
            if (cpMatch) {
              cycle = Number(cpMatch[1]);
              if (cpMatch[2]) cyclePercent = Number(cpMatch[2]);
            }

            // Try reading CheckpointTimelineMeta sidecar (<file>.timeline.json or <stem>.timeline.json)
            const sidecarCandidates = [
              `${full}.timeline.json`,
              full.replace(/\.sav$/i, '.timeline.json'),
              full.replace(/\.sav$/i, '.json'),
            ];
            for (const sc of sidecarCandidates) {
              if (fs.existsSync(sc)) {
                try {
                  const scData = JSON.parse(fs.readFileSync(sc, 'utf8')) as Record<string, unknown>;
                  if (typeof scData.GlobalCycle === 'number') cycle = scData.GlobalCycle;
                  if (typeof scData.GlobalCyclePercent === 'number') cyclePercent = scData.GlobalCyclePercent;
                  const wList = (scData.Worlds || scData.worlds) as Array<Record<string, unknown>> | undefined;
                  if (Array.isArray(wList)) {
                    worlds = wList.map((w) => ({
                      worldId: Number(w.WorldId ?? w.worldId ?? 0),
                      worldName: String(w.WorldName ?? w.worldName ?? ''),
                      ownerName: String(w.OwnerName ?? w.ownerName ?? ''),
                      activeCycle: Number(w.ActiveCycle ?? w.activeCycle ?? 0),
                      activeCyclePercent: Number(w.ActiveCyclePercent ?? w.activeCyclePercent ?? 0),
                      isPaused: Boolean(w.IsPaused ?? w.isPaused ?? false),
                    }));
                  }
                  break;
                } catch {
                  // ignore malformed sidecar
                }
              }
            }
          } else if (relLower.includes('auto_save/')) {
            kind = 'autosave';
            const cycleMatch = entry.name.match(/Cycle\s*(\d+)/i);
            if (cycleMatch) cycle = Number(cycleMatch[1]);
          } else if (relLower.startsWith('backups/')) {
            kind = 'backup';
            const segs = rel.split('/');
            if (segs.length >= 2) {
              folderName = segs[1];
              const parts = folderName.split('_');
              if (parts.length >= 4) {
                tag = parts.slice(3).join('_');
              }
            }
          }

          items.push({
            relPath: rel,
            fileName: entry.name,
            kind,
            sizeBytes: stat.size,
            mtimeIso: stat.mtime.toISOString(),
            folderName,
            cycle,
            cyclePercent,
            tag,
            worlds,
          });
        }
      }
    };

    walk(saveFilesRoot, '');
    items.sort((a, b) => {
      if (a.kind === 'active' && b.kind !== 'active') return -1;
      if (b.kind === 'active' && a.kind !== 'active') return 1;
      return Date.parse(b.mtimeIso) - Date.parse(a.mtimeIso);
    });
    return items;
  }

  public resolveSafeDownloadPath(saveId: string, relFile: string): string {
    if (!relFile || relFile.includes('\0')) {
      throw new Error('缺少文件路径参数');
    }
    const cleanRel = relFile.replace(/\\/g, '/').replace(/^\/+/, '');
    const segs = cleanRel.split('/');
    if (segs.some((s) => s === '..' || s === '.' || s === '')) {
      throw new Error('非法文件路径（禁止路径穿越）');
    }
    const saveFilesRoot = path.resolve(this.getSaveFilesDir(saveId));
    const full = path.resolve(saveFilesRoot, ...segs);
    if (!full.startsWith(saveFilesRoot + path.sep)) {
      throw new Error('文件路径越界');
    }
    if (!fs.existsSync(full) || !fs.statSync(full).isFile()) {
      throw new Error('目标文件不存在');
    }
    return full;
  }

  public createOfflineBackup(saveId: string, tag?: string): BackupItem {
    const meta = this.getSaveMeta(saveId);
    if (!meta) throw new Error(`存档 '${saveId}' 不存在`);
    const activeAbs = this.getActiveSaveAbsolutePath(meta);
    if (!activeAbs || !fs.existsSync(activeAbs)) {
      throw new Error('当前存档缺少主 .sav 文件，无法创建备份');
    }

    const colonyStem = sanitizeSlug(path.basename(activeAbs, '.sav'), 'colony');
    const safeTag = tag ? sanitizeSlug(tag, '').slice(0, 24) : '';
    const stamp = formatStamp();
    const folderName = safeTag ? `${colonyStem}_${stamp}_${safeTag}` : `${colonyStem}_${stamp}`;
    const backupsRoot = path.join(this.getSaveFilesDir(saveId), 'backups');
    const destDir = path.join(backupsRoot, folderName);
    fs.mkdirSync(destDir, { recursive: true });

    const savName = path.basename(activeAbs);
    const destSav = path.join(destDir, savName);
    fs.copyFileSync(activeAbs, destSav);

    const pngSrc = activeAbs.replace(/\.sav$/i, '.png');
    if (fs.existsSync(pngSrc)) {
      try {
        fs.copyFileSync(pngSrc, path.join(destDir, path.basename(pngSrc)));
      } catch {
        // best effort
      }
    }

    const cpSrc = path.join(path.dirname(activeAbs), 'oni_together_checkpoints');
    if (fs.existsSync(cpSrc) && fs.statSync(cpSrc).isDirectory()) {
      const cpDst = path.join(destDir, 'oni_together_checkpoints');
      fs.mkdirSync(cpDst, { recursive: true });
      for (const f of fs.readdirSync(cpSrc)) {
        if (isForbiddenIdentityFile(f)) continue;
        const srcF = path.join(cpSrc, f);
        if (fs.statSync(srcF).isFile()) {
          fs.copyFileSync(srcF, path.join(cpDst, f));
        }
      }
    }

    const stat = fs.statSync(destSav);
    const relPath = path.relative(this.getSaveFilesDir(saveId), destSav).replace(/\\/g, '/');
    this.openDb(saveId).insertEvent({
      ts: Date.now(),
      kind: 'backup',
      severity: 'info',
      summary: `已创建本地备份 ${folderName} (${Math.round(stat.size / 1024)} KB)`,
      detail: { relPath, tag: safeTag || undefined },
    });

    return {
      relPath,
      fileName: savName,
      kind: 'backup',
      sizeBytes: stat.size,
      mtimeIso: stat.mtime.toISOString(),
      folderName,
      tag: safeTag || undefined,
    };
  }

  public async restoreBackup(saveId: string, relFile: string): Promise<{ safetyBackup: BackupItem; meta: SaveMeta }> {
    const meta = this.getSaveMeta(saveId);
    if (!meta) throw new Error(`存档 '${saveId}' 不存在`);
    const sourceAbs = this.resolveSafeDownloadPath(saveId, relFile);
    if (!sourceAbs.toLowerCase().endsWith('.sav')) {
      throw new Error('只能恢复 .sav 备份或检查点文件');
    }

    const activeAbs = this.getActiveSaveAbsolutePath(meta);
    if (!activeAbs) {
      throw new Error('存档缺少主存档路径');
    }

    // Always create a safety backup before overwriting
    const safetyBackup = this.createOfflineBackup(saveId, 'pre_restore');

    fs.mkdirSync(path.dirname(activeAbs), { recursive: true });
    fs.copyFileSync(sourceAbs, activeAbs);

    // Refresh metadata from restored .sav header if readable
    try {
      const header = await parseOniSaveHeaderFromFile(activeAbs);
      if (header.numberOfCycles > 0) meta.cycle = header.numberOfCycles;
      if (header.numberOfDuplicants >= 0) meta.dupes = header.numberOfDuplicants;
      this.saveMeta(meta);
    } catch {
      // keep existing meta if synthetic/unreadable
    }

    this.openDb(saveId).insertEvent({
      ts: Date.now(),
      kind: 'restore',
      severity: 'warn',
      summary: `已从 '${relFile}' 恢复主存档（已保留恢复前安全备份 ${safetyBackup.folderName}）`,
      detail: { restoredFrom: relFile, safetyBackup: safetyBackup.relPath },
    });

    return { safetyBackup, meta };
  }

  /**
   * Syncs rolling backups created by C# DedicatedBackupScheduler under <runHome>/backups/
   * into the per-save saves/<saveId>/save_files/backups/ directory, strictly filtering out
   * backups belonging to other saves (preventing cross-save contamination).
   */
  public syncExternalBackupsIntoSave(
    saveId: string,
    runHomeBackupsDir: string,
    opts?: { excludeFolderNames?: ReadonlySet<string> },
  ): number {
    if (!runHomeBackupsDir || !fs.existsSync(runHomeBackupsDir)) return 0;
    const meta = this.getSaveMeta(saveId);
    if (!meta) return 0;

    const activeAbs = this.getActiveSaveAbsolutePath(meta);
    const activeSavFileName = activeAbs ? path.basename(activeAbs).toLowerCase() : '';
    const activeStem = activeAbs ? path.basename(activeAbs, '.sav') : meta.name;
    const expectedPrefix = activeStem
      .replace(/ /g, '_')
      .replace(/[^\p{L}\p{N}_-]/gu, '')
      .slice(0, 48)
      .replace(/^[_-]+|[_-]+$/g, '')
      .toLowerCase();

    const destRoot = path.join(this.getSaveFilesDir(saveId), 'backups');
    fs.mkdirSync(destRoot, { recursive: true });
    let synced = 0;

    for (const entry of fs.readdirSync(runHomeBackupsDir, { withFileTypes: true })) {
      if (!entry.isDirectory()) continue;
      if (opts?.excludeFolderNames?.has(entry.name)) continue;

      const srcDir = path.join(runHomeBackupsDir, entry.name);
      const dstDir = path.join(destRoot, entry.name);
      if (fs.existsSync(dstDir)) continue;

      // Verify ownership: inspect .sav inside srcDir so Save A's backup can NEVER contaminate Save B!
      let belongsToSave = false;
      try {
        const innerFiles = fs
          .readdirSync(srcDir, { withFileTypes: true })
          .filter((f) => f.isFile() && f.name.toLowerCase().endsWith('.sav') && !f.name.toLowerCase().endsWith('.tmp.sav'));
        if (innerFiles.length === 0) continue;

        const firstSavPath = path.join(srcDir, innerFiles[0].name);
        let backupGuid = '';
        try {
          const fd = fs.openSync(firstSavPath, 'r');
          try {
            const headBuf = Buffer.alloc(65536);
            const readLen = fs.readSync(fd, headBuf, 0, headBuf.length, 0);
            if (readLen >= 16) {
              const hdr = parseOniSaveHeaderFromBuffer(headBuf.subarray(0, readLen));
              backupGuid = hdr.colonyGuid || '';
            }
          } finally {
            fs.closeSync(fd);
          }
        } catch {
          // synthetic or large header -> fall back to filename/prefix match
        }

        if (meta.colonyGuid && backupGuid) {
          belongsToSave = meta.colonyGuid.toLowerCase() === backupGuid.toLowerCase();
        } else if (activeSavFileName && innerFiles.some((f) => f.name.toLowerCase() === activeSavFileName)) {
          belongsToSave = true;
        } else if (expectedPrefix && entry.name.toLowerCase().startsWith(`${expectedPrefix}_`)) {
          belongsToSave = true;
        }
      } catch {
        continue;
      }

      if (!belongsToSave) continue;

      try {
        fs.cpSync(srcDir, dstDir, {
          recursive: true,
          filter: (src) => !isForbiddenIdentityFile(src),
        });
        synced++;
      } catch {
        // best effort
      }
    }
    return synced;
  }

  /**
   * Reverse-syncs a live engine save directory (e.g. a newly worldgen-created save running
   * inside <runHome>/Documents/Klei/.../save_files/<Colony>/) back into saves/<saveId>/save_files/
   * so stopping/switching/downloading never loses first-session progress or checkpoints.
   */
  public async syncLiveSaveIntoLibrary(saveId: string, liveSavePath: string): Promise<boolean> {
    if (!liveSavePath || !fs.existsSync(liveSavePath)) return false;
    const meta = this.getSaveMeta(saveId);
    if (!meta) return false;

    const saveFilesDir = this.getSaveFilesDir(saveId);
    const currentActiveAbs = this.getActiveSaveAbsolutePath(meta);
    const resolvedLive = path.resolve(liveSavePath);
    if (currentActiveAbs && resolvedLive.toLowerCase() === path.resolve(currentActiveAbs).toLowerCase()) {
      return false;
    }

    const dstColonyDir = currentActiveAbs
      ? path.dirname(currentActiveAbs)
      : path.join(saveFilesDir, sanitizeFolderName(meta.name || path.basename(resolvedLive, '.sav'), 'Colony'));
    const dstSavPath = currentActiveAbs || path.join(dstColonyDir, path.basename(resolvedLive));
    fs.mkdirSync(dstColonyDir, { recursive: true });

    // Copy main .sav via temp file + rename so readers never see half-written save
    const tmpSav = `${dstSavPath}.${process.pid}.${Date.now()}.tmp`;
    fs.copyFileSync(resolvedLive, tmpSav);
    fs.renameSync(tmpSav, dstSavPath);

    // Copy matching .png preview if present
    const livePng = resolvedLive.replace(/\.sav$/i, '.png');
    if (fs.existsSync(livePng)) {
      try {
        fs.copyFileSync(livePng, dstSavPath.replace(/\.sav$/i, '.png'));
      } catch {
        // best effort
      }
    }

    // Copy auto_save/ and oni_together_checkpoints/ siblings (stripping player_key.txt)
    const srcColonyDir = path.dirname(resolvedLive);
    for (const subName of ['auto_save', 'oni_together_checkpoints']) {
      const srcSub = path.join(srcColonyDir, subName);
      if (!fs.existsSync(srcSub) || !fs.statSync(srcSub).isDirectory()) continue;
      const dstSub = path.join(dstColonyDir, subName);
      fs.mkdirSync(dstSub, { recursive: true });
      for (const ent of fs.readdirSync(srcSub, { withFileTypes: true })) {
        if (!ent.isFile() || isForbiddenIdentityFile(ent.name)) continue;
        if (ent.name.toLowerCase().endsWith('.tmp.sav')) continue;
        const ext = path.extname(ent.name).toLowerCase();
        if (ext !== '.sav' && ext !== '.json' && ext !== '.png') continue;
        const srcF = path.join(srcSub, ent.name);
        const dstF = path.join(dstSub, ent.name);
        try {
          const sStat = fs.statSync(srcF);
          const dStat = fs.existsSync(dstF) ? fs.statSync(dstF) : null;
          if (!dStat || sStat.mtimeMs > dStat.mtimeMs || sStat.size !== dStat.size) {
            fs.copyFileSync(srcF, dstF);
          }
        } catch {
          // best effort
        }
      }
    }

    meta.activeSaveRelPath = path.relative(saveFilesDir, dstSavPath).replace(/\\/g, '/');
    try {
      const hdr = await parseOniSaveHeaderFromFile(dstSavPath);
      if (hdr.numberOfCycles > 0) meta.cycle = hdr.numberOfCycles;
      if (hdr.numberOfDuplicants >= 0) meta.dupes = hdr.numberOfDuplicants;
      if (hdr.colonyGuid) meta.colonyGuid = hdr.colonyGuid;
      if (hdr.clusterId) meta.clusterId = hdr.clusterId;
      if (hdr.dlcIds.length > 0) meta.dlcs = hdr.dlcIds;
    } catch {
      // keep existing metadata if unreadable
    }
    this.saveMeta(meta);
    return true;
  }

  public getLatestArchivedPlayerLog(saveId: string, liveRunHomeDir?: string): string | null {
    // Prefer live Player.log if this save is currently active
    if (liveRunHomeDir) {
      const liveCandidates = [
        path.join(liveRunHomeDir, 'logs', 'Player.log'),
        path.join(liveRunHomeDir, 'Player.log'),
      ];
      for (const c of liveCandidates) {
        if (fs.existsSync(c)) return c;
      }
    }
    const logsDir = this.getLogsDir(saveId);
    if (!fs.existsSync(logsDir)) return null;
    const files = fs
      .readdirSync(logsDir)
      .filter((f) => f.startsWith('player_') && f.endsWith('.log'))
      .map((f) => ({ full: path.join(logsDir, f), mtime: fs.statSync(path.join(logsDir, f)).mtimeMs }))
      .sort((a, b) => b.mtime - a.mtime);
    return files[0]?.full || null;
  }
}
