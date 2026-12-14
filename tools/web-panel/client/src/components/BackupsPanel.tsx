import React, { useState } from 'react';
import { Archive, Download, Loader2, RotateCcw, Save, RefreshCw } from 'lucide-react';
import { api } from '../api';
import type { BackupItem, TelemetrySnapshot } from '../types';
import { formatBytes, formatDateTime } from '../utils/format';
import { Modal } from './Modal';

interface BackupsPanelProps {
  saveId: string;
  isActive: boolean;
  backups: BackupItem[];
  telemetry: TelemetrySnapshot | null;
  onRefresh: () => Promise<void>;
  onToast: (type: 'success' | 'error' | 'info', msg: string) => void;
}

const KIND_META: Record<BackupItem['kind'], { label: string; cls: string }> = {
  active: { label: '当前主档', cls: 'bg-emerald-500/15 text-emerald-300 border-emerald-500/35' },
  autosave: { label: '周期自动存档', cls: 'bg-sky-500/15 text-sky-300 border-sky-500/35' },
  backup: { label: '带标签备份', cls: 'bg-indigo-500/15 text-indigo-300 border-indigo-500/35' },
  checkpoint_auto: { label: 'SL 自动点', cls: 'bg-cyan-500/15 text-cyan-300 border-cyan-500/35' },
  checkpoint_manual: { label: 'SL 手动点', cls: 'bg-amber-500/15 text-amber-300 border-amber-500/35' },
  checkpoint_prereload: { label: 'SL 回档前', cls: 'bg-purple-500/15 text-purple-300 border-purple-500/35' },
  checkpoint: { label: 'SL 检查点', cls: 'bg-slate-700/60 text-slate-300 border-slate-600' },
};

