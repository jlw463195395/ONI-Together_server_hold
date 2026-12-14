import React, { useCallback, useEffect, useMemo, useState } from 'react';
import {
  AlertTriangle,
  ArrowLeft,
  ArrowRight,
  Check,
  CheckCircle2,
  ClipboardPaste,
  Copy,
  Dices,
  Globe,
  Loader2,
  RefreshCw,
  Rocket,
  Shield,
  Sparkles,
  Star,
  Sliders,
} from 'lucide-react';
import { api, ApiError } from '../api';
import type {
  CatalogCluster,
  CatalogData,
  PreviewPlanet,
  PreviewResponse,
  SupervisorStatus,
  WorldgenStatus,
} from '../types';
import { copyToClipboard, getDlcBadge, rollColonyName } from '../utils/format';
import { Modal } from './Modal';

interface CreateSaveWizardProps {
  status: SupervisorStatus | null;
  liveWorldgen: WorldgenStatus | null;
  onNavigate: (path: string) => void;
  onToast: (type: 'success' | 'error' | 'info', msg: string) => void;
  onCreatedRefresh: () => Promise<void>;
}

const STEPS = [
  { id: 1, title: '模式与星群' },
  { id: 2, title: '目的地与坐标' },
  { id: 3, title: '故事特质与混搭' },
  { id: 4, title: '游戏与联机设置' },
  { id: 5, title: '命名与创世' },
];

const CATEGORY_TABS: Array<{ id: CatalogCluster['category']; label: string; badge?: string }> = [
  { id: 'shared_universe', label: '共享宇宙推荐', badge: '多人首选' },
  { id: 'spaced_out', label: '眼冒金星原版' },
  { id: 'classic', label: '经典大行星' },
  { id: 'base_special', label: '基础版 / 特殊' },
];

const WORLDGEN_PHASES: Array<{ key: WorldgenStatus['phase']; label: string }> = [
  { key: 'booting_standby', label: '待机引擎' },
  { key: 'applying_config', label: '应用配置' },
  { key: 'generating', label: '世界生成' },
  { key: 'embarking', label: '登舱首存' },
  { key: 'starting_host', label: '启动联机' },
  { key: 'completed', label: '上线完成' },
];

