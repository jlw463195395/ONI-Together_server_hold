using System;
using System.Collections.Generic;
using Shared.Sync;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Slice 3a, host: the hot-cell set (<see cref="HotCellSet"/>) and its promotion sources. Patches report doors
    /// (Critical), accepted dig / build / deconstruct / mop commands, running pumps and vents, falling-water landings
    /// (Hot), sensor sample cells (Fine); the cell scan reports element jumps (Hot). <see cref="CellDeltaSyncer"/> scans the
    /// hot cells inside each client's viewport first on every native step (the hot lane, at most a quarter of the client's
    /// cell budget) and with the class's finer thresholds. Off with "synccfg hotcell=0"; the wire format is unchanged.
    /// </summary>
    internal static class HotCells
    {
        private static HotCellSet _set;
        private static readonly long[] BySource = new long[16];
        private static long _stateSkippedFull;
        private static readonly int[] ClassCounts = new int[4];
        private static long _skippedNoSet;

        /// <summary>Host with per-player cell shadows (CellInterestSync) and the switch on.</summary>
        public static bool Enabled => HighTickSettings.CellHotLane && MultiplayerSession.IsHost && HighTickSettings.CellInterestSync;

        /// <summary>The host's native step (5 per game second at any speed): hot deadlines count in steps.</summary>
        public static uint Step => SimEdge.HostStep;

        /// <summary>The set for the current grid, created or resized on demand (null without a grid).</summary>
        public static HotCellSet Set
        {
            get
            {
                int count = Grid.CellCount, width = Grid.WidthInCells;
                if (count <= 0 || width <= 0 || count % width != 0)
                    return null;
                if (_set == null)
                    _set = new HotCellSet(count, width);
                else if (_set.CellCount != count || _set.GridWidth != width)
                    _set.Resize(count, width);
                return _set;
            }
        }

        /// <summary>Promotes the square of <paramref name="radius"/> around <paramref name="cell"/>. Host only, never throws.</summary>
        public static void Promote(int cell, int radius, HotClass cls, uint steps, HotSource source)
        {
            if (!Enabled) return;
            var set = Set;
            if (set == null) { _skippedNoSet++; return; }
            BySource[(int)source]++;
            if (radius <= 0) set.Promote(cell, cls, Step, steps);
            else set.PromoteRadius(cell, radius, cls, Step, steps);
        }

        /// <summary>Promotes every cell of <paramref name="cells"/> (and its ring of <paramref name="radius"/>).</summary>
        public static void PromoteCells(IList<int> cells, int radius, HotClass cls, uint steps, HotSource source)
        {
            if (!Enabled || cells == null) return;
            var set = Set;
            if (set == null) { _skippedNoSet++; return; }
            BySource[(int)source]++;
            uint step = Step;
            for (int i = 0; i < cells.Count; i++)
            {
                if (radius <= 0) set.Promote(cells[i], cls, step, steps);
                else set.PromoteRadius(cells[i], radius, cls, step, steps);
            }
        }

        /// <summary>
        /// The cell scan found a viewport cell in the Fine state (thin fluid, near a phase change): Fine for a renewal period.
        /// Low priority: a cell not yet in the set only enters while the ring is under three quarters full, so a large thin-gas
        /// area never evicts door or pump cells. The caller (the scan) has checked <see cref="Enabled"/>.
        /// </summary>
        public static void PromoteState(int cell)
        {
            var set = _set;
            if (set == null) return;
            uint step = Step;
            if (set.ClassOf(cell, step) == HotClass.Normal && set.Count >= set.Capacity * 3 / 4)
            {
                _stateSkippedFull++;
                return;
            }
            BySource[(int)HotSource.FineState]++;
            set.Promote(cell, HotClass.Fine, step, HotCellThresholds.RenewedSteps);
        }

        /// <summary>Host, after each native step (CellDeltaSyncer.OnSimEdge): reclaims expired entries.</summary>
        public static void OnSimEdge()
        {
            if (_set == null || _set.Count == 0) return;
            _set.Expire(Step, 4096);
        }

        public static void ResetOnLevelLoad()
        {
            _set?.Clear();
            _set?.ResetCounters();
            Array.Clear(BySource, 0, BySource.Length);
            _skippedNoSet = _stateSkippedFull = 0;
        }

        public static void ResetCounters()
        {
            _set?.ResetCounters();
            Array.Clear(BySource, 0, BySource.Length);
            _skippedNoSet = _stateSkippedFull = 0;
        }

        /// <summary>TestHarness "hotcell": the summary line, or "hotcell promote CELL hot|fine|critical [STEPS] [RADIUS]" (host).</summary>
        public static string Execute(string[] a)
        {
            if (a.Length >= 4 && a[1] == "promote")
            {
                if (!int.TryParse(a[2], out int cell) || !Grid.IsValidCell(cell)) return "hotcell promote: bad cell";
                HotClass cls;
                switch (a[3])
                {
                    case "hot": cls = HotClass.Hot; break;
                    case "fine": cls = HotClass.Fine; break;
                    case "critical": cls = HotClass.Critical; break;
                    default: return "hotcell promote: class hot|fine|critical";
                }
                uint steps = a.Length > 4 && uint.TryParse(a[4], out uint st) ? st : HotCellThresholds.HotSteps;
                int radius = a.Length > 5 && int.TryParse(a[5], out int r) ? r : 0;
                if (!Enabled) return "hotcell promote: off (host only, synccfg hotcell=1, cell interest sync)";
                Promote(cell, radius, cls, steps, HotSource.Test);
            }
            var d = Describe();
            var active = (int[])d["active"];
            var src = (Dictionary<string, object>)d["bySource"];
            var parts = new List<string>();
            foreach (var kv in src) parts.Add(kv.Key + "=" + kv.Value);
            return $"hotcell enabled={d["enabled"]} inSet={d["inSet"]} hot={active[0]} fine={active[1]} critical={active[2]} "
                + $"promotions={d["promotions"]} added={d["added"]} evicted={d["evicted"]} expired={d["expired"]} step={Step} sources: {string.Join(" ", parts)}";
        }

        public static Dictionary<string, object> Describe()
        {
            var set = _set;
            if (set != null) set.CountByClass(Step, ClassCounts);
            else Array.Clear(ClassCounts, 0, ClassCounts.Length);
            var sources = new Dictionary<string, object>();
            foreach (HotSource s in Enum.GetValues(typeof(HotSource)))
                sources[s.ToString()] = BySource[(int)s];
            return new Dictionary<string, object>
            {
                ["enabled"] = Enabled,
                ["inSet"] = set?.Count ?? 0,
                ["capacity"] = set?.Capacity ?? HotCellSet.DefaultCapacity,
                ["active"] = new[] { ClassCounts[1], ClassCounts[2], ClassCounts[3] }, // hot, fine, critical
                ["promotions"] = set?.Promotions ?? 0,
                ["added"] = set?.Added ?? 0,
                ["renewed"] = set?.Renewed ?? 0,
                ["evicted"] = set?.Evicted ?? 0,
                ["expired"] = set?.Expired ?? 0,
                ["bySource"] = sources,
                ["skippedNoGrid"] = _skippedNoSet,
                ["stateSkippedFull"] = _stateSkippedFull,
            };
        }
    }
}
