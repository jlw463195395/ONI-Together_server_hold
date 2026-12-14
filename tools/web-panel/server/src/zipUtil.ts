import fs from 'node:fs';
import path from 'node:path';
import { Transform } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import yauzl from 'yauzl';
import yazl from 'yazl';

export interface SafeExtractResult {
  extractedFiles: string[];
  savFiles: string[];
  checkpointFiles: string[];
  strippedFiles: string[];
  skippedFiles: string[];
  totalBytes: number;
}

export interface SafeExtractOptions {
  maxTotalBytes?: number;
  maxFiles?: number;
}

const ALLOWED_EXTENSIONS = new Set(['.sav', '.png', '.json']);

export function validateZipEntryPath(rawEntryName: string): {
  safe: boolean;
  normalizedRel: string;
  reason?: string;
} {
  if (!rawEntryName || rawEntryName.includes('\0')) {
    return { safe: false, normalizedRel: '', reason: '空路径或包含空字节' };
  }
  const unified = rawEntryName.replace(/\\/g, '/');
  if (unified.startsWith('/') || /^[a-zA-Z]:/.test(unified)) {
    return { safe: false, normalizedRel: '', reason: `禁止绝对路径: ${rawEntryName}` };
  }
  const segments = unified.split('/').filter((s) => s.length > 0);
  if (segments.length === 0) {
    return { safe: true, normalizedRel: '' };
  }
  for (const seg of segments) {
    if (seg === '..' || seg === '.') {
      return { safe: false, normalizedRel: '', reason: `检测到路径穿越片段 '${seg}': ${rawEntryName}` };
    }
    if (/[<>:"|?*]/.test(seg)) {
      return { safe: false, normalizedRel: '', reason: `包含非法文件名字符: ${rawEntryName}` };
    }
  }
  return { safe: true, normalizedRel: segments.join('/') };
}

export function isForbiddenIdentityFile(relPath: string): boolean {
  const base = path.posix.basename(relPath.replace(/\\/g, '/')).toLowerCase();
  return base === 'player_key.txt';
}

export async function safeExtractSaveZip(
  zipPath: string,
  destDir: string,
  options?: SafeExtractOptions,
): Promise<SafeExtractResult> {
  const maxTotalBytes = options?.maxTotalBytes ?? 600 * 1024 * 1024;
  const maxFiles = options?.maxFiles ?? 500;
  const resolvedDest = path.resolve(destDir);
  fs.mkdirSync(resolvedDest, { recursive: true });

  const result: SafeExtractResult = {
    extractedFiles: [],
    savFiles: [],
    checkpointFiles: [],
    strippedFiles: [],
    skippedFiles: [],
    totalBytes: 0,
  };

  return new Promise<SafeExtractResult>((resolve, reject) => {
    yauzl.open(zipPath, { lazyEntries: true, validateEntrySizes: false }, (openErr, zipfile) => {
      if (openErr || !zipfile) {
        reject(new Error(`无法打开 ZIP 文件: ${openErr?.message || '未知错误'}`));
        return;
      }

      let failed = false;
      const fail = (err: Error) => {
        if (failed) return;
        failed = true;
        try {
          zipfile.close();
        } catch {
          // ignore
        }
        reject(err);
      };

      zipfile.on('error', (err) => fail(err instanceof Error ? err : new Error(String(err))));

      zipfile.on('end', () => {
        if (!failed) resolve(result);
      });

      zipfile.on('entry', (entry: yauzl.Entry) => {
        if (failed) return;

        const rawName = entry.fileName;
        // Directory entry
        if (rawName.endsWith('/') || rawName.endsWith('\\')) {
          const check = validateZipEntryPath(rawName);
          if (!check.safe) {
            fail(new Error(`ZIP 安全校验拦截: ${check.reason}`));
            return;
          }
          zipfile.readEntry();
          return;
        }

        const check = validateZipEntryPath(rawName);
        if (!check.safe) {
          fail(new Error(`ZIP 安全校验拦截: ${check.reason}`));
          return;
        }

        const relPosix = check.normalizedRel;
        if (isForbiddenIdentityFile(relPosix)) {
          result.strippedFiles.push(relPosix);
          zipfile.readEntry();
          return;
        }

        const ext = path.posix.extname(relPosix).toLowerCase();
        if (!ALLOWED_EXTENSIONS.has(ext)) {
          result.skippedFiles.push(relPosix);
          zipfile.readEntry();
          return;
        }

        if (result.extractedFiles.length >= maxFiles) {
          fail(new Error(`ZIP 内文件数量超过安全上限 (${maxFiles})`));
          return;
        }

        const outPath = path.resolve(resolvedDest, ...relPosix.split('/'));
        if (outPath !== resolvedDest && !outPath.startsWith(resolvedDest + path.sep)) {
          fail(new Error(`ZIP 目标路径越界: ${rawName}`));
          return;
        }

        zipfile.openReadStream(entry, async (streamErr, readStream) => {
          if (streamErr || !readStream) {
            fail(new Error(`读取 ZIP 条目 '${relPosix}' 失败: ${streamErr?.message || '未知错误'}`));
            return;
          }

          try {
            fs.mkdirSync(path.dirname(outPath), { recursive: true });
            const limiter = new Transform({
              transform(chunk: Buffer, _enc, cb) {
                result.totalBytes += chunk.length;
                if (result.totalBytes > maxTotalBytes) {
                  cb(new Error(`ZIP 解压总大小超过安全上限 (${Math.round(maxTotalBytes / (1024 * 1024))} MB)`));
                  return;
                }
                cb(null, chunk);
              },
            });

            const writer = fs.createWriteStream(outPath);
            await pipeline(readStream, limiter, writer);

            result.extractedFiles.push(relPosix);
            if (ext === '.sav') {
              if (relPosix.toLowerCase().includes('oni_together_checkpoints/')) {
                result.checkpointFiles.push(relPosix);
              } else {
                result.savFiles.push(relPosix);
              }
            }
            zipfile.readEntry();
          } catch (err) {
            try {
              if (fs.existsSync(outPath)) fs.unlinkSync(outPath);
            } catch {
              // ignore
            }
            fail(err instanceof Error ? err : new Error(String(err)));
          }
        });
      });

      zipfile.readEntry();
    });
  });
}

export interface ZipWriteEntry {
  name: string;
  content?: Buffer | string;
  filePath?: string;
}

export function createZipStream(entries: ZipWriteEntry[]): NodeJS.ReadableStream {
  const zip = new yazl.ZipFile();
  for (const item of entries) {
    const cleanName = item.name.replace(/\\/g, '/').replace(/^\/+/, '');
    if (item.filePath && fs.existsSync(item.filePath)) {
      zip.addFile(item.filePath, cleanName);
    } else if (item.content !== undefined) {
      const buf = Buffer.isBuffer(item.content) ? item.content : Buffer.from(item.content, 'utf8');
      zip.addBuffer(buf, cleanName);
    }
  }
  zip.end();
  return zip.outputStream;
}

export async function createZipBuffer(entries: ZipWriteEntry[]): Promise<Buffer> {
  const stream = createZipStream(entries);
  const chunks: Buffer[] = [];
  for await (const chunk of stream) {
    chunks.push(Buffer.isBuffer(chunk) ? chunk : Buffer.from(chunk));
  }
  return Buffer.concat(chunks);
}
