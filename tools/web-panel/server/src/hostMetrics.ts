import os from 'node:os';
import type { HostMetricsSnapshot } from './types.js';

interface CpuTotals {
  idle: number;
  total: number;
}

export class HostMetricsSampler {
  private prevCpu: CpuTotals;
  private lastSampledAt = 0;
  private cached: HostMetricsSnapshot | null = null;
  private readonly minIntervalMs: number;

  constructor(minIntervalMs = 1000) {
    this.prevCpu = this.readCpuTotals();
    this.minIntervalMs = minIntervalMs;
  }

  private readCpuTotals(): CpuTotals {
    const cpus = os.cpus();
    let idle = 0;
    let total = 0;
    for (const cpu of cpus) {
      const t = cpu.times;
      idle += t.idle;
      total += t.user + t.nice + t.sys + t.idle + t.irq;
    }
    return { idle, total };
  }

  public sample(force = false): HostMetricsSnapshot {
    const now = Date.now();
    if (!force && this.cached && now - this.lastSampledAt < this.minIntervalMs) {
      return this.cached;
    }

    const cur = this.readCpuTotals();
    const totalDiff = cur.total - this.prevCpu.total;
    const idleDiff = cur.idle - this.prevCpu.idle;
    this.prevCpu = cur;
    this.lastSampledAt = now;

    let cpuPct = this.cached?.cpuPct ?? 0;
    if (totalDiff > 0) {
      cpuPct = ((totalDiff - idleDiff) / totalDiff) * 100;
      cpuPct = Math.max(0, Math.min(100, Math.round(cpuPct * 10) / 10));
    }

    const totalMem = os.totalmem();
    const freeMem = os.freemem();
    const usedMem = Math.max(0, totalMem - freeMem);
    const ramPct = totalMem > 0 ? Math.round((usedMem / totalMem) * 1000) / 10 : 0;

    this.cached = {
      ts: now,
      cpuPct,
      ramPct,
      ramUsedMb: Math.round(usedMem / (1024 * 1024)),
      ramTotalMb: Math.round(totalMem / (1024 * 1024)),
      loadAvg1m: Math.round((os.loadavg()[0] || 0) * 100) / 100,
      uptimeSec: Math.floor(os.uptime()),
    };
    return this.cached;
  }
}
