import React, { useCallback, useEffect, useState } from 'react';
import {
  Activity,
  AlertTriangle,
  Archive,
  ArrowLeft,
  Cpu,
  Download,
  Globe,
  Loader2,
  Mail,
  Network,
  Pause,
  Play,
  RefreshCw,
  Save,
  Settings,
  Shield,
  ShieldOff,
  Square,
  Terminal,
  UserX,
  Users,
} from 'lucide-react';
import { api, ApiError } from '../api';
import type {
  BackupItem,
  EventRecord,
  MetricsRange,
  MetricsSeriesPoint,
  SaveMeta,
  SaveServerSettings,
  SupervisorStatus,
  TelemetryPlayer,
  TelemetrySnapshot,
} from '../types';
import { formatDateTime, formatDuration, formatKbps, formatMb, getDlcBadge } from '../utils/format';
import { BackupsPanel } from './BackupsPanel';
import { DiagnosticsWorkbench } from './DiagnosticsWorkbench';
import { SyncSnapshotPanel } from './SyncSnapshotPanel';
import { Modal } from './Modal';
import { TelemetryCharts } from './TelemetryCharts';

interface SaveDashboardViewProps {
  saveId: string;
  status: SupervisorStatus | null;
  liveTelemetry: TelemetrySnapshot | null;
  onNavigate: (path: string) => void;
  onGlobalRefresh: () => Promise<void>;
  onToast: (type: 'success' | 'error' | 'info', msg: string) => void;
}

type DashboardTab = 'overview' | 'diagnostics' | 'backups' | 'config';

