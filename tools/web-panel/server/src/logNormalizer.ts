import type { LogEntry, LogLevel } from './types.js';

const SYNC_TAGS = new Set([
  'StorageReconciler',
  'EntityReconciler',
  'WorldTimeline',
  'PlantSyncer',
  'Operational',
  'OxySync',
  'CellDelta',
  'ConduitFlow',
  'ChoreSync',
  'EntitySync',
  'HardSync',
  'PodMail',
  'WorldRollback',
  'QuickSL',
]);

const NET_TAGS = new Set([
  'LiteNetLib',
  'LiteNetLibServer',
  'TcpFileTransfer',
  'TcpFallback',
  'SaveFileRequest',
  'HotJoin',
  'Network',
  'Net',
  'Transport',
  'JoinReplay',
  'Handshake',
  'PacketSender',
]);

const CHAT_TAGS = new Set(['Chat', 'OxySyncChat', 'DedicatedControl', 'DedicatedCmd']);

const TAG_REGEX = /\[([A-Za-z0-9_.\-/: ]{2,42})\]/g;

export function extractTag(text: string): string {
  TAG_REGEX.lastIndex = 0;
  let match: RegExpExecArray | null;
  let fallbackOuter: string | null = null;
  while ((match = TAG_REGEX.exec(text)) !== null) {
    const candidate = match[1].trim();
    // Skip timestamps or generic severity brackets like [12:34:56] or [INFO]
    if (/^\d{1,2}:\d{2}(:\d{2})?(\.\d+)?$/.test(candidate)) continue;
    if (/^\d{4}-\d{2}-\d{2}/.test(candidate)) continue;
    if (/^(ERROR|ERR|WARN|WARNING|INFO|DEBUG|TRACE|LOG|FATAL|EXCEPTION)$/i.test(candidate)) continue;
    // Unwrap outer [ONI_Together] if a more specific subsystem tag follows (matches DedicatedLogRingBuffer.ParseTag)
    if (candidate.toLowerCase() === 'oni_together') {
      fallbackOuter = candidate;
      continue;
    }
    return candidate;
  }
  return fallbackOuter || 'Engine';
}

export function classifyLevel(rawLevel: string | undefined, tag: string, message: string): LogLevel {
  const upper = (rawLevel || '').toUpperCase().trim();
  if (upper === 'ERROR' || upper === 'FATAL' || upper === 'EXCEPTION' || upper === 'CRITICAL') {
    return 'ERROR';
  }
  if (upper === 'WARN' || upper === 'WARNING') {
    return 'WARN';
  }
  if (upper === 'SYNC' || upper === 'NET' || upper === 'CHAT' || upper === 'ENGINE') {
    return upper as LogLevel;
  }

  const lower = message.toLowerCase();
  if (
    /\b(exception|nullreferenceexception|crash|fatal|unhandled|stacktrace|failed to load|corrupt)\b/i.test(message) ||
    lower.includes('[error]') ||
    lower.includes('logerror')
  ) {
    return 'ERROR';
  }
  if (
    (/\b(warn|warning|timeout|mismatch|backoff|retrying|desync|dropped|stale)\b/i.test(message) &&
      !lower.includes('recovered from backoff')) ||
    lower.includes('[warn]')
  ) {
    return 'WARN';
  }
  if (CHAT_TAGS.has(tag) || lower.includes('[chat]')) {
    return 'CHAT';
  }
  if (NET_TAGS.has(tag) || /\b(connected|disconnected|peer|litenetlib|tcp transfer|packet)\b/i.test(message)) {
    return 'NET';
  }
  if (SYNC_TAGS.has(tag)) {
    return 'SYNC';
  }
  if (tag === 'Engine' || tag.startsWith('Mono') || tag.startsWith('Unity') || tag.startsWith('Moono')) {
    return 'ENGINE';
  }
  return 'INFO';
}

export function isStackContinuationLine(line: string): boolean {
  const trimmed = line.trim();
  if (!trimmed) return false;
  return (
    /^\s+at\s+/.test(line) ||
    /^at\s+[A-Za-z0-9_.<>,`]+\(/.test(trimmed) ||
    /^UnityEngine\.Debug:Log/.test(trimmed) ||
    /^--- End of stack trace/.test(trimmed) ||
    /^Rethrow as\s+/.test(trimmed)
  );
}

export function normalizeRawLogLines(
  lines: string[],
  source: LogEntry['source'],
  sessionId: string,
  startSeq: number,
  baseTs = Date.now(),
): LogEntry[] {
  const out: LogEntry[] = [];
  let seq = startSeq;

  for (let i = 0; i < lines.length; i++) {
    const raw = lines[i];
    if (!raw || !raw.trim()) continue;
    const trimmed = raw.trimEnd();

    if (out.length > 0 && isStackContinuationLine(raw)) {
      const prev = out[out.length - 1];
      prev.detail = prev.detail ? `${prev.detail}\n${trimmed}` : trimmed;
      continue;
    }

    // Try to parse leading ISO or [HH:MM:SS] timestamp
    let ts = baseTs;
    let body = trimmed;
    const isoMatch = body.match(/^\[?(\d{4}-\d{2}-\d{2}[T ]\d{2}:\d{2}:\d{2}(?:\.\d+)?Z?)\]?\s*(.*)$/);
    if (isoMatch) {
      const parsed = Date.parse(isoMatch[1]);
      if (!Number.isNaN(parsed)) ts = parsed;
      body = isoMatch[2] || body;
    }

    const levelMatch = body.match(/^\[(ERROR|ERR|WARN|WARNING|INFO|DEBUG|SYNC|NET|CHAT|ENGINE)\]\s*(.*)$/i);
    const explicitLevel = levelMatch ? levelMatch[1] : undefined;
    if (levelMatch) {
      body = levelMatch[2] || body;
    }

    const tag = extractTag(body);
    const level = classifyLevel(explicitLevel, tag, body);

    out.push({
      ts,
      sessionId,
      seq: seq++,
      level,
      tag,
      source,
      message: body,
    });
  }

  return out;
}

export function normalizeBridgeLogEntry(
  raw: Record<string, unknown>,
  sessionId: string,
  fallbackSeq: number,
): LogEntry {
  const message = String(raw.message ?? raw.Message ?? raw.text ?? raw.Text ?? '');
  const rawTag = String(raw.tag ?? raw.Tag ?? raw.subsystem ?? raw.Subsystem ?? '').trim();
  const tag = rawTag || extractTag(message);
  const rawLevel = String(raw.level ?? raw.Level ?? '').trim();
  const level = classifyLevel(rawLevel, tag, message);
  const rawTs = raw.ts ?? raw.Ts ?? raw.timestamp ?? raw.Timestamp ?? raw.timestampUtc ?? raw.TimestampUtc;
  let ts = Date.now();
  if (typeof rawTs === 'number' && Number.isFinite(rawTs)) {
    ts = rawTs < 1e12 ? rawTs * 1000 : rawTs;
  } else if (typeof rawTs === 'string' && rawTs) {
    const parsed = Date.parse(rawTs);
    if (!Number.isNaN(parsed)) ts = parsed;
  }
  const seq = Number(raw.seq ?? raw.Seq ?? fallbackSeq);
  const detailRaw = raw.detail ?? raw.Detail ?? raw.stackTrace ?? raw.StackTrace;
  const detail = detailRaw ? String(detailRaw) : undefined;

  return {
    ts,
    sessionId,
    seq,
    level,
    tag,
    source: 'bridge',
    message,
    detail,
  };
}
