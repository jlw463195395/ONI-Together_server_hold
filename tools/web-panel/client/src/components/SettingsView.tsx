import React, { useEffect, useState } from 'react';
import {
  CheckCircle2,
  Cpu,
  KeyRound,
  Loader2,
  RefreshCw,
  Save,
  Server,
  XCircle,
} from 'lucide-react';
import { api } from '../api';
import type { CatalogData, PublicPanelConfig, SystemInfo } from '../types';
import { formatDateTime, formatDuration, formatMb } from '../utils/format';

interface SettingsViewProps {
  onToast: (type: 'success' | 'error' | 'info', msg: string) => void;
  onPasswordChanged: () => void;
  onSettingsUpdated: () => Promise<void>;
}

export const SettingsView: React.FC<SettingsViewProps> = ({
  onToast,
  onPasswordChanged,
  onSettingsUpdated,
}) => {
  const [config, setConfig] = useState<PublicPanelConfig | null>(null);
  const [sysInfo, setSysInfo] = useState<SystemInfo | null>(null);
  const [catalog, setCatalog] = useState<CatalogData | null>(null);
  const [loading, setLoading] = useState(true);
  const [savingCfg, setSavingCfg] = useState(false);
  const [refreshingCat, setRefreshingCat] = useState(false);

  // Password form
  const [curPwd, setCurPwd] = useState('');
  const [newPwd, setNewPwd] = useState('');
  const [confirmPwd, setConfirmPwd] = useState('');
  const [changingPwd, setChangingPwd] = useState(false);

  const loadAll = async () => {
    setLoading(true);
    try {
      const [cfgRes, infoRes, catRes] = await Promise.all([
        api.getSettings(),
        api.getSystemInfo(),
        api.getCatalog(),
      ]);
      setConfig(cfgRes.config);
      setSysInfo(infoRes);
      setCatalog(catRes);
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '加载系统设置失败');
    } finally {
      setLoading(false);
    }
  };

  useEffect(() => {
    void loadAll();
  }, []);

  const handleSaveConfig = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!config) return;
    setSavingCfg(true);
    try {
      const res = await api.updateSettings(config);
      setConfig(res.config);
      onToast('success', '系统路径与端口配置已保存');
      await onSettingsUpdated();
      await loadAll();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '保存配置失败');
    } finally {
      setSavingCfg(false);
    }
  };

  const handleChangePassword = async (e: React.FormEvent) => {
    e.preventDefault();
    if (newPwd.length < 8) {
      onToast('error', '新密码长度至少需要 8 位');
      return;
    }
    if (newPwd !== confirmPwd) {
      onToast('error', '两次输入的新密码不一致');
      return;
    }
    setChangingPwd(true);
    try {
      const res = await api.changePassword(curPwd, newPwd);
      setCurPwd('');
      setNewPwd('');
      setConfirmPwd('');
      onToast('success', res.message || '密码修改成功');
      onPasswordChanged();
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '修改密码失败');
    } finally {
      setChangingPwd(false);
    }
  };

  const handleRefreshCatalog = async () => {
    setRefreshingCat(true);
    try {
      const fresh = await api.refreshCatalog();
      setCatalog(fresh);
      onToast('success', `已刷新游戏创世目录（${fresh.clusters.length} 星群）`);
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '刷新目录失败');
    } finally {
      setRefreshingCat(false);
    }
  };

  if (loading || !config || !sysInfo) {
    return (
      <div className="panel-card p-12 flex items-center justify-center gap-2 text-slate-400 text-sm">
        <Loader2 className="h-5 w-5 animate-spin text-sky-400" />
        <span>正在加载系统配置与主机信息...</span>
      </div>
    );
  }

  const PathBadge = ({ ok }: { ok: boolean }) =>
    ok ? (
      <span className="inline-flex items-center gap-1 text-[11px] text-emerald-400">
        <CheckCircle2 className="h-3.5 w-3.5" />
        已就绪
      </span>
    ) : (
      <span className="inline-flex items-center gap-1 text-[11px] text-amber-400">
        <XCircle className="h-3.5 w-3.5" />
        路径未检测到
      </span>
    );

  return (
    <div className="space-y-5">
      <div>
        <h1 className="text-xl font-bold text-slate-100">系统设置与 188 运行环境</h1>
        <p className="text-xs text-slate-400 mt-0.5">
          管理全站登录安全凭证、专服路径端口配置与游戏引擎创世目录缓存
        </p>
      </div>

      <div className="grid grid-cols-1 lg:grid-cols-12 gap-5">
        {/* Server Paths & Ports */}
        <form onSubmit={handleSaveConfig} className="lg:col-span-7 panel-card p-5 space-y-4">
          <h2 className="text-sm font-bold text-slate-100 flex items-center gap-2">
            <Server className="h-4 w-4 text-sky-400" />
            <span>专用服务器路径与网络端口配置</span>
          </h2>

          <div className="space-y-3 text-xs">
            <div>
              <div className="flex items-center justify-between mb-1">
                <label className="text-slate-300 font-medium">OniMoono.exe 可执行文件路径</label>
                <PathBadge ok={sysInfo.moonoExeExists} />
              </div>
              <input
                type="text"
                value={config.moonoExe}
                onChange={(e) => setConfig({ ...config, moonoExe: e.target.value })}
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 font-mono text-slate-100"
              />
            </div>

            <div>
              <div className="flex items-center justify-between mb-1">
                <label className="text-slate-300 font-medium">《缺氧》游戏目录 (--game)</label>
                <PathBadge ok={sysInfo.gameDirExists} />
              </div>
              <input
                type="text"
                value={config.gameDir}
                onChange={(e) => setConfig({ ...config, gameDir: e.target.value })}
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 font-mono text-slate-100"
              />
            </div>

            <div>
              <div className="flex items-center justify-between mb-1">
                <label className="text-slate-300 font-medium">引擎运行目录 (--run-home，严禁设为个人 Documents\Klei)</label>
                <PathBadge ok={sysInfo.serverRunHomeExists} />
              </div>
              <input
                type="text"
                value={config.serverRunHome}
                onChange={(e) => setConfig({ ...config, serverRunHome: e.target.value })}
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 font-mono text-slate-100"
              />
            </div>

            <div className="grid grid-cols-1 sm:grid-cols-3 gap-3">
              <div>
                <label className="block text-slate-400 mb-1">联机游戏端口 (UDP / +1 TCP)</label>
                <input
                  type="number"
                  min={1024}
                  max={65534}
                  value={config.gamePort}
                  onChange={(e) => setConfig({ ...config, gamePort: Number(e.target.value) || 7877 })}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 font-mono text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">内部桥接端口 (127.0.0.1)</label>
                <input
                  type="number"
                  min={1024}
                  max={65535}
                  value={config.bridgePort}
                  onChange={(e) => setConfig({ ...config, bridgePort: Number(e.target.value) || 18081 })}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 font-mono text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">默认最大玩家数</label>
                <input
                  type="number"
                  min={1}
                  max={64}
                  value={config.defaultMaxPlayers}
                  onChange={(e) => setConfig({ ...config, defaultMaxPlayers: Number(e.target.value) || 8 })}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 font-mono text-slate-100 tabular-nums"
                />
              </div>
            </div>

            <div className="grid grid-cols-1 sm:grid-cols-2 gap-3">
              <div>
                <label className="block text-slate-400 mb-1">局域网展示地址 (LAN)</label>
                <input
                  type="text"
                  value={config.lanAddress}
                  onChange={(e) => setConfig({ ...config, lanAddress: e.target.value })}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 font-mono text-slate-100"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">Tailscale 展示地址</label>
                <input
                  type="text"
                  value={config.tailscaleAddress}
                  onChange={(e) => setConfig({ ...config, tailscaleAddress: e.target.value })}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 font-mono text-slate-100"
                />
              </div>
            </div>
          </div>

          <button
            type="submit"
            disabled={savingCfg}
            className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500 hover:bg-sky-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
          >
            {savingCfg ? <Loader2 className="h-3.5 w-3.5 animate-spin" /> : <Save className="h-3.5 w-3.5" />}
            <span>保存配置</span>
          </button>
        </form>

        {/* Right Column: Password Change + Catalog + 188 Host Status */}
        <div className="lg:col-span-5 space-y-5">
          {/* Change Admin Password */}
          <form onSubmit={handleChangePassword} className="panel-card p-5 space-y-3">
            <h2 className="text-sm font-bold text-slate-100 flex items-center gap-2">
              <KeyRound className="h-4 w-4 text-amber-400" />
              <span>修改管理员登录密码</span>
            </h2>
            <p className="text-xs text-slate-400">
              修改后使用全新 <code className="text-sky-300">scrypt</code> 盐值重算哈希，并立即注销其余设备上的旧会话。
            </p>
            <div className="space-y-2.5 text-xs">
              <input
                type="password"
                value={curPwd}
                onChange={(e) => setCurPwd(e.target.value)}
                placeholder="当前管理员密码"
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100"
              />
              <input
                type="password"
                value={newPwd}
                onChange={(e) => setNewPwd(e.target.value)}
                placeholder="新密码（至少 8 位）"
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100"
              />
              <input
                type="password"
                value={confirmPwd}
                onChange={(e) => setConfirmPwd(e.target.value)}
                placeholder="再次确认新密码"
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-slate-100"
              />
            </div>
            <button
              type="submit"
              disabled={changingPwd || !curPwd || !newPwd || !confirmPwd}
              className="inline-flex items-center gap-1.5 rounded-lg bg-amber-500 hover:bg-amber-400 disabled:bg-slate-700 disabled:text-slate-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              {changingPwd && <Loader2 className="h-3.5 w-3.5 animate-spin" />}
              <span>更新管理员密码</span>
            </button>
          </form>

          {/* Catalog Cache */}
          <div className="panel-card p-5 space-y-3 text-xs">
            <div className="flex items-center justify-between gap-2">
              <h2 className="text-sm font-bold text-slate-100">游戏创世目录缓存</h2>
              <button
                type="button"
                disabled={refreshingCat}
                onClick={() => void handleRefreshCatalog()}
                className="inline-flex items-center gap-1.5 rounded-lg border border-sky-500/40 bg-sky-500/15 hover:bg-sky-500/25 px-3 py-1.5 text-xs font-semibold text-sky-300 cursor-pointer disabled:opacity-50"
              >
                <RefreshCw className={`h-3.5 w-3.5 ${refreshingCat ? 'animate-spin' : ''}`} />
                <span>刷新游戏目录</span>
              </button>
            </div>
            <div className="rounded-lg border border-slate-800 bg-[#0d141e] p-3 space-y-1.5 tabular-nums">
              <div className="flex justify-between">
                <span className="text-slate-400">目录来源</span>
                <span className="text-slate-100">{catalog?.source}</span>
              </div>
              <div className="flex justify-between">
                <span className="text-slate-400">星群 / 故事特质 / 设置项</span>
                <span className="text-slate-100">
                  {catalog?.clusters.length ?? 0} / {catalog?.storyTraits.length ?? 0} / {catalog?.gameSettings.length ?? 0}
                </span>
              </div>
              <div className="flex justify-between">
                <span className="text-slate-400">更新时间</span>
                <span className="text-slate-300">{formatDateTime(catalog?.fetchedAt)}</span>
              </div>
            </div>
          </div>

          {/* 188 Host Environment Info */}
          <div className="panel-card p-5 space-y-3 text-xs">
            <h2 className="text-sm font-bold text-slate-100 flex items-center gap-2">
              <Cpu className="h-4 w-4 text-emerald-400" />
              <span>188 运行环境状态</span>
            </h2>
            <div className="rounded-lg border border-slate-800 bg-[#0d141e] p-3 space-y-1.5 tabular-nums">
              <div className="flex justify-between gap-2">
                <span className="text-slate-400">主机名 / 平台</span>
                <span className="text-slate-100 truncate">{sysInfo.hostName} · {sysInfo.platform}</span>
              </div>
              <div className="flex justify-between gap-2">
                <span className="text-slate-400">Node.js 运行时</span>
                <span className="font-mono text-emerald-300">{sysInfo.nodeVersion} (node:sqlite)</span>
              </div>
              <div className="flex justify-between gap-2">
                <span className="text-slate-400">CPU</span>
                <span className="text-slate-200 truncate">{sysInfo.cpuModel} ({sysInfo.cpuCores} 线程)</span>
              </div>
              <div className="flex justify-between gap-2">
                <span className="text-slate-400">物理内存</span>
                <span className="text-slate-200">
                  可用 {formatMb(sysInfo.freeMemoryMb)} / 总计 {formatMb(sysInfo.totalMemoryMb)}
                </span>
              </div>
              <div className="flex justify-between gap-2">
                <span className="text-slate-400">系统运行时间 / WS 连接</span>
                <span className="text-slate-200">
                  {formatDuration(sysInfo.uptimeSec)} · {sysInfo.wsClients} 个浏览器会话
                </span>
              </div>
              <div className="flex justify-between gap-2">
                <span className="text-slate-400 shrink-0">DATA_DIR</span>
                <span className="font-mono text-slate-300 truncate" title={sysInfo.dataDir}>{sysInfo.dataDir}</span>
              </div>
            </div>
          </div>
        </div>
      </div>
    </div>
  );
};