export const SaveDashboardView: React.FC<SaveDashboardViewProps> = ({
  saveId,
  status,
  liveTelemetry,
  onNavigate,
  onGlobalRefresh,
  onToast,
}) => {
  const [tab, setTab] = useState<DashboardTab>('overview');
  const [save, setSave] = useState<SaveMeta | null>(null);
  const [storedTelemetry, setStoredTelemetry] = useState<TelemetrySnapshot | null>(null);
  const [events, setEvents] = useState<EventRecord[]>([]);
  const [backups, setBackups] = useState<BackupItem[]>([]);
  const [loading, setLoading] = useState(true);
  const [actionBusy, setActionBusy] = useState(false);

  // Metrics state
  const [range, setRange] = useState<MetricsRange>('15m');
  const [resolution, setResolution] = useState<'raw' | '1m'>('raw');
  const [points, setPoints] = useState<MetricsSeriesPoint[]>([]);
  const [loadingMetrics, setLoadingMetrics] = useState(false);

  // Cross-link chart click / error KPI click -> Diagnostics Workbench
  const [diagLevelFilter, setDiagLevelFilter] = useState<string | null>(null);
  const [diagTimeWindow, setDiagTimeWindow] = useState<{ from: number; to: number } | null>(null);

  // Player whisper modal & switch-start confirm modal
  const [whisperTarget, setWhisperTarget] = useState<TelemetryPlayer | null>(null);
  const [whisperText, setWhisperText] = useState('');
  const [switchMsg, setSwitchMsg] = useState<string | null>(null);

  // Per-save editable settings state
  const [editName, setEditName] = useState('');
  const [editNotes, setEditNotes] = useState('');
  const [editSrv, setEditSrv] = useState<SaveServerSettings>({});
  const [savingConfig, setSavingConfig] = useState(false);

  const isActive = status?.activeSaveId === saveId && status.mode !== 'stopped';
  const telemetry = isActive && liveTelemetry?.saveId === saveId ? liveTelemetry : storedTelemetry;

  const loadSaveDetail = useCallback(async () => {
    try {
      const [detail, bk] = await Promise.all([api.getSave(saveId), api.listBackups(saveId)]);
      setSave(detail.save);
      setStoredTelemetry(detail.latestTelemetry);
      setEvents(detail.events);
      setBackups(bk.backups);
      setEditName(detail.save.name);
      setEditNotes(detail.save.notes || '');
      setEditSrv(detail.save.serverSettings || {});
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '加载存档详情失败');
    } finally {
      setLoading(false);
    }
  }, [saveId, onToast]);

  const loadMetrics = useCallback(async (targetRange: MetricsRange) => {
    setLoadingMetrics(true);
    try {
      const res = await api.getMetrics(saveId, targetRange);
      setPoints(res.points);
      setResolution(res.resolution);
    } catch {
      // ignore transient error
    } finally {
      setLoadingMetrics(false);
    }
  }, [saveId]);

  useEffect(() => {
    setLoading(true);
    void loadSaveDetail();
  }, [loadSaveDetail]);

  useEffect(() => {
    void loadMetrics(range);
  }, [loadMetrics, range]);

  // Append incoming live telemetry points smoothly onto 15m/1h chart without refetching
  useEffect(() => {
    if (!isActive || !liveTelemetry || liveTelemetry.saveId !== saveId) return;
    setStoredTelemetry(liveTelemetry);
    if (range === '15m' || range === '1h') {
      const nextPt: MetricsSeriesPoint = {
        ts: liveTelemetry.ts,
        fps: liveTelemetry.fps,
        targetFps: liveTelemetry.targetFps,
        frameMsAvg: liveTelemetry.frameMsAvg,
        frameMsP95: liveTelemetry.frameMsP95,
        sim200Ms: liveTelemetry.sim200Ms,
        workingSetMb: liveTelemetry.workingSetMb,
        managedHeapMb: liveTelemetry.managedHeapMb,
        hostCpuPct: liveTelemetry.hostCpuPct,
        hostRamPct: liveTelemetry.hostRamPct,
        onlinePlayers: liveTelemetry.onlinePlayers,
        netTxKbps: liveTelemetry.network.txKbps,
        netRxKbps: liveTelemetry.network.rxKbps,
        netCellDeltaKbps: liveTelemetry.network.cellDeltaKbps,
        netOxySyncKbps: liveTelemetry.network.oxySyncKbps,
        netAnimKbps: liveTelemetry.network.animKbps,
        netConduitKbps: liveTelemetry.network.conduitKbps,
        netStorageKbps: liveTelemetry.network.storageKbps,
        netChoresKbps: liveTelemetry.network.choresKbps,
        netCommandsKbps: liveTelemetry.network.commandsKbps,
        storageMismatch: liveTelemetry.syncHealth.storageMismatches,
        storageBackoff: liveTelemetry.syncHealth.storageBackoffs,
        oxySyncDirty: liveTelemetry.syncHealth.oxySyncDirtyQueue,
        plantsWilting: liveTelemetry.entities.plantsWilting,
        activeWorlds: liveTelemetry.activeWorlds,
        pausedWorlds: liveTelemetry.pausedWorlds,
        cycle: liveTelemetry.cycle,
      };
      const maxPts = range === '15m' ? 450 : 1800;
      setPoints((prev) => {
        if (prev.length > 0 && prev[prev.length - 1].ts === nextPt.ts) return prev;
        return [...prev, nextPt].slice(-maxPts);
      });
    }
  }, [liveTelemetry, isActive, saveId, range]);

  const handleStart = async (switchIfRunning = false) => {
    setActionBusy(true);
    try {
      await api.startSave(saveId, switchIfRunning);
      setSwitchMsg(null);
      onToast('success', `正在启动存档「${save?.name}」...`);
      await onGlobalRefresh();
      await loadSaveDetail();
    } catch (err) {
      if (err instanceof ApiError && err.status === 409 && !switchIfRunning) {
        setSwitchMsg(err.message);
      } else {
        onToast('error', err instanceof Error ? err.message : '启动失败');
      }
    } finally {
      setActionBusy(false);
    }
  };

  const handleStop = async () => {
    setActionBusy(true);
    try {
      await api.stopSave(saveId);
      onToast('info', '已安全停止服务器');
      await onGlobalRefresh();
      await loadSaveDetail();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '停止失败');
    } finally {
      setActionBusy(false);
    }
  };

  const runQuickCmd = async (cmd: string) => {
    try {
      const res = await api.sendCommand(cmd);
      onToast(res.ok ? 'success' : 'error', `${cmd} => ${res.output}`);
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '执行命令失败');
    }
  };

  const handleSaveConfig = async (e: React.FormEvent) => {
    e.preventDefault();
    setSavingConfig(true);
    try {
      const res = await api.updateSave(saveId, {
        name: editName.trim(),
        notes: editNotes.trim(),
        serverSettings: editSrv,
      });
      setSave(res.save);
      onToast('success', '存档配置已保存（下次启动时生效）');
      await onGlobalRefresh();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '保存配置失败');
    } finally {
      setSavingConfig(false);
    }
  };

  const jumpToLogsAt = (ts: number) => {
    setDiagTimeWindow({ from: ts - 120_000, to: ts + 120_000 });
    setDiagLevelFilter('ALL');
    setTab('diagnostics');
  };

  const jumpToErrorLogs = () => {
    setDiagTimeWindow(null);
    setDiagLevelFilter('ERROR');
    setTab('diagnostics');
  };

  if (loading || !save) {
    return (
      <div className="panel-card p-12 flex items-center justify-center gap-2 text-slate-400 text-sm">
        <Loader2 className="h-5 w-5 animate-spin text-sky-400" />
        <span>正在加载存档看板与遥测数据库...</span>
      </div>
    );
  }

  const players = telemetry?.players || [];
  const worlds = telemetry?.worlds || [];
  const discoveredWorldsCount = worlds.filter((w) => w.isDiscovered).length;

  return (
    <div className="space-y-4">
      {/* Save Header Bar */}
      <div className="panel-card p-4 flex flex-wrap items-center justify-between gap-3">
        <div className="flex items-start gap-3 min-w-0">
          <button
            type="button"
            onClick={() => onNavigate('/')}
            className="mt-0.5 rounded-lg border border-slate-700 bg-slate-800/70 hover:bg-slate-800 p-2 text-slate-300 cursor-pointer"
            title="返回存档库"
          >
            <ArrowLeft className="h-4 w-4" />
          </button>
          <div className="min-w-0">
            <div className="flex items-center gap-2 flex-wrap">
              <h1 className="text-lg font-bold text-slate-100 truncate">{save.name}</h1>
              {isActive ? (
                <span className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/35 bg-emerald-500/15 px-2.5 py-0.5 text-xs font-medium text-emerald-300">
                  <span className="h-1.5 w-1.5 rounded-full bg-emerald-400 animate-pulse" />
                  实时运行中
                </span>
              ) : (
                <span className="inline-flex items-center gap-1.5 rounded-full border border-slate-700 bg-slate-800 px-2.5 py-0.5 text-xs font-medium text-slate-300">
                  已停止 · 历史回看模式
                </span>
              )}
              {save.dlcs.map((d) => {
                const b = getDlcBadge(d);
                return (
                  <span key={d} className={`rounded border px-1.5 py-0.5 text-[10px] ${b.cls}`}>
                    {b.label}
                  </span>
                );
              })}
            </div>
            <div className="text-xs text-slate-400 mt-1 flex flex-wrap items-center gap-x-3 gap-y-1">
              <span>{save.clusterName}</span>
              {save.coordinate && <span className="font-mono text-sky-300/90">{save.coordinate}</span>}
              <span>最近运行：{formatDateTime(save.lastStartedAt)}</span>
            </div>
          </div>
        </div>

        <div className="flex flex-wrap items-center gap-2">
          {isActive ? (
            <button
              type="button"
              disabled={actionBusy}
              onClick={() => void handleStop()}
              className="inline-flex items-center gap-1.5 rounded-lg bg-amber-500/20 hover:bg-amber-500/30 border border-amber-500/40 px-3.5 py-2 text-xs font-semibold text-amber-200 cursor-pointer disabled:opacity-50"
            >
              {actionBusy ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Square className="h-3.5 w-3.5" />}
              <span>安全停服</span>
            </button>
          ) : (
            <button
              type="button"
              disabled={actionBusy}
              onClick={() => void handleStart(false)}
              className="inline-flex items-center gap-1.5 rounded-lg bg-emerald-500 hover:bg-emerald-400 px-4 py-2 text-xs font-bold text-slate-950 cursor-pointer disabled:opacity-50"
            >
              {actionBusy ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Play className="h-3.5 w-3.5" />}
              <span>启动此存档</span>
            </button>
          )}
          <a
            href={`/api/saves/${encodeURIComponent(saveId)}/diagnostics.zip`}
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800/80 hover:bg-slate-700 px-3 py-2 text-xs font-medium text-slate-200"
          >
            <Download className="h-3.5 w-3.5" />
            <span>导出诊断包</span>
          </a>
        </div>
      </div>

      {/* KPI Live Overview Cards */}
      <div className="grid grid-cols-2 sm:grid-cols-3 lg:grid-cols-5 xl:grid-cols-9 gap-2.5 tabular-nums">
        <div className="panel-card p-3">
          <div className="text-[10px] text-slate-500">周期 / 倍速</div>
          <div className="text-base font-bold text-sky-300 mt-1">
            C{telemetry?.cycle ?? save.cycle}
            <span className="ml-1.5 text-xs font-normal text-slate-400">
              {telemetry?.globalPaused ? '已暂停' : `${(telemetry?.effectiveSpeed ?? 0) + 1}x`}
            </span>
          </div>
          <div className="text-[10px] text-slate-500 mt-0.5 truncate">
            运行 {formatDuration(telemetry?.uptimeSec ?? 0)}
          </div>
        </div>

        <div className="panel-card p-3">
          <div className="text-[10px] text-slate-500">FPS / 目标帧率</div>
          <div
            className={`text-base font-bold mt-1 ${
              telemetry && telemetry.fps < telemetry.targetFps * 0.7 ? 'text-amber-400' : 'text-emerald-400'
            }`}
          >
            {telemetry ? telemetry.fps.toFixed(1) : '-'}
            <span className="text-xs font-normal text-slate-500"> / {telemetry?.targetFps ?? 64}</span>
          </div>
          <div className="text-[10px] text-slate-500 mt-0.5">Tick {telemetry?.activeTickRate ?? '-'} Hz</div>
        </div>

        <div className="panel-card p-3">
          <div className="text-[10px] text-slate-500">帧耗时 Avg / P95</div>
          <div className="text-base font-bold text-slate-100 mt-1">
            {telemetry ? `${telemetry.frameMsAvg.toFixed(1)}` : '-'}
            <span className="text-xs font-normal text-amber-300"> / {telemetry ? `${telemetry.frameMsP95.toFixed(1)}ms` : '-'}</span>
          </div>
          <div className="text-[10px] text-slate-500 mt-0.5">Sim200 {telemetry ? `${telemetry.sim200Ms.toFixed(1)}ms` : '-'}</div>
        </div>

        <div className="panel-card p-3">
          <div className="text-[10px] text-slate-500">进程内存 / GC 堆</div>
          <div className="text-base font-bold text-sky-200 mt-1">{formatMb(telemetry?.workingSetMb)}</div>
          <div className="text-[10px] text-slate-500 mt-0.5">
            堆 {formatMb(telemetry?.managedHeapMb)} · G2:{telemetry?.gcGen2 ?? 0}
          </div>
        </div>

        <div className="panel-card p-3">
          <div className="text-[10px] text-slate-500 flex items-center gap-1">
            <Cpu className="h-3 w-3 text-amber-400" />
            188 主机 CPU
          </div>
          <div className="text-base font-bold text-amber-300 mt-1">
            {telemetry ? `${telemetry.hostCpuPct.toFixed(1)}%` : `${status?.hostMetrics.cpuPct.toFixed(1) ?? '-'}%`}
          </div>
          <div className="text-[10px] text-slate-500 mt-0.5">
            RAM {(telemetry?.hostRamPct ?? status?.hostMetrics.ramPct ?? 0).toFixed(1)}%
          </div>
        </div>

        <div className="panel-card p-3">
          <div className="text-[10px] text-slate-500 flex items-center gap-1">
            <Users className="h-3 w-3 text-emerald-400" />
            在线人数
          </div>
          <div className="text-base font-bold text-emerald-300 mt-1">
            {isActive ? telemetry?.onlinePlayers ?? 0 : 0}
            <span className="text-xs font-normal text-slate-500"> / {telemetry?.maxPlayers ?? save.serverSettings?.maxPlayers ?? 8}</span>
          </div>
          <div className="text-[10px] text-slate-500 mt-0.5">
            热加入 {telemetry?.syncHealth.hotJoinSessions ?? 0}
          </div>
        </div>

        <div className="panel-card p-3">
          <div className="text-[10px] text-slate-500 flex items-center gap-1">
            <Network className="h-3 w-3 text-sky-400" />
            网络上行 / 下行
          </div>
          <div className="text-sm font-bold text-slate-100 mt-1">
            ↑ {formatKbps(telemetry?.network.txKbps ?? 0)}
          </div>
          <div className="text-[10px] text-slate-400 mt-0.5">
            ↓ {formatKbps(telemetry?.network.rxKbps ?? 0)}
          </div>
        </div>

        <div className="panel-card p-3">
          <div className="text-[10px] text-slate-500 flex items-center gap-1">
            <Globe className="h-3 w-3 text-indigo-400" />
            星球运行 / 暂停
          </div>
          <div className="text-base font-bold text-slate-100 mt-1">
            <span className="text-emerald-400">{telemetry?.activeWorlds ?? 0}</span>
            <span className="text-slate-600 mx-1">/</span>
            <span className="text-indigo-400">{telemetry?.pausedWorlds ?? 0}</span>
          </div>
          <div className="text-[10px] text-slate-500 mt-0.5">
            已发现 {discoveredWorldsCount} / 共 {worlds.length}
          </div>
        </div>

        <button
          type="button"
          onClick={jumpToErrorLogs}
          className={`text-left panel-card p-3 transition cursor-pointer ${
            (telemetry?.errorCountSession ?? 0) > 0
              ? 'border-red-500/40 bg-red-950/20 hover:bg-red-950/35'
              : 'hover:border-slate-700'
          }`}
          title="点击直接跳转到错误与告警日志筛选"
        >
          <div className="text-[10px] text-slate-400 flex items-center gap-1">
            <AlertTriangle className="h-3 w-3 text-red-400" />
            错误 / 告警
          </div>
          <div className="text-base font-bold mt-1">
            <span className={(telemetry?.errorCountSession ?? 0) > 0 ? 'text-red-400' : 'text-slate-200'}>
              {telemetry?.errorCountSession ?? 0}
            </span>
            <span className="text-slate-600 mx-1">/</span>
            <span className={(telemetry?.warnCountSession ?? 0) > 0 ? 'text-amber-400' : 'text-slate-400'}>
              {telemetry?.warnCountSession ?? 0}
            </span>
          </div>
          <div className="text-[10px] text-sky-400 mt-0.5">点击查日志 →</div>
        </button>
      </div>

      {/* Navigation Tabs */}
      <div className="flex flex-wrap gap-1.5 border-b border-slate-800 pb-2">
        {[
          { id: 'overview' as const, label: '性能图表与实时管理', icon: Activity },
          { id: 'diagnostics' as const, label: '诊断日志与控制台', icon: Terminal },
          { id: 'backups' as const, label: `实体普查与备份/SL (${backups.length})`, icon: Archive },
          { id: 'config' as const, label: '存档配置与事件', icon: Settings },
        ].map((t) => {
          const Icon = t.icon;
          const active = tab === t.id;
          return (
            <button
              key={t.id}
              type="button"
              onClick={() => setTab(t.id)}
              className={`inline-flex items-center gap-1.5 rounded-lg px-3.5 py-2 text-xs font-semibold transition cursor-pointer ${
                active
                  ? 'bg-sky-500/15 text-sky-300 border border-sky-500/35'
                  : 'text-slate-400 hover:bg-slate-800/60 hover:text-slate-200 border border-transparent'
              }`}
            >
              <Icon className="h-3.5 w-3.5" />
              <span>{t.label}</span>
            </button>
          );
        })}
      </div>

      {/* TAB 1: Overview Charts + Players + Worlds */}
      {tab === 'overview' && (
        <div className="space-y-5">
          <TelemetryCharts
            points={points}
            range={range}
            resolution={resolution}
            loading={loadingMetrics}
            onRangeChange={setRange}
            onJumpToTimestamp={jumpToLogsAt}
          />

          {/* Online Players Table */}
          <div className="panel-card overflow-hidden">
            <div className="flex items-center justify-between border-b border-slate-800 bg-[#0e1520] px-4 py-2.5">
              <h3 className="text-xs font-bold text-slate-100 flex items-center gap-1.5">
                <Users className="h-4 w-4 text-emerald-400" />
                <span>在线玩家列表 ({players.length})</span>
              </h3>
              {isActive && (
                <button
                  type="button"
                  onClick={() => void runQuickCmd('/resync all')}
                  className="inline-flex items-center gap-1 rounded border border-slate-700 bg-slate-800 hover:bg-slate-700 px-2.5 py-1 text-[11px] text-slate-200 cursor-pointer"
                >
                  <RefreshCw className="h-3 w-3" />
                  全服强同步
                </button>
              )}
            </div>
            <div className="overflow-x-auto">
              <table className="w-full text-left text-xs tabular-nums">
                <thead className="border-b border-slate-800/80 text-[11px] text-slate-400">
                  <tr>
                    <th className="px-4 py-2 font-medium">玩家</th>
                    <th className="px-3 py-2 font-medium">延迟 / 丢包</th>
                    <th className="px-3 py-2 font-medium">上下行</th>
                    <th className="px-3 py-2 font-medium">观看星球 / 归属母星</th>
                    <th className="px-3 py-2 font-medium">倍速投票</th>
                    <th className="px-4 py-2 font-medium text-right">管理操作</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-slate-800/70">
                  {players.length === 0 ? (
                    <tr>
                      <td colSpan={6} className="px-4 py-6 text-center text-slate-500">
                        {isActive ? '当前无在线玩家（空闲降频待机中）' : '服务器已停止'}
                      </td>
                    </tr>
                  ) : (
                    players.map((p) => (
                      <tr key={p.connId} className="hover:bg-slate-800/35">
                        <td className="px-4 py-2.5">
                          <div className="flex items-center gap-1.5 font-semibold text-slate-100">
                            <span>{p.name}</span>
                            {p.isOp && (
                              <span className="rounded bg-amber-500/20 border border-amber-500/40 px-1.5 py-0.2 text-[10px] text-amber-300">
                                OP
                              </span>
                            )}
                          </div>
                          <div className="font-mono text-[10px] text-slate-500">
                            #{p.connId} · {p.playerKey || '-'}
                          </div>
                        </td>
                        <td className="px-3 py-2.5">
                          <span className={p.pingMs > 150 ? 'text-amber-400' : 'text-emerald-300'}>{p.pingMs} ms</span>
                          <span className="text-slate-500 ml-1.5">丢包 {p.packetLossPct.toFixed(1)}%</span>
                        </td>
                        <td className="px-3 py-2.5 text-slate-300">
                          ↑{p.txKbps.toFixed(1)} / ↓{p.rxKbps.toFixed(1)} KB/s
                        </td>
                        <td className="px-3 py-2.5">
                          <div className="text-slate-200">{p.viewingWorldName}</div>
                          <div className="text-[10px] text-slate-500">母星：{p.homeWorldName}</div>
                        </td>
                        <td className="px-3 py-2.5 text-slate-300">
                          {p.speedVote !== null ? `${p.speedVote + 1}x` : '-'}
                        </td>
                        <td className="px-4 py-2.5 text-right whitespace-nowrap">
                          <div className="inline-flex items-center gap-1">
                            <button
                              type="button"
                              disabled={!isActive}
                              onClick={() => void runQuickCmd(`/resync ${p.name}`)}
                              className="rounded border border-sky-500/35 bg-sky-500/15 px-2 py-1 text-[11px] text-sky-300 hover:bg-sky-500/25 cursor-pointer disabled:opacity-40"
                              title="向该玩家推送增量重同步"
                            >
                              强同步
                            </button>
                            <button
                              type="button"
                              disabled={!isActive}
                              onClick={() => setWhisperTarget(p)}
                              className="rounded border border-slate-700 bg-slate-800 p-1 text-slate-300 hover:bg-slate-700 cursor-pointer disabled:opacity-40"
                              title="向该玩家发送 @提醒公告"
                            >
                              <Mail className="h-3.5 w-3.5" />
                            </button>
                            <button
                              type="button"
                              disabled={!isActive}
                              onClick={() =>
                                void runQuickCmd(p.isOp ? `/op remove ${p.playerKey || p.name}` : `/op add ${p.playerKey || p.name}`)
                              }
                              className="rounded border border-amber-500/35 bg-amber-500/15 p-1 text-amber-300 hover:bg-amber-500/25 cursor-pointer disabled:opacity-40"
                              title={p.isOp ? '撤销 OP 权限' : '设为 OP 管理员'}
                            >
                              {p.isOp ? <ShieldOff className="h-3.5 w-3.5" /> : <Shield className="h-3.5 w-3.5" />}
                            </button>
                            <button
                              type="button"
                              disabled={!isActive}
                              onClick={() => void runQuickCmd(`/kick ${p.connId}`)}
                              className="rounded border border-red-500/35 bg-red-500/15 p-1 text-red-300 hover:bg-red-500/25 cursor-pointer disabled:opacity-40"
                              title="踢出服务器"
                            >
                              <UserX className="h-3.5 w-3.5" />
                            </button>
                          </div>
                        </td>
                      </tr>
                    ))
                  )}
                </tbody>
              </table>
            </div>
          </div>

          {/* World Status Matrix Table */}
          <div className="panel-card overflow-hidden">
            <div className="flex items-center justify-between border-b border-slate-800 bg-[#0e1520] px-4 py-2.5">
              <h3 className="text-xs font-bold text-slate-100 flex items-center gap-1.5">
                <Globe className="h-4 w-4 text-sky-400" />
                <span>
                  星球状态矩阵（已发现 {discoveredWorldsCount} / 全部星体与火箭舱 {worlds.length}）
                </span>
              </h3>
            </div>
            <div className="overflow-x-auto">
              <table className="w-full text-left text-xs tabular-nums">
                <thead className="border-b border-slate-800/80 text-[11px] text-slate-400">
                  <tr>
                    <th className="px-4 py-2 font-medium">ID / 星球名</th>
                    <th className="px-3 py-2 font-medium">归属玩家</th>
                    <th className="px-3 py-2 font-medium">状态</th>
                    <th className="px-3 py-2 font-medium">本地周期</th>
                    <th className="px-3 py-2 font-medium">复制人 / 动物</th>
                    <th className="px-3 py-2 font-medium">植物 (健康 / 枯萎)</th>
                    <th className="px-3 py-2 font-medium">建筑 / 散物</th>
                    <th className="px-4 py-2 font-medium text-right">单星控制</th>
                  </tr>
                </thead>
                <tbody className="divide-y divide-slate-800/70">
                  {worlds.length === 0 ? (
                    <tr>
                      <td colSpan={8} className="px-4 py-6 text-center text-slate-500">
                        暂无星球遥测矩阵数据
                      </td>
                    </tr>
                  ) : (
                    worlds.map((w) => {
                      const statusChip =
                        w.status === 'running'
                          ? 'border-emerald-500/35 bg-emerald-500/15 text-emerald-300'
                          : w.status === 'frozen'
                            ? 'border-cyan-500/35 bg-cyan-500/15 text-cyan-300'
                            : w.status === 'rocket'
                              ? 'border-purple-500/35 bg-purple-500/15 text-purple-300'
                              : 'border-indigo-500/35 bg-indigo-500/15 text-indigo-300';
                      const statusText =
                        w.status === 'running'
                          ? '运行中'
                          : w.status === 'frozen'
                            ? '离线冻结'
                            : w.status === 'rocket'
                              ? '火箭舱'
                              : '已暂停';
                      return (
                        <tr key={w.worldId} className="hover:bg-slate-800/35">
                          <td className="px-4 py-2.5">
                            <span className="font-mono text-slate-500 mr-1.5">w{w.worldId}</span>
                            <span className="font-semibold text-slate-100">{w.name}</span>
                            {!w.isDiscovered && (
                              <span className="ml-1.5 rounded bg-slate-800 border border-slate-700 px-1.5 py-0.5 text-[10px] text-slate-400">
                                未探索
                              </span>
                            )}
                          </td>
                          <td className="px-3 py-2.5 text-slate-300">{w.ownerName || '公共 / 未认领'}</td>
                          <td className="px-3 py-2.5">
                            <span className={`rounded-full border px-2 py-0.5 text-[10px] font-medium ${statusChip}`}>
                              {statusText}
                            </span>
                          </td>
                          <td className="px-3 py-2.5 text-slate-200">
                            C{w.localCycle} ({w.localCyclePercent}%)
                          </td>
                          <td className="px-3 py-2.5 text-slate-200">
                            {w.dupes} / {w.critters}
                          </td>
                          <td className="px-3 py-2.5">
                            <span className="text-emerald-300">{w.plantsHealthy}</span>
                            <span className="text-slate-600 mx-1">/</span>
                            <span className={w.plantsWilting > 0 ? 'text-amber-400 font-semibold' : 'text-slate-400'}>
                              {w.plantsWilting}
                            </span>
                          </td>
                          <td className="px-3 py-2.5 text-slate-300">
                            {w.buildings} / {w.pickupables}
                          </td>
                          <td className="px-4 py-2.5 text-right">
                            {!w.isModuleInterior && (
                              <button
                                type="button"
                                disabled={!isActive}
                                onClick={() => void runQuickCmd(w.isPaused ? `/unpause w${w.worldId}` : `/pause w${w.worldId}`)}
                                className={`inline-flex items-center gap-1 rounded border px-2.5 py-1 text-[11px] font-medium cursor-pointer disabled:opacity-40 ${
                                  w.isPaused
                                    ? 'border-emerald-500/35 bg-emerald-500/15 text-emerald-300 hover:bg-emerald-500/25'
                                    : 'border-indigo-500/35 bg-indigo-500/15 text-indigo-300 hover:bg-indigo-500/25'
                                }`}
                              >
                                {w.isPaused ? <Play className="h-3 w-3" /> : <Pause className="h-3 w-3" />}
                                <span>{w.isPaused ? '解冻' : '暂停'}</span>
                              </button>
                            )}
                          </td>
                        </tr>
                      );
                    })
                  )}
                </tbody>
              </table>
            </div>
          </div>
        </div>
      )}

      {/* TAB 2: Diagnostics Workbench */}
      {tab === 'diagnostics' && (
        <>
          <DiagnosticsWorkbench
            saveId={saveId}
            isActive={isActive}
            externalLevelFilter={diagLevelFilter}
            externalTimeWindow={diagTimeWindow}
            onClearExternalTimeWindow={() => setDiagTimeWindow(null)}
            onStopServer={handleStop}
            onToast={onToast}
          />
          <SyncSnapshotPanel isActive={isActive} onToast={onToast} />
        </>
      )}

      {/* TAB 3: Backups & Entity Census */}
      {tab === 'backups' && (
        <BackupsPanel
          saveId={saveId}
          isActive={isActive}
          backups={backups}
          telemetry={telemetry}
          onRefresh={loadSaveDetail}
          onToast={onToast}
        />
      )}

      {/* TAB 4: Per-Save Config & Lifecycle Events */}
      {tab === 'config' && (
        <div className="grid grid-cols-1 lg:grid-cols-12 gap-5">
          <form onSubmit={handleSaveConfig} className="lg:col-span-7 panel-card p-5 space-y-4">
            <h3 className="text-sm font-bold text-slate-100">本存档专属运行配置</h3>
            <div className="grid grid-cols-1 sm:grid-cols-2 gap-3 text-xs">
              <div>
                <label className="block text-slate-400 mb-1">存档显示名称</label>
                <input
                  type="text"
                  value={editName}
                  onChange={(e) => setEditName(e.target.value)}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">最大玩家人数</label>
                <input
                  type="number"
                  min={1}
                  max={64}
                  value={editSrv.maxPlayers ?? 8}
                  onChange={(e) => setEditSrv((p) => ({ ...p, maxPlayers: Number(e.target.value) || 8 }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">活跃目标帧率 (FPS)</label>
                <input
                  type="number"
                  min={15}
                  max={240}
                  value={editSrv.activeFrameRate ?? 64}
                  onChange={(e) => setEditSrv((p) => ({ ...p, activeFrameRate: Number(e.target.value) || 64 }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">空闲目标帧率 (FPS)</label>
                <input
                  type="number"
                  min={1}
                  max={60}
                  value={editSrv.idleFrameRate ?? 12}
                  onChange={(e) => setEditSrv((p) => ({ ...p, idleFrameRate: Number(e.target.value) || 12 }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">自动保存间隔 (分钟)</label>
                <input
                  type="number"
                  min={0}
                  max={1440}
                  value={editSrv.autoSaveIntervalMinutes ?? 10}
                  onChange={(e) => setEditSrv((p) => ({ ...p, autoSaveIntervalMinutes: Number(e.target.value) }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">自动备份间隔 (分钟)</label>
                <input
                  type="number"
                  min={0}
                  max={10080}
                  value={editSrv.backupIntervalMinutes ?? 30}
                  onChange={(e) => setEditSrv((p) => ({ ...p, backupIntervalMinutes: Number(e.target.value) }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100 tabular-nums"
                />
              </div>
              <div className="sm:col-span-2">
                <label className="block text-slate-400 mb-1">入服密码（留空免密码）</label>
                <input
                  type="text"
                  value={editSrv.password ?? ''}
                  onChange={(e) => setEditSrv((p) => ({ ...p, password: e.target.value }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100"
                />
              </div>
              <div className="sm:col-span-2">
                <label className="block text-slate-400 mb-1">备注</label>
                <textarea
                  rows={3}
                  value={editNotes}
                  onChange={(e) => setEditNotes(e.target.value)}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100"
                />
              </div>
            </div>
            <button
              type="submit"
              disabled={savingConfig}
              className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500 hover:bg-sky-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              {savingConfig ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Save className="h-3.5 w-3.5" />}
              <span>保存存档配置</span>
            </button>
          </form>

          <div className="lg:col-span-5 panel-card p-5 space-y-3">
            <h3 className="text-sm font-bold text-slate-100">本存档关键事件时间线</h3>
            <div className="space-y-2 max-h-[420px] overflow-y-auto pr-1">
              {events.length === 0 ? (
                <div className="text-xs text-slate-500 py-6 text-center">暂无事件记录</div>
              ) : (
                events.map((ev, i) => (
                  <div key={ev.id ?? i} className="rounded-lg border border-slate-800 bg-[#0d141e] p-2.5 text-xs">
                    <div className="flex items-center justify-between gap-2 text-[10px]">
                      <span
                        className={`font-semibold uppercase ${
                          ev.severity === 'error'
                            ? 'text-red-400'
                            : ev.severity === 'warn'
                              ? 'text-amber-400'
                              : 'text-sky-400'
                        }`}
                      >
                        {ev.kind}
                      </span>
                      <span className="text-slate-500 tabular-nums">{formatDateTime(ev.ts)}</span>
                    </div>
                    <div className="text-slate-200 mt-1">{ev.summary}</div>
                  </div>
                ))
              )}
            </div>
          </div>
        </div>
      )}

      {/* Player Notice Modal (uses supported /broadcast @name) */}
      <Modal
        open={Boolean(whisperTarget)}
        onClose={() => setWhisperTarget(null)}
        title={`向 ${whisperTarget?.name} 发送 @提醒公告`}
        subtitle="通过专服原生 /broadcast 命令发送定向 @提醒公告（显示在游戏内系统通知与聊天框）"
        footer={
          <>
            <button
              type="button"
              onClick={() => setWhisperTarget(null)}
              className="rounded-lg border border-slate-700 px-3 py-1.5 text-xs text-slate-300 cursor-pointer"
            >
              取消
            </button>
            <button
              type="button"
              onClick={() => {
                if (!whisperTarget || !whisperText.trim()) return;
                void runQuickCmd(`/broadcast @${whisperTarget.name} ${whisperText.trim()}`);
                setWhisperText('');
                setWhisperTarget(null);
              }}
              className="rounded-lg bg-sky-500 hover:bg-sky-400 px-4 py-1.5 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              立即发送
            </button>
          </>
        }
      >
        <input
          type="text"
          autoFocus
          value={whisperText}
          onChange={(e) => setWhisperText(e.target.value)}
          placeholder="输入要提醒该玩家的通知消息..."
          className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
        />
      </Modal>

      {/* Switch Save Confirm Modal */}
      <Modal
        open={Boolean(switchMsg)}
        onClose={() => setSwitchMsg(null)}
        title="确认切换运行存档"
        footer={
          <>
            <button
              type="button"
              onClick={() => setSwitchMsg(null)}
              className="rounded-lg border border-slate-700 px-3 py-1.5 text-xs text-slate-300 cursor-pointer"
            >
              取消
            </button>
            <button
              type="button"
              onClick={() => void handleStart(true)}
              className="rounded-lg bg-amber-500 hover:bg-amber-400 px-4 py-1.5 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              安全停服并切换启动
            </button>
          </>
        }
      >
        <p className="text-sm text-slate-300">{switchMsg}</p>
      </Modal>
    </div>
  );
};