export const BackupsPanel: React.FC<BackupsPanelProps> = ({
  saveId,
  isActive,
  backups,
  telemetry,
  onRefresh,
  onToast,
}) => {
  const [tag, setTag] = useState('');
  const [busy, setBusy] = useState(false);
  const [restoreItem, setRestoreItem] = useState<BackupItem | null>(null);
  const [autoRestart, setAutoRestart] = useState(true);

  const handleManualSave = async () => {
    setBusy(true);
    try {
      const res = await api.sendCommand('/save');
      onToast(res.ok ? 'success' : 'error', res.output || '已保存');
      await onRefresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '手动保存失败');
    } finally {
      setBusy(false);
    }
  };

  const handleCreateBackup = async () => {
    setBusy(true);
    try {
      const res = await api.backupSave(saveId, tag.trim() || undefined);
      onToast('success', res.message || '备份已创建');
      setTag('');
      await onRefresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '创建备份失败');
    } finally {
      setBusy(false);
    }
  };

  const handleConfirmRestore = async () => {
    if (!restoreItem) return;
    setBusy(true);
    try {
      const res = await api.restoreBackup(saveId, restoreItem.relPath, autoRestart);
      onToast(
        res.warning ? 'info' : 'success',
        res.warning
          ? `已恢复「${restoreItem.fileName}」；${res.warning}`
          : `已安全恢复「${restoreItem.fileName}」（恢复前主档已自动保留备份）`,
      );
      setRestoreItem(null);
      await onRefresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '恢复备份失败');
    } finally {
      setBusy(false);
    }
  };

  const ents = telemetry?.entities;

  return (
    <div className="space-y-4">
      {/* Colony Entity Census */}
      <div className="panel-card p-4">
        <h3 className="text-xs font-bold text-slate-200 mb-3">殖民地实体普查（最近一次遥测快照）</h3>
        <div className="grid grid-cols-2 sm:grid-cols-4 lg:grid-cols-8 gap-2.5 text-center tabular-nums">
          {[
            { label: '复制人', value: ents?.dupes ?? '-', cls: 'text-sky-300' },
            { label: '小动物', value: ents?.critters ?? '-', cls: 'text-emerald-300' },
            { label: '植物总数', value: ents?.plantsTotal ?? '-', cls: 'text-green-300' },
            { label: '健康植物', value: ents?.plantsHealthy ?? '-', cls: 'text-emerald-400' },
            { label: '枯萎植物', value: ents?.plantsWilting ?? '-', cls: (ents?.plantsWilting ?? 0) > 0 ? 'text-amber-400' : 'text-slate-300' },
            { label: '建筑设施', value: ents?.buildings ?? '-', cls: 'text-slate-200' },
            { label: '地上散物', value: ents?.pickupables ?? '-', cls: 'text-slate-300' },
            { label: '火箭舱', value: ents?.rockets ?? '-', cls: 'text-indigo-300' },
          ].map((item) => (
            <div key={item.label} className="rounded-lg border border-slate-800 bg-[#0d141e] p-2.5">
              <div className="text-[10px] text-slate-500">{item.label}</div>
              <div className={`text-lg font-bold mt-0.5 ${item.cls}`}>{item.value}</div>
            </div>
          ))}
        </div>
      </div>

      {/* Backup Action Toolbar */}
      <div className="panel-card p-3.5 flex flex-wrap items-center justify-between gap-3">
        <div className="flex flex-wrap items-center gap-2">
          {isActive && (
            <button
              type="button"
              disabled={busy}
              onClick={() => void handleManualSave()}
              className="inline-flex items-center gap-1.5 rounded-lg border border-sky-500/40 bg-sky-500/15 hover:bg-sky-500/25 px-3 py-1.5 text-xs font-semibold text-sky-300 cursor-pointer disabled:opacity-50"
            >
              <Save className="h-3.5 w-3.5" />
              <span>立即保存主档 (/save)</span>
            </button>
          )}
          <input
            type="text"
            value={tag}
            onChange={(e) => setTag(e.target.value)}
            placeholder="备份标签（如 pre_update）..."
            className="rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none w-52"
          />
          <button
            type="button"
            disabled={busy}
            onClick={() => void handleCreateBackup()}
            className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-500 hover:bg-emerald-400 disabled:opacity-50 px-3 py-1.5 text-xs font-semibold text-slate-950 cursor-pointer"
          >
            {busy ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Archive className="h-3.5 w-3.5" />}
            <span>创建带标签备份</span>
          </button>
        </div>

        <button
          type="button"
          onClick={() => void onRefresh()}
          className="inline-flex items-center gap-1 rounded-lg border border-slate-700 bg-slate-800 hover:bg-slate-700 px-2.5 py-1.5 text-xs text-slate-300 cursor-pointer"
        >
          <RefreshCw className="h-3.5 w-3.5" />
          <span>刷新列表</span>
        </button>
      </div>

      {/* Backups & Checkpoints Table */}
      <div className="panel-card overflow-x-auto">
        <table className="w-full text-left text-xs">
          <thead className="border-b border-slate-800 bg-[#0e1520] text-[11px] text-slate-400">
            <tr>
              <th className="px-4 py-2.5 font-medium">类型</th>
              <th className="px-3 py-2.5 font-medium">文件名 / 路径</th>
              <th className="px-3 py-2.5 font-medium">周期 / 星球时间线</th>
              <th className="px-3 py-2.5 font-medium">大小</th>
              <th className="px-3 py-2.5 font-medium">修改时间</th>
              <th className="px-4 py-2.5 font-medium text-right">操作</th>
            </tr>
          </thead>
          <tbody className="divide-y divide-slate-800/80 tabular-nums">
            {backups.length === 0 ? (
              <tr>
                <td colSpan={6} className="px-4 py-8 text-center text-slate-500">
                  暂无备份或检查点记录
                </td>
              </tr>
            ) : (
              backups.map((b) => {
                const badge = KIND_META[b.kind] || KIND_META.backup;
                return (
                  <tr key={b.relPath} className="hover:bg-slate-800/35">
                    <td className="px-4 py-2.5 whitespace-nowrap">
                      <span className={`rounded border px-2 py-0.5 text-[10px] font-medium ${badge.cls}`}>
                        {badge.label}
                      </span>
                      {b.tag && (
                        <span className="ml-1.5 rounded bg-slate-800 px-1.5 py-0.5 text-[10px] text-slate-300">
                          #{b.tag}
                        </span>
                      )}
                    </td>
                    <td className="px-3 py-2.5">
                      <div className="font-mono text-slate-200">{b.fileName}</div>
                      <div className="font-mono text-[10px] text-slate-500">{b.relPath}</div>
                    </td>
                    <td className="px-3 py-2.5 text-slate-300">
                      {b.cycle ? (
                        <span>
                          第 {b.cycle} 周期{b.cyclePercent !== undefined ? ` (${b.cyclePercent}%)` : ''}
                        </span>
                      ) : (
                        <span className="text-slate-500">-</span>
                      )}
                      {b.worlds && b.worlds.length > 0 && (
                        <div className="mt-1 flex flex-wrap gap-1">
                          {b.worlds.slice(0, 4).map((w) => (
                            <span
                              key={w.worldId}
                              className="rounded bg-slate-800/90 px-1.5 py-0.5 text-[10px] text-slate-400"
                            >
                              {w.worldName || `w${w.worldId}`} C{w.activeCycle}
                            </span>
                          ))}
                          {b.worlds.length > 4 && (
                            <span className="text-[10px] text-slate-500">+{b.worlds.length - 4} 星</span>
                          )}
                        </div>
                      )}
                    </td>
                    <td className="px-3 py-2.5 text-slate-300 whitespace-nowrap">{formatBytes(b.sizeBytes)}</td>
                    <td className="px-3 py-2.5 text-slate-400 whitespace-nowrap">{formatDateTime(b.mtimeIso)}</td>
                    <td className="px-4 py-2.5 text-right whitespace-nowrap">
                      <div className="inline-flex items-center gap-1.5">
                        <a
                          href={`/api/saves/${encodeURIComponent(saveId)}/backups/download?file=${encodeURIComponent(b.relPath)}`}
                          className="inline-flex items-center gap-1 rounded border border-slate-700 bg-slate-800 hover:bg-slate-700 px-2 py-1 text-[11px] text-slate-200"
                        >
                          <Download className="h-3 w-3" />
                          下载
                        </a>
                        {b.kind !== 'active' && (
                          <button
                            type="button"
                            onClick={() => setRestoreItem(b)}
                            className="inline-flex items-center gap-1 rounded border border-amber-500/35 bg-amber-500/15 hover:bg-amber-500/25 px-2 py-1 text-[11px] text-amber-200 cursor-pointer"
                          >
                            <RotateCcw className="h-3 w-3" />
                            恢复
                          </button>
                        )}
                      </div>
                    </td>
                  </tr>
                );
              })
            )}
          </tbody>
        </table>
      </div>

      {/* Restore Backup Modal */}
      <Modal
        open={Boolean(restoreItem)}
        onClose={() => !busy && setRestoreItem(null)}
        title="确认恢复历史备份"
        footer={
          <>
            <button
              type="button"
              disabled={busy}
              onClick={() => setRestoreItem(null)}
              className="rounded-lg border border-slate-700 px-3.5 py-2 text-xs text-slate-300 hover:bg-slate-800 cursor-pointer"
            >
              取消
            </button>
            <button
              type="button"
              disabled={busy}
              onClick={() => void handleConfirmRestore()}
              className="inline-flex items-center gap-1.5 rounded-lg bg-amber-500 hover:bg-amber-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              {busy && <Loader2 className="h-3.5 w-3.5 animate-spin" />}
              <span>确认恢复</span>
            </button>
          </>
        }
      >
        <p className="text-sm text-slate-300 leading-relaxed">
          即将用 <code className="text-amber-300">{restoreItem?.fileName}</code> 覆盖当前主存档。
          {isActive && '（系统会先安全停服保存，并自动创建一份 pre_restore 备份，确保零数据丢失。）'}
        </p>
        <label className="mt-3 flex items-center gap-2 text-xs text-slate-300 cursor-pointer">
          <input
            type="checkbox"
            checked={autoRestart}
            onChange={(e) => setAutoRestart(e.target.checked)}
            className="accent-sky-500"
          />
          <span>恢复完成后自动启动服务器</span>
        </label>
      </Modal>
    </div>
  );
};
