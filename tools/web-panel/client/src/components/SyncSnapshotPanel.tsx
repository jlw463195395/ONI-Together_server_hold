import React, { useCallback, useEffect, useState } from 'react';
import { Camera, FileText, RefreshCw, X } from 'lucide-react';
import { api } from '../api';
import type { SnapshotList, SnapshotSummary } from '../types';

interface SyncSnapshotPanelProps {
  isActive: boolean;
  onToast: (type: 'success' | 'error' | 'info', msg: string) => void;
}

/**
 * Synchronized sync snapshot: pauses the server, every client dumps the same instant, uploads it, and the server
 * writes a host-vs-client diff report (snapshot start / cancel through the engine bridge).
 */
export const SyncSnapshotPanel: React.FC<SyncSnapshotPanelProps> = ({ isActive, onToast }) => {
  const [list, setList] = useState<SnapshotList | null>(null);
  const [tag, setTag] = useState('');
  const [rateKB, setRateKB] = useState(64);
  const [hold, setHold] = useState(false);
  const [busy, setBusy] = useState(false);
  const [report, setReport] = useState<{ tag: string; text: string } | null>(null);

  const refresh = useCallback(async () => {
    if (!isActive) return;
    try {
      setList(await api.listSnapshots());
    } catch (err) {
      setList(null);
      onToast('error', `读取快照列表失败：${err instanceof Error ? err.message : String(err)}`);
    }
  }, [isActive, onToast]);

  useEffect(() => {
    void refresh();
  }, [refresh]);

  useEffect(() => {
    if (!isActive || !list || list.running === 'idle' || list.running.startsWith('idle;')) return;
    const timer = window.setTimeout(() => void refresh(), 3000);
    return () => window.clearTimeout(timer);
  }, [isActive, list, refresh]);

  const start = async () => {
    setBusy(true);
    try {
      const res = await api.startSnapshot({ tag: tag.trim() || undefined, rateKB, hold });
      onToast(res.ok ? 'success' : 'error', res.output || '已发送快照指令');
      await refresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : String(err));
    } finally {
      setBusy(false);
    }
  };

  const cancel = async () => {
    try {
      const res = await api.cancelSnapshot();
      onToast('info', res.output || '已取消');
      await refresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : String(err));
    }
  };

  const openReport = async (s: SnapshotSummary) => {
    try {
      const res = await api.snapshotReport(s.tag);
      setReport({ tag: s.tag, text: res.report || res.summary || '（报告尚未生成）' });
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : String(err));
    }
  };

  const running = list && list.running !== 'idle' && !list.running.startsWith('idle;');

  return (
    <div className="panel-card p-4 space-y-3 mt-5">
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div>
          <h3 className="text-sm font-bold text-slate-100">同步快照（主机 vs 每个客机逐格/逐对象对比）</h3>
          <p className="text-[11px] text-slate-500">
            暂停 → 等客机确认已应用全部同步 → 所有端同时转储 → 客机限速上传 → 服务器生成差异报告。文件目录：{list?.root || '（未知）'}
          </p>
        </div>
        <button type="button" onClick={() => void refresh()} className="inline-flex items-center gap-1 rounded border border-slate-700 px-2.5 py-1 text-[11px] text-slate-300 cursor-pointer">
          <RefreshCw className="h-3 w-3" /> 刷新
        </button>
      </div>
      <div className="flex flex-wrap items-center gap-2">
        <input
          value={tag}
          onChange={(e) => setTag(e.target.value)}
          placeholder="标签（可空，自动按时间命名）"
          className="rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none w-56"
        />
        <label className="text-[11px] text-slate-400">
          上传限速 KB/s
          <input
            type="number"
            min={8}
            max={2048}
            value={rateKB}
            onChange={(e) => setRateKB(Number(e.target.value) || 64)}
            className="ml-1 w-20 rounded border border-slate-700 bg-[#0b1017] px-2 py-1 text-xs text-slate-100"
          />
        </label>
        <label className="text-[11px] text-slate-400 inline-flex items-center gap-1">
          <input type="checkbox" checked={hold} onChange={(e) => setHold(e.target.checked)} /> 上传完成前保持暂停
        </label>
        <button
          type="button"
          disabled={!isActive || busy || Boolean(running)}
          onClick={() => void start()}
          className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-500 hover:bg-emerald-400 disabled:opacity-50 px-3 py-1.5 text-xs font-semibold text-slate-950 cursor-pointer"
        >
          <Camera className="h-3.5 w-3.5" /> 拍摄同步快照
        </button>
        {running && (
          <button type="button" onClick={() => void cancel()} className="inline-flex items-center gap-1 rounded-lg border border-rose-500/40 bg-rose-500/15 px-3 py-1.5 text-xs text-rose-300 cursor-pointer">
            <X className="h-3.5 w-3.5" /> 取消
          </button>
        )}
      </div>
      {list && <div className="text-[11px] text-slate-400 font-mono break-all">状态：{list.running}</div>}
      <div className="space-y-2">
        {(list?.snapshots || []).map((s) => (
          <div key={s.tag} className="rounded-lg border border-slate-800 bg-[#0d141e] p-2.5 text-[11px]">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <span className="font-semibold text-slate-200">
                {s.tag} <span className="text-slate-500">({s.phase}，{s.createdUtc.replace('T', ' ').slice(0, 19)} UTC)</span>
              </span>
              <button type="button" onClick={() => void openReport(s)} className="inline-flex items-center gap-1 rounded border border-sky-500/40 px-2 py-0.5 text-sky-300 cursor-pointer">
                <FileText className="h-3 w-3" /> 报告
              </button>
            </div>
            {s.summary.map((line) => (
              <div key={line} className="font-mono text-slate-400 break-all">{line}</div>
            ))}
            {s.clients.filter((c) => c.failed).map((c) => (
              <div key={c.id} className="text-amber-300">未参与：{c.name}（{c.failed}）</div>
            ))}
          </div>
        ))}
        {list && list.snapshots.length === 0 && <div className="text-[11px] text-slate-500">还没有快照。</div>}
      </div>
      {report && (
        <div className="rounded-lg border border-slate-700 bg-[#070b10] p-2">
          <div className="flex items-center justify-between mb-1 text-[11px] text-slate-300">
            <span>报告：{report.tag}</span>
            <button type="button" onClick={() => setReport(null)} className="cursor-pointer text-slate-400">
              <X className="h-3.5 w-3.5" />
            </button>
          </div>
          <pre className="max-h-[480px] overflow-auto text-[10.5px] leading-snug text-slate-300 whitespace-pre">{report.text}</pre>
        </div>
      )}
    </div>
  );
};
