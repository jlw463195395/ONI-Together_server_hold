import fs from 'node:fs/promises';

export interface ParsedSaveHeader {
  buildVersion: number;
  headerVersion: number;
  isCompressed: boolean;
  headerSize: number;
  numberOfCycles: number;
  numberOfDuplicants: number;
  baseName: string;
  isAutoSave: boolean;
  originalSaveName: string;
  saveMajorVersion: number;
  saveMinorVersion: number;
  clusterId: string;
  worldTraits: string[];
  sandboxEnabled: boolean;
  colonyGuid: string;
  dlcIds: string[];
  dlcId: string;
  rawGameInfo: Record<string, unknown>;
}

const MAX_HEADER_BYTES = 16 * 1024 * 1024;

function pick<T>(obj: Record<string, unknown>, ...keys: string[]): T | undefined {
  for (const k of keys) {
    if (Object.prototype.hasOwnProperty.call(obj, k) && obj[k] !== undefined && obj[k] !== null) {
      return obj[k] as T;
    }
  }
  return undefined;
}

function normalizeGameInfo(
  buildVersion: number,
  headerVersion: number,
  isCompressed: boolean,
  headerSize: number,
  raw: Record<string, unknown>,
): ParsedSaveHeader {
  const dlcIdsRaw = pick<unknown>(raw, 'dlcIds', 'DlcIds');
  const dlcIdSingle = String(pick<string>(raw, 'dlcId', 'DlcId') ?? '');
  const dlcIds: string[] = Array.isArray(dlcIdsRaw)
    ? dlcIdsRaw.map((x) => String(x)).filter(Boolean)
    : dlcIdSingle
      ? [dlcIdSingle]
      : [];

  const worldTraitsRaw = pick<unknown>(raw, 'worldTraits', 'WorldTraits');
  const worldTraits: string[] = Array.isArray(worldTraitsRaw)
    ? worldTraitsRaw.map((x) => String(x)).filter(Boolean)
    : [];

  return {
    buildVersion,
    headerVersion,
    isCompressed,
    headerSize,
    numberOfCycles: Number(pick<number>(raw, 'numberOfCycles', 'NumberOfCycles') ?? 0),
    numberOfDuplicants: Number(pick<number>(raw, 'numberOfDuplicants', 'NumberOfDuplicants') ?? 0),
    baseName: String(pick<string>(raw, 'baseName', 'BaseName') ?? ''),
    isAutoSave: Boolean(pick<boolean>(raw, 'isAutoSave', 'IsAutoSave') ?? false),
    originalSaveName: String(pick<string>(raw, 'originalSaveName', 'OriginalSaveName') ?? ''),
    saveMajorVersion: Number(pick<number>(raw, 'saveMajorVersion', 'SaveMajorVersion') ?? 0),
    saveMinorVersion: Number(pick<number>(raw, 'saveMinorVersion', 'SaveMinorVersion') ?? 0),
    clusterId: String(pick<string>(raw, 'clusterId', 'ClusterId') ?? ''),
    worldTraits,
    sandboxEnabled: Boolean(pick<boolean>(raw, 'sandboxEnabled', 'SandboxEnabled') ?? false),
    colonyGuid: String(pick<string>(raw, 'colonyGuid', 'ColonyGuid') ?? ''),
    dlcIds,
    dlcId: dlcIdSingle || (dlcIds[0] ?? ''),
    rawGameInfo: raw,
  };
}

/**
 * Pure-JS parser for ONI `.sav` SaveGameHeader:
 *   offset 0..3  : uint32 LE buildVersion
 *   offset 4..7  : int32  LE headerSize
 *   offset 8..11 : uint32 LE headerVersion
 *   offset 12..15: int32  LE compression (present when headerVersion >= 1)
 *   following headerSize bytes: UTF-8 JSON GameInfo
 */
