import React, { useState } from 'react';
import {
  Activity,
  Check,
  Copy,
  Cpu,
  Database,
  HardDrive,
  LogOut,
  Menu,
  PlusCircle,
  Radio,
  Settings,
  ShieldAlert,
  Wifi,
  WifiOff,
  X,
} from 'lucide-react';
import type { SupervisorStatus } from '../types';
import { copyToClipboard } from '../utils/format';

interface LayoutProps {
  currentPath: string;
  onNavigate: (path: string) => void;
  status: SupervisorStatus | null;
  wsConnected: boolean;
  needsPasswordChange: boolean;
  onLogout: () => void;
  children: React.ReactNode;
}

export const Layout: React.FC<LayoutProps> = ({
  currentPath,
  onNavigate,
  status,
  wsConnected,
  needsPasswordChange,
  onLogout,
  children,
}) => {
  const [copiedKey, setCopiedKey] = useState<string | null>(null);
  const [mobileMenuOpen, setMobileMenuOpen] = useState(false);

  const handleCopy = async (key: string, text: string) => {
    if (await copyToClipboard(text)) {
      setCopiedKey(key);
      window.setTimeout(() => setCopiedKey((prev) => (prev === key ? null : prev)), 1800);
    }
  };

  const lanAddr = status ? `${status.lanAddress}:${status.gamePort}` : '192.168.0.188:7877';
  const tsAddr = status?.tailscaleAddress ? `${status.tailscaleAddress}:${status.gamePort}` : '';

  const navItems = [
    { path: '/', label: '存档库总览', icon: Database, match: (p: string) => p === '/' },
    { path: '/create', label: '创建新存档', icon: PlusCircle, match: (p: string) => p === '/create' },
    ...(status?.activeSaveId
      ? [
          {
            path: `/saves/${status.activeSaveId}`,
            label: '当前运行看板',
            icon: Activity,
            badge: 'LIVE',
            match: (p: string) => p === `/saves/${status.activeSaveId}`,
          },
        ]
      : []),
    { path: '/settings', label: '系统设置', icon: Settings, match: (p: string) => p === '/settings' },
  ];

  const modeBadge = () => {
    const m = status?.mode || 'stopped';
    if (m === 'running') {
      return (
        <span className="inline-flex items-center gap-1.5 rounded-full border border-emerald-500/35 bg-emerald-500/15 px-2.5 py-0.5 text-xs font-medium text-emerald-300">
          <span className="h-2 w-2 rounded-full bg-emerald-400 animate-pulse" />
          运行中 · {status?.activeSaveName || status?.activeSaveId}
        </span>
      );
    }
    if (m === 'starting' || m === 'worldgen') {
      return (
        <span className="inline-flex items-center gap-1.5 rounded-full border border-sky-500/35 bg-sky-500/15 px-2.5 py-0.5 text-xs font-medium text-sky-300">
          <span className="h-2 w-2 rounded-full bg-sky-400 animate-ping" />
          {m === 'worldgen' ? '创世生成中' : '启动加载中'}
        </span>
      );
    }
    if (m === 'stopping') {
      return (
        <span className="inline-flex items-center gap-1.5 rounded-full border border-amber-500/35 bg-amber-500/15 px-2.5 py-0.5 text-xs font-medium text-amber-300">
          安全停服中...
        </span>
      );
    }
    if (m === 'standby') {
      return (
        <span className="inline-flex items-center gap-1.5 rounded-full border border-indigo-500/35 bg-indigo-500/15 px-2.5 py-0.5 text-xs font-medium text-indigo-300">
          主菜单待机
        </span>
      );
    }
    return (
      <span className="inline-flex items-center gap-1.5 rounded-full border border-slate-700 bg-slate-800/70 px-2.5 py-0.5 text-xs font-medium text-slate-400">
        <span className="h-2 w-2 rounded-full bg-slate-500" />
        引擎未运行
      </span>
    );
  };

  return (
    <div className="min-h-screen flex bg-[#0b1017] text-slate-100">
      {/* Desktop Sidebar */}
      <aside className="hidden lg:flex w-56 shrink-0 flex-col border-r border-slate-800/90 bg-[#0e1520]">
        <div className="flex items-center gap-2.5 border-b border-slate-800/90 px-4 py-3.5">
          <div className="flex h-8 w-8 items-center justify-center rounded-lg bg-sky-500/15 border border-sky-500/30 text-sky-400">
            <Radio className="h-4 w-4" />
          </div>
          <div className="min-w-0">
            <div className="text-sm font-bold tracking-tight text-slate-100 truncate">ONI Together</div>
            <div className="text-[11px] text-slate-400">专用服务器主控台</div>
          </div>
        </div>

        <nav className="flex-1 space-y-1 p-3">
          {navItems.map((item) => {
            const Icon = item.icon;
            const active = item.match(currentPath);
            return (
              <button
                key={item.path}
                type="button"
                onClick={() => onNavigate(item.path)}
                className={`w-full flex items-center justify-between gap-2 rounded-lg px-3 py-2 text-sm font-medium transition cursor-pointer ${
                  active
                    ? 'bg-sky-500/15 text-sky-300 border border-sky-500/30'
                    : 'text-slate-300 hover:bg-slate-800/70 hover:text-slate-100 border border-transparent'
                }`}
              >
                <span className="flex items-center gap-2.5 truncate">
                  <Icon className="h-4 w-4 shrink-0" />
                  <span className="truncate">{item.label}</span>
                </span>
                {'badge' in item && item.badge && (
                  <span className="rounded bg-emerald-500/20 px-1.5 py-0.5 text-[10px] font-bold text-emerald-300">
                    {item.badge}
                  </span>
                )}
              </button>
            );
          })}
        </nav>

        <div className="border-t border-slate-800/90 p-3 space-y-2">
          <div className="flex items-center justify-between rounded-lg bg-[#0b1017] px-2.5 py-2 text-xs border border-slate-800">
            <span className="text-slate-400">实时推送</span>
            <span className={`inline-flex items-center gap-1 font-medium ${wsConnected ? 'text-emerald-400' : 'text-amber-400'}`}>
              {wsConnected ? <Wifi className="h-3.5 w-3.5" /> : <WifiOff className="h-3.5 w-3.5" />}
              {wsConnected ? '已连接' : '重连中'}
            </span>
          </div>
          <button
            type="button"
            onClick={onLogout}
            className="w-full flex items-center justify-center gap-2 rounded-lg border border-slate-700/80 bg-slate-800/50 hover:bg-slate-800 px-3 py-2 text-xs font-medium text-slate-300 hover:text-slate-100 transition cursor-pointer"
          >
            <LogOut className="h-3.5 w-3.5" />
            <span>安全退出登录</span>
          </button>
        </div>
      </aside>

      {/* Mobile Drawer */}
      {mobileMenuOpen && (
        <div className="fixed inset-0 z-50 lg:hidden flex">
          <div className="fixed inset-0 bg-black/70" onClick={() => setMobileMenuOpen(false)} />
          <div className="relative z-10 flex w-64 flex-col bg-[#0e1520] border-r border-slate-800 p-4">
            <div className="flex items-center justify-between mb-4">
              <span className="font-bold text-slate-100">ONI Together 控制台</span>
              <button
                type="button"
                onClick={() => setMobileMenuOpen(false)}
                className="p-1 text-slate-400 hover:text-slate-100"
              >
                <X className="h-5 w-5" />
              </button>
            </div>
            <nav className="flex-1 space-y-1">
              {navItems.map((item) => {
                const Icon = item.icon;
                const active = item.match(currentPath);
                return (
                  <button
                    key={item.path}
                    type="button"
                    onClick={() => {
                      onNavigate(item.path);
                      setMobileMenuOpen(false);
                    }}
                    className={`w-full flex items-center gap-2.5 rounded-lg px-3 py-2.5 text-sm font-medium ${
                      active ? 'bg-sky-500/15 text-sky-300 border border-sky-500/30' : 'text-slate-300 hover:bg-slate-800'
                    }`}
                  >
                    <Icon className="h-4 w-4" />
                    <span>{item.label}</span>
                  </button>
                );
              })}
            </nav>
            <button
              type="button"
              onClick={onLogout}
              className="mt-4 w-full flex items-center justify-center gap-2 rounded-lg border border-slate-700 bg-slate-800/70 px-3 py-2 text-xs text-slate-300"
            >
              <LogOut className="h-3.5 w-3.5" />
              <span>安全退出登录</span>
            </button>
          </div>
        </div>
      )}

      {/* Main Column */}
      <div className="flex-1 flex flex-col min-w-0">
        {/* Global Top Status Bar */}
        <header className="sticky top-0 z-30 border-b border-slate-800/90 bg-[#0e1520]/95 backdrop-blur-sm px-4 py-2.5">
          <div className="flex flex-wrap items-center justify-between gap-2.5">
            <div className="flex items-center gap-2.5 min-w-0">
              <button
                type="button"
                onClick={() => setMobileMenuOpen(true)}
                className="lg:hidden rounded-lg border border-slate-700 p-1.5 text-slate-300 hover:bg-slate-800"
                aria-label="打开导航"
              >
                <Menu className="h-4 w-4" />
              </button>

              <button
                type="button"
                onClick={() => {
                  if (status?.activeSaveId) onNavigate(`/saves/${status.activeSaveId}`);
                }}
                className={status?.activeSaveId ? 'cursor-pointer' : 'cursor-default'}
              >
                {modeBadge()}
              </button>

              <span className="hidden sm:inline-flex items-center rounded-md border border-slate-700/80 bg-slate-800/60 px-2 py-0.5 text-[11px] font-mono text-slate-300 tabular-nums">
                协议 v{status?.protocolVersion ?? 32}
              </span>
            </div>

            {/* Copyable Addresses + 188 Host CPU/RAM */}
            <div className="flex flex-wrap items-center gap-2 text-xs">
              <button
                type="button"
                onClick={() => void handleCopy('lan', lanAddr)}
                title="点击复制局域网联机地址"
                className="inline-flex items-center gap-1.5 rounded-md border border-slate-700/90 bg-[#0b1017] hover:border-sky-500/50 px-2.5 py-1 font-mono text-slate-200 transition cursor-pointer"
              >
                <span className="text-[10px] text-slate-400 font-sans">LAN</span>
                <span>{lanAddr}</span>
                {copiedKey === 'lan' ? (
                  <Check className="h-3.5 w-3.5 text-emerald-400" />
                ) : (
                  <Copy className="h-3 w-3 text-slate-400" />
                )}
              </button>

              {tsAddr && (
                <button
                  type="button"
                  onClick={() => void handleCopy('ts', tsAddr)}
                  title="点击复制 Tailscale 联机地址"
                  className="inline-flex items-center gap-1.5 rounded-md border border-sky-500/30 bg-sky-950/30 hover:border-sky-400/60 px-2.5 py-1 font-mono text-sky-200 transition cursor-pointer"
                >
                  <span className="text-[10px] text-sky-400 font-sans">TS</span>
                  <span>{tsAddr}</span>
                  {copiedKey === 'ts' ? (
                    <Check className="h-3.5 w-3.5 text-emerald-400" />
                  ) : (
                    <Copy className="h-3 w-3 text-sky-400" />
                  )}
                </button>
              )}

              {status?.hostMetrics && (
                <div className="hidden md:flex items-center gap-3 rounded-md border border-slate-800 bg-[#0b1017] px-2.5 py-1 tabular-nums text-[11px] text-slate-300">
                  <span className="inline-flex items-center gap-1">
                    <Cpu className="h-3.5 w-3.5 text-sky-400" />
                    CPU {status.hostMetrics.cpuPct.toFixed(1)}%
                  </span>
                  <span className="inline-flex items-center gap-1">
                    <HardDrive className="h-3.5 w-3.5 text-indigo-400" />
                    RAM {status.hostMetrics.ramPct.toFixed(1)}%
                  </span>
                </div>
              )}
            </div>
          </div>

          {needsPasswordChange && (
            <div className="mt-2 flex items-center justify-between gap-2 rounded-lg border border-amber-500/35 bg-amber-500/10 px-3 py-1.5 text-xs text-amber-200">
              <span className="flex items-center gap-1.5">
                <ShieldAlert className="h-4 w-4 text-amber-400 shrink-0" />
                当前仍在使用首次启动生成的初始密码，建议立即前往「系统设置」修改管理员密码。
              </span>
              <button
                type="button"
                onClick={() => onNavigate('/settings')}
                className="shrink-0 rounded bg-amber-500/20 hover:bg-amber-500/30 px-2 py-0.5 font-medium text-amber-100 cursor-pointer"
              >
                去修改
              </button>
            </div>
          )}
        </header>

        <main className="flex-1 p-4 md:p-6 max-w-[1680px] w-full mx-auto">{children}</main>
      </div>
    </div>
  );
};
