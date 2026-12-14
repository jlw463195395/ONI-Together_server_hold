import React, { useCallback, useEffect, useRef, useState } from 'react';
import {
  ChevronDown,
  ChevronRight,
  Clock,
  Download,
  Megaphone,
  Pause,
  Play,
  RefreshCw,
  Save,
  Search,
  Send,
  Square,
  Terminal,
  X,
  Archive,
} from 'lucide-react';
import { api, panelWs } from '../api';
import type { LogEntry, LogLevel } from '../types';
import { formatDateTime, getLevelBadgeClass } from '../utils/format';

interface DiagnosticsWorkbenchProps {
  saveId: string;
  isActive: boolean;
  externalLevelFilter?: string | null;
  externalTimeWindow?: { from: number; to: number } | null;
  onClearExternalTimeWindow: () => void;
  onStopServer: () => Promise<void>;
  onToast: (type: 'success' | 'error' | 'info', msg: string) => void;
}

const LEVELS: Array<LogLevel | 'ALL'> = ['ALL', 'ERROR', 'WARN', 'INFO', 'SYNC', 'NET', 'CHAT', 'ENGINE'];

export const DiagnosticsWorkbench: React.FC<DiagnosticsWorkbenchProps> = ({
  saveId,
  isActive,
  externalLevelFilter,
  externalTimeWindow,
  onClearExternalTimeWindow,
  onStopServer,
  onToast,
}) => {
  const [level, setLevel] = useState<string>(externalLevelFilter || 'ALL');
  const [tag, setTag] = useState<string>('ALL');
  const [query, setQuery] = useState('');
  const [useRegex, setUseRegex] = useState(false);
  const [autoScroll, setAutoScroll] = useState(true);
  const [entries, setEntries] = useState<LogEntry[]>([]);
  const [total, setTotal] = useState(0);
  const [tags, setTags] = useState<string[]>([]);
  const [countsByLevel, setCountsByLevel] = useState<Record<string, number>>({});
  const [loading, setLoading] = useState(false);
  const [expandedIds, setExpandedIds] = useState<Set<string>>(new Set());

  // Live command console state
  const [cmdInput, setCmdInput] = useState('');
  const [cmdHistory, setCmdHistory] = useState<string[]>([]);
  const [historyIdx, setHistoryIdx] = useState(-1);
  const [sendingCmd, setSendingCmd] = useState(false);
  const [lastCmdResult, setLastCmdResult] = useState<{ cmd: string; output: string; ok: boolean } | null>(null);
  const [broadcastText, setBroadcastText] = useState('');
  const [broadcastOpen, setBroadcastOpen] = useState(false);

  const listRef = useRef<HTMLDivElement | null>(null);
  const seenKeysRef = useRef<Set<string>>(new Set());
  const filtersRef = useRef({ level, tag, query, useRegex, externalTimeWindow, isActive });
  filtersRef.current = { level, tag, query, useRegex, externalTimeWindow, isActive };

  const entryKey = (e: LogEntry): string => (e.id !== undefined ? `id:${e.id}` : `s:${e.sessionId}:${e.seq}:${e.ts}`);

  useEffect(() => {
    if (externalLevelFilter) setLevel(externalLevelFilter);
  }, [externalLevelFilter]);

  const fetchLogs = useCallback(async () => {
    setLoading(true);
    try {
      const res = await api.getLogs(saveId, {
        level,
        tag,
        q: query.trim() || undefined,
        regex: useRegex,
        from: externalTimeWindow?.from,
        to: externalTimeWindow?.to,
        limit: 300,
        offset: 0,
      });
      // Reverse to chronological order for comfortable terminal reading
      const ordered = [...res.entries].reverse();
      seenKeysRef.current = new Set(ordered.map(entryKey));
      setEntries(ordered);
      setTotal(res.total);
      setTags(res.tags);
      setCountsByLevel(res.countsByLevel);
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '加载日志失败');
    } finally {
      setLoading(false);
    }
  }, [saveId, level, tag, query, useRegex, externalTimeWindow, onToast]);

  useEffect(() => {
    const t = window.setTimeout(() => {
      void fetchLogs();
    }, 150);
    return () => window.clearTimeout(t);
  }, [fetchLogs]);

  // Subscribe directly to live WebSocket logs with strict deduplication (no dropped batches, no filter-change double counting)
  useEffect(() => {
    return panelWs.subscribe((msg) => {
      if (msg.type !== 'logs' || msg.saveId !== saveId) return;
      const f = filtersRef.current;
      if (!f.isActive || f.externalTimeWindow) return;

      const fresh: LogEntry[] = [];
      for (const e of msg.payload) {
        const k = entryKey(e);
        if (seenKeysRef.current.has(k)) continue;
        seenKeysRef.current.add(k);
        fresh.push(e);
      }
      if (fresh.length === 0) return;
      if (seenKeysRef.current.size > 4000) {
        const trim = Array.from(seenKeysRef.current).slice(-2000);
        seenKeysRef.current = new Set(trim);
      }

      setCountsByLevel((prev) => {
        const next = { ...prev };
        for (const e of fresh) {
          next.ALL = (next.ALL || 0) + 1;
          next[e.level] = (next[e.level] || 0) + 1;
        }
        return next;
      });

      const newTags = fresh.map((e) => e.tag).filter(Boolean);
      if (newTags.length > 0) {
        setTags((prev) => {
          const merged = new Set(prev);
          let changed = false;
          for (const t of newTags) {
            if (!merged.has(t)) {
              merged.add(t);
              changed = true;
            }
          }
          return changed ? Array.from(merged).sort() : prev;
        });
      }

      const matched = fresh.filter((e) => {
        if (f.level !== 'ALL' && e.level !== f.level) return false;
        if (f.tag !== 'ALL' && e.tag !== f.tag) return false;
        if (f.query.trim()) {
          if (f.useRegex) {
            try {
              const rx = new RegExp(f.query.trim(), 'i');
              return rx.test(e.message) || rx.test(e.tag) || (e.detail ? rx.test(e.detail) : false);
            } catch {
              return false;
            }
          }
          const q = f.query.trim().toLowerCase();
          return (
            e.message.toLowerCase().includes(q) ||
            e.tag.toLowerCase().includes(q) ||
            (e.detail?.toLowerCase().includes(q) ?? false)
          );
        }
        return true;
      });

      if (matched.length > 0) {
        setEntries((prev) => [...prev, ...matched].slice(-600));
        setTotal((t) => t + matched.length);
      }
    });
  }, [saveId]);

  useEffect(() => {
    if (autoScroll && listRef.current) {
      listRef.current.scrollTop = listRef.current.scrollHeight;
    }
  }, [entries, autoScroll]);

  const runCommand = async (raw: string) => {
    const cmd = raw.trim();
    if (!cmd || sendingCmd) return;
    setSendingCmd(true);
    try {
      const res = await api.sendCommand(cmd);
      setLastCmdResult({ cmd, output: res.output, ok: res.ok });
      setCmdHistory((prev) => [cmd, ...prev.filter((x) => x !== cmd)].slice(0, 30));
      setHistoryIdx(-1);
      onToast(res.ok ? 'success' : 'error', `${cmd} → ${res.output}`);
    } catch (err) {
      const msg = err instanceof Error ? err.message : '命令执行失败';
      setLastCmdResult({ cmd, output: msg, ok: false });
      onToast('error', msg);
    } finally {
      setSendingCmd(false);
    }
  };

  const toggleExpand = (key: string) => {
    setExpandedIds((prev) => {
      const next = new Set(prev);
      if (next.has(key)) next.delete(key);
      else next.add(key);
      return next;
    });
  };

  return (
    <div className="space-y-4">
      {/* Filter Controls */}
      <div className="panel-card p-3.5 space-y-3">
        <div className="flex flex-wrap items-center justify-between gap-2">
          {/* Level Pills */}
          <div className="flex flex-wrap items-center gap-1.5">
            {LEVELS.map((lv) => {
              const active = level === lv;
              const cnt = countsByLevel[lv] ?? 0;
              return (
                <button
                  key={lv}
                  type="button"
                  onClick={() => setLevel(lv)}
                  className={`inline-flex items-center gap-1.5 rounded-full border px-2.5 py-1 text-[11px] font-semibold transition cursor-pointer tabular-nums ${
                    active
                      ? 'border-sky-400 bg-sky-500/20 text-sky-200'
                      : 'border-slate-800 bg-[#0d141e] text-slate-400 hover:text-slate-200'
                  }`}
                >
                  <span>{lv}</span>
                  <span className="text-[10px] opacity-75">{cnt}</span>
                </button>
              );
            })}
          </div>

          <div className="flex items-center gap-2">
            <a
              href={`/api/saves/${encodeURIComponent(saveId)}/diagnostics.zip`}
              className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500/15 hover:bg-sky-500/25 border border-sky-500/35 px-3 py-1.5 text-xs font-semibold text-sky-300 transition"
            >
              <Download className="h-3.5 w-3.5" />
              <span>一键导出诊断包 (.zip)</span>
            </a>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          {/* Subsystem Tag Dropdown */}
          <select
            value={tag}
            onChange={(e) => setTag(e.target.value)}
            className="rounded-lg border border-slate-700 bg-[#0b1017] px-2.5 py-1.5 text-xs text-slate-200 focus:border-sky-500 focus:outline-none min-w-[165px]"
          >
            <option value="ALL">全部子系统标签</option>
            {tags.map((t) => (
              <option key={t} value={t}>
                [{t}]
              </option>
            ))}
          </select>

          {/* Search Input */}
          <div className="relative flex-1 min-w-[220px]">
            <Search className="pointer-events-none absolute left-3 top-1/2 -translate-y-1/2 h-3.5 w-3.5 text-slate-500" />
            <input
              type="text"
              value={query}
              onChange={(e) => setQuery(e.target.value)}
              placeholder={useRegex ? '输入正则表达式过滤日志...' : '搜索关键字、错误堆栈或子系统...'}
              className="w-full rounded-lg border border-slate-700 bg-[#0b1017] pl-8 pr-3 py-1.5 text-xs text-slate-100 placeholder:text-slate-500 focus:border-sky-500 focus:outline-none font-mono"
            />
          </div>

          <label className="inline-flex items-center gap-1.5 rounded-lg border border-slate-800 bg-[#0d141e] px-2.5 py-1.5 text-xs text-slate-300 cursor-pointer">
            <input
              type="checkbox"
              checked={useRegex}
              onChange={(e) => setUseRegex(e.target.checked)}
              className="accent-sky-500"
            />
            <span>正则</span>
          </label>

          <label className="inline-flex items-center gap-1.5 rounded-lg border border-slate-800 bg-[#0d141e] px-2.5 py-1.5 text-xs text-slate-300 cursor-pointer">
            <input
              type="checkbox"
              checked={autoScroll}
              onChange={(e) => setAutoScroll(e.target.checked)}
              className="accent-sky-500"
            />
            <span>自动滚屏</span>
          </label>

          <button
            type="button"
            onClick={() => void fetchLogs()}
            className="rounded-lg border border-slate-700 bg-slate-800 hover:bg-slate-700 p-1.5 text-slate-300 cursor-pointer"
            title="刷新日志"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
          </button>
        </div>

        {externalTimeWindow && (
          <div className="flex items-center justify-between rounded-lg border border-indigo-500/35 bg-indigo-500/10 px-3 py-1.5 text-xs text-indigo-200">
            <span className="flex items-center gap-1.5 tabular-nums">
              <Clock className="h-3.5 w-3.5 text-indigo-400" />
              已联动图表定位时间窗：{formatDateTime(externalTimeWindow.from)} ~ {formatDateTime(externalTimeWindow.to)}
            </span>
            <button
              type="button"
              onClick={onClearExternalTimeWindow}
              className="inline-flex items-center gap-1 rounded bg-indigo-500/20 hover:bg-indigo-500/30 px-2 py-0.5 text-[11px] cursor-pointer"
            >
              <X className="h-3 w-3" />
              清除时间筛选
            </button>
          </div>
        )}
      </div>

      {/* Log Stream Viewer */}
      <div className="panel-card overflow-hidden">
        <div className="flex items-center justify-between border-b border-slate-800 bg-[#0e1520] px-3.5 py-2 text-[11px] text-slate-400 tabular-nums">
          <span>
            显示 {entries.length} / 匹配 {total} 条结构化日志（点击含堆栈行可展开详情）
          </span>
          <span>SQLite 持久化检索 + 实时推送</span>
        </div>

        <div
          ref={listRef}
          className="h-[420px] overflow-y-auto bg-[#080c12] p-2 font-mono text-[11px] space-y-0.5"
        >
          {entries.length === 0 ? (
            <div className="h-full flex items-center justify-center text-slate-600">
              当前筛选条件下暂无日志记录
            </div>
          ) : (
            entries.map((e, idx) => {
              const key = String(e.id ?? `${e.ts}-${e.seq}-${idx}`);
              const hasDetail = Boolean(e.detail);
              const expanded = expandedIds.has(key);
              return (
                <div
                  key={key}
                  className={`rounded px-2 py-1 hover:bg-slate-800/40 ${
                    e.level === 'ERROR' ? 'bg-red-950/20' : e.level === 'WARN' ? 'bg-amber-950/15' : ''
                  }`}
                >
                  <div
                    onClick={() => hasDetail && toggleExpand(key)}
                    className={`flex items-start gap-2 ${hasDetail ? 'cursor-pointer' : ''}`}
                  >
                    <span className="text-slate-500 shrink-0 tabular-nums">{formatDateTime(e.ts).slice(5)}</span>
                    <span
                      className={`shrink-0 rounded border px-1.5 py-0 text-[10px] font-semibold ${getLevelBadgeClass(
                        e.level,
                      )}`}
                    >
                      {e.level}
                    </span>
                    <span className="shrink-0 text-sky-400/90">[{e.tag}]</span>
                    <span className="text-slate-200 break-all flex-1 leading-relaxed">{e.message}</span>
                    {hasDetail && (
                      <span className="shrink-0 text-slate-400 mt-0.5">
                        {expanded ? <ChevronDown className="h-3.5 w-3.5" /> : <ChevronRight className="h-3.5 w-3.5" />}
                      </span>
                    )}
                  </div>
                  {hasDetail && expanded && (
                    <pre className="mt-1.5 ml-6 rounded border border-slate-800 bg-[#0d141e] p-2.5 text-[11px] text-slate-300 overflow-x-auto whitespace-pre-wrap">
                      {e.detail}
                    </pre>
                  )}
                </div>
              );
            })
          )}
        </div>
      </div>

      {/* Live Command Console & Quick Admin Actions */}
      <div className="panel-card p-3.5 space-y-3">
        <div className="flex flex-wrap items-center justify-between gap-2">
          <div className="flex items-center gap-1.5 text-xs font-bold text-slate-200">
            <Terminal className="h-4 w-4 text-sky-400" />
            <span>实时命令行控制台</span>
            {!isActive && (
              <span className="rounded bg-slate-800 px-2 py-0.5 text-[10px] font-normal text-slate-400">
                当前存档未运行（离线回看模式）
              </span>
            )}
          </div>

          {/* Quick Command Buttons */}
          <div className="flex flex-wrap items-center gap-1.5">
            <button
              type="button"
              disabled={!isActive || sendingCmd}
              onClick={() => void runCommand('/save')}
              className="inline-flex items-center gap-1 rounded border border-slate-700 bg-slate-800/80 hover:bg-slate-700 disabled:opacity-40 px-2.5 py-1 text-[11px] text-slate-200 cursor-pointer"
            >
              <Save className="h-3 w-3 text-sky-400" />
              保存
            </button>
            <button
              type="button"
              disabled={!isActive || sendingCmd}
              onClick={() => void runCommand('/backup')}
              className="inline-flex items-center gap-1 rounded border border-slate-700 bg-slate-800/80 hover:bg-slate-700 disabled:opacity-40 px-2.5 py-1 text-[11px] text-slate-200 cursor-pointer"
            >
              <Archive className="h-3 w-3 text-emerald-400" />
              备份
            </button>
            <button
              type="button"
              disabled={!isActive || sendingCmd}
              onClick={() => void runCommand('/pause')}
              className="inline-flex items-center gap-1 rounded border border-indigo-500/35 bg-indigo-500/15 hover:bg-indigo-500/25 disabled:opacity-40 px-2.5 py-1 text-[11px] text-indigo-200 cursor-pointer"
            >
              <Pause className="h-3 w-3" />
              全服暂停
            </button>
            <button
              type="button"
              disabled={!isActive || sendingCmd}
              onClick={() => void runCommand('/unpause all')}
              className="inline-flex items-center gap-1 rounded border border-emerald-500/35 bg-emerald-500/15 hover:bg-emerald-500/25 disabled:opacity-40 px-2.5 py-1 text-[11px] text-emerald-200 cursor-pointer"
            >
              <Play className="h-3 w-3" />
              全服解冻
            </button>
            <button
              type="button"
              disabled={!isActive || sendingCmd}
              onClick={() => setBroadcastOpen((v) => !v)}
              className="inline-flex items-center gap-1 rounded border border-sky-500/35 bg-sky-500/15 hover:bg-sky-500/25 disabled:opacity-40 px-2.5 py-1 text-[11px] text-sky-200 cursor-pointer"
            >
              <Megaphone className="h-3 w-3" />
              广播公告
            </button>
            <button
              type="button"
              disabled={!isActive || sendingCmd}
              onClick={() => void runCommand('/resync all')}
              className="inline-flex items-center gap-1 rounded border border-amber-500/35 bg-amber-500/15 hover:bg-amber-500/25 disabled:opacity-40 px-2.5 py-1 text-[11px] text-amber-200 cursor-pointer"
            >
              <RefreshCw className="h-3 w-3" />
              强制重同步
            </button>
            <button
              type="button"
              disabled={!isActive || sendingCmd}
              onClick={() => void onStopServer()}
              className="inline-flex items-center gap-1 rounded border border-red-500/35 bg-red-500/15 hover:bg-red-500/25 disabled:opacity-40 px-2.5 py-1 text-[11px] text-red-200 cursor-pointer"
            >
              <Square className="h-3 w-3" />
              安全停服
            </button>
          </div>
        </div>

        {broadcastOpen && isActive && (
          <div className="flex gap-2">
            <input
              type="text"
              value={broadcastText}
              onChange={(e) => setBroadcastText(e.target.value)}
              placeholder="输入要向全服在线玩家广播的系统公告..."
              className="flex-1 rounded-lg border border-sky-500/40 bg-[#0b1017] px-3 py-1.5 text-xs text-slate-100 focus:outline-none"
            />
            <button
              type="button"
              onClick={() => {
                if (!broadcastText.trim()) return;
                void runCommand(`/broadcast ${broadcastText.trim()}`);
                setBroadcastText('');
                setBroadcastOpen(false);
              }}
              className="rounded-lg bg-sky-500 hover:bg-sky-400 px-3 py-1.5 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              发送公告
            </button>
          </div>
        )}

        <form
          onSubmit={(e) => {
            e.preventDefault();
            if (!cmdInput.trim()) return;
            void runCommand(cmdInput);
            setCmdInput('');
          }}
          className="flex gap-2"
        >
          <input
            type="text"
            disabled={!isActive || sendingCmd}
            value={cmdInput}
            onChange={(e) => setCmdInput(e.target.value)}
            onKeyDown={(e) => {
              if (e.key === 'ArrowUp' && cmdHistory.length > 0) {
                e.preventDefault();
                const next = Math.min(cmdHistory.length - 1, historyIdx + 1);
                setHistoryIdx(next);
                setCmdInput(cmdHistory[next]);
              } else if (e.key === 'ArrowDown') {
                e.preventDefault();
                const next = historyIdx - 1;
                if (next < 0) {
                  setHistoryIdx(-1);
                  setCmdInput('');
                } else {
                  setHistoryIdx(next);
                  setCmdInput(cmdHistory[next]);
                }
              }
            }}
            placeholder={
              isActive
                ? '输入控制台命令（如 /status, /speed 2, /pause w1, /op list, /help），支持上下键翻阅历史...'
                : '请先启动此存档后再执行控制台命令'
            }
            className="flex-1 rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-xs font-mono text-slate-100 placeholder:text-slate-500 focus:border-sky-500 focus:outline-none disabled:opacity-50"
          />
          <button
            type="submit"
            disabled={!isActive || sendingCmd || !cmdInput.trim()}
            className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500 hover:bg-sky-400 disabled:bg-slate-700 disabled:text-slate-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
          >
            <Send className="h-3.5 w-3.5" />
            <span>执行</span>
          </button>
        </form>

        {lastCmdResult && (
          <div
            className={`rounded-lg border px-3 py-2 text-xs font-mono ${
              lastCmdResult.ok
                ? 'border-emerald-500/30 bg-emerald-500/10 text-emerald-200'
                : 'border-red-500/30 bg-red-500/10 text-red-200'
            }`}
          >
            <span className="text-slate-400">$ {lastCmdResult.cmd} =&gt; </span>
            <span>{lastCmdResult.output}</span>
          </div>
        )}
      </div>
    </div>
  );
};
