using System;
using System.Collections.Generic;
using System.Globalization;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// The M5 high-tick switches from <see cref="ServerSettings"/>, clamped, plus the TestHarness "synccfg" setter.
    /// Read live every tick, so a harness run can switch between the old and the new behaviour without a rebuild.
    /// </summary>
    internal static class HighTickSettings
    {
        private static ServerSettings Server => Configuration.Instance?.Host?.Server;

        public static bool DupeWorldInterest => Server?.DupeWorldInterest ?? false;

        public static float DupeOffWorldHz => Mathf.Clamp(Server?.DupeOffWorldHz ?? 4f, 0.2f, 30f);

        /// <summary>Off-world interval of duplicant state other than the transform (vitals).</summary>
        public const float DupeOffWorldSlowSeconds = 5f;

        public static bool CellInterestSync => Server?.CellInterestSync ?? false;

        public static double[] CellIntervals(double[] into)
        {
            var s = Server;
            into[0] = Mathf.Clamp(s?.CellViewportIntervalMs ?? 250, 50, 10000) / 1000.0;
            into[1] = Mathf.Clamp(s?.CellViewedWorldIntervalMs ?? 500, 50, 30000) / 1000.0;
            into[2] = Mathf.Clamp(s?.CellOtherWorldIntervalMs ?? 5000, 100, 600000) / 1000.0;
            return into;
        }

        public static int CellBudgetBytesPerSecond => Mathf.Clamp(Server?.CellBudgetBytesPerSecond ?? 48 * 1024, 1024, 16 * 1024 * 1024);

        public static CellDeltaThresholds CellThresholds => new CellDeltaThresholds
        {
            MassKg = 0.01f,
            MassRelative = Mathf.Clamp(Server?.CellMassRelativeThreshold ?? 0f, 0f, 0.5f),
            TemperatureK = Mathf.Max(0f, Server?.CellTemperatureThresholdK ?? 0f),
        };

        public static Dictionary<string, object> Describe()
        {
            var s = Server;
            return new Dictionary<string, object>
            {
                ["dupeWorldInterest"] = DupeWorldInterest,
                ["dupeOffWorldHz"] = DupeOffWorldHz,
                ["cellInterestSync"] = CellInterestSync,
                ["cellViewportIntervalMs"] = s?.CellViewportIntervalMs ?? 0,
                ["cellViewedWorldIntervalMs"] = s?.CellViewedWorldIntervalMs ?? 0,
                ["cellOtherWorldIntervalMs"] = s?.CellOtherWorldIntervalMs ?? 0,
                ["cellBudgetBytesPerSecond"] = CellBudgetBytesPerSecond,
                ["cellTemperatureThresholdK"] = s?.CellTemperatureThresholdK ?? 0f,
                ["cellMassRelativeThreshold"] = s?.CellMassRelativeThreshold ?? 0f,
                ["serverTickRate"] = s?.TickRate.ToString() ?? "",
            };
        }

        public static string DescribeLine()
        {
            var parts = new List<string>();
            foreach (var kv in Describe())
                parts.Add(kv.Key + "=" + Convert.ToString(kv.Value, CultureInfo.InvariantCulture));
            return string.Join(" ", parts);
        }

        /// <summary>
        /// "synccfg key=value ..." (not saved to the config file). Keys: dupeInterest, dupeHz, cellInterest,
        /// viewportMs, worldMs, otherMs, budget (bytes/s), tempK, massRel, legacy (all M5 switches off) and m5 (all on, defaults).
        /// </summary>
        public static string Apply(string[] args, int start)
        {
            var s = Server;
            if (s == null) return "no configuration";
            for (int i = start; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg == "legacy")
                {
                    s.DupeWorldInterest = false;
                    s.CellInterestSync = false;
                    continue;
                }
                if (arg == "m5")
                {
                    var d = new ServerSettings();
                    s.DupeWorldInterest = d.DupeWorldInterest;
                    s.DupeOffWorldHz = d.DupeOffWorldHz;
                    s.CellInterestSync = d.CellInterestSync;
                    s.CellViewportIntervalMs = d.CellViewportIntervalMs;
                    s.CellViewedWorldIntervalMs = d.CellViewedWorldIntervalMs;
                    s.CellOtherWorldIntervalMs = d.CellOtherWorldIntervalMs;
                    s.CellBudgetBytesPerSecond = d.CellBudgetBytesPerSecond;
                    s.CellTemperatureThresholdK = d.CellTemperatureThresholdK;
                    s.CellMassRelativeThreshold = d.CellMassRelativeThreshold;
                    continue;
                }
                int eq = arg.IndexOf('=');
                if (eq <= 0) return $"bad argument '{arg}' (key=value, legacy or m5)";
                string key = arg.Substring(0, eq).ToLowerInvariant();
                string value = arg.Substring(eq + 1);
                bool flag = value == "1" || value.Equals("true", StringComparison.OrdinalIgnoreCase) || value.Equals("on", StringComparison.OrdinalIgnoreCase);
                float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float number);
                switch (key)
                {
                    case "dupeinterest": s.DupeWorldInterest = flag; break;
                    case "dupehz": s.DupeOffWorldHz = number; break;
                    case "cellinterest": s.CellInterestSync = flag; break;
                    case "viewportms": s.CellViewportIntervalMs = (int)number; break;
                    case "worldms": s.CellViewedWorldIntervalMs = (int)number; break;
                    case "otherms": s.CellOtherWorldIntervalMs = (int)number; break;
                    case "budget": s.CellBudgetBytesPerSecond = (int)number; break;
                    case "tempk": s.CellTemperatureThresholdK = number; break;
                    case "massrel": s.CellMassRelativeThreshold = number; break;
                    default: return $"unknown key '{key}'";
                }
            }
            return DescribeLine();
        }
    }
}
