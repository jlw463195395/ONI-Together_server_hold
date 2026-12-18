using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    public enum CellDelta : byte { None = 0, Unreliable = 1, Reliable = 2 }

    /// <summary>When a cell differs enough from what a client was last sent to be sent again.</summary>
    public struct CellDeltaThresholds
    {
        public const int DefaultDiseaseMinCount = 500;
        public const float DefaultDiseaseRelative = 0.20f;

        /// <summary>Absolute mass floor in kg (the legacy scan's 10 g).</summary>
        public float MassKg;
        /// <summary>Share of the cell's mass that also counts as noise (0 = absolute floor only, as the legacy scan).</summary>
        public float MassRelative;
        /// <summary>Kelvin; 0 = a change of temperature alone is never sent (legacy).</summary>
        public float TemperatureK;
        /// <summary>Absolute germ count floor; 0 (with DiseaseRelative=0) = disease-only changes are ignored.</summary>
        public int DiseaseMinCount;
        /// <summary>Relative germ count threshold (0.20 = 20% of max(old, new)).</summary>
        public float DiseaseRelative;
        /// <summary>
        /// Phase 1 low-mass floor in kg (0 = off): replaces <see cref="MassKg"/> for thin liquids (below
        /// <see cref="FineLiquidBelowKg"/>) and thin gases (below <see cref="FineGasBelowKg"/>), so liquid locks, droplets
        /// and trace gas stop hiding under the 10 g floor.
        /// </summary>
        public float FineMassKg;
        public float FineLiquidBelowKg;
        public float FineGasBelowKg;

        public const float DefaultFineMassKg = 0.001f;
        public const float DefaultFineLiquidBelowKg = 1f;
        public const float DefaultFineGasBelowKg = 0.1f;

        public static CellDeltaThresholds Legacy => new CellDeltaThresholds { MassKg = 0.01f };
    }

    public static class CellDeltaRules
    {
        /// <summary>
        /// Element changes go reliable (dug tiles, phase changes must not be lost); mass and temperature
        /// corrections unreliable. With <see cref="CellDeltaThresholds.Legacy"/> this is exactly the old scan.
        /// </summary>
        public static CellDelta Classify(ushort shadowElement, float shadowMass, float shadowTemperature,
            ushort element, float mass, float temperature, in CellDeltaThresholds t)
            => Classify(shadowElement, shadowMass, shadowTemperature, element, mass, temperature, t.MassKg, t);

        /// <summary>
        /// The absolute mass floor for one cell: <see cref="CellDeltaThresholds.FineMassKg"/> while the cell (now or as last
        /// sent) holds a thin liquid or gas, otherwise <see cref="CellDeltaThresholds.MassKg"/>.
        /// </summary>
        public static float MassFloor(in CellDeltaThresholds t, CellPhase phase, float mass, float shadowMass)
        {
            if (t.FineMassKg <= 0f || t.FineMassKg >= t.MassKg) return t.MassKg;
            float larger = Math.Max(mass, shadowMass);
            if (phase == CellPhase.Liquid && larger < t.FineLiquidBelowKg) return t.FineMassKg;
            if (phase == CellPhase.Gas && larger < t.FineGasBelowKg) return t.FineMassKg;
            return t.MassKg;
        }

        /// <summary>The cell's mass threshold: max(floor, relative share of the larger of new and last-sent mass).</summary>
        public static float MassLimit(float floor, in CellDeltaThresholds t, float mass, float shadowMass)
            => Math.Max(floor, t.MassRelative * Math.Max(mass, shadowMass));

        /// <summary><see cref="Classify(ushort,float,float,ushort,float,float,in CellDeltaThresholds)"/> with the low-mass floor of <paramref name="phase"/>.</summary>
        public static CellDelta Classify(ushort shadowElement, float shadowMass, float shadowTemperature,
            ushort element, float mass, float temperature, CellPhase phase, in CellDeltaThresholds t)
            => Classify(shadowElement, shadowMass, shadowTemperature, element, mass, temperature, MassFloor(t, phase, mass, shadowMass), t);

        private static CellDelta Classify(ushort shadowElement, float shadowMass, float shadowTemperature,
            ushort element, float mass, float temperature, float massFloor, in CellDeltaThresholds t)
        {
            if (element != shadowElement) return CellDelta.Reliable;
            float massLimit = MassLimit(massFloor, t, mass, shadowMass);
            if (Math.Abs(mass - shadowMass) > massLimit) return CellDelta.Unreliable;
            if (t.TemperatureK > 0f && mass > 0f && Math.Abs(temperature - shadowTemperature) > t.TemperatureK)
                return CellDelta.Unreliable;
            return CellDelta.None;
        }

        /// <summary>
        /// Extends <see cref="Classify(ushort,float,float,ushort,float,float,in CellDeltaThresholds)"/> with germ delta
        /// classification: disease index changes, 0 &lt;-&gt; nonzero transitions, or count deltas exceeding
        /// max(DiseaseMinCount, DiseaseRelative * max(old, new)) emit an unreliable cell update.
        /// </summary>
        public static CellDelta Classify(
            ushort shadowElement, float shadowMass, float shadowTemperature, byte shadowDiseaseIdx, int shadowDiseaseCount,
            ushort element, float mass, float temperature, byte diseaseIdx, int diseaseCount,
            in CellDeltaThresholds t)
        {
            var baseDelta = Classify(shadowElement, shadowMass, shadowTemperature, element, mass, temperature, t);
            return baseDelta != CellDelta.None ? baseDelta : ClassifyDisease(shadowDiseaseIdx, shadowDiseaseCount, diseaseIdx, diseaseCount, t);
        }

        /// <summary>The germ-aware classification with the Phase 1 low-mass floor of <paramref name="phase"/> (what the host scan uses).</summary>
        public static CellDelta Classify(
            ushort shadowElement, float shadowMass, float shadowTemperature, byte shadowDiseaseIdx, int shadowDiseaseCount,
            ushort element, float mass, float temperature, byte diseaseIdx, int diseaseCount,
            CellPhase phase, in CellDeltaThresholds t)
        {
            var baseDelta = Classify(shadowElement, shadowMass, shadowTemperature, element, mass, temperature, phase, t);
            return baseDelta != CellDelta.None ? baseDelta : ClassifyDisease(shadowDiseaseIdx, shadowDiseaseCount, diseaseIdx, diseaseCount, t);
        }

        private static CellDelta ClassifyDisease(byte shadowDiseaseIdx, int shadowDiseaseCount, byte diseaseIdx, int diseaseCount, in CellDeltaThresholds t)
        {
            if (t.DiseaseMinCount <= 0 && t.DiseaseRelative <= 0f) return CellDelta.None;

            int oldCount = shadowDiseaseIdx == byte.MaxValue ? 0 : Math.Max(0, shadowDiseaseCount);
            int newCount = diseaseIdx == byte.MaxValue ? 0 : Math.Max(0, diseaseCount);
            if (oldCount == 0 && newCount == 0) return CellDelta.None;
            if ((oldCount == 0) != (newCount == 0)) return CellDelta.Unreliable;
            if (diseaseIdx != shadowDiseaseIdx) return CellDelta.Unreliable;

            float diseaseLimit = Math.Max(t.DiseaseMinCount, t.DiseaseRelative * Math.Max(oldCount, newCount));
            if (Math.Abs(newCount - oldCount) > diseaseLimit) return CellDelta.Unreliable;
            return CellDelta.None;
        }
    }

    /// <summary>
    /// The 16x16 chunks of the global grid (<see cref="EntityDigest.ChunkSize"/>, the interest-group chunks) and the
    /// worlds with cells in each. A chunk keeps at most two worlds; a third one (a corner where three worlds meet)
    /// only loses interest priority there, its cells are still scanned with the chunk.
    /// </summary>
    public sealed class ChunkWorldMap
    {
        public const int NoWorld = -1;

        public readonly int GridWidth;
        public readonly int GridHeight;
        public readonly int ChunksPerRow;
        public readonly int ChunkRows;
        public readonly int Count;
        private readonly short[] _worldA;
        private readonly short[] _worldB;

        public ChunkWorldMap(int gridWidth, int gridHeight)
        {
            if (gridWidth <= 0 || gridHeight <= 0) throw new ArgumentOutOfRangeException(nameof(gridWidth));
            GridWidth = gridWidth;
            GridHeight = gridHeight;
            ChunksPerRow = EntityDigest.ChunksPerRow(gridWidth);
            ChunkRows = (gridHeight + EntityDigest.ChunkSize - 1) / EntityDigest.ChunkSize;
            Count = ChunksPerRow * ChunkRows;
            _worldA = new short[Count];
            _worldB = new short[Count];
            for (int i = 0; i < Count; i++) { _worldA[i] = NoWorld; _worldB[i] = NoWorld; }
        }

        public int ChunkOfCell(int cell) => EntityDigest.ChunkOf(cell, GridWidth);

        /// <summary>Forgets every world (before a refill: rocket interiors come and go inside the same grid).</summary>
        public void Clear()
        {
            for (int i = 0; i < Count; i++) { _worldA[i] = NoWorld; _worldB[i] = NoWorld; }
        }

        /// <summary>Records that <paramref name="world"/> (0..254; others are "no world") has a cell in that cell's chunk.</summary>
        public void AddCell(int cell, int world)
        {
            if (world < 0 || world >= 255 || cell < 0 || cell >= GridWidth * GridHeight) return;
            int chunk = ChunkOfCell(cell);
            if (_worldA[chunk] == world || _worldB[chunk] == world) return;
            if (_worldA[chunk] == NoWorld) _worldA[chunk] = (short)world;
            else if (_worldB[chunk] == NoWorld) _worldB[chunk] = (short)world;
        }

        public bool Contains(int chunk, int world) => world >= 0 && (_worldA[chunk] == world || _worldB[chunk] == world);

        public int PrimaryWorld(int chunk) => _worldA[chunk];

        public int SecondaryWorld(int chunk) => _worldB[chunk];

        /// <summary>Cell rectangle [x0, x1) x [y0, y1) of a chunk, clipped to the grid.</summary>
        public void CellRect(int chunk, out int x0, out int y0, out int x1, out int y1)
        {
            int cx = chunk % ChunksPerRow, cy = chunk / ChunksPerRow;
            x0 = cx * EntityDigest.ChunkSize;
            y0 = cy * EntityDigest.ChunkSize;
            x1 = Math.Min(GridWidth, x0 + EntityDigest.ChunkSize);
            y1 = Math.Min(GridHeight, y0 + EntityDigest.ChunkSize);
        }
    }

    public enum CellTier : byte { Viewport = 0, ViewedWorld = 1, OtherWorld = 2 }

    /// <summary>
    /// Token bucket in bytes: refills at <see cref="RatePerSecond"/> up to <see cref="Capacity"/>. A send may
    /// overdraw it (one chunk's worth); the debt is paid back before anything else goes out.
    /// </summary>
    public sealed class ByteBudget
    {
        public double RatePerSecond { get; private set; }
        public double Capacity { get; private set; }
        public double Available { get; private set; }
        public long Spent { get; private set; }
        private double _last;

        public ByteBudget(double ratePerSecond, double burstSeconds, double now)
        {
            SetRate(ratePerSecond, burstSeconds);
            Available = Capacity;
            _last = now;
        }

        public void SetRate(double ratePerSecond, double burstSeconds)
        {
            RatePerSecond = Math.Max(1.0, ratePerSecond);
            Capacity = Math.Max(1.0, RatePerSecond * Math.Max(0.05, burstSeconds));
            if (Available > Capacity) Available = Capacity;
        }

        public void Refill(double now)
        {
            double dt = now - _last;
            _last = now;
            if (dt <= 0) return;
            Available = Math.Min(Capacity, Available + dt * RatePerSecond);
        }

        public bool CanSpend => Available > 0;

        public void Spend(int bytes)
        {
            if (bytes <= 0) return;
            Available -= bytes;
            Spent += bytes;
        }
    }

    public struct CellTickResult
    {
        public int Chunks;
        public int Bytes;
        public int Tier0, Tier1, Tier2;
        /// <summary>A tier still had due chunks when the budget or the chunk cap stopped this tick.</summary>
        public bool Starved0, Starved1, Starved2;
    }

    /// <summary>
    /// Per client: which chunks to scan next. Chunks in the client's viewport (tier 0) come first, then the
    /// rest of the world it views (tier 1), then every other world (tier 2); inside a tier the chunk that has
    /// waited longest goes first (a round-robin cursor over chunks with one interval). Scans stop when the
    /// byte budget or the chunk cap runs out, but tiers 1 and 2 may each overdraw the budget by one chunk every
    /// <see cref="MinProgressSeconds"/>, so nothing starves and the overdraft stays bounded (two chunks a second).
    /// When tiers 1-2 fall behind, their intervals stretch (x1.5 per starved second, up to
    /// <see cref="MaxMultiplier"/>) and come back (/1.5 after three calm seconds): the adaptive back-off.
    /// Tier 0 is never stretched; only the budget delays it.
    /// </summary>
    public sealed class CellChunkScheduler
    {
        private readonly ChunkWorldMap _map;
        private readonly double[] _nextDue;
        private readonly CellTier[] _tier;
        private readonly List<int>[] _lists = { new List<int>(), new List<int>(), new List<int>() };
        private readonly int[] _cursor = new int[3];
        private readonly double[] _lastForced = { double.NegativeInfinity, double.NegativeInfinity, double.NegativeInfinity };
        private int _vx0 = 0, _vy0 = 0, _vx1 = -1, _vy1 = -1, _vWorld = int.MinValue;
        private bool _initialized;
        private double _windowStart;
        private bool _windowStarved;
        private int _calmWindows;

        public double MaxMultiplier { get; set; } = 8.0;
        public double MinProgressSeconds { get; set; } = 1.0;
        public double LowerTierMultiplier { get; private set; } = 1.0;

        public CellChunkScheduler(ChunkWorldMap map, double now)
        {
            _map = map ?? throw new ArgumentNullException(nameof(map));
            _nextDue = new double[map.Count];
            _tier = new CellTier[map.Count];
            for (int i = 0; i < map.Count; i++) _nextDue[i] = now;
            _windowStart = now;
        }

        public int CountInTier(CellTier tier) => _lists[(int)tier].Count;

        public CellTier TierOf(int chunk) => _tier[chunk];

        public double NextDue(int chunk) => _nextDue[chunk];

        /// <summary>The chunk map changed: the next <see cref="SetView"/> rebuilds the tiers even for the same view.</summary>
        public void InvalidateView() => _vWorld = int.MinValue + 1;

        /// <summary>Marks every chunk belonging to <paramref name="worldId"/> due immediately so unfrozen worlds catch up on the next tick.</summary>
        public void MarkWorldDueNow(int worldId, double now)
        {
            if (worldId < 0) return;
            for (int chunk = 0; chunk < _map.Count; chunk++)
            {
                if (_map.Contains(chunk, worldId) && _nextDue[chunk] > now)
                    _nextDue[chunk] = now;
            }
        }

        /// <summary>
        /// Phase 1 Sim-Edge: the native step just finished (Grid points at the new frame), so every chunk of
        /// <paramref name="tier"/> is due now; the next <see cref="Run"/> scans them in this frame. Returns the tier's chunk count.
        /// </summary>
        public int MarkTierDueNow(CellTier tier, double now)
        {
            var list = _lists[(int)tier];
            for (int i = 0; i < list.Count; i++)
            {
                int chunk = list[i];
                if (_nextDue[chunk] > now)
                    _nextDue[chunk] = now;
            }
            return list.Count;
        }

        /// <summary>
        /// Sets the client's interest: the inclusive chunk rectangle of its viewport (x1 &lt; x0 for none) and its
        /// active world (negative = unknown; then the viewport alone is tier 0 and everything else tier 2).
        /// A chunk that moves to a better tier is due at once. Returns true when the tiers were rebuilt.
        /// </summary>
        public bool SetView(int chunkX0, int chunkY0, int chunkX1, int chunkY1, int activeWorld, double now)
        {
            if (_initialized && chunkX0 == _vx0 && chunkY0 == _vy0 && chunkX1 == _vx1 && chunkY1 == _vy1 && activeWorld == _vWorld)
                return false;
            _vx0 = chunkX0; _vy0 = chunkY0; _vx1 = chunkX1; _vy1 = chunkY1; _vWorld = activeWorld;
            // Each tier's cursor resumes at the same chunk id, so a panning camera does not restart the walk.
            var resume = new int[3];
            for (int t = 0; t < 3; t++)
            {
                var old = _lists[t];
                resume[t] = old.Count > 0 && _cursor[t] < old.Count ? old[_cursor[t]] : 0;
                old.Clear();
            }
            for (int chunk = 0; chunk < _map.Count; chunk++)
            {
                int cx = chunk % _map.ChunksPerRow, cy = chunk / _map.ChunksPerRow;
                bool inView = cx >= chunkX0 && cx <= chunkX1 && cy >= chunkY0 && cy <= chunkY1;
                bool inWorld = activeWorld >= 0 && _map.Contains(chunk, activeWorld);
                CellTier tier = inView && (inWorld || activeWorld < 0) ? CellTier.Viewport
                    : inWorld ? CellTier.ViewedWorld : CellTier.OtherWorld;
                if (_initialized && tier < _tier[chunk] && _nextDue[chunk] > now)
                    _nextDue[chunk] = now;
                _tier[chunk] = tier;
                _lists[(int)tier].Add(chunk);
            }
            for (int t = 0; t < 3; t++)
            {
                int index = _lists[t].BinarySearch(resume[t]);
                _cursor[t] = index >= 0 ? index : ~index;
            }
            _initialized = true;
            return true;
        }

        /// <summary>
        /// Scans what is due now. <paramref name="intervals"/> are the three tier intervals in seconds (before the
        /// back-off); <paramref name="scan"/> scans one chunk and returns the bytes it queued for this client.
        /// Optional <paramref name="isChunkPaused"/> skips frozen-world chunks without charging chunk budget or advancing their due timer.
        /// </summary>
        public CellTickResult Run(double now, double[] intervals, ByteBudget budget, int maxChunks, Func<int, int> scan, Func<int, bool>? isChunkPaused = null)
        {
            if (intervals == null || intervals.Length < 3) throw new ArgumentException("three tier intervals", nameof(intervals));
            var result = new CellTickResult();
            budget.Refill(now);
            for (int t = 0; t < 3; t++)
            {
                var list = _lists[t];
                if (list.Count == 0) continue;
                double interval = Math.Max(0.01, intervals[t]) * (t == 0 ? 1.0 : LowerTierMultiplier);
                bool forced = false, starved = false;
                int visited = 0;
                while (visited < list.Count)
                {
                    if (_cursor[t] >= list.Count) _cursor[t] = 0;
                    int chunk = list[_cursor[t]];
                    if (isChunkPaused != null && isChunkPaused(chunk)) { _cursor[t]++; visited++; continue; }
                    if (_nextDue[chunk] > now) { _cursor[t]++; visited++; continue; }
                    if (result.Chunks >= maxChunks) { starved = true; break; }
                    if (!budget.CanSpend)
                    {
                        if (t == 0 || forced || now - _lastForced[t] < MinProgressSeconds) { starved = true; break; }
                        forced = true;
                        _lastForced[t] = now;
                    }
                    int bytes = Math.Max(0, scan(chunk));
                    budget.Spend(bytes);
                    _nextDue[chunk] = now + interval;
                    result.Chunks++;
                    result.Bytes += bytes;
                    if (t == 0) result.Tier0++; else if (t == 1) result.Tier1++; else result.Tier2++;
                    _cursor[t]++;
                    visited++;
                }
                if (t == 0) result.Starved0 = starved; else if (t == 1) result.Starved1 = starved; else result.Starved2 = starved;
            }
            UpdateBackoff(now, result.Starved1 || result.Starved2);
            return result;
        }

        private void UpdateBackoff(double now, bool starved)
        {
            _windowStarved |= starved;
            if (now - _windowStart < 1.0) return;
            if (_windowStarved)
            {
                LowerTierMultiplier = Math.Min(MaxMultiplier, LowerTierMultiplier * 1.5);
                _calmWindows = 0;
            }
            else if (++_calmWindows >= 3)
            {
                LowerTierMultiplier = Math.Max(1.0, LowerTierMultiplier / 1.5);
                _calmWindows = 0;
            }
            _windowStarved = false;
            _windowStart = now;
        }
    }
}