export const CreateSaveWizard: React.FC<CreateSaveWizardProps> = ({
  status,
  liveWorldgen,
  onNavigate,
  onToast,
  onCreatedRefresh,
}) => {
  const [step, setStep] = useState(1);
  const [catalog, setCatalog] = useState<CatalogData | null>(null);
  const [loadingCatalog, setLoadingCatalog] = useState(true);
  const [refreshingCatalog, setRefreshingCatalog] = useState(false);

  // Step 1: mode & cluster
  const [gameMode, setGameMode] = useState<'survival' | 'no_sweat'>('survival');
  const [categoryTab, setCategoryTab] = useState<CatalogCluster['category']>('shared_universe');
  const [selectedClusterId, setSelectedClusterId] = useState('clusters/OniTogetherSharedUniverse');

  // Step 2: seed / coordinate / preview
  const [seed, setSeed] = useState<number>(() => Math.floor(100000000 + Math.random() * 1900000000));
  const [pasteCoordinate, setPasteCoordinate] = useState('');
  const [preview, setPreview] = useState<PreviewResponse | null>(null);
  const [loadingPreview, setLoadingPreview] = useState(false);
  const [copiedCoord, setCopiedCoord] = useState(false);
  const [expandedTraitKey, setExpandedTraitKey] = useState<string | null>(null);

  // Step 3: story traits & mixing
  const [storyTraits, setStoryTraits] = useState<Record<string, string>>({});
  const [mixing, setMixing] = useState<Record<string, string>>({});
  const [conflictNotices, setConflictNotices] = useState<Array<{ optionId: string; reason: string }>>([]);

  // Step 4: vanilla game settings & shared universe settings
  const [gameSettings, setGameSettings] = useState<Record<string, string>>({});
  const [sharedUniverse, setSharedUniverse] = useState({
    perWorldImmigration: true,
    perPlayerResearch: true,
    perPlayerSchedules: true,
    podMail: true,
    podMailTransitCycles: 0.5,
    singleWorldPause: true,
  });
  const [serverSettings, setServerSettings] = useState({
    maxPlayers: 8,
    activeFrameRate: 64,
    idleFrameRate: 12,
    speedPolicy: 'MinActiveRunning' as 'MinActiveRunning' | 'Free' | 'Locked',
    password: '',
  });

  // Step 5: colony name & worldgen execution
  const [colonyName, setColonyName] = useState(() => rollColonyName());
  const [notes, setNotes] = useState('');
  const [creating, setCreating] = useState(false);
  const [createdSaveId, setCreatedSaveId] = useState<string | null>(null);
  const [stopConfirmMsg, setStopConfirmMsg] = useState<string | null>(null);

  // Load initial catalog
  useEffect(() => {
    let alive = true;
    (async () => {
      try {
        const cat = await api.getCatalog();
        if (!alive) return;
        setCatalog(cat);
        initializeDefaultsFromCatalog(cat, 'survival');
        if (cat.clusters.length > 0 && !cat.clusters.some((c) => c.id === selectedClusterId)) {
          setSelectedClusterId(cat.clusters[0].id);
        }
      } catch (err) {
        onToast('error', err instanceof Error ? err.message : '加载游戏创世目录失败');
      } finally {
        if (alive) setLoadingCatalog(false);
      }
    })();
    return () => {
      alive = false;
    };
  }, []);

  const initializeDefaultsFromCatalog = (cat: CatalogData, mode: 'survival' | 'no_sweat') => {
    const stories: Record<string, string> = {};
    for (const st of cat.storyTraits) stories[st.id] = st.defaultState || 'Off';
    setStoryTraits(stories);

    const mix: Record<string, string> = {};
    for (const m of cat.mixingOptions) mix[m.id] = m.defaultLevel || 'Disabled';
    setMixing(mix);

    const gs: Record<string, string> = {};
    for (const s of cat.gameSettings) {
      gs[s.id] = mode === 'no_sweat' ? s.defaultNoSweat : s.defaultSurvival;
    }
    setGameSettings(gs);
  };

  const handleModeSwitch = (mode: 'survival' | 'no_sweat') => {
    setGameMode(mode);
    if (!catalog) return;
    setGameSettings((prev) => {
      const next = { ...prev };
      for (const s of catalog.gameSettings) {
        next[s.id] = mode === 'no_sweat' ? s.defaultNoSweat : s.defaultSurvival;
      }
      return next;
    });
  };

  const selectedCluster = useMemo(
    () => catalog?.clusters.find((c) => c.id === selectedClusterId) || catalog?.clusters[0] || null,
    [catalog, selectedClusterId],
  );

  const clustersInTab = useMemo(
    () => (catalog?.clusters || []).filter((c) => c.category === categoryTab),
    [catalog, categoryTab],
  );

  const runPreview = useCallback(
    async (opts?: {
      overrideSeed?: number;
      overrideCoordinate?: string;
      coordinateOnly?: boolean;
      overrideMixing?: Record<string, string>;
      overrideStories?: Record<string, string>;
      autoBootStandby?: boolean;
    }) => {
      setLoadingPreview(true);
      try {
        // When parsing a pasted coordinate, omit clusterId/seed/settings so DedicatedWebBridge.HandlePreview
        // decodes the pasted coordinate verbatim without overwriting it with stale wizard state!
        const payload: Record<string, unknown> = opts?.coordinateOnly
          ? {
              coordinate: opts.overrideCoordinate,
              gameMode,
              autoBootStandby: opts.autoBootStandby ?? false,
            }
          : {
              clusterId: selectedClusterId,
              seed: opts?.overrideSeed ?? seed,
              coordinate: opts?.overrideCoordinate,
              gameMode,
              storyTraits: opts?.overrideStories ?? storyTraits,
              mixing: opts?.overrideMixing ?? mixing,
              gameSettings,
              autoBootStandby: opts?.autoBootStandby ?? false,
            };

        const res = await api.previewWorld(payload);
        setPreview(res);

        if (opts?.coordinateOnly) {
          if (typeof res.seed === 'number' && Number.isFinite(res.seed)) {
            setSeed(res.seed);
          }
          if (res.clusterId) {
            setSelectedClusterId(res.clusterId);
            const matchedCluster = catalog?.clusters.find((c) => c.id === res.clusterId);
            if (matchedCluster) setCategoryTab(matchedCluster.category);
          }
          if (res.appliedQualitySettings && Object.keys(res.appliedQualitySettings).length > 0) {
            setGameSettings((prev) => ({ ...prev, ...res.appliedQualitySettings }));
          }
          if (res.appliedStorySettings && Object.keys(res.appliedStorySettings).length > 0) {
            setStoryTraits((prev) => ({ ...prev, ...res.appliedStorySettings }));
          }
          if (res.appliedMixingSettings && Object.keys(res.appliedMixingSettings).length > 0) {
            setMixing((prev) => ({ ...prev, ...res.appliedMixingSettings }));
          }
        } else {
          if (res.clusterId && res.clusterId !== selectedClusterId) {
            setSelectedClusterId(res.clusterId);
          }
        }

        if (res.conflictsCleared?.length > 0) {
          setConflictNotices(res.conflictsCleared);
          setMixing((prev) => {
            const next = { ...prev };
            for (const c of res.conflictsCleared) next[c.optionId] = 'Disabled';
            return next;
          });
        }

        // If waking the standby engine succeeded while we were on builtin_fallback catalog, pull live catalog too
        if (res.source === 'engine_live' && catalog?.source === 'builtin_fallback') {
          try {
            const freshCat = await api.getCatalog();
            setCatalog(freshCat);
          } catch {
            // ignore
          }
        }
      } catch (err) {
        onToast('error', err instanceof Error ? err.message : '星群预览失败');
      } finally {
        setLoadingPreview(false);
      }
    },
    [catalog, selectedClusterId, seed, gameMode, storyTraits, mixing, gameSettings, onToast],
  );

  // Trigger preview when entering Step 2-4 or changing cluster/seed/mode/stories/mixing/gameSettings
  useEffect(() => {
    if (!catalog || step < 2 || step === 5) return;
    const t = window.setTimeout(() => {
      void runPreview();
    }, 180);
    return () => window.clearTimeout(t);
  }, [catalog, step, selectedClusterId, seed, gameMode, storyTraits, mixing, gameSettings]);

  const handleRefreshCatalog = async () => {
    setRefreshingCatalog(true);
    try {
      const fresh = await api.refreshCatalog();
      setCatalog(fresh);
      onToast('success', `已从游戏引擎刷新最新创世目录（共 ${fresh.clusters.length} 个星群）`);
    } catch (err) {
      onToast('error', err instanceof Error ? err.message : '刷新目录失败');
    } finally {
      setRefreshingCatalog(false);
    }
  };

  const handleRollSeed = () => {
    const nextSeed = Math.floor(100000000 + Math.random() * 1900000000);
    setSeed(nextSeed);
  };

  const handleParseCoordinate = async () => {
    const trimmed = pasteCoordinate.trim();
    if (!trimmed) return;
    await runPreview({ overrideCoordinate: trimmed, coordinateOnly: true });
    onToast('info', `已解析坐标：${trimmed}`);
  };

  const handleMixingChange = (optionId: string, level: string) => {
    const next = { ...mixing, [optionId]: level };
    const cleared: Array<{ optionId: string; reason: string }> = [];
    const opt = catalog?.mixingOptions.find((m) => m.id === optionId);
    if (level !== 'Disabled' && opt?.conflictsWith) {
      for (const cid of opt.conflictsWith) {
        if (next[cid] && next[cid] !== 'Disabled') {
          const cDef = catalog?.mixingOptions.find((m) => m.id === cid);
          next[cid] = 'Disabled';
          cleared.push({
            optionId: cid,
            reason: `「${cDef?.name || cid}」与「${opt.name}」冲突，已自动关闭`,
          });
        }
      }
    }
    setMixing(next);
    setConflictNotices(cleared);
  };

  const setAllStories = (mode: 'all' | 'none' | 'random5') => {
    if (!catalog) return;
    const ids = catalog.storyTraits.map((t) => t.id);
    const next: Record<string, string> = {};
    if (mode === 'all') {
      ids.forEach((id) => (next[id] = 'Guaranteed'));
    } else if (mode === 'none') {
      ids.forEach((id) => (next[id] = 'Off'));
    } else {
      ids.forEach((id) => (next[id] = 'Off'));
      const pool = [...ids].sort(() => Math.random() - 0.5);
      const picked = new Set(pool.slice(0, Math.min(5, pool.length)));
      if (ids.includes('HijackHeadquarters')) {
        picked.add('HijackHeadquarters');
        while (picked.size > 5) {
          const first = Array.from(picked).find((x) => x !== 'HijackHeadquarters');
          if (!first) break;
          picked.delete(first);
        }
      }
      picked.forEach((id) => (next[id] = 'Guaranteed'));
    }
    setStoryTraits(next);
  };

  const colonyNameTrimmed = colonyName.trim();
  const colonyNameValid =
    colonyNameTrimmed.length >= 1 &&
    colonyNameTrimmed.length <= 40 &&
    /^[\p{L}\p{N} _-]+$/u.test(colonyNameTrimmed);

  const handleCreateAndStart = async (stopCurrentIfRunning = false) => {
    if (!colonyNameValid) {
      onToast('error', '殖民地名称须为 1-40 个字符，且仅允许中英文字符、数字、空格、连字符 (-) 和下划线 (_)');
      return;
    }
    setCreating(true);
    setStopConfirmMsg(null);
    try {
      const res = await api.createSave({
        colonyName: colonyNameTrimmed,
        notes: notes.trim(),
        clusterId: selectedClusterId,
        seed,
        // Only send coordinate when computed natively by the engine; never pass synthetic offline placeholders!
        coordinate: preview?.source === 'engine_live' ? preview.coordinate : undefined,
        gameMode,
        storyTraits,
        mixing,
        gameSettings,
        sharedUniverse,
        serverSettings,
        stopCurrentIfRunning,
      });
      setCreatedSaveId(res.save.id);
      onToast('success', `已发起新世界「${res.save.name}」创世流程`);
      await onCreatedRefresh();
    } catch (err) {
      if (err instanceof ApiError && err.status === 409 && !stopCurrentIfRunning) {
        setStopConfirmMsg(err.message);
      } else {
        onToast('error', err instanceof Error ? err.message : '发起创世失败');
      }
    } finally {
      setCreating(false);
    }
  };

  const activeWg = liveWorldgen?.saveId && (liveWorldgen.saveId === createdSaveId || liveWorldgen.active)
    ? liveWorldgen
    : status?.worldgen?.saveId === createdSaveId
      ? status?.worldgen
      : null;

  if (loadingCatalog || !catalog) {
    return (
      <div className="panel-card p-12 flex flex-col items-center justify-center gap-3 text-slate-400">
        <Loader2 className="h-7 w-7 animate-spin text-sky-400" />
        <span className="text-sm">正在加载原版星群与创世目录...</span>
      </div>
    );
  }

  return (
    <div className="space-y-5">
      {/* Top Wizard Header */}
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <div className="flex items-center gap-2">
            <h1 className="text-xl font-bold text-slate-100">创建新殖民地存档</h1>
            <span
              className={`rounded-full border px-2 py-0.5 text-[11px] font-medium ${
                catalog.source === 'engine_live'
                  ? 'border-emerald-500/35 bg-emerald-500/15 text-emerald-300'
                  : catalog.source === 'cached'
                    ? 'border-sky-500/35 bg-sky-500/15 text-sky-300'
                    : 'border-amber-500/35 bg-amber-500/15 text-amber-300'
              }`}
            >
              {catalog.source === 'engine_live'
                ? '实时游戏目录'
                : catalog.source === 'cached'
                  ? '已缓存引擎目录'
                  : '内置标准目录（可点击刷新）'}
            </span>
          </div>
          <p className="text-xs text-slate-400 mt-0.5">
            完整复刻《缺氧》原版星群、星球特质预览、6 项故事特质、DLC 混搭与联机共享宇宙配置
          </p>
        </div>

        <div className="flex items-center gap-2">
          <button
            type="button"
            disabled={refreshingCatalog}
            onClick={() => void handleRefreshCatalog()}
            className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800/70 hover:bg-slate-800 px-3 py-2 text-xs font-medium text-slate-200 transition cursor-pointer disabled:opacity-50"
          >
            <RefreshCw className={`h-3.5 w-3.5 ${refreshingCatalog ? 'animate-spin' : ''}`} />
            <span>刷新游戏目录</span>
          </button>
          <button
            type="button"
            onClick={() => onNavigate('/')}
            className="rounded-lg border border-slate-700 px-3 py-2 text-xs text-slate-300 hover:bg-slate-800 cursor-pointer"
          >
            返回存档库
          </button>
        </div>
      </div>

      {/* Stepper Bar */}
      <div className="panel-card p-3">
        <div className="grid grid-cols-5 gap-2">
          {STEPS.map((s) => {
            const active = step === s.id;
            const done = step > s.id;
            return (
              <button
                key={s.id}
                type="button"
                onClick={() => setStep(s.id)}
                className={`flex items-center gap-2 rounded-lg px-3 py-2 text-left text-xs font-medium transition cursor-pointer border ${
                  active
                    ? 'border-sky-500/50 bg-sky-500/15 text-sky-200'
                    : done
                      ? 'border-emerald-500/25 bg-emerald-500/10 text-emerald-300'
                      : 'border-slate-800 bg-[#0d141e] text-slate-400 hover:text-slate-200'
                }`}
              >
                <span
                  className={`flex h-5 w-5 shrink-0 items-center justify-center rounded-full text-[11px] font-bold ${
                    active
                      ? 'bg-sky-500 text-slate-950'
                      : done
                        ? 'bg-emerald-500/30 text-emerald-200'
                        : 'bg-slate-800 text-slate-400'
                  }`}
                >
                  {done ? <Check className="h-3 w-3" /> : s.id}
                </span>
                <span className="truncate">{s.title}</span>
              </button>
            );
          })}
        </div>
      </div>

      {/* STEP 1: Game Mode & Cluster Selection */}
      {step === 1 && (
        <div className="space-y-4">
          {/* Survival / No Sweat Toggle */}
          <div className="panel-card p-4 flex flex-wrap items-center justify-between gap-4">
            <div>
              <div className="text-sm font-semibold text-slate-100">游戏模式</div>
              <div className="text-xs text-slate-400 mt-0.5">自动套用对应的原版生存难度或轻松预设（第 4 步可逐项微调）</div>
            </div>
            <div className="inline-flex rounded-lg border border-slate-700 bg-[#0b1017] p-1">
              <button
                type="button"
                onClick={() => handleModeSwitch('survival')}
                className={`rounded-md px-4 py-1.5 text-xs font-semibold transition cursor-pointer ${
                  gameMode === 'survival' ? 'bg-sky-500 text-slate-950' : 'text-slate-300 hover:text-white'
                }`}
              >
                生存模式 (Survival)
              </button>
              <button
                type="button"
                onClick={() => handleModeSwitch('no_sweat')}
                className={`rounded-md px-4 py-1.5 text-xs font-semibold transition cursor-pointer ${
                  gameMode === 'no_sweat' ? 'bg-emerald-500 text-slate-950' : 'text-slate-300 hover:text-white'
                }`}
              >
                轻松模式 (No Sweat)
              </button>
            </div>
          </div>

          {/* Category Tabs */}
          <div className="flex flex-wrap gap-2">
            {CATEGORY_TABS.map((tab) => (
              <button
                key={tab.id}
                type="button"
                onClick={() => setCategoryTab(tab.id)}
                className={`inline-flex items-center gap-1.5 rounded-lg border px-3.5 py-2 text-xs font-semibold transition cursor-pointer ${
                  categoryTab === tab.id
                    ? 'border-sky-500/50 bg-sky-500/15 text-sky-200'
                    : 'border-slate-800 bg-[#131b26] text-slate-400 hover:text-slate-200'
                }`}
              >
                <span>{tab.label}</span>
                {tab.badge && (
                  <span className="rounded bg-sky-500/20 px-1.5 py-0.5 text-[10px] text-sky-300">{tab.badge}</span>
                )}
              </button>
            ))}
          </div>

          {/* Cluster Cards */}
          <div className="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-3.5">
            {clustersInTab.map((c) => {
              const selected = c.id === selectedClusterId;
              return (
                <button
                  key={c.id}
                  type="button"
                  onClick={() => {
                    setSelectedClusterId(c.id);
                    if (c.homeCount > 1) {
                      setServerSettings((prev) => ({ ...prev, maxPlayers: Math.max(prev.maxPlayers, c.homeCount + 2) }));
                    }
                  }}
                  className={`text-left panel-card p-4 transition cursor-pointer flex flex-col justify-between gap-3 ${
                    selected
                      ? 'border-sky-400 ring-1 ring-sky-500/40 bg-[#152233]'
                      : 'hover:border-slate-600'
                  }`}
                >
                  <div>
                    <div className="flex items-start justify-between gap-2">
                      <div className="font-bold text-sm text-slate-100">{c.name}</div>
                      <div className="flex items-center gap-0.5 shrink-0 text-amber-400" title={`难度 ${c.difficulty}/5`}>
                        {Array.from({ length: 5 }, (_, i) => (
                          <Star
                            key={i}
                            className={`h-3 w-3 ${i < c.difficulty ? 'fill-amber-400 text-amber-400' : 'text-slate-700'}`}
                          />
                        ))}
                      </div>
                    </div>
                    <p className="mt-1.5 text-xs text-slate-400 leading-relaxed">{c.description}</p>
                  </div>

                  <div className="space-y-2">
                    <div className="flex flex-wrap items-center gap-2 text-[11px] text-slate-300 tabular-nums">
                      <span className="rounded bg-slate-800 px-2 py-0.5">总星球：{c.planetCount} 颗</span>
                      <span className="rounded bg-sky-500/15 text-sky-300 px-2 py-0.5">母星：{c.homeCount} 颗</span>
                      {c.memoryHint && <span className="rounded bg-slate-800/80 text-slate-400 px-2 py-0.5">{c.memoryHint}</span>}
                      {c.genTimeHint && <span className="rounded bg-slate-800/80 text-slate-400 px-2 py-0.5">{c.genTimeHint}</span>}
                    </div>
                    <div className="flex flex-wrap gap-1">
                      {c.requiredDlcs.length === 0 ? (
                        <span className="rounded border border-slate-700 bg-slate-800 px-1.5 py-0.5 text-[10px] text-slate-400">
                          基础版即可
                        </span>
                      ) : (
                        c.requiredDlcs.map((d) => {
                          const b = getDlcBadge(d);
                          return (
                            <span key={d} className={`rounded border px-1.5 py-0.5 text-[10px] ${b.cls}`}>
                              {b.label}
                            </span>
                          );
                        })
                      )}
                    </div>
                  </div>
                </button>
              );
            })}
          </div>
        </div>
      )}

      {/* STEP 2: Destination, Seed/Coordinate Refresh & Per-Planet Details */}
      {step === 2 && (
        <div className="space-y-4">
          {/* Coordinate Control Bar */}
          <div className="panel-card p-4 space-y-3">
            <div className="flex flex-wrap items-center justify-between gap-3">
              <div>
                <div className="text-sm font-semibold text-slate-100 flex items-center gap-2">
                  <Globe className="h-4 w-4 text-sky-400" />
                  <span>{selectedCluster?.name || selectedClusterId}</span>
                  {preview && (
                    <span
                      className={`rounded-full border px-2 py-0.5 text-[10px] ${
                        preview.source === 'engine_live'
                          ? 'border-emerald-500/35 bg-emerald-500/15 text-emerald-300'
                          : 'border-amber-500/35 bg-amber-500/15 text-amber-300'
                      }`}
                    >
                      {preview.source === 'engine_live' ? '100% 引擎原生特质预览' : '离线预估预览'}
                    </span>
                  )}
                </div>
                <div className="text-xs text-slate-400 mt-0.5">
                  刷新种子或粘贴完整坐标后实时更新星群内每一颗星球的尺寸、环距、特质与流星雨
                </div>
              </div>

              {preview?.coordinate && (
                <button
                  type="button"
                  onClick={async () => {
                    if (await copyToClipboard(preview.coordinate)) {
                      setCopiedCoord(true);
                      window.setTimeout(() => setCopiedCoord(false), 1600);
                    }
                  }}
                  className="inline-flex items-center gap-2 rounded-lg border border-sky-500/40 bg-sky-950/35 hover:bg-sky-950/60 px-3 py-1.5 text-xs font-mono text-sky-200 cursor-pointer"
                >
                  <span>{preview.coordinate}</span>
                  {copiedCoord ? <Check className="h-3.5 w-3.5 text-emerald-400" /> : <Copy className="h-3.5 w-3.5 text-sky-400" />}
                </button>
              )}
            </div>

            <div className="grid grid-cols-1 lg:grid-cols-12 gap-3 pt-2 border-t border-slate-800/80">
              <div className="lg:col-span-5 flex items-center gap-2">
                <label className="text-xs text-slate-400 shrink-0">世界种子</label>
                <input
                  type="number"
                  min={0}
                  max={2147483647}
                  value={seed}
                  onChange={(e) => setSeed(Math.max(0, Number(e.target.value) || 0))}
                  className="flex-1 rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-1.5 text-xs font-mono text-slate-100 focus:border-sky-500 focus:outline-none tabular-nums"
                />
                <button
                  type="button"
                  onClick={handleRollSeed}
                  className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500 hover:bg-sky-400 px-3 py-1.5 text-xs font-semibold text-slate-950 cursor-pointer shrink-0"
                >
                  <Dices className="h-3.5 w-3.5" />
                  <span>刷新坐标</span>
                </button>
              </div>

              <div className="lg:col-span-7 flex items-center gap-2">
                <input
                  type="text"
                  value={pasteCoordinate}
                  onChange={(e) => setPasteCoordinate(e.target.value)}
                  placeholder="粘贴完整坐标解析，例如：SNDST-C-123456789-0-D3-0"
                  className="flex-1 rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-1.5 text-xs font-mono text-slate-100 placeholder:text-slate-500 focus:border-sky-500 focus:outline-none"
                />
                <button
                  type="button"
                  onClick={() => void handleParseCoordinate()}
                  className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800 hover:bg-slate-700 px-3 py-1.5 text-xs font-medium text-slate-200 cursor-pointer shrink-0"
                >
                  <ClipboardPaste className="h-3.5 w-3.5" />
                  <span>解析坐标</span>
                </button>
              </div>
            </div>

            {preview?.warnings && preview.warnings.length > 0 && (
              <div className="rounded-lg border border-amber-500/30 bg-amber-500/10 px-3 py-2 text-xs text-amber-200 flex items-center justify-between gap-2">
                <span className="flex items-center gap-1.5">
                  <AlertTriangle className="h-4 w-4 text-amber-400 shrink-0" />
                  {preview.warnings[0]}
                </span>
                <button
                  type="button"
                  onClick={() => void runPreview({ autoBootStandby: true })}
                  className="shrink-0 rounded bg-amber-500/20 hover:bg-amber-500/30 px-2.5 py-1 text-[11px] font-medium text-amber-100 cursor-pointer"
                >
                  尝试唤醒引擎原生预览
                </button>
              </div>
            )}
          </div>

          {/* Per-Planet Details Grid */}
          {loadingPreview && !preview ? (
            <div className="panel-card p-10 flex items-center justify-center gap-2 text-slate-400 text-sm">
              <Loader2 className="h-5 w-5 animate-spin text-sky-400" />
              <span>正在计算星群星球与特质分布...</span>
            </div>
          ) : (
            <div className="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-3.5">
              {(preview?.planets || []).map((planet: PreviewPlanet) => {
                const roleBadge =
                  planet.role === 'start'
                    ? { label: '主星 · 起始', cls: 'bg-emerald-500/15 text-emerald-300 border-emerald-500/35' }
                    : planet.role === 'home'
                      ? { label: '可认领母星', cls: 'bg-sky-500/15 text-sky-300 border-sky-500/35' }
                      : { label: '外星资源星', cls: 'bg-slate-700/60 text-slate-300 border-slate-600' };

                return (
                  <div key={`${planet.worldId}-${planet.index}`} className="panel-card p-3.5 space-y-2.5">
                    <div className="flex items-start justify-between gap-2">
                      <div>
                        <div className="flex items-center gap-1.5 flex-wrap">
                          <span className="text-sm font-bold text-slate-100">{planet.name}</span>
                          <span className={`rounded border px-1.5 py-0.5 text-[10px] font-medium ${roleBadge.cls}`}>
                            {roleBadge.label}
                          </span>
                        </div>
                        <div className="text-[11px] text-slate-400 mt-0.5 tabular-nums">
                          尺寸 <span className="font-mono text-slate-200">{planet.sizeLabel}</span> · 星图环距{' '}
                          <span className="font-mono text-slate-200">
                            {planet.ringMin === planet.ringMax ? `环 ${planet.ringMin}` : `环 ${planet.ringMin}-${planet.ringMax}`}
                          </span>
                        </div>
                      </div>
                      {planet.dlcId && (
                        <span className={`rounded border px-1.5 py-0.5 text-[10px] ${getDlcBadge(planet.dlcId).cls}`}>
                          {getDlcBadge(planet.dlcId).label}
                        </span>
                      )}
                    </div>

                    {/* Planet Traits */}
                    <div>
                      <div className="text-[10px] text-slate-500 mb-1">星球特质（点击可展开说明）</div>
                      {planet.traits.length === 0 ? (
                        <span className="text-[11px] text-slate-500">无特殊星球特质</span>
                      ) : (
                        <div className="flex flex-wrap gap-1.5">
                          {planet.traits.map((tr) => {
                            const key = `${planet.index}:${tr.id}`;
                            const isOpen = expandedTraitKey === key;
                            return (
                              <div key={tr.id} className="inline-flex flex-col">
                                <button
                                  type="button"
                                  title={tr.description}
                                  onClick={() => setExpandedTraitKey(isOpen ? null : key)}
                                  className="inline-flex items-center gap-1 rounded-full border px-2 py-0.5 text-[11px] font-medium transition cursor-pointer"
                                  style={{
                                    borderColor: `${tr.color}55`,
                                    backgroundColor: `${tr.color}1a`,
                                    color: tr.color,
                                  }}
                                >
                                  <span className="h-1.5 w-1.5 rounded-full" style={{ backgroundColor: tr.color }} />
                                  {tr.name}
                                </button>
                                {isOpen && tr.description && (
                                  <div className="mt-1 rounded-md border border-slate-700 bg-[#0b1017] p-2 text-[11px] text-slate-300 max-w-xs">
                                    {tr.description}
                                  </div>
                                )}
                              </div>
                            );
                          })}
                        </div>
                      )}
                    </div>

                    {/* Biomes & Meteors & Mixing */}
                    <div className="pt-2 border-t border-slate-800/80 space-y-1 text-[11px]">
                      {planet.biomes.length > 0 && (
                        <div className="text-slate-400">
                          <span className="text-slate-500">生态：</span>
                          <span className="text-slate-300">{planet.biomes.join(' · ')}</span>
                        </div>
                      )}
                      {planet.meteorSeasons.length > 0 && (
                        <div className="text-slate-400">
                          <span className="text-slate-500">流星雨：</span>
                          <span className="text-amber-300/90">{planet.meteorSeasons.join('、')}</span>
                        </div>
                      )}
                      {planet.geyserHints && planet.geyserHints.length > 0 && (
                        <div className="text-slate-400">
                          <span className="text-slate-500">特色喷泉：</span>
                          <span className="text-cyan-300/90">{planet.geyserHints.join(' · ')}</span>
                        </div>
                      )}
                      {planet.mixingApplied.length > 0 && (
                        <div className="flex flex-wrap gap-1 pt-0.5">
                          {planet.mixingApplied.map((m) => (
                            <span key={m} className="rounded bg-indigo-500/15 border border-indigo-500/30 px-1.5 py-0.5 text-[10px] text-indigo-300">
                              混搭：{m}
                            </span>
                          ))}
                        </div>
                      )}
                    </div>
                  </div>
                );
              })}
            </div>
          )}
        </div>
      )}

      {/* STEP 3: Story Traits & DLC/Subworld/World Mixing */}
      {step === 3 && (
        <div className="space-y-5">
          {/* Story Traits */}
          <div className="panel-card p-4 space-y-3">
            <div className="flex flex-wrap items-center justify-between gap-2">
              <div>
                <h2 className="text-sm font-bold text-slate-100 flex items-center gap-1.5">
                  <Sparkles className="h-4 w-4 text-amber-400" />
                  <span>故事特质（共 {catalog.storyTraits.length} 项）</span>
                </h2>
                <p className="text-xs text-slate-400 mt-0.5">独立控制每项故事特质是否必定生成于新宇宙中</p>
              </div>
              <div className="flex items-center gap-2">
                <button
                  type="button"
                  onClick={() => setAllStories('all')}
                  className="rounded-lg border border-sky-500/40 bg-sky-500/15 px-2.5 py-1 text-xs font-medium text-sky-300 hover:bg-sky-500/25 cursor-pointer"
                >
                  一键全开
                </button>
                <button
                  type="button"
                  onClick={() => setAllStories('random5')}
                  className="rounded-lg border border-indigo-500/40 bg-indigo-500/15 px-2.5 py-1 text-xs font-medium text-indigo-300 hover:bg-indigo-500/25 cursor-pointer"
                >
                  随机 5 个
                </button>
                <button
                  type="button"
                  onClick={() => setAllStories('none')}
                  className="rounded-lg border border-slate-700 bg-slate-800 px-2.5 py-1 text-xs font-medium text-slate-300 hover:bg-slate-700 cursor-pointer"
                >
                  一键全关
                </button>
              </div>
            </div>

            <div className="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-3">
              {catalog.storyTraits.map((st) => {
                const enabled = storyTraits[st.id] === 'Guaranteed';
                return (
                  <button
                    key={st.id}
                    type="button"
                    onClick={() =>
                      setStoryTraits((prev) => ({
                        ...prev,
                        [st.id]: enabled ? 'Off' : 'Guaranteed',
                      }))
                    }
                    className={`text-left rounded-xl border p-3.5 transition cursor-pointer ${
                      enabled
                        ? 'border-emerald-500/45 bg-emerald-500/10'
                        : 'border-slate-800 bg-[#0d141e] hover:border-slate-700'
                    }`}
                  >
                    <div className="flex items-center justify-between gap-2">
                      <span className="text-xs font-bold text-slate-100">{st.name}</span>
                      <span
                        className={`rounded-full px-2 py-0.5 text-[10px] font-semibold ${
                          enabled ? 'bg-emerald-500/25 text-emerald-300' : 'bg-slate-800 text-slate-400'
                        }`}
                      >
                        {enabled ? '必出' : '关闭'}
                      </span>
                    </div>
                    <p className="mt-1.5 text-[11px] text-slate-400 leading-relaxed">{st.description}</p>
                  </button>
                );
              })}
            </div>
          </div>

          {/* Conflict Auto-Clear Notices */}
          {conflictNotices.length > 0 && (
            <div className="rounded-lg border border-amber-500/35 bg-amber-500/10 p-3 space-y-1 text-xs text-amber-200">
              {conflictNotices.map((c, idx) => (
                <div key={idx} className="flex items-center gap-1.5">
                  <AlertTriangle className="h-3.5 w-3.5 text-amber-400 shrink-0" />
                  <span>{c.reason}</span>
                </div>
              ))}
            </div>
          )}

          {/* DLC / Subworld / World Mixing */}
          {(['dlc', 'subworld', 'world'] as const).map((group) => {
            const items = catalog.mixingOptions.filter((m) => m.group === group);
            if (items.length === 0) return null;
            const groupTitle =
              group === 'dlc' ? 'DLC 内容混搭' : group === 'subworld' ? '生态混搭 (Subworld Mixing)' : '星球混搭 (World Mixing)';
            return (
              <div key={group} className="panel-card p-4 space-y-3">
                <h3 className="text-sm font-bold text-slate-100">{groupTitle}</h3>
                <div className="grid grid-cols-1 md:grid-cols-2 gap-3">
                  {items.map((opt) => (
                    <div
                      key={opt.id}
                      className="rounded-lg border border-slate-800 bg-[#0d141e] p-3 flex flex-col justify-between gap-2.5"
                    >
                      <div>
                        <div className="flex items-center justify-between gap-2">
                          <span className="text-xs font-semibold text-slate-100">{opt.name}</span>
                          {opt.dlcId && (
                            <span className={`rounded border px-1.5 py-0.5 text-[10px] ${getDlcBadge(opt.dlcId).cls}`}>
                              {getDlcBadge(opt.dlcId).label}
                            </span>
                          )}
                        </div>
                        <p className="text-[11px] text-slate-400 mt-1">{opt.description}</p>
                      </div>
                      <div className="flex flex-wrap gap-1.5">
                        {opt.levels.map((lv) => {
                          const active = (mixing[opt.id] || opt.defaultLevel) === lv.id;
                          return (
                            <button
                              key={lv.id}
                              type="button"
                              onClick={() => handleMixingChange(opt.id, lv.id)}
                              className={`rounded-md border px-2.5 py-1 text-[11px] font-medium transition cursor-pointer ${
                                active
                                  ? 'border-sky-500/50 bg-sky-500/20 text-sky-200'
                                  : 'border-slate-700/80 bg-[#0b1017] text-slate-400 hover:text-slate-200'
                              }`}
                            >
                              {lv.label}
                            </button>
                          );
                        })}
                      </div>
                    </div>
                  ))}
                </div>
              </div>
            );
          })}
        </div>
      )}

      {/* STEP 4: Vanilla Game Settings + Shared Universe Settings */}
      {step === 4 && (
        <div className="space-y-5">
          {/* Vanilla Game Settings */}
          <div className="panel-card p-4 space-y-4">
            <div className="flex items-center gap-2">
              <Sliders className="h-4 w-4 text-sky-400" />
              <h2 className="text-sm font-bold text-slate-100">原版全部游戏设置（{catalog.gameSettings.length} 项）</h2>
            </div>

            <div className="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-3">
              {catalog.gameSettings.map((setting) => {
                const currentVal =
                  gameSettings[setting.id] ||
                  (gameMode === 'no_sweat' ? setting.defaultNoSweat : setting.defaultSurvival);
                return (
                  <div key={setting.id} className="rounded-lg border border-slate-800 bg-[#0d141e] p-3 space-y-2">
                    <div>
                      <div className="text-xs font-semibold text-slate-100">{setting.name}</div>
                      <div className="text-[11px] text-slate-400 mt-0.5">{setting.description}</div>
                    </div>
                    {setting.levels.length <= 4 ? (
                      <div className="flex flex-wrap gap-1.5">
                        {setting.levels.map((lv) => (
                          <button
                            key={lv.id}
                            type="button"
                            onClick={() => setGameSettings((p) => ({ ...p, [setting.id]: lv.id }))}
                            className={`rounded-md border px-2 py-1 text-[11px] font-medium transition cursor-pointer ${
                              currentVal === lv.id
                                ? 'border-sky-500/50 bg-sky-500/20 text-sky-200'
                                : 'border-slate-700/80 bg-[#0b1017] text-slate-400 hover:text-slate-200'
                            }`}
                          >
                            {lv.label}
                          </button>
                        ))}
                      </div>
                    ) : (
                      <select
                        value={currentVal}
                        onChange={(e) => setGameSettings((p) => ({ ...p, [setting.id]: e.target.value }))}
                        className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-2.5 py-1.5 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
                      >
                        {setting.levels.map((lv) => (
                          <option key={lv.id} value={lv.id}>
                            {lv.label}
                          </option>
                        ))}
                      </select>
                    )}
                  </div>
                );
              })}
            </div>
          </div>

          {/* Shared Universe & Dedicated Server Settings */}
          <div className="panel-card p-4 space-y-4">
            <div className="flex items-center gap-2">
              <Shield className="h-4 w-4 text-emerald-400" />
              <h2 className="text-sm font-bold text-slate-100">联机共享宇宙与专服策略</h2>
            </div>

            <div className="grid grid-cols-1 md:grid-cols-2 xl:grid-cols-3 gap-3 text-xs">
              {[
                { key: 'perWorldImmigration', label: '每颗母星独立打印舱', desc: '各母星独立计时打印复制人与补给包裹' },
                { key: 'perPlayerResearch', label: '按玩家独立科研队列', desc: '各自选择研究目标，已解锁科技全宇宙共享' },
                { key: 'perPlayerSchedules', label: '按玩家独立作息表', desc: '每位玩家管理自己的复制人作息表' },
                { key: 'singleWorldPause', label: '单星独立暂停与离线冻结', desc: '玩家离线自动冻结其母星，不拖慢他人' },
                { key: 'podMail', label: '跨星打印舱邮递', desc: '允许在母星打印舱向其他玩家寄送物资与食物' },
              ].map((item) => {
                const checked = Boolean(sharedUniverse[item.key as keyof typeof sharedUniverse]);
                return (
                  <label
                    key={item.key}
                    className={`rounded-lg border p-3 flex items-start justify-between gap-3 cursor-pointer transition ${
                      checked ? 'border-emerald-500/35 bg-emerald-500/8' : 'border-slate-800 bg-[#0d141e]'
                    }`}
                  >
                    <div>
                      <div className="font-semibold text-slate-100">{item.label}</div>
                      <div className="text-[11px] text-slate-400 mt-0.5">{item.desc}</div>
                    </div>
                    <input
                      type="checkbox"
                      checked={checked}
                      onChange={(e) =>
                        setSharedUniverse((prev) => ({ ...prev, [item.key]: e.target.checked }))
                      }
                      className="mt-1 h-4 w-4 accent-emerald-500"
                    />
                  </label>
                );
              })}

              {sharedUniverse.podMail && (
                <div className="rounded-lg border border-slate-800 bg-[#0d141e] p-3">
                  <div className="font-semibold text-slate-100">跨星邮递运输周期</div>
                  <div className="text-[11px] text-slate-400 mt-0.5 mb-2">控制打印舱互寄包裹送达时间</div>
                  <div className="flex gap-1.5">
                    {[
                      { v: 0, l: '即时送达 (0)' },
                      { v: 0.5, l: '0.5 周期' },
                      { v: 1.0, l: '1.0 周期' },
                    ].map((opt) => (
                      <button
                        key={opt.v}
                        type="button"
                        onClick={() => setSharedUniverse((p) => ({ ...p, podMailTransitCycles: opt.v }))}
                        className={`rounded border px-2.5 py-1 text-[11px] cursor-pointer ${
                          sharedUniverse.podMailTransitCycles === opt.v
                            ? 'border-sky-500/50 bg-sky-500/20 text-sky-200'
                            : 'border-slate-700 bg-[#0b1017] text-slate-400'
                        }`}
                      >
                        {opt.l}
                      </button>
                    ))}
                  </div>
                </div>
              )}
            </div>

            <div className="grid grid-cols-1 sm:grid-cols-2 lg:grid-cols-5 gap-3 pt-3 border-t border-slate-800/80 text-xs">
              <div>
                <label className="block text-slate-400 mb-1">最大玩家人数</label>
                <input
                  type="number"
                  min={1}
                  max={32}
                  value={serverSettings.maxPlayers}
                  onChange={(e) => setServerSettings((p) => ({ ...p, maxPlayers: Math.max(1, Number(e.target.value) || 8) }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-1.5 text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">活跃帧率 (FPS)</label>
                <input
                  type="number"
                  min={15}
                  max={144}
                  value={serverSettings.activeFrameRate}
                  onChange={(e) => setServerSettings((p) => ({ ...p, activeFrameRate: Number(e.target.value) || 64 }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-1.5 text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">无人空闲帧率 (FPS)</label>
                <input
                  type="number"
                  min={1}
                  max={60}
                  value={serverSettings.idleFrameRate}
                  onChange={(e) => setServerSettings((p) => ({ ...p, idleFrameRate: Number(e.target.value) || 12 }))}
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-1.5 text-slate-100 tabular-nums"
                />
              </div>
              <div>
                <label className="block text-slate-400 mb-1">倍速治理策略</label>
                <select
                  value={serverSettings.speedPolicy}
                  onChange={(e) =>
                    setServerSettings((p) => ({
                      ...p,
                      speedPolicy: e.target.value as 'MinActiveRunning' | 'Free' | 'Locked',
                    }))
                  }
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-2.5 py-1.5 text-slate-100"
                >
                  <option value="MinActiveRunning">木桶协商 (最低运行倍速)</option>
                  <option value="Free">自由切换</option>
                  <option value="Locked">锁定 1x 倍速</option>
                </select>
              </div>
              <div>
                <label className="block text-slate-400 mb-1">入服密码（可选）</label>
                <input
                  type="text"
                  value={serverSettings.password}
                  onChange={(e) => setServerSettings((p) => ({ ...p, password: e.target.value }))}
                  placeholder="留空免密码直连"
                  className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-1.5 text-slate-100"
                />
              </div>
            </div>
          </div>
        </div>
      )}

      {/* STEP 5: Colony Naming & Live Worldgen Monitor */}
      {step === 5 && (
        <div className="grid grid-cols-1 lg:grid-cols-12 gap-5">
          <div className="lg:col-span-5 panel-card p-5 space-y-4">
            <h2 className="text-base font-bold text-slate-100 flex items-center gap-2">
              <Rocket className="h-4 w-4 text-sky-400" />
              <span>殖民地命名与最终确认</span>
            </h2>

            <div>
              <label className="block text-xs font-medium text-slate-300 mb-1.5">殖民地名称（1-40 字符）</label>
              <div className="flex gap-2">
                <input
                  type="text"
                  maxLength={40}
                  value={colonyName}
                  onChange={(e) => setColonyName(e.target.value)}
                  placeholder="输入殖民地名称..."
                  className={`flex-1 rounded-lg border bg-[#0b1017] px-3 py-2 text-sm text-slate-100 focus:outline-none ${
                    colonyNameTrimmed && !colonyNameValid
                      ? 'border-red-500/70 focus:border-red-400'
                      : 'border-slate-700 focus:border-sky-500'
                  }`}
                />
                <button
                  type="button"
                  onClick={() => setColonyName(rollColonyName())}
                  className="rounded-lg border border-slate-700 bg-slate-800 hover:bg-slate-700 px-3 py-2 text-xs text-slate-200 cursor-pointer"
                  title="随机命名"
                >
                  <Dices className="h-4 w-4" />
                </button>
              </div>
              {colonyNameTrimmed && !colonyNameValid && (
                <p className="mt-1 text-[11px] text-red-400">
                  仅允许中英文字符、数字、空格、连字符 (-) 和下划线 (_)
                </p>
              )}
            </div>

            <div>
              <label className="block text-xs font-medium text-slate-300 mb-1.5">存档备注（可选）</label>
              <textarea
                rows={2}
                value={notes}
                onChange={(e) => setNotes(e.target.value)}
                placeholder="记录开荒日期、参与玩家或特殊规则..."
                className="w-full rounded-lg border border-slate-700 bg-[#0b1017] px-3 py-2 text-xs text-slate-100 focus:border-sky-500 focus:outline-none"
              />
            </div>

            {/* Config Summary */}
            <div className="rounded-lg border border-slate-800 bg-[#0d141e] p-3.5 space-y-2 text-xs">
              <div className="flex justify-between">
                <span className="text-slate-400">目标星群</span>
                <span className="font-semibold text-slate-100">{selectedCluster?.name}</span>
              </div>
              <div className="flex justify-between">
                <span className="text-slate-400">模式 / 种子</span>
                <span className="font-mono text-sky-300">
                  {gameMode === 'survival' ? '生存' : '轻松'} · {seed}
                </span>
              </div>
              {preview?.coordinate && (
                <div className="flex justify-between gap-2">
                  <span className="text-slate-400 shrink-0">完整坐标</span>
                  <span className="font-mono text-slate-200 truncate">{preview.coordinate}</span>
                </div>
              )}
              <div className="flex justify-between">
                <span className="text-slate-400">必出故事特质</span>
                <span className="text-slate-200">
                  {Object.values(storyTraits).filter((v) => v === 'Guaranteed').length} 项
                </span>
              </div>
              <div className="flex justify-between">
                <span className="text-slate-400">帧率与人数</span>
                <span className="tabular-nums text-slate-200">
                  {serverSettings.activeFrameRate}Hz / {serverSettings.idleFrameRate}Hz · 最多 {serverSettings.maxPlayers} 人
                </span>
              </div>
            </div>

            <button
              type="button"
              disabled={creating || activeWg?.active}
              onClick={() => void handleCreateAndStart(false)}
              className="w-full flex items-center justify-center gap-2 rounded-lg bg-sky-500 hover:bg-sky-400 disabled:bg-slate-700 disabled:text-slate-400 px-4 py-2.5 text-sm font-bold text-slate-950 transition cursor-pointer"
            >
              {creating || activeWg?.active ? (
                <>
                  <Loader2 className="h-4 w-4 animate-spin" />
                  <span>创世生成进行中...</span>
                </>
              ) : (
                <>
                  <Rocket className="h-4 w-4" />
                  <span>创建并启动服务器</span>
                </>
              )}
            </button>
          </div>

          {/* Live Worldgen Monitor */}
          <div className="lg:col-span-7 panel-card p-5 flex flex-col justify-between gap-4">
            <div className="space-y-4">
              <div className="flex items-center justify-between">
                <h3 className="text-sm font-bold text-slate-100">实时创世进度监控</h3>
                {activeWg && (
                  <span className="font-mono text-xs text-sky-300 tabular-nums">
                    {activeWg.progressPct}% {activeWg.attempt > 1 ? `· 第 ${activeWg.attempt} 次重试种子` : ''}
                  </span>
                )}
              </div>

              {/* Phase Steps */}
              <div className="grid grid-cols-3 sm:grid-cols-6 gap-2">
                {WORLDGEN_PHASES.map((p, idx) => {
                  const effectivePhase = activeWg?.phase === 'retrying_seed' ? 'generating' : activeWg?.phase;
                  const curIdx = WORLDGEN_PHASES.findIndex((x) => x.key === effectivePhase);
                  const reached = curIdx >= idx && curIdx !== -1;
                  const current = effectivePhase === p.key;
                  const isRetryingThis = activeWg?.phase === 'retrying_seed' && p.key === 'generating';
                  return (
                    <div
                      key={p.key}
                      className={`rounded-lg border px-2 py-2 text-center text-[11px] font-medium ${
                        isRetryingThis
                          ? 'border-amber-400 bg-amber-500/20 text-amber-200'
                          : current
                            ? 'border-sky-400 bg-sky-500/20 text-sky-200'
                            : reached
                              ? 'border-emerald-500/35 bg-emerald-500/10 text-emerald-300'
                              : 'border-slate-800 bg-[#0d141e] text-slate-500'
                      }`}
                    >
                      {isRetryingThis ? `重试种子 #${activeWg?.attempt}` : p.label}
                    </div>
                  );
                })}
              </div>

              {/* Progress Bar */}
              <div>
                <div className="flex items-center justify-between text-xs mb-1.5">
                  <span className="text-slate-300">
                    {activeWg?.currentStep || '准备就绪：确认配置后点击左侧「创建并启动服务器」'}
                  </span>
                  <span className="font-mono text-slate-400 tabular-nums">{activeWg?.progressPct ?? 0}%</span>
                </div>
                <div className="h-2.5 w-full rounded-full bg-slate-800 overflow-hidden">
                  <div
                    className={`h-full transition-all duration-300 ${
                      activeWg?.phase === 'failed'
                        ? 'bg-red-500'
                        : activeWg?.phase === 'completed'
                          ? 'bg-emerald-400'
                          : 'bg-sky-400'
                    }`}
                    style={{ width: `${activeWg?.progressPct ?? 0}%` }}
                  />
                </div>
              </div>

              {activeWg?.error && (
                <div className="rounded-lg border border-red-500/35 bg-red-500/10 px-3 py-2 text-xs text-red-300">
                  创世失败：{activeWg.error}
                </div>
              )}

              {/* Live Worldgen Logs */}
              <div className="rounded-lg border border-slate-800 bg-[#090d13] p-3 h-56 overflow-y-auto font-mono text-[11px] space-y-1 text-slate-300">
                {activeWg?.logs && activeWg.logs.length > 0 ? (
                  activeWg.logs.map((line, i) => (
                    <div key={i} className="leading-relaxed break-all">
                      {line}
                    </div>
                  ))
                ) : (
                  <div className="text-slate-600">等待世界生成事件流与自动重试种子日志...</div>
                )}
              </div>
            </div>

            {activeWg?.phase === 'completed' && createdSaveId && (
              <div className="rounded-lg border border-emerald-500/35 bg-emerald-500/10 p-3.5 flex flex-wrap items-center justify-between gap-3">
                <span className="flex items-center gap-2 text-xs font-semibold text-emerald-200">
                  <CheckCircle2 className="h-4 w-4 text-emerald-400" />
                  新宇宙已成功生成、自动登舱首存并上线开服！
                </span>
                <button
                  type="button"
                  onClick={() => onNavigate(`/saves/${createdSaveId}`)}
                  className="rounded-lg bg-emerald-500 hover:bg-emerald-400 px-4 py-1.5 text-xs font-bold text-slate-950 cursor-pointer"
                >
                  进入该存档专属看板
                </button>
              </div>
            )}
          </div>
        </div>
      )}

      {/* Footer Prev / Next Nav */}
      <div className="flex items-center justify-between pt-2">
        <button
          type="button"
          disabled={step === 1}
          onClick={() => setStep((s) => Math.max(1, s - 1))}
          className="inline-flex items-center gap-1.5 rounded-lg border border-slate-700 bg-slate-800/70 hover:bg-slate-800 disabled:opacity-40 px-4 py-2 text-xs font-medium text-slate-200 cursor-pointer"
        >
          <ArrowLeft className="h-3.5 w-3.5" />
          <span>上一步</span>
        </button>

        {step < 5 && (
          <button
            type="button"
            onClick={() => setStep((s) => Math.min(5, s + 1))}
            className="inline-flex items-center gap-1.5 rounded-lg bg-sky-500 hover:bg-sky-400 px-5 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
          >
            <span>下一步：{STEPS[step].title}</span>
            <ArrowRight className="h-3.5 w-3.5" />
          </button>
        )}
      </div>

      {/* Confirm Stop Running Server Before Worldgen */}
      <Modal
        open={Boolean(stopConfirmMsg)}
        onClose={() => setStopConfirmMsg(null)}
        title="确认停服并开始创世"
        footer={
          <>
            <button
              type="button"
              onClick={() => setStopConfirmMsg(null)}
              className="rounded-lg border border-slate-700 px-3.5 py-2 text-xs text-slate-300 hover:bg-slate-800 cursor-pointer"
            >
              取消
            </button>
            <button
              type="button"
              onClick={() => void handleCreateAndStart(true)}
              className="rounded-lg bg-amber-500 hover:bg-amber-400 px-4 py-2 text-xs font-semibold text-slate-950 cursor-pointer"
            >
              安全停服并立即创世
            </button>
          </>
        }
      >
        <p className="text-sm text-slate-300 leading-relaxed">{stopConfirmMsg}</p>
      </Modal>
    </div>
  );
};
