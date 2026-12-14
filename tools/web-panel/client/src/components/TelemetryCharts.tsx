import React, { useEffect, useRef } from 'react';
import * as echarts from 'echarts';
import type { MetricsRange, MetricsSeriesPoint } from '../types';
import { formatDateTime, formatTimeShort } from '../utils/format';

interface TelemetryChartsProps {
  points: MetricsSeriesPoint[];
  range: MetricsRange;
  resolution: 'raw' | '1m';
  loading: boolean;
  onRangeChange: (r: MetricsRange) => void;
  onJumpToTimestamp: (ts: number) => void;
}

const RANGES: Array<{ id: MetricsRange; label: string }> = [
  { id: '15m', label: '实时 15m' },
  { id: '1h', label: '1 小时' },
  { id: '6h', label: '6 小时' },
  { id: '24h', label: '24 小时' },
  { id: '7d', label: '7 天' },
];

interface ChartBoxProps {
  title: string;
  subtitle: string;
  option: echarts.EChartsOption;
  timestamps: number[];
  onPointClick: (ts: number) => void;
}

const ChartBox: React.FC<ChartBoxProps> = ({ title, subtitle, option, timestamps, onPointClick }) => {
  const containerRef = useRef<HTMLDivElement | null>(null);
  const chartRef = useRef<echarts.ECharts | null>(null);
  const tsRef = useRef<number[]>(timestamps);
  tsRef.current = timestamps;
  const clickRef = useRef(onPointClick);
  clickRef.current = onPointClick;

  useEffect(() => {
    const el = containerRef.current;
    if (!el) return;
    const chart = echarts.init(el, undefined, { renderer: 'canvas' });
    chartRef.current = chart;

    chart.on('click', (params: { dataIndex?: number }) => {
      if (typeof params.dataIndex === 'number') {
        const ts = tsRef.current[params.dataIndex];
        if (ts) clickRef.current(ts);
      }
    });

    const ro = new ResizeObserver(() => {
      chart.resize();
    });
    ro.observe(el);

    return () => {
      ro.disconnect();
      chart.dispose();
      chartRef.current = null;
    };
  }, []);

  useEffect(() => {
    if (!chartRef.current) return;
    chartRef.current.setOption(option, { notMerge: true });
  }, [option]);

  return (
    <div className="panel-card p-3.5">
      <div className="flex items-center justify-between gap-2 mb-2">
        <div>
          <h3 className="text-xs font-bold text-slate-100">{title}</h3>
          <p className="text-[11px] text-slate-500">{subtitle}</p>
        </div>
        <span className="text-[10px] text-slate-500">点击数据点可跳转对应时刻日志</span>
      </div>
      <div ref={containerRef} className="h-56 w-full" />
    </div>
  );
};

const BASE_GRID = { left: 48, right: 48, top: 30, bottom: 26 };

