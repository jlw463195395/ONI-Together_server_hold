import React, { useCallback, useEffect, useState } from 'react';
import { CheckCircle2, Info, Loader2, XCircle } from 'lucide-react';
import { api, panelWs, setUnauthorizedHandler } from './api';
import { CreateSaveWizard } from './components/CreateSaveWizard';
import { Layout } from './components/Layout';
import { LoginView } from './components/LoginView';
import { SaveDashboardView } from './components/SaveDashboardView';
import { SaveLibraryView } from './components/SaveLibraryView';
import { SettingsView } from './components/SettingsView';
import type {
  AuthStatus,
  SaveSummary,
  SupervisorStatus,
  TelemetrySnapshot,
  WorldgenStatus,
} from './types';

interface ToastItem {
  id: number;
  type: 'success' | 'error' | 'info';
  msg: string;
}

export const App: React.FC = () => {
  const [auth, setAuth] = useState<AuthStatus | null>(null);
  const [route, setRoute] = useState<string>(() => window.location.pathname || '/');
  const [saves, setSaves] = useState<SaveSummary[]>([]);
  const [status, setStatus] = useState<SupervisorStatus | null>(null);
  const [loadingSaves, setLoadingSaves] = useState(false);
  const [wsConnected, setWsConnected] = useState(false);
  const [liveTelemetry, setLiveTelemetry] = useState<TelemetrySnapshot | null>(null);
  const [liveWorldgen, setLiveWorldgen] = useState<WorldgenStatus | null>(null);
  const [toasts, setToasts] = useState<ToastItem[]>([]);

  const pushToast = useCallback((type: ToastItem['type'], msg: string) => {
    const id = Date.now() + Math.random();
    setToasts((prev) => [...prev.slice(-3), { id, type, msg }]);
    window.setTimeout(() => {
      setToasts((prev) => prev.filter((t) => t.id !== id));
    }, 4500);
  }, []);

  const navigate = useCallback((nextPath: string) => {
    if (window.location.pathname !== nextPath) {
      window.history.pushState({}, '', nextPath);
    }
    setRoute(nextPath);
    window.scrollTo({ top: 0, behavior: 'instant' });
  }, []);

  useEffect(() => {
    const onPop = () => setRoute(window.location.pathname || '/');
    window.addEventListener('popstate', onPop);
    return () => window.removeEventListener('popstate', onPop);
  }, []);

  // Strict global 401 handler -> immediately lock UI back to LoginView
  useEffect(() => {
    setUnauthorizedHandler(() => {
      panelWs.stop();
      setAuth((prev) => ({
        authenticated: false,
        hostName: prev?.hostName || '',
        needsPasswordChange: false,
      }));
      setSaves([]);
      setStatus(null);
      setLiveTelemetry(null);
    });
    return () => setUnauthorizedHandler(null);
  }, []);

  // Check initial authentication status ONLY (never leak data before auth)
  useEffect(() => {
    let alive = true;
    (async () => {
      try {
        const res = await api.authStatus();
        if (alive) setAuth(res);
      } catch {
        if (alive) {
          setAuth({ authenticated: false, hostName: '', needsPasswordChange: false });
        }
      }
    })();
    return () => {
      alive = false;
    };
  }, []);

  const refreshSaves = useCallback(async () => {
    setLoadingSaves(true);
    try {
      const res = await api.listSaves();
      setSaves(res.saves);
      setStatus(res.status);
    } catch {
      // handled via 401 or toast
    } finally {
      setLoadingSaves(false);
    }
  }, []);

  // Connect WebSocket & fetch data ONLY when authenticated!
  useEffect(() => {
    if (!auth?.authenticated) {
      panelWs.stop();
      return;
    }

    void refreshSaves();
    panelWs.start();
    const unsubState = panelWs.subscribeState(setWsConnected);
    const unsubMsg = panelWs.subscribe((msg) => {
      if (msg.type === 'status') {
        setStatus(msg.payload);
      } else if (msg.type === 'telemetry') {
        setLiveTelemetry(msg.payload);
      } else if (msg.type === 'worldgen') {
        setLiveWorldgen(msg.payload);
      } else if (msg.type === 'saves_changed') {
        void refreshSaves();
      }
    });

    return () => {
      unsubState();
      unsubMsg();
    };
  }, [auth?.authenticated, refreshSaves]);

  const handleLogout = async () => {
    try {
      await api.logout();
    } catch {
      // ignore
    }
    panelWs.stop();
    setAuth((prev) => ({
      authenticated: false,
      hostName: prev?.hostName || '',
      needsPasswordChange: false,
    }));
    setSaves([]);
    setStatus(null);
    setLiveTelemetry(null);
  };

  if (!auth) {
    return (
      <div className="min-h-screen flex items-center justify-center bg-[#0b1017] text-slate-400 gap-2 text-sm">
        <Loader2 className="h-5 w-5 animate-spin text-sky-400" />
        <span>正在检查会话状态...</span>
      </div>
    );
  }

  // STRICT AUTH GATE: Unauthenticated visitors see ONLY the LoginView!
  if (!auth.authenticated) {
    return (
      <LoginView
        hostName={auth.hostName}
        onSuccess={(nextAuth) => {
          setAuth(nextAuth);
          pushToast('success', '登录成功，欢迎进入 ONI Together 控制台');
        }}
      />
    );
  }

  // Parse active route
  const saveMatch = route.match(/^\/saves\/([^/]+)$/);
  const activeSaveRouteId = saveMatch ? decodeURIComponent(saveMatch[1]) : null;

  return (
    <>
      <Layout
        currentPath={route}
        onNavigate={navigate}
        status={status}
        wsConnected={wsConnected}
        needsPasswordChange={auth.needsPasswordChange}
        onLogout={() => void handleLogout()}
      >
        {route === '/create' ? (
          <CreateSaveWizard
            status={status}
            liveWorldgen={liveWorldgen}
            onNavigate={navigate}
            onToast={pushToast}
            onCreatedRefresh={refreshSaves}
          />
        ) : route === '/settings' ? (
          <SettingsView
            onToast={pushToast}
            onPasswordChanged={() => setAuth((p) => (p ? { ...p, needsPasswordChange: false } : p))}
            onSettingsUpdated={refreshSaves}
          />
        ) : activeSaveRouteId ? (
          <SaveDashboardView
            saveId={activeSaveRouteId}
            status={status}
            liveTelemetry={liveTelemetry}
            onNavigate={navigate}
            onGlobalRefresh={refreshSaves}
            onToast={pushToast}
          />
        ) : (
          <SaveLibraryView
            saves={saves}
            status={status}
            loading={loadingSaves}
            onRefresh={refreshSaves}
            onNavigate={navigate}
            onToast={pushToast}
          />
        )}
      </Layout>

      {/* Toast Stack */}
      <div className="fixed bottom-4 right-4 z-50 flex flex-col gap-2 max-w-sm">
        {toasts.map((t) => (
          <div
            key={t.id}
            className={`flex items-start gap-2 rounded-xl border px-3.5 py-2.5 text-xs shadow-xl backdrop-blur-sm ${
              t.type === 'success'
                ? 'border-emerald-500/40 bg-[#0d1f19]/95 text-emerald-200'
                : t.type === 'error'
                  ? 'border-red-500/40 bg-[#241115]/95 text-red-200'
                  : 'border-sky-500/40 bg-[#0e1b2a]/95 text-sky-200'
            }`}
          >
            {t.type === 'success' ? (
              <CheckCircle2 className="h-4 w-4 text-emerald-400 shrink-0 mt-0.5" />
            ) : t.type === 'error' ? (
              <XCircle className="h-4 w-4 text-red-400 shrink-0 mt-0.5" />
            ) : (
              <Info className="h-4 w-4 text-sky-400 shrink-0 mt-0.5" />
            )}
            <span className="leading-relaxed">{t.msg}</span>
          </div>
        ))}
      </div>
    </>
  );
};