export function parseOniSaveHeaderFromBuffer(buf: Buffer): ParsedSaveHeader {
  if (!Buffer.isBuffer(buf) || buf.length < 16) {
    throw new Error('无效的 ONI 存档文件：文件长度不足（小于 16 字节）');
  }

  const buildVersion = buf.readUInt32LE(0);
  const headerSize = buf.readInt32LE(4);
  const headerVersion = buf.readUInt32LE(8);

  if (headerSize <= 2 || headerSize > MAX_HEADER_BYTES) {
    throw new Error(`无效的 ONI 存档头长度: ${headerSize}`);
  }

  let jsonOffset = 16;
  let isCompressed = false;
  if (headerVersion >= 1) {
    isCompressed = buf.readInt32LE(12) !== 0;
    jsonOffset = 16;
  } else {
    jsonOffset = 12;
  }

  if (buf.length < jsonOffset + headerSize) {
    throw new Error(
      `ONI 存档头不完整：需要 ${jsonOffset + headerSize} 字节，实际仅 ${buf.length} 字节`,
    );
  }

  const jsonSlice = buf.subarray(jsonOffset, jsonOffset + headerSize);
  const jsonText = jsonSlice.toString('utf8').replace(/^\uFEFF/, '').trim();
  let parsed: unknown;
  try {
    parsed = JSON.parse(jsonText);
  } catch (err) {
    throw new Error(`无法解析 ONI 存档头 JSON: ${(err as Error).message}`);
  }

  if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) {
    throw new Error('ONI 存档头 JSON 格式无效（预期为对象）');
  }

  return normalizeGameInfo(
    buildVersion,
    headerVersion,
    isCompressed,
    headerSize,
    parsed as Record<string, unknown>,
  );
}

/**
 * Reads only the binary header + JSON metadata prefix from a `.sav` file on disk,
 * avoiding loading large 50-200 MB compressed bodies into memory.
 */
export async function parseOniSaveHeaderFromFile(filePath: string): Promise<ParsedSaveHeader> {
  const fh = await fs.open(filePath, 'r');
  try {
    const prefix = Buffer.alloc(16);
    const { bytesRead } = await fh.read(prefix, 0, 16, 0);
    if (bytesRead < 16) {
      throw new Error('无效的 ONI 存档文件：文件长度不足 16 字节');
    }

    const headerSize = prefix.readInt32LE(4);
    const headerVersion = prefix.readUInt32LE(8);
    if (headerSize <= 2 || headerSize > MAX_HEADER_BYTES) {
      throw new Error(`无效的 ONI 存档头长度: ${headerSize}`);
    }

    const jsonOffset = headerVersion >= 1 ? 16 : 12;
    const totalNeeded = jsonOffset + headerSize;
    const headerBuf = Buffer.alloc(totalNeeded);
    const prefixCopied = Math.min(16, totalNeeded);
    prefix.copy(headerBuf, 0, 0, prefixCopied);

    let offset = prefixCopied;
    while (offset < totalNeeded) {
      const res = await fh.read(headerBuf, offset, totalNeeded - offset, offset);
      if (res.bytesRead <= 0) {
        throw new Error('ONI 存档头被截断');
      }
      offset += res.bytesRead;
    }

    return parseOniSaveHeaderFromBuffer(headerBuf);
  } finally {
    await fh.close();
  }
}

/**
 * Builds a valid ONI SaveGameHeader buffer (for unit/integration tests and fixtures).
 */
export function buildSyntheticOniSaveBuffer(
  gameInfo: Record<string, unknown>,
  opts?: { buildVersion?: number; headerVersion?: number; isCompressed?: boolean; body?: Buffer },
): Buffer {
  const buildVersion = opts?.buildVersion ?? 764961;
  const headerVersion = opts?.headerVersion ?? 1;
  const isCompressed = opts?.isCompressed ?? true;
  const jsonBytes = Buffer.from(JSON.stringify(gameInfo), 'utf8');
  const prefixLen = headerVersion >= 1 ? 16 : 12;
  const prefix = Buffer.alloc(prefixLen);
  prefix.writeUInt32LE(buildVersion, 0);
  prefix.writeInt32LE(jsonBytes.length, 4);
  prefix.writeUInt32LE(headerVersion, 8);
  if (headerVersion >= 1) {
    prefix.writeInt32LE(isCompressed ? 1 : 0, 12);
  }
  const body = opts?.body ?? Buffer.from([0x00, 0x00, 0x00, 0x00]);
  return Buffer.concat([prefix, jsonBytes, body]);
}
