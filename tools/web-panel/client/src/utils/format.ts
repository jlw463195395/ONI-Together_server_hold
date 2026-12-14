import type { LogLevel } from '../types';

export function formatBytes(bytes: number): string {
  if (!Number.isFinite(bytes) || bytes <= 0) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB'];
  let idx = 0;
  let val = bytes;
  while (val >= 1024 && idx < units.length - 1) {
    val /= 1024;
    idx++;
  }
  return `${val >= 100 || idx === 0 ? val.toFixed(0) : val.toFixed(1)} ${units[idx]}`;
}

export function formatMb(mb: number | null | undefined): string {
  if (mb === null || mb === undefined || !Number.isFinite(mb)) return '-';
  if (mb >= 1024) return `${(mb / 1024).toFixed(2)} GB`;
  return `${Math.round(mb)} MB`;
}

export function formatKbps(kbps: number): string {
  if (!Number.isFinite(kbps)) return '0 KB/s';
  if (kbps >= 1024) return `${(kbps / 1024).toFixed(2)} MB/s`;
  return `${kbps.toFixed(1)} KB/s`;
}

export function formatDuration(seconds: number): string {
  if (!Number.isFinite(seconds) || seconds <= 0) return '0秒';
  const s = Math.floor(seconds);
  const d = Math.floor(s / 86400);
  const h = Math.floor((s % 86400) / 3600);
  const m = Math.floor((s % 3600) / 60);
  const rem = s % 60;
  if (d > 0) return `${d}天 ${h}小时`;
  if (h > 0) return `${h}小时 ${m}分`;
  if (m > 0) return `${m}分 ${rem}秒`;
  return `${rem}秒`;
}

export function formatDateTime(input: string | number | null | undefined): string {
  if (!input) return '-';
  const d = typeof input === 'number' ? new Date(input) : new Date(input);
  if (Number.isNaN(d.getTime())) return '-';
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
}

export function formatTimeShort(ts: number): string {
  const d = new Date(ts);
  if (Number.isNaN(d.getTime())) return '-';
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}`;
}

export function formatRelativeTime(iso: string | null | undefined): string {
  if (!iso) return '从未启动';
  const ts = Date.parse(iso);
  if (Number.isNaN(ts)) return '-';
  const diffSec = Math.max(0, Math.floor((Date.now() - ts) / 1000));
  if (diffSec < 60) return '刚刚';
  if (diffSec < 3600) return `${Math.floor(diffSec / 60)} 分钟前`;
  if (diffSec < 86400) return `${Math.floor(diffSec / 3600)} 小时前`;
  if (diffSec < 86400 * 30) return `${Math.floor(diffSec / 86400)} 天前`;
  return formatDateTime(iso).slice(0, 10);
}

const DLC_META: Record<string, { label: string; cls: string }> = {
  EXPANSION1_ID: { label: '眼冒金星', cls: 'bg-sky-500/15 text-sky-300 border-sky-500/30' },
  DLC2_ID: { label: '寒霜', cls: 'bg-cyan-500/15 text-cyan-300 border-cyan-500/30' },
  DLC3_ID: { label: '仿生', cls: 'bg-violet-500/15 text-violet-300 border-violet-500/30' },
  DLC4_ID: { label: '史前', cls: 'bg-amber-500/15 text-amber-300 border-amber-500/30' },
  DLC5_ID: { label: '水生', cls: 'bg-teal-500/15 text-teal-300 border-teal-500/30' },
};

export function getDlcBadge(dlcId: string): { label: string; cls: string } {
  return DLC_META[dlcId] || { label: dlcId, cls: 'bg-slate-700/60 text-slate-300 border-slate-600' };
}

export function getLevelBadgeClass(level: LogLevel): string {
  switch (level) {
    case 'ERROR':
      return 'bg-red-500/15 text-red-400 border-red-500/30';
    case 'WARN':
      return 'bg-amber-500/15 text-amber-300 border-amber-500/30';
    case 'SYNC':
      return 'bg-sky-500/15 text-sky-300 border-sky-500/30';
    case 'NET':
      return 'bg-indigo-500/15 text-indigo-300 border-indigo-500/30';
    case 'CHAT':
      return 'bg-emerald-500/15 text-emerald-300 border-emerald-500/30';
    case 'ENGINE':
      return 'bg-purple-500/15 text-purple-300 border-purple-500/30';
    default:
      return 'bg-slate-700/50 text-slate-300 border-slate-600/60';
  }
}

export async function copyToClipboard(text: string): Promise<boolean> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch {
    // fallback below
  }
  try {
    const ta = document.createElement('textarea');
    ta.value = text;
    ta.style.position = 'fixed';
    ta.style.opacity = '0';
    document.body.appendChild(ta);
    ta.select();
    document.execCommand('copy');
    document.body.removeChild(ta);
    return true;
  } catch {
    return false;
  }
}

const COLONY_PREFIXES = ['星港', '蓝氧', '极光', '深空', '曙光', '泰拉', '环宇', '远征', '氢氧', '量子'];
const COLONY_SUFFIXES = ['空间站', '前哨', '方舟', '枢纽', '基地', '星城', '殖民地', '要塞', '研究院', '港湾'];

export function rollColonyName(): string {
  const p = COLONY_PREFIXES[Math.floor(Math.random() * COLONY_PREFIXES.length)];
  const s = COLONY_SUFFIXES[Math.floor(Math.random() * COLONY_SUFFIXES.length)];
  const n = Math.floor(10 + Math.random() * 90);
  return `${p}${s}-${n}`;
}
