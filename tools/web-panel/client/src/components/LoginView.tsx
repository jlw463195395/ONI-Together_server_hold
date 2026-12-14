import React, { useState } from 'react';
import { ShieldCheck, Lock, Server, AlertTriangle, Loader2, Eye, EyeOff } from 'lucide-react';
import { api, ApiError } from '../api';
import type { AuthStatus } from '../types';

interface LoginViewProps {
  hostName: string;
  onSuccess: (status: AuthStatus) => void;
}

export const LoginView: React.FC<LoginViewProps> = ({ hostName, onSuccess }) => {
  const [password, setPassword] = useState('');
  const [showPwd, setShowPwd] = useState(false);
  const [submitting, setSubmitting] = useState(false);
  const [error, setError] = useState<string | null>(null);

  const handleSubmit = async (e: React.FormEvent) => {
    e.preventDefault();
    if (!password.trim() || submitting) return;
    setSubmitting(true);
    setError(null);
    try {
      const status = await api.login(password);
      onSuccess(status);
    } catch (err) {
      if (err instanceof ApiError) {
        setError(err.message);
      } else {
        setError('登录请求失败，请检查控制台服务连接');
      }
    } finally {
      setSubmitting(false);
    }
  };

  return (
    <div className="min-h-screen flex items-center justify-center bg-[#0b1017] px-4 relative overflow-hidden">
      {/* Subtle Mission Control grid backdrop */}
      <div
        className="pointer-events-none absolute inset-0 opacity-20"
        style={{
          backgroundImage:
            'linear-gradient(to right, #1e293b 1px, transparent 1px), linear-gradient(to bottom, #1e293b 1px, transparent 1px)',
          backgroundSize: '36px 36px',
        }}
      />
      <div className="pointer-events-none absolute top-1/3 left-1/2 -translate-x-1/2 -translate-y-1/2 h-96 w-96 rounded-full bg-sky-500/10 blur-3xl" />

      <div className="relative z-10 w-full max-w-md panel-card-elevated p-7 shadow-2xl">
        <div className="flex items-center gap-3 mb-6">
          <div className="flex h-11 w-11 items-center justify-center rounded-xl bg-sky-500/15 border border-sky-500/30 text-sky-400">
            <ShieldCheck className="h-6 w-6" />
          </div>
          <div>
            <h1 className="text-lg font-bold text-slate-100 tracking-tight">ONI Together 专服控制台</h1>
            <p className="text-xs text-slate-400 flex items-center gap-1.5 mt-0.5">
              <Server className="h-3.5 w-3.5 text-sky-400" />
              <span>主机：{hostName || '188 专用服务器'}</span>
            </p>
          </div>
        </div>

        <div className="mb-5 rounded-lg border border-sky-500/20 bg-sky-950/25 px-3.5 py-2.5 text-xs text-slate-300 leading-relaxed">
          本控制台已启用全站强制管理员鉴权（<code className="text-sky-300">HttpOnly</code> 签名会话 + 防暴力破解限流）。未登录前不会暴露任何存档、遥测或日志信息。
        </div>

        <form onSubmit={handleSubmit} className="space-y-4">
          <div>
            <label htmlFor="admin-password" className="block text-xs font-medium text-slate-300 mb-1.5">
              管理员密码
            </label>
            <div className="relative">
              <Lock className="pointer-events-none absolute left-3 top-1/2 -translate-y-1/2 h-4 w-4 text-slate-500" />
              <input
                id="admin-password"
                type={showPwd ? 'text' : 'password'}
                value={password}
                onChange={(e) => setPassword(e.target.value)}
                autoFocus
                autoComplete="current-password"
                placeholder="请输入管理员密码..."
                className="w-full rounded-lg border border-slate-700 bg-[#0d141e] pl-9 pr-10 py-2.5 text-sm text-slate-100 placeholder:text-slate-500 focus:border-sky-500 focus:outline-none focus:ring-1 focus:ring-sky-500"
              />
              <button
                type="button"
                onClick={() => setShowPwd((v) => !v)}
                className="absolute right-2.5 top-1/2 -translate-y-1/2 rounded p-1 text-slate-500 hover:text-slate-300"
                aria-label={showPwd ? '隐藏密码' : '显示密码'}
              >
                {showPwd ? <EyeOff className="h-4 w-4" /> : <Eye className="h-4 w-4" />}
              </button>
            </div>
          </div>

          {error && (
            <div className="flex items-start gap-2 rounded-lg border border-red-500/30 bg-red-500/10 px-3 py-2 text-xs text-red-300">
              <AlertTriangle className="h-4 w-4 shrink-0 mt-0.5 text-red-400" />
              <span>{error}</span>
            </div>
          )}

          <button
            type="submit"
            disabled={submitting || !password.trim()}
            className="w-full flex items-center justify-center gap-2 rounded-lg bg-sky-500 hover:bg-sky-400 disabled:bg-slate-700 disabled:text-slate-400 px-4 py-2.5 text-sm font-semibold text-slate-950 transition cursor-pointer disabled:cursor-not-allowed"
          >
            {submitting ? (
              <>
                <Loader2 className="h-4 w-4 animate-spin" />
                <span>验证中...</span>
              </>
            ) : (
              <span>登录控制台</span>
            )}
          </button>
        </form>

        <p className="mt-5 text-center text-[11px] text-slate-500">
          首次启动密码已写入数据目录 <code className="text-slate-400">initial_password.txt</code>，登录后请及时修改。
        </p>
      </div>
    </div>
  );
};