export const TelemetryCharts: React.FC<TelemetryChartsProps> = ({
  points,
  range,
  resolution,
  loading,
  onRangeChange,
  onJumpToTimestamp,
}) => {
  const timestamps = points.map((p) => p.ts);
  const labels = points.map((p) =>
    range === '15m' || range === '1h' ? formatTimeShort(p.ts) : formatDateTime(p.ts).slice(5, 16),
  );

  const commonTooltip = {
    trigger: 'axis' as const,
    backgroundColor: '#0e1520',
    borderColor: '#2c3d55',
    textStyle: { color: '#e2e8f0', fontSize: 11 },
  };

  const commonLegend = {
    top: 0,
    left: 0,
    itemWidth: 10,
    itemHeight: 6,
    textStyle: { color: '#94a3b8', fontSize: 10 },
  };

  const xAxisBase = {
    type: 'category' as const,
    data: labels,
    axisLine: { lineStyle: { color: '#26364d' } },
    axisLabel: { color: '#64748b', fontSize: 10 },
  };

  const splitLine = { lineStyle: { color: '#1b2636' } };

  // Chart 1: FPS / Target FPS + Frame Avg / P95 / Sim200ms
  const chart1Option: echarts.EChartsOption = {
    animation: false,
    grid: BASE_GRID,
    tooltip: commonTooltip,
    legend: commonLegend,
    xAxis: xAxisBase,
    yAxis: [
      {
        type: 'value',
        name: 'FPS',
        nameTextStyle: { color: '#64748b', fontSize: 10 },
        axisLabel: { color: '#64748b', fontSize: 10 },
        splitLine,
      },
      {
        type: 'value',
        name: 'ms',
        nameTextStyle: { color: '#64748b', fontSize: 10 },
        axisLabel: { color: '#64748b', fontSize: 10 },
        splitLine: { show: false },
      },
    ],
    series: [
      {
        name: '实时 FPS',
        type: 'line',
        yAxisIndex: 0,
        showSymbol: false,
        smooth: true,
        lineStyle: { width: 2, color: '#22c55e' },
        itemStyle: { color: '#22c55e' },
        data: points.map((p) => p.fps),
      },
      {
        name: '目标 FPS',
        type: 'line',
        yAxisIndex: 0,
        showSymbol: false,
        lineStyle: { width: 1.5, type: 'dashed', color: '#38bdf8' },
        itemStyle: { color: '#38bdf8' },
        data: points.map((p) => p.targetFps),
      },
      {
        name: '帧耗时 Avg (ms)',
        type: 'line',
        yAxisIndex: 1,
        showSymbol: false,
        lineStyle: { width: 1.5, color: '#f59e0b' },
        itemStyle: { color: '#f59e0b' },
        data: points.map((p) => p.frameMsAvg),
      },
      {
        name: '帧耗时 P95 (ms)',
        type: 'line',
        yAxisIndex: 1,
        showSymbol: false,
        lineStyle: { width: 1.5, color: '#ef4444' },
        itemStyle: { color: '#ef4444' },
        data: points.map((p) => p.frameMsP95),
      },
      {
        name: 'Sim200ms (ms)',
        type: 'line',
        yAxisIndex: 1,
        showSymbol: false,
        lineStyle: { width: 1.5, color: '#a855f7' },
        itemStyle: { color: '#a855f7' },
        data: points.map((p) => p.sim200Ms),
      },
    ],
  };

  // Chart 2: Process WorkingSet & Managed Heap + 188 Host CPU %
  const chart2Option: echarts.EChartsOption = {
    animation: false,
    grid: BASE_GRID,
    tooltip: commonTooltip,
    legend: commonLegend,
    xAxis: xAxisBase,
    yAxis: [
      {
        type: 'value',
        name: 'MB',
        nameTextStyle: { color: '#64748b', fontSize: 10 },
        axisLabel: { color: '#64748b', fontSize: 10 },
        splitLine,
      },
      {
        type: 'value',
        name: 'CPU %',
        min: 0,
        max: 100,
        nameTextStyle: { color: '#64748b', fontSize: 10 },
        axisLabel: { color: '#64748b', fontSize: 10 },
        splitLine: { show: false },
      },
    ],
    series: [
      {
        name: 'WorkingSet (MB)',
        type: 'line',
        yAxisIndex: 0,
        showSymbol: false,
        areaStyle: { color: 'rgba(56, 189, 248, 0.14)' },
        lineStyle: { width: 2, color: '#38bdf8' },
        itemStyle: { color: '#38bdf8' },
        data: points.map((p) => p.workingSetMb),
      },
      {
        name: 'Managed Heap (MB)',
        type: 'line',
        yAxisIndex: 0,
        showSymbol: false,
        areaStyle: { color: 'rgba(129, 140, 248, 0.12)' },
        lineStyle: { width: 1.5, color: '#818cf8' },
        itemStyle: { color: '#818cf8' },
        data: points.map((p) => p.managedHeapMb),
      },
      {
        name: '188 主机 CPU (%)',
        type: 'line',
        yAxisIndex: 1,
        showSymbol: false,
        lineStyle: { width: 1.8, color: '#f59e0b' },
        itemStyle: { color: '#f59e0b' },
        data: points.map((p) => p.hostCpuPct),
      },
    ],
  };

  // Chart 3: Network TX/RX + Packet Category Breakdown
  const chart3Option: echarts.EChartsOption = {
    animation: false,
    grid: BASE_GRID,
    tooltip: commonTooltip,
    legend: commonLegend,
    xAxis: xAxisBase,
    yAxis: [
      {
        type: 'value',
        name: 'KB/s',
        nameTextStyle: { color: '#64748b', fontSize: 10 },
        axisLabel: { color: '#64748b', fontSize: 10 },
        splitLine,
      },
    ],
    series: [
      {
        name: 'CellDelta',
        type: 'line',
        stack: 'pkt',
        showSymbol: false,
        areaStyle: { opacity: 0.35 },
        lineStyle: { width: 1 },
        itemStyle: { color: '#38bdf8' },
        data: points.map((p) => p.netCellDeltaKbps),
      },
      {
        name: 'OxySync',
        type: 'line',
        stack: 'pkt',
        showSymbol: false,
        areaStyle: { opacity: 0.35 },
        lineStyle: { width: 1 },
        itemStyle: { color: '#22c55e' },
        data: points.map((p) => p.netOxySyncKbps),
      },
      {
        name: 'Anim',
        type: 'line',
        stack: 'pkt',
        showSymbol: false,
        areaStyle: { opacity: 0.35 },
        lineStyle: { width: 1 },
        itemStyle: { color: '#818cf8' },
        data: points.map((p) => p.netAnimKbps),
      },
      {
        name: 'Conduit',
        type: 'line',
        stack: 'pkt',
        showSymbol: false,
        areaStyle: { opacity: 0.35 },
        lineStyle: { width: 1 },
        itemStyle: { color: '#06b6d4' },
        data: points.map((p) => p.netConduitKbps),
      },
      {
        name: 'Storage',
        type: 'line',
        stack: 'pkt',
        showSymbol: false,
        areaStyle: { opacity: 0.35 },
        lineStyle: { width: 1 },
        itemStyle: { color: '#f59e0b' },
        data: points.map((p) => p.netStorageKbps),
      },
      {
        name: 'Chores',
        type: 'line',
        stack: 'pkt',
        showSymbol: false,
        areaStyle: { opacity: 0.35 },
        lineStyle: { width: 1 },
        itemStyle: { color: '#ec4899' },
        data: points.map((p) => p.netChoresKbps),
      },
      {
        name: 'Commands',
        type: 'line',
        stack: 'pkt',
        showSymbol: false,
        areaStyle: { opacity: 0.35 },
        lineStyle: { width: 1 },
        itemStyle: { color: '#a855f7' },
        data: points.map((p) => p.netCommandsKbps),
      },
      {
        name: '总上行 TX',
        type: 'line',
        showSymbol: false,
        lineStyle: { width: 2, color: '#f8fafc' },
        itemStyle: { color: '#f8fafc' },
        data: points.map((p) => p.netTxKbps),
      },
      {
        name: '总下行 RX',
        type: 'line',
        showSymbol: false,
        lineStyle: { width: 1.5, type: 'dashed', color: '#94a3b8' },
        itemStyle: { color: '#94a3b8' },
        data: points.map((p) => p.netRxKbps),
      },
    ],
  };

  // Chart 4: Sync Health & Colony Metrics
  const chart4Option: echarts.EChartsOption = {
    animation: false,
    grid: BASE_GRID,
    tooltip: commonTooltip,
    legend: commonLegend,
    xAxis: xAxisBase,
    yAxis: [
      {
        type: 'value',
        name: '计数',
        nameTextStyle: { color: '#64748b', fontSize: 10 },
        axisLabel: { color: '#64748b', fontSize: 10 },
        splitLine,
      },
      {
        type: 'value',
        name: '在线人数',
        minInterval: 1,
        nameTextStyle: { color: '#64748b', fontSize: 10 },
        axisLabel: { color: '#64748b', fontSize: 10 },
        splitLine: { show: false },
      },
    ],
    series: [
      {
        name: '仓储失配',
        type: 'line',
        yAxisIndex: 0,
        showSymbol: false,
        lineStyle: { width: 1.8, color: '#ef4444' },
        itemStyle: { color: '#ef4444' },
        data: points.map((p) => p.storageMismatch),
      },
      {
        name: '仓储退避',
        type: 'line',
        yAxisIndex: 0,
        showSymbol: false,
        lineStyle: { width: 1.5, color: '#f59e0b' },
        itemStyle: { color: '#f59e0b' },
        data: points.map((p) => p.storageBackoff),
      },
      {
        name: 'OxySync 脏队列',
        type: 'line',
        yAxisIndex: 0,
        showSymbol: false,
        lineStyle: { width: 1.5, color: '#38bdf8' },
        itemStyle: { color: '#38bdf8' },
        data: points.map((p) => p.oxySyncDirty),
      },
      {
        name: '植物枯萎数',
        type: 'line',
        yAxisIndex: 0,
        showSymbol: false,
        lineStyle: { width: 1.5, color: '#a855f7' },
        itemStyle: { color: '#a855f7' },
        data: points.map((p) => p.plantsWilting),
      },
      {
        name: '在线人数',
        type: 'bar',
        yAxisIndex: 1,
        barMaxWidth: 10,
        itemStyle: { color: 'rgba(34, 197, 94, 0.35)' },
        data: points.map((p) => p.onlinePlayers),
      },
    ],
  };

  return (
    <div className="space-y-3">
      {/* Range Toolbar */}
      <div className="flex flex-wrap items-center justify-between gap-2">
        <div className="inline-flex rounded-lg border border-slate-800 bg-[#0e1520] p-1">
          {RANGES.map((r) => (
            <button
              key={r.id}
              type="button"
              onClick={() => onRangeChange(r.id)}
              className={`rounded-md px-3 py-1 text-xs font-medium transition cursor-pointer ${
                range === r.id ? 'bg-sky-500 text-slate-950 font-semibold' : 'text-slate-400 hover:text-slate-100'
              }`}
            >
              {r.label}
            </button>
          ))}
        </div>
        <div className="text-xs text-slate-400 tabular-nums">
          {loading
            ? '正在加载遥测曲线...'
            : `共 ${points.length} 个采样点 · 粒度：${resolution === '1m' ? '1 分钟聚合' : '原始实时 (2s)'}`}
        </div>
      </div>

      {points.length === 0 ? (
        <div className="panel-card p-10 text-center text-xs text-slate-500">
          该时间范围内暂无遥测采样记录。启动服务器后每 2 秒自动采集并持久化至本存档独立 SQLite 数据库。
        </div>
      ) : (
        <div className="grid grid-cols-1 xl:grid-cols-2 gap-4">
          <ChartBox
            title="帧率与仿真耗时 (FPS / Frame / Sim200ms)"
            subtitle="左轴 FPS 与目标帧率，右轴帧耗时 Avg/P95 及 Sim200ms"
            option={chart1Option}
            timestamps={timestamps}
            onPointClick={onJumpToTimestamp}
          />
          <ChartBox
            title="进程内存与 188 主机 CPU"
            subtitle="WorkingSet / Managed Heap (MB) + 宿主机 CPU 占用 (%)"
            option={chart2Option}
            timestamps={timestamps}
            onPointClick={onJumpToTimestamp}
          />
          <ChartBox
            title="网络带宽与分包类别构成"
            subtitle="总上下行 TX/RX (KB/s) + 7 大同步通道堆叠拆解"
            option={chart3Option}
            timestamps={timestamps}
            onPointClick={onJumpToTimestamp}
          />
          <ChartBox
            title="同步健康度与殖民地状态"
            subtitle="StorageReconciler 失配/退避、OxySync 脏队列、枯萎植物与在线人数"
            option={chart4Option}
            timestamps={timestamps}
            onPointClick={onJumpToTimestamp}
          />
        </div>
      )}
    </div>
  );
};
