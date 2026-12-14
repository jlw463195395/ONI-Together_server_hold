import React, { useMemo, useRef, useState } from 'react';
import {
  Activity,
  Archive,
  Check,
  Copy,
  Download,
  FileArchive,
  FolderOpen,
  LayoutGrid,
  List,
  Loader2,
  Play,
  Plus,
  RefreshCw,
  Search,
  Square,
  Trash2,
  Upload,
  Users,
} from 'lucide-react';
import { api, ApiError } from '../api';
import type { SaveSummary, SupervisorStatus } from '../types';
import { copyToClipboard, formatBytes, formatMb, formatRelativeTime, getDlcBadge } from '../utils/format';
import { Modal } from './Modal';

interface SaveLibraryViewProps {
  saves: SaveSummary[];
  status: SupervisorStatus | null;
  loading: boolean;
  onRefresh: () => Promise<void>;
  onNavigate: (path: string) => void;
  onToast: (type: 'success' | 'error' | 'info', msg: string) => void;
}

export const SaveLibraryView: React.FC<SaveLibraryViewProps> = ({
  saves,
  status,
  loading,
  onRefresh,
  onNavigate,
  onToast,
}) => {
  const [search, setSearch] = useState('');
  const [viewMode, setViewMode] = useState<'cards' | 'table'>('cards');
  const [busyId, setBusyId] = useState<string | null>(null);
  const [copiedId, setCopiedId] = useState<string | null>(null);

  // Switch-save / Delete confirm modals
  const [switchTarget, setSwitchTarget] = useState<{ save: SaveSummary; message: string } | null>(null);
  const [deleteTarget, setDeleteTarget] = useState<SaveSummary | null>(null);

  // Import modal
  const [importOpen, setImportOpen] = useState(false);
  const [importTab, setImportTab] = useState<'upload' | 'local'>('upload');
  const [dragActive, setDragActive] = useState(false);
  const [uploadFile, setUploadFile] = useState<File | null>(null);
  const [localPath, setLocalPath] = useState('');
  const [importName, setImportName] = useState('');
  const [importNotes, setImportNotes] = useState('');
  const [uploadPct, setUploadPct] = useState(0);
  const [importing, setImporting] = useState(false);
  const fileInputRef = useRef<HTMLInputElement | null>(null);

  const filtered = useMemo(() => {
    const q = search.trim().toLowerCase();
    if (!q) return saves;
    return saves.filter(
      (s) =>
        s.name.toLowerCase().includes(q) ||
        s.clusterName.toLowerCase().includes(q) ||
        s.coordinate.toLowerCase().includes(q) ||
        s.notes.toLowerCase().includes(q),
    );
  }, [saves, search]);

  const handleStart = async (save: SaveSummary, switchIfRunning = false) => {
    setBusyId(save.id);
    try {
      await api.startSave(save.id, switchIfRunning);
      setSwitchTarget(null);
      onToast('success', `正在启动存档「${save.name}」...`);
      await onRefresh();
    } catch (err) {
      if (err instanceof ApiError && err.status === 409 && !switchIfRunning) {
        setSwitchTarget({ save, message: err.message });
      } else {
        onToast('error', err instanceof Error ? err.message : '启动存档失败');
      }
    } finally {
      setBusyId(null);
    }
  };

  const handleStop = async (save: SaveSummary) => {
    setBusyId(save.id);
    try {
      await api.stopSave(save.id);
      onToast('info', `已安全停止存档「${save.name}」`);
      await onRefresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '停止存档失败');
    } finally {
      setBusyId(null);
    }
  };

  const handleBackup = async (save: SaveSummary) => {
    setBusyId(save.id);
    try {
      const res = await api.backupSave(save.id);
      onToast('success', res.message || `已创建「${save.name}」备份`);
      await onRefresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '备份失败');
    } finally {
      setBusyId(null);
    }
  };

  const handleDelete = async () => {
    if (!deleteTarget) return;
    setBusyId(deleteTarget.id);
    try {
      await api.deleteSave(deleteTarget.id);
      onToast('info', `已删除存档「${deleteTarget.name}」`);
      setDeleteTarget(null);
      await onRefresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '删除失败');
    } finally {
      setBusyId(null);
    }
  };

  const handleImportSubmit = async () => {
    setImporting(true);
    setUploadPct(0);
    try {
      let res;
      if (importTab === 'upload') {
        if (!uploadFile) throw new Error('请选择要上传的 .sav 或 .zip 文件');
        res = await api.importUploadSave(uploadFile, {
          name: importName.trim() || undefined,
          notes: importNotes.trim() || undefined,
          onProgress: setUploadPct,
        });
      } else {
        if (!localPath.trim()) throw new Error('请输入服务器上的本地文件或存档目录路径');
        res = await api.importLocalSave(localPath.trim(), importName.trim() || undefined, importNotes.trim() || undefined);
      }

      const warnText = res.warnings.length > 0 ? `（${res.warnings[0]}）` : '';
      onToast('success', `已成功导入存档「${res.save.name}」${warnText}`);
      setImportOpen(false);
      setUploadFile(null);
      setLocalPath('');
      setImportName('');
      setImportNotes('');
      await onRefresh();
      onNavigate(`/saves/${res.save.id}`);
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '导入存档失败');
    } finally {
      setImporting(false);
    }
  };

  const renderStatusBadge = (s: SaveSummary) => {
    switch (s.runtimeState) {
      case 'running':
        return (
          <span className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/35 bg-emerald-500/15 px-2.5 py-0.5 text-xs font-medium text-emerald-300">
            <span className="h-1.5 w-1.5 rounded-full bg-emerald-400 animate-pulse" />
            运行中
          </span>
        );
      case 'starting':
      case 'worldgen':
        return (
          <span className="inline-flex items-center gap-1.5 rounded-full border border-sky-500/35 bg-sky-500/15 px-2.5 py-0.5 text-xs font-medium text-sky-300">
            <Loader2 className="h-3 w-3 animate-spin" />
            {s.runtimeState === 'worldgen' ? '创世中' : '启动中'}
          </span>
        );
      case 'stopping':
        return (
          <span className="inline-flex items-center gap-1.5 rounded-full border border-amber-500/35 bg-amber-500/15 px-2.5 py-0.5 text-xs font-medium text-amber-300">
            停止中
          </span>
        );
      default:
        return (
          <span className="inline-flex items-center gap-1.5 rounded-full border border-slate-700 bg-slate-800/80 px-2.5 py-0.5 text-xs font-medium text-slate-400">
            已停止
          </span>
        );
    }
  };

  return (
    <div className="space-y-5">
      {/* Header Toolbar */}
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-xl font-bold text-slate-100 tracking-tight">多存档库总览</h1>
          <p className="text-xs text-slate-400 mt-0.5">
            管理多个独立殖民地存档（独立遥测数据库、日志与检查点），同一时刻单活运行在固定联机端口{' '}
            <span className="font-mono text-sky-300">UDP {status?.gamePort ?? 7877} / TCP {(status?.gamePort ?? 7877) + 1}</span>
          </p>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          <button
            type="button"
            onClick={() => void onRefresh()}
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800/70 hover:bg-slate-800 px-3 py-2 text-xs font-medium text-slate-200 transition cursor-pointer"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${loading ? 'animate-spin' : ''}`} />
            <span>刷新</span>
          </button>
          <button
            type="button"
            onClick={() => setImportOpen(true)}
            className="inline-flex items-center gap-1.5 rounded-lg border border-sky-500/40 bg-sky-500/10 hover:bg-sky-500/20 px-3.5 py-2 text-xs font-semibold text-sky-300 transition cursor-pointer"
          >
            <Upload className="h-3.5 w-3.5" />
            <span>导入存档 (.sav / .zip)</span>
          </button>
          <button
            type="button"
            onClick={() => onNavigate('/create')}
            className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500 hover:bg-sky-400 px-3.5 py-2 text-xs font-semibold text-slate-950 transition cursor-pointer"
          >
            <Plus className="h-4 w-4" />
            <span>创建新存档</span>
          </button>
        </div>
      </div>

      {/* Filter & View Bar */}
      <div className="flex flex-wrap items-center justify-between gap-3 panel-card px-4 py-2.5">
        <div className="relative flex-1 min-w-[220px] max-w-md">
          <Search className="pointer-events-none absolute left-3 top-1/2 -translate-y-1/2 h-4 w-4 text-slate-500" />
          <input
            type="text"
            value={search}
            onChange={(e) => setSearch(e.target.value)}
            placeholder="搜索存档名、星群、坐标或备注..."
            className="w-full rounded-lg border border-slate-700/80 bg-[#0b1017] pl-9 pr-3 py-1.5 text-xs text-slate-100 placeholder:text-slate-500 focus:border-sky-500 focus:outline-none"
          />
        </div>
        <div className="flex items-center gap-3 text-xs text-slate-400">
          <span className="tabular-nums">共 {filtered.length} 个存档</span>
          <div className="inline-flex rounded-lg border border-slate-700/80 bg-[#0b1017] p-0.5">
            <button
              type="button"
              onClick={() => setViewMode('cards')}
              className={`rounded-md p-1.5 cursor-pointer ${viewMode === 'cards' ? 'bg-slate-700 text-slate-100' : 'text-slate-400 hover:text-slate-200'}`}
              title="卡片视图"
            >
              <LayoutGrid className="h-3.5 w-3.5" />
            </button>
            <button
              type="button"
              onClick={() => setViewMode('table')}
              className={`rounded-md p-1.5 cursor-pointer ${viewMode === 'table' ? 'bg-slate-700 text-slate-100' : 'text-slate-400 hover:text-slate-200'}`}
              title="表格视图"
            >
              <List className="h-3.5 w-3.5" />
            </button>
          </div>
        </div>
      </div>

      {/* Empty State */}
      {filtered.length === 0 ? (
        <div className="panel-card p-12 text-center">
          <FileArchive className="mx-auto h-10 w-10 text-slate-600 mb-3" />
          <h3 className="text-base font-semibold text-slate-200">
            {saves.length === 0 ? '存档库还是空的' : '未找到匹配的存档'}
          </h3>
          <p className="mt-1 text-xs text-slate-400">
            {saves.length === 0
              ? '你可以点击「创建新存档」使用原版级星群向导开荒，或导入已有 .sav / .zip 殖民地存档。'
              : '请尝试清空或调整搜索关键字。'}
          </p>
          {saves.length === 0 && (
            <div className="mt-5 flex items-center justify-center gap-3">
              <button
                type="button"
                onClick={() => onNavigate('/create')}
                className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500 hover:bg-sky-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
              >
                <Plus className="h-4 w-4" />
                <span>创建新存档</span>
              </button>
              <button
                type="button"
                onClick={() => setImportOpen(true)}
                className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800 hover:bg-slate-700 px-4 py-2 text-xs font-medium text-slate-200 cursor-pointer"
              >
                <Upload className="h-3.5 w-3.5" />
                <span>导入现有存档</span>
              </button>
            </div>
          )}
        </div>
      ) : viewMode === 'cards' ? (
        <div className="grid grid-cols-1 xl:grid-cols-2 gap-4">
          {filtered.map((s) => {
            const isBusy = busyId === s.id;
            const isRunning = s.runtimeState === 'running' || s.runtimeState === 'starting';
            return (
              <div
                key={s.id}
                className={`panel-card p-4 flex flex-col justify-between gap-4 transition ${
                  s.isActive ? 'border-emerald-500/40 ring-1 ring-emerald-500/20' : 'hover:border-slate-700'
                }`}
              >
                <div>
                  <div className="flex items-start justify-between gap-3">
                    <div className="min-w-0">
                      <div className="flex items-center gap-2 flex-wrap">
                        <button
                          type="button"
                          onClick={() => onNavigate(`/saves/${s.id}`)}
                          className="text-base font-bold text-slate-100 hover:text-sky-300 transition truncate cursor-pointer text-left"
                        >
                          {s.name}
                        </button>
                        {renderStatusBadge(s)}
                        <span className="rounded bg-slate-800 px-1.5 py-0.5 text-[10px] text-slate-400">
                          {s.source === 'created' ? '面板创世' : '导入'}
                        </span>
                      </div>
                      <p className="text-xs text-slate-400 mt-1 truncate">{s.clusterName || s.clusterId || '未知星群'}</p>
                    </div>

                    <div className="text-right shrink-0 tabular-nums">
                      <div className="text-sm font-semibold text-sky-300">第 {s.cycle} 周期</div>
                      <div className="text-[11px] text-slate-400">{s.dupes} 名复制人</div>
                    </div>
                  </div>

                  {/* Metadata Badges */}
                  <div className="mt-3 flex flex-wrap items-center gap-1.5">
                    {s.dlcs.map((dlc) => {
                      const badge = getDlcBadge(dlc);
                      return (
                        <span key={dlc} className={`rounded border px-1.5 py-0.5 text-[10px] font-medium ${badge.cls}`}>
                          {badge.label}
                        </span>
                      );
                    })}
                    {s.coordinate && (
                      <button
                        type="button"
                        onClick={async () => {
                          if (await copyToClipboard(s.coordinate)) {
                            setCopiedId(s.id);
                            window.setTimeout(() => setCopiedId((prev) => (prev === s.id ? null : prev)), 1500);
                          }
                        }}
                        className="inline-flex items-center gap-1 rounded border border-slate-700/80 bg-[#0b1017] px-2 py-0.5 text-[11px] font-mono text-slate-300 hover:border-sky-500/40 cursor-pointer"
                        title="复制星群坐标"
                      >
                        <span>{s.coordinate}</span>
                        {copiedId === s.id ? <Check className="h-3 w-3 text-emerald-400" /> : <Copy className="h-3 w-3 text-slate-500" />}
                      </button>
                    )}
                  </div>

                  {/* Key Metrics Strip */}
                  <div className="mt-3 grid grid-cols-2 sm:grid-cols-4 gap-2 rounded-lg bg-[#0d141e] border border-slate-800/80 p-2.5 text-xs tabular-nums">
                    <div>
                      <div className="text-[10px] text-slate-500">在线人数</div>
                      <div className="font-medium text-slate-200 flex items-center gap-1 mt-0.5">
                        <Users className="h-3 w-3 text-sky-400" />
                        {s.onlinePlayers} / {s.serverSettings?.maxPlayers ?? 8}
                      </div>
                    </div>
                    <div>
                      <div className="text-[10px] text-slate-500">最近 FPS / 内存</div>
                      <div className="font-medium text-slate-200 mt-0.5">
                        {s.lastFps !== null ? `${s.lastFps.toFixed(1)} FPS` : '-'} · {formatMb(s.lastWorkingSetMb)}
                      </div>
                    </div>
                    <div>
                      <div className="text-[10px] text-slate-500">存档 / 备份 / SL</div>
                      <div className="font-medium text-slate-200 mt-0.5">
                        {formatBytes(s.saveFileBytes)} · {s.backupCount} / {s.checkpointCount}
                      </div>
                    </div>
                    <div>
                      <div className="text-[10px] text-slate-500">最后游玩</div>
                      <div className="font-medium text-slate-300 mt-0.5">{formatRelativeTime(s.lastStartedAt || s.createdAt)}</div>
                    </div>
                  </div>

                  {s.notes && <p className="mt-2 text-xs text-slate-400 line-clamp-2">{s.notes}</p>}
                </div>

                {/* Action Buttons */}
                <div className="flex flex-wrap items-center justify-between gap-2 pt-3 border-t border-slate-800/80">
                  <div className="flex flex-wrap items-center gap-2">
                    <button
                      type="button"
                      onClick={() => onNavigate(`/saves/${s.id}`)}
                      className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500/15 hover:bg-sky-500/25 border border-sky-500/35 px-3 py-1.5 text-xs font-semibold text-sky-300 transition cursor-pointer"
                    >
                      <Activity className="h-3.5 w-3.5" />
                      <span>进入看板</span>
                    </button>

                    {isRunning ? (
                      <button
                        type="button"
                        disabled={isBusy}
                        onClick={() => void handleStop(s)}
                        className="inline-flex items-center gap-1.5 rounded-lg bg-amber-500/15 hover:bg-amber-500/25 border border-amber-500/35 px-3 py-1.5 text-xs font-semibold text-amber-300 transition cursor-pointer disabled:opacity-50"
                      >
                        {isBusy ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Square className="h-3.5 w-3.5" />}
                        <span>安全停服</span>
                      </button>
                    ) : (
                      <button
                        type="button"
                        disabled={isBusy}
                        onClick={() => void handleStart(s, false)}
                        className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-500/15 hover:bg-emerald-500/25 border border-emerald-500/35 px-3 py-1.5 text-xs font-semibold text-emerald-300 transition cursor-pointer disabled:opacity-50"
                      >
                        {isBusy ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Play className="h-3.5 w-3.5" />}
                        <span>{status?.activeSaveId && status.activeSaveId !== s.id ? '切换启动' : '启动'}</span>
                      </button>
                    )}
                  </div>

                  <div className="flex items-center gap-1.5">
                    <button
                      type="button"
                      disabled={isBusy}
                      onClick={() => void handleBackup(s)}
                      title="立即创建备份"
                      className="inline-flex items-center gap-1 rounded-lg border border-slate-700/90 bg-slate-800/60 hover:bg-slate-800 px-2.5 py-1.5 text-xs text-slate-300 transition cursor-pointer disabled:opacity-50"
                    >
                      <Archive className="h-3.5 w-3.5" />
                      <span>备份</span>
                    </button>
                    <a
                      href={`/api/saves/${encodeURIComponent(s.id)}/diagnostics.zip`}
                      title="导出诊断包 (.zip)"
                      className="inline-flex items-center gap-1 rounded-lg border border-slate-700/90 bg-slate-800/60 hover:bg-slate-800 px-2.5 py-1.5 text-xs text-slate-300 transition"
                    >
                      <Download className="h-3.5 w-3.5" />
                      <span>诊断包</span>
                    </a>
                    <button
                      type="button"
                      disabled={isRunning || isBusy}
                      onClick={() => setDeleteTarget(s)}
                      title={isRunning ? '请先停服再删除' : '删除存档'}
                      className="rounded-lg border border-slate-700/90 bg-slate-800/60 hover:border-red-500/40 hover:text-red-400 p-1.5 text-slate-400 transition cursor-pointer disabled:opacity-40 disabled:cursor-not-allowed"
                    >
                      <Trash2 className="h-3.5 w-3.5" />
                    </button>
                  </div>
                </div>
              </div>
            );
          })}
        </div>
      ) : (
        /* Table View */
        <div className="panel-card overflow-x-auto">
          <table className="w-full text-left text-xs">
            <thead className="border-b border-slate-800 bg-[#0e1520] text-[11px] text-slate-400">
              <tr>
                <th className="px-4 py-3 font-medium">殖民地名称</th>
                <th className="px-3 py-3 font-medium">状态</th>
                <th className="px-3 py-3 font-medium">星群</th>
                <th className="px-3 py-3 font-medium">周期 / 复制人</th>
                <th className="px-3 py-3 font-medium">DLC</th>
                <th className="px-3 py-3 font-medium">最后游玩</th>
                <th className="px-4 py-3 font-medium text-right">操作</th>
              </tr>
            </thead>
            <tbody className="divide-y divide-slate-800/80 tabular-nums">
              {filtered.map((s) => {
                const isRunning = s.runtimeState === 'running' || s.runtimeState === 'starting';
                return (
                  <tr key={s.id} className="hover:bg-slate-800/35">
                    <td className="px-4 py-3">
                      <button
                        type="button"
                        onClick={() => onNavigate(`/saves/${s.id}`)}
                        className="font-semibold text-slate-100 hover:text-sky-300 cursor-pointer"
                      >
                        {s.name}
                      </button>
                      {s.coordinate && <div className="font-mono text-[10px] text-slate-500 mt-0.5">{s.coordinate}</div>}
                    </td>
                    <td className="px-3 py-3">{renderStatusBadge(s)}</td>
                    <td className="px-3 py-3 text-slate-300 max-w-[200px] truncate">{s.clusterName}</td>
                    <td className="px-3 py-3 text-slate-200">
                      C{s.cycle} · {s.dupes} 人
                    </td>
                    <td className="px-3 py-3">
                      <div className="flex flex-wrap gap-1">
                        {s.dlcs.map((d) => {
                          const b = getDlcBadge(d);
                          return (
                            <span key={d} className={`rounded border px-1 py-0.5 text-[10px] ${b.cls}`}>
                              {b.label}
                            </span>
                          );
                        })}
                      </div>
                    </td>
                    <td className="px-3 py-3 text-slate-400">{formatRelativeTime(s.lastStartedAt || s.createdAt)}</td>
                    <td className="px-4 py-3 text-right">
                      <div className="inline-flex items-center gap-1.5">
                        <button
                          type="button"
                          onClick={() => onNavigate(`/saves/${s.id}`)}
                          className="rounded border border-sky-500/35 bg-sky-500/15 px-2 py-1 text-sky-300 hover:bg-sky-500/25 cursor-pointer"
                        >
                          看板
                        </button>
                        {isRunning ? (
                          <button
                            type="button"
                            onClick={() => void handleStop(s)}
                            className="rounded border border-amber-500/35 bg-amber-500/15 px-2 py-1 text-amber-300 hover:bg-amber-500/25 cursor-pointer"
                          >
                            停止
                          </button>
                        ) : (
                          <button
                            type="button"
                            onClick={() => void handleStart(s, false)}
                            className="rounded border border-emerald-500/35 bg-emerald-500/15 px-2 py-1 text-emerald-300 hover:bg-emerald-500/25 cursor-pointer"
                          >
                            启动
                          </button>
                        )}
                        <button
                          type="button"
                          disabled={busyId === s.id}
                          onClick={() => void handleBackup(s)}
                          className="rounded border border-slate-700 bg-slate-800 px-2 py-1 text-slate-300 hover:bg-slate-700 cursor-pointer disabled:opacity-40"
                        >
                          备份
                        </button>
                        <a
                          href={`/api/saves/${encodeURIComponent(s.id)}/diagnostics.zip`}
                          className="rounded border border-slate-700 bg-slate-800 px-2 py-1 text-slate-300 hover:bg-slate-700"
                        >
                          诊断包
                        </a>
                        <button
                          type="button"
                          disabled={isRunning || busyId === s.id}
                          onClick={() => setDeleteTarget(s)}
                          title={isRunning ? '请先停服再删除' : '删除存档'}
                          className="rounded border border-slate-700 bg-slate-800 px-2 py-1 text-slate-400 hover:border-red-500/40 hover:text-red-400 cursor-pointer disabled:opacity-40 disabled:cursor-not-allowed"
                        >
                          删除
                        </button>
                      </div>
                    </td>
                  </tr>
                );
              })}
            </tbody>
          </table>
        </div>
      )}

      {/* Import Save Modal */}
      <Modal
        open={importOpen}
        onClose={() => !importing && setImportOpen(false)}
        title="导入已有殖民地存档"
        subtitle="自动解析 ONI .sav 二进制头信息，安全剔除个人 player_key.txt 身份文件"
        maxWidthClass="max-w-xl"
        footer={
          <>
            <button
              type="button"
              disabled={importing}
              onClick={() => setImportOpen(false)}
              className="rounded-lg border border-slate-700 px-3.5 py-2 text-xs text-slate-300 hover:bg-slate-800 cursor-pointer"
            >
              取消
            </button>
            <button
              type="button"
              disabled={importing || (importTab === 'upload' ? !uploadFile : !localPath.trim())}
              onClick={() => void handleImportSubmit()}
              className="inline-flex items-center gap-2 rounded-lg bg-sky-500 hover:bg-sky-400 disabled:bg-slate-700 disabled:text-slate-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              {importing && <Loader2 className="h-3.5 w-3.5 animate-spin" />}
              <span>{importing ? (importTab === 'upload' ? `上传解析中 ${uploadPct}%` : '导入解析中...') : '开始导入'}</span>
            </button>
          </>
        }
      >
        <div className="space-y-4">
          <div className="grid grid-cols-2 gap-1 rounded-lg bg-[#0b1017] p-1 border border-slate-800">
            <button
              type="button"
              onClick={() => setImportTab('upload')}
              className={`rounded-md py-1.5 text-xs font-medium flex items-center justify-center gap-1.5 cursor-pointer ${
                importTab === 'upload' ? 'bg-sky-500/20 text-sky-300' : 'text-slate-400 hover:text-slate-200'
              }`}
            >
              <Upload className="h-3.5 w-3.5" />
              <span>上传 .sav / .zip（最大 250MB）</span>
            </button>
            <button
              type="button"
              onClick={() => setImportTab('local')}
              className={`rounded-md py-1.5 text-xs font-medium flex items-center justify-center gap-1.5 cursor-pointer ${
                importTab === 'local' ? 'bg-sky-500/20 text-sky-300' : 'text-slate-400 hover:text-slate-200'
              }`}
            >
              <FolderOpen className="h-3.5 w-3.5" />
              <span>188 服务器本地路径导入</span>
            </button>
          </div>

          {importTab === 'upload' ? (
            <div
              onDragOver={(e) => {
                e.preventDefault();
                setDragActive(true);
              }}
              onDragLeave={() => setDragActive(false)}
              onDrop={(e) => {
                e.preventDefault();
                setDragActive(false);
                const f = e.dataTransfer.files?.[0];
                if (f) setUploadFile(f);
              }}
              onClick={() => fileInputRef.current?.click()}
              className={`rounded-xl border-2 border-dashed p-6 text-center transition cursor-pointer ${
                dragActive
                  ? 'border-sky-400 bg-sky-500/10'
                  : 'border-slate-700 bg-[#0b1017] hover:border-slate-500'
              }`}
            >
              <input
                ref={fileInputRef}
                type="file"
                accept=".sav,.zip"
                className="hidden"
                onChange={(e) => {
                  const f = e.target.files?.[0];
                  if (f) setUploadFile(f);
                }}
              />
              <Upload className="mx-auto h-8 w-8 text-sky-400 mb-2" />
              {uploadFile ? (
                <div>
                  <div className="text-sm font-semibold text-slate-100">{uploadFile.name}</div>
                  <div className="text-xs text-slate-400 mt-1">{formatBytes(uploadFile.size)} · 点击可重新选择</div>
                </div>
              ) : (
                <div>
                  <div className="text-sm font-medium text-slate-200">拖拽 .sav 或 .zip 到此处，或点击选择文件</div>
                  <div className="text-xs text-slate-500 mt-1">
                    支持包含 <code className="text-slate-400">oni_together_checkpoints/</code> 的完整殖民地压缩包
                  </div>
                </div>
              )}
              {importing && uploadPct > 0 && (
                <div className="mt-4 w-full bg-slate-800 rounded-full h-2 overflow-hidden">
                  <div className="bg-sky-400 h-full transition-all" style={{ width: `${uploadPct}%` }} />
                </div>
              )}
            </div>
          ) : (
            <div>
              <label className="block text-xs font-medium text-slate-300 mb-1.5">
                服务器本地路径（支持 .sav 文件、.zip 包或殖民地文件夹）
              </label>
              <input
                type="text"
                value={localPath}
                onChange={(e) => setLocalPath(e.target.value)}
                placeholder="例如：D:\oni-dedicated\imports\MyColony 或 D:\backups\MyColony.sav"
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-xs font-mono text-slate-100 focus:border-sky-500 focus:outline-none"
              />
            </div>
          )}

          <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
            <div>
              <label className="block text-xs font-medium text-slate-300 mb-1">存档显示名称（可选，默认读取存档内名）</label>
              <input
                type="text"
                value={importName}
                onChange={(e) => setImportName(e.target.value)}
                placeholder="留空自动从 .sav 头读取"
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
              />
            </div>
            <div>
              <label className="block text-xs font-medium text-slate-300 mb-1">备注说明（可选）</label>
              <input
                type="text"
                value={importNotes}
                onChange={(e) => setImportNotes(e.target.value)}
                placeholder="例如：周末 6 人开荒档"
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
              />
            </div>
          </div>
        </div>
      </Modal>

      {/* Switch Save Confirm Modal */}
      <Modal
        open={Boolean(switchTarget)}
        onClose={() => setSwitchTarget(null)}
        title="确认切换运行存档"
        footer={
          <>
            <button
              type="button"
              onClick={() => setSwitchTarget(null)}
              className="rounded-lg border border-slate-700 px-3.5 py-2 text-xs text-slate-300 hover:bg-slate-800 cursor-pointer"
            >
              取消
            </button>
            <button
              type="button"
              onClick={() => switchTarget && void handleStart(switchTarget.save, true)}
              className="rounded-lg bg-amber-500 hover:bg-amber-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              安全停服并切换启动
            </button>
          </>
        }
      >
        <p className="text-sm text-slate-300 leading-relaxed">{switchTarget?.message}</p>
        <p className="mt-2 text-xs text-slate-400">
          系统将先向当前运行中的服务器发送 <code className="text-sky-300">/stop</code> 保存并等待安全退服，随后在同一联机端口启动目标存档。
        </p>
      </Modal>

      {/* Delete Confirm Modal */}
      <Modal
        open={Boolean(deleteTarget)}
        onClose={() => setDeleteTarget(null)}
        title="确认永久删除存档"
        footer={
          <>
            <button
              type="button"
              onClick={() => setDeleteTarget(null)}
              className="rounded-lg border border-slate-700 px-3.5 py-2 text-xs text-slate-300 hover:bg-slate-800 cursor-pointer"
            >
              取消
            </button>
            <button
              type="button"
              onClick={() => void handleDelete()}
              className="rounded-lg bg-red-500 hover:bg-red-400 px-4 py-2 text-xs font-semibold text-white cursor-pointer"
            >
              确认永久删除
            </button>
          </>
        }
      >
        <p className="text-sm text-slate-300">
          即将永久删除存档 <strong className="text-red-300">「{deleteTarget?.name}」</strong> 及其所有备份、检查点、遥测数据库和归档日志。此操作不可撤销！
        </p>
      </Modal>
    </div>
  );
};
