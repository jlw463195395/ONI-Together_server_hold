using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Shared.ServerMode
{
    /// <summary>Auto-checkpoint cadence for multiplayer Quick SL.</summary>
    public enum QuickCheckpointInterval
    {
        Off = 0,
        CycleQuarter = 1,
        CycleHalf = 2,
        CycleFull = 3,
        Real3Min = 4,
        Real5Min = 5,
    }

    public enum QuickCheckpointKind
    {
        Auto = 0,
        Manual = 1,
        PreReload = 2,
    }

    public sealed class QuickCheckpointMeta
    {
        public string FileName { get; set; } = string.Empty;
        public string FullPath { get; set; } = string.Empty;
        public QuickCheckpointKind Kind { get; set; }
        public System.DateTime TimestampLocal { get; set; }
        public int Cycle { get; set; }
        public int CyclePercent { get; set; }
        public long FileSizeBytes { get; set; }
    }

    /// <summary>
    /// Pure filename, retention and interval rules for Quick SL checkpoints.
    /// Format: cp_&lt;auto|manual|presl&gt;_&lt;yyyyMMdd_HHmmss&gt;_c&lt;cycle4&gt;_p&lt;pct2&gt;.sav
    /// </summary>
    public static class QuickCheckpointRules
    {
        public const float CycleLengthSeconds = 600f;
        public const int DefaultMaxAuto = 8;
        public const int DefaultMaxManual = 8;
        public const int DefaultMaxPreReload = 4;
        public const string SubFolderName = "oni_together_checkpoints";

        public static string KindToken(QuickCheckpointKind kind) => kind switch
        {
            QuickCheckpointKind.Manual => "manual",
            QuickCheckpointKind.PreReload => "presl",
            _ => "auto",
        };

        public static string FormatFileName(QuickCheckpointKind kind, System.DateTime timestampLocal, int cycle, int cyclePercent)
        {
            int c = Math.Max(1, cycle);
            int p = Math.Max(0, Math.Min(99, cyclePercent));
            return string.Format(
                CultureInfo.InvariantCulture,
                "cp_{0}_{1:yyyyMMdd_HHmmss}_c{2:D4}_p{3:D2}.sav",
                KindToken(kind),
                timestampLocal,
                c,
                p);
        }

        public static bool TryParseFileName(string fileName, out QuickCheckpointMeta? meta)
        {
            meta = null;
            if (string.IsNullOrWhiteSpace(fileName))
                return false;
            string name = fileName.Trim();
            if (!name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase))
                return false;

            string stem = name.Substring(0, name.Length - 4);
            string[] parts = stem.Split('_');
            // cp, kind, yyyyMMdd, HHmmss, cXXXX, pXX
            if (parts.Length != 6 || !string.Equals(parts[0], "cp", StringComparison.OrdinalIgnoreCase))
                return false;

            QuickCheckpointKind kind;
            switch (parts[1].ToLowerInvariant())
            {
                case "auto": kind = QuickCheckpointKind.Auto; break;
                case "manual": kind = QuickCheckpointKind.Manual; break;
                case "presl": kind = QuickCheckpointKind.PreReload; break;
                default: return false;
            }

            if (!System.DateTime.TryParseExact(parts[2] + "_" + parts[3], "yyyyMMdd_HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var ts))
                return false;

            if (parts[4].Length < 2 || (parts[4][0] != 'c' && parts[4][0] != 'C'))
                return false;
            if (!int.TryParse(parts[4].Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out int cycle) || cycle < 1)
                return false;

            if (parts[5].Length < 2 || (parts[5][0] != 'p' && parts[5][0] != 'P'))
                return false;
            if (!int.TryParse(parts[5].Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out int pct) || pct < 0 || pct > 99)
                return false;

            meta = new QuickCheckpointMeta
            {
                FileName = name,
                Kind = kind,
                TimestampLocal = ts,
                Cycle = cycle,
                CyclePercent = pct,
            };
            return true;
        }

        /// <summary>
        /// Sorts newest first (by timestamp, then cycle, then percent, then filename) and returns
        /// entries that exceed the per-kind rolling retention caps.
        /// </summary>
        public static List<QuickCheckpointMeta> SelectToPrune(
            IEnumerable<QuickCheckpointMeta> entries,
            int maxAuto = DefaultMaxAuto,
            int maxManual = DefaultMaxManual,
            int maxPreReload = DefaultMaxPreReload)
        {
            var prune = new List<QuickCheckpointMeta>();
            if (entries == null)
                return prune;

            int capAuto = Math.Max(1, maxAuto);
            int capManual = Math.Max(1, maxManual);
            int capPre = Math.Max(1, maxPreReload);

            var sorted = SortNewestFirst(entries);
            int seenAuto = 0, seenManual = 0, seenPre = 0;
            foreach (var item in sorted)
            {
                switch (item.Kind)
                {
                    case QuickCheckpointKind.Auto:
                        if (++seenAuto > capAuto) prune.Add(item);
                        break;
                    case QuickCheckpointKind.Manual:
                        if (++seenManual > capManual) prune.Add(item);
                        break;
                    case QuickCheckpointKind.PreReload:
                        if (++seenPre > capPre) prune.Add(item);
                        break;
                }
            }
            return prune;
        }

        public static List<QuickCheckpointMeta> SortNewestFirst(IEnumerable<QuickCheckpointMeta> entries)
        {
            if (entries == null)
                return new List<QuickCheckpointMeta>();
            return entries
                .OrderByDescending(e => e.TimestampLocal)
                .ThenByDescending(e => e.Cycle)
                .ThenByDescending(e => e.CyclePercent)
                .ThenByDescending(e => e.FileName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        public static QuickCheckpointInterval NextInterval(QuickCheckpointInterval current) => current switch
        {
            QuickCheckpointInterval.CycleHalf => QuickCheckpointInterval.CycleQuarter,
            QuickCheckpointInterval.CycleQuarter => QuickCheckpointInterval.CycleFull,
            QuickCheckpointInterval.CycleFull => QuickCheckpointInterval.Real3Min,
            QuickCheckpointInterval.Real3Min => QuickCheckpointInterval.Real5Min,
            QuickCheckpointInterval.Real5Min => QuickCheckpointInterval.Off,
            _ => QuickCheckpointInterval.CycleHalf,
        };

        public static bool TryParseInterval(string? raw, out QuickCheckpointInterval value)
        {
            value = QuickCheckpointInterval.CycleHalf;
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            switch (raw!.Trim().ToLowerInvariant())
            {
                case "off":
                case "0":
                case "none":
                    value = QuickCheckpointInterval.Off;
                    return true;
                case "quarter":
                case "0.25":
                case "cyclequarter":
                    value = QuickCheckpointInterval.CycleQuarter;
                    return true;
                case "half":
                case "0.5":
                case "cyclehalf":
                    value = QuickCheckpointInterval.CycleHalf;
                    return true;
                case "full":
                case "1":
                case "1.0":
                case "cyclefull":
                    value = QuickCheckpointInterval.CycleFull;
                    return true;
                case "3m":
                case "3min":
                case "real3min":
                    value = QuickCheckpointInterval.Real3Min;
                    return true;
                case "5m":
                case "5min":
                case "real5min":
                    value = QuickCheckpointInterval.Real5Min;
                    return true;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Decides when the next automatic Quick SL checkpoint is due. Never triggers while paused.
    /// </summary>
    public sealed class QuickCheckpointScheduler
    {
        private bool _initialized;
        private float _lastGameTimeSec;
        private float _unpausedRealSec;

        public void Reset(float currentGameTimeSec)
        {
            _initialized = true;
            _lastGameTimeSec = Math.Max(0f, currentGameTimeSec);
            _unpausedRealSec = 0f;
        }

        public void Clear()
        {
            _initialized = false;
            _lastGameTimeSec = 0f;
            _unpausedRealSec = 0f;
        }

        public bool ShouldAutoSave(QuickCheckpointInterval interval, float gameTimeSec, float unscaledDeltaSec, bool isPaused)
        {
            if (interval == QuickCheckpointInterval.Off)
                return false;

            float safeGameTime = Math.Max(0f, gameTimeSec);
            if (!_initialized)
            {
                Reset(safeGameTime);
                return false;
            }

            // World reloaded to an earlier time: re-anchor cleanly.
            if (safeGameTime + 1f < _lastGameTimeSec)
            {
                Reset(safeGameTime);
                return false;
            }

            if (isPaused)
                return false;

            float safeDelta = unscaledDeltaSec > 0f ? Math.Min(unscaledDeltaSec, 10f) : 0f;
            _unpausedRealSec += safeDelta;

            switch (interval)
            {
                case QuickCheckpointInterval.CycleQuarter:
                    return CheckGameThreshold(safeGameTime, QuickCheckpointRules.CycleLengthSeconds * 0.25f);
                case QuickCheckpointInterval.CycleHalf:
                    return CheckGameThreshold(safeGameTime, QuickCheckpointRules.CycleLengthSeconds * 0.50f);
                case QuickCheckpointInterval.CycleFull:
                    return CheckGameThreshold(safeGameTime, QuickCheckpointRules.CycleLengthSeconds);
                case QuickCheckpointInterval.Real3Min:
                    return CheckRealThreshold(safeGameTime, 180f);
                case QuickCheckpointInterval.Real5Min:
                    return CheckRealThreshold(safeGameTime, 300f);
                default:
                    return false;
            }
        }

        private bool CheckGameThreshold(float currentGameTime, float thresholdSec)
        {
            if (currentGameTime - _lastGameTimeSec < thresholdSec)
                return false;
            _lastGameTimeSec = currentGameTime;
            _unpausedRealSec = 0f;
            return true;
        }

        private bool CheckRealThreshold(float currentGameTime, float thresholdSec)
        {
            if (_unpausedRealSec < thresholdSec)
                return false;
            _lastGameTimeSec = currentGameTime;
            _unpausedRealSec = 0f;
            return true;
        }
    }
}
