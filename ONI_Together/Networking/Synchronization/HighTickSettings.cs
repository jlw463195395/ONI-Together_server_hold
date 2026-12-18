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
        public const int DedicatedCellViewportIntervalMs = 100;
        public const int DedicatedCellViewedWorldIntervalMs = 350;
        // perf/net M5 (audit B-F3): 48 KiB/s per client, now charged at the real per-update cost (it was 192 KiB/s of
        // 14 B estimates, ~95 KB/s real, spent mostly on float jitter of gas cells).
        public const int DedicatedCellBudgetBytesPerSecond = 48 * 1024;
        /// <summary>perf/net M5 defaults: a 2 % relative mass floor and 2 K, replacing the old 0.2 % / 1 K that let
        /// diffusion jitter through. Configs still holding the old defaults get the new ones; a live synccfg wins.</summary>
        public const float DefaultCellMassRelativeThreshold = 0.02f;
        public const float DefaultCellTemperatureThresholdK = 2f;
        private const float LegacyCellMassRelativeThreshold = 0.002f;
        private const float LegacyCellTemperatureThresholdK = 1f;
        public const float DedicatedDupeOffWorldHz = 3f;
        public const double DedicatedConduitSyncIntervalSeconds = 0.5;
        public const double ListenConduitSyncIntervalSeconds = 1.5;
        public const double DedicatedAnimTickIntervalSeconds = 0.05;
        public const double ListenAnimTickIntervalSeconds = 0.2;
        public const float DedicatedClockSyncIntervalSeconds = 0.2f;
        public const float ListenClockSyncIntervalSeconds = 0.5f;
        public const float HighTickCursorSendIntervalSeconds = 1f / 30f;

        private static readonly HashSet<string> LiveOverrides = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        private static ServerSettings Server => Configuration.Instance?.Host?.Server;

        public static bool UseDedicatedHighTickProfile => MultiplayerSession.IsDedicatedServer;

        public static bool DupeWorldInterest => Server?.DupeWorldInterest ?? false;

        public static float DupeOffWorldHz
        {
            get
            {
                float configured = Server?.DupeOffWorldHz ?? 4f;
                if (UseDedicatedHighTickProfile && !LiveOverrides.Contains("dupehz") && Mathf.Approximately(configured, 4f))
                    configured = DedicatedDupeOffWorldHz;
                return Mathf.Clamp(configured, 0.2f, 30f);
            }
        }

        /// <summary>Off-world interval of duplicant state other than the transform (vitals).</summary>
        public const float DupeOffWorldSlowSeconds = 5f;

        public static bool CellInterestSync => Server?.CellInterestSync ?? false;

        public static int EffectiveCellViewportIntervalMs
        {
            get
            {
                int configured = Server?.CellViewportIntervalMs ?? 250;
                if (UseDedicatedHighTickProfile && !LiveOverrides.Contains("viewportms") && configured == 250)
                    configured = DedicatedCellViewportIntervalMs;
                return Mathf.Clamp(configured, 50, 10000);
            }
        }

        public static int EffectiveCellViewedWorldIntervalMs
        {
            get
            {
                int configured = Server?.CellViewedWorldIntervalMs ?? 500;
                if (UseDedicatedHighTickProfile && !LiveOverrides.Contains("worldms") && configured == 500)
                    configured = DedicatedCellViewedWorldIntervalMs;
                return Mathf.Clamp(configured, 50, 30000);
            }
        }

        public static int EffectiveCellOtherWorldIntervalMs => Mathf.Clamp(Server?.CellOtherWorldIntervalMs ?? 5000, 100, 600000);

        public static double[] CellIntervals(double[] into)
        {
            into[0] = EffectiveCellViewportIntervalMs / 1000.0;
            into[1] = EffectiveCellViewedWorldIntervalMs / 1000.0;
            into[2] = EffectiveCellOtherWorldIntervalMs / 1000.0;
            return into;
        }

        public static int CellBudgetBytesPerSecond
        {
            get
            {
                int configured = Server?.CellBudgetBytesPerSecond ?? 48 * 1024;
                if (UseDedicatedHighTickProfile && !LiveOverrides.Contains("budget") && configured == 48 * 1024)
                    configured = DedicatedCellBudgetBytesPerSecond;
                return Mathf.Clamp(configured, 1024, 16 * 1024 * 1024);
            }
        }

        /// <summary>
        /// Host, dedicated high-tick profile: the per-client cell budget follows the game speed (48 / 72 / 96 KiB/s at
        /// 1x / 2x / 3x, <see cref="SimEdgeRules.SpeedScaledCellBudget"/>). Off ("synccfg budgetspeed=0") = the flat budget.
        /// </summary>
        public static bool CellBudgetSpeedScale = true;

        /// <summary>
        /// The governor's base budget per client at <paramref name="speedIndex"/> (0 = 1x). Scaled only on a dedicated
        /// server with the default budget; an explicit budget (a config value other than 48 KiB/s, or a live
        /// "synccfg budget=") and listen hosts, whose upload is a player's home line, stay flat. The total upload cap and
        /// AdaptiveBandwidthGovernor still bound the result (CellDeltaSyncer.TickPlayers).
        /// </summary>
        public static int CellBudgetForSpeed(int speedIndex)
        {
            int flat = CellBudgetBytesPerSecond;
            if (!CellBudgetSpeedScales) return flat;
            return Mathf.Clamp(SimEdgeRules.SpeedScaledCellBudget(flat, speedIndex), 1024, 16 * 1024 * 1024);
        }

        private static bool CellBudgetSpeedScales =>
            CellBudgetSpeedScale && UseDedicatedHighTickProfile && !LiveOverrides.Contains("budget")
            && (Server?.CellBudgetBytesPerSecond ?? 48 * 1024) == 48 * 1024;

        /// <summary>The host's game speed index (0 = 1x, 1 = 2x, 2 = 3x); 0 before the speed screen exists.</summary>
        public static int CurrentSpeedIndex => SpeedControlScreen.Instance != null ? SpeedControlScreen.Instance.GetSpeed() : 0;

        public static int TotalServerUploadCapBytesPerSecond
        {
            get
            {
                int configured = Server?.TotalServerUploadCapBytesPerSecond ?? AdaptiveBandwidthGovernor.DefaultServerUploadCapBytesPerSecond;
                if (UseDedicatedHighTickProfile && !LiveOverrides.Contains("uploadcap"))
                    configured = ONI_Together.ServerMode.DedicatedServerConfig.Current.BandwidthCapBytesPerSecTotal;
                return Mathf.Clamp(configured, 32 * 1024, 16 * 1024 * 1024);
            }
        }

        public static double ConduitSyncIntervalSeconds =>
            UseDedicatedHighTickProfile ? DedicatedConduitSyncIntervalSeconds : ListenConduitSyncIntervalSeconds;

        public static double AnimTickIntervalSeconds =>
            UseDedicatedHighTickProfile ? DedicatedAnimTickIntervalSeconds : ListenAnimTickIntervalSeconds;

        public static float ClockSyncIntervalSeconds =>
            UseDedicatedHighTickProfile ? DedicatedClockSyncIntervalSeconds : ListenClockSyncIntervalSeconds;

        // ---- Phase 1 Sim-Edge switches (2026-12-18). Live and not saved: "synccfg simedge=0 conduitedge=0 logictick=0
        // lowmass=0" on the host returns to the protocol 38 behaviour without a rebuild; no wire change either way. ----

        /// <summary>Host: scan the viewport tier on the frame of each native step (CellDeltaSyncer.OnSimEdge).</summary>
        public static bool CellSimEdge = true;
        /// <summary>Host: send gas/liquid pipe contents on the conduit tick (ConduitFlowSyncer.OnHostConduitTick).</summary>
        public static bool ConduitSimEdge = true;
        /// <summary>Host: check automation state after every logic tick (LogicStateSyncer.OnHostLogicTick).</summary>
        public static bool LogicTickSync = true;
        /// <summary>Host: 1 g mass floor for liquids under 1 kg and gases under 0.1 kg (CellDeltaRules.MassFloor).</summary>
        public static bool CellLowMassFloor = true;
        /// <summary>
        /// Host, protocol 39 (Slice 2): element changes and vacuum echoes leave the reliable ch0 for the unreliable cell
        /// stream, and every unreliable cell packet is tracked: a packet the client did not acknowledge within the RTO gets
        /// its still-newest cells resent with their current value (ReliableLatestTracker). Off ("synccfg rl=0"): element
        /// changes on reliable ch0 again and no resends (acknowledgements are still counted).
        /// </summary>
        public static bool CellReliableLatest = true;
        /// <summary>Host test switch ("synccfg droppct=N", 0-90): drops N % of the unreliable cell packets at send time, so
        /// reliable latest can be measured (recovery, loss rate; rl=0 is the control). Never set on a live server.</summary>
        public static int CellDropPercent;
        // ---- Slice 3a: hot cells ----
        /// <summary>
        /// Host, Slice 3a: the hot-cell lane ("synccfg hotcell=0/1", default on). Door cells (Critical), accepted dig / build /
        /// deconstruct / mop targets, running pumps and vents, element jumps and falling-water landings (Hot), thin fluids,
        /// cells near a phase change and sensor cells (Fine) get finer thresholds in the viewport, and the hot cells of each
        /// client's viewport are scanned first on every native step under a quarter of its cell budget (HotCells,
        /// CellDeltaSyncer). No wire change.
        /// </summary>
        public static bool CellHotLane = true;
        // ---- Slice 3c: logic tick bundle ----
        /// <summary>
        /// Host: automation as one LogicTickBundlePacket per frame and client (LogicTickBundleSync); clients freeze their
        /// logic senders and door latches. "synccfg logictickbundle=0/1", live, not saved; a FeatureFlags bit, so the
        /// clients follow the host's value. Off = the Slice 2 behaviour (local logic + LogicStateSyncer's digest sends).
        /// </summary>
        public static bool LogicTickBundle = true;

        // ---- Slice 3b: conduit freeze ----
        /// <summary>
        /// "synccfg conduitfreeze=0/1" (default 1, live). Host: tell clients to freeze their gas/liquid pipes (only while
        /// conduitedge=1, the tick edges re-phase them) and send tick-edge pulses; a change makes every client get the full
        /// view again. Client: its own switch on top of the host's (both must be on). Off resumes the local pipe simulation
        /// from the current contents.
        /// </summary>
        public static bool ConduitFreeze = true;
        /// <summary>Host, "synccfg conduitfine=0/1" (default 1): 0.1 K temperature threshold next to pipe thermo sensors and
        /// thermo regulators / aquatuners (0.5 K elsewhere).</summary>
        public static bool ConduitFineTemperature = true;
        // ---- end Slice 3b ----

        // ---- Slice 4a: client native mirror ----
        /// <summary>
        /// Host: B0 client native mirror ("synccfg nativemirror=0/1", default 1 in this branch, live, not saved; a FeatureFlags
        /// bit, so every client follows the host). Clients send native frames with elapsed 0 and block local sim writes outside
        /// the host's scopes (ClientNativeMirror, ClientSimWriteFilter); the host streams building / item temperatures and the
        /// radiation field at 1 Hz (Slice 4b). Off = the Slice 3 behaviour, no restart.
        /// </summary>
        public static bool NativeMirror = true;

        public static CellDeltaThresholds CellThresholds => new CellDeltaThresholds
        {
            MassKg = 0.01f,
            MassRelative = Mathf.Clamp(EffectiveMassRelative, 0f, 0.5f),
            TemperatureK = Mathf.Max(0f, EffectiveTemperatureK),
            FineMassKg = CellLowMassFloor ? CellDeltaThresholds.DefaultFineMassKg : 0f,
            FineLiquidBelowKg = CellDeltaThresholds.DefaultFineLiquidBelowKg,
            FineGasBelowKg = CellDeltaThresholds.DefaultFineGasBelowKg,
        };

        private static float EffectiveMassRelative
        {
            get
            {
                float configured = Server?.CellMassRelativeThreshold ?? DefaultCellMassRelativeThreshold;
                if (!LiveOverrides.Contains("massrel") && Mathf.Abs(configured - LegacyCellMassRelativeThreshold) < 1e-6f)
                    configured = DefaultCellMassRelativeThreshold;
                return configured;
            }
        }

        private static float EffectiveTemperatureK
        {
            get
            {
                float configured = Server?.CellTemperatureThresholdK ?? DefaultCellTemperatureThresholdK;
                if (!LiveOverrides.Contains("tempk") && Mathf.Abs(configured - LegacyCellTemperatureThresholdK) < 1e-6f)
                    configured = DefaultCellTemperatureThresholdK;
                return configured;
            }
        }

        /// <summary>Chunk resync (CellResyncHost.cs); needs the per-player shadows of CellInterestSync.</summary>
        public static bool CellResync => (Server?.CellResync ?? false) && CellInterestSync;

        public static float CellResyncIntervalSeconds => Mathf.Clamp(Server?.CellResyncIntervalMs ?? 1000, 50, 60000) / 1000f;

        public static int CellResyncBatchSize => Mathf.Clamp(Server?.CellResyncBatchSize ?? 12, 1, 64);

        public static float CellResyncRecheckSeconds => Mathf.Clamp(Server?.CellResyncRecheckMs ?? 5000, 100, 600000) / 1000f;

        public static CellResyncTolerances CellResyncTolerances => new CellResyncTolerances
        {
            MassRelative = Mathf.Clamp(Server?.CellResyncMassTolerance ?? 0.05f, 0f, 10f),
            GasMassRelative = Mathf.Clamp(Server?.CellResyncGasMassTolerance ?? 0.15f, 0f, 10f),
            TemperatureK = Mathf.Max(0f, Server?.CellResyncTemperatureToleranceK ?? 3f),
            Liquids = Server?.CellResyncLiquidElements ?? true,
            Gases = Server?.CellResyncGasElements ?? true,
            Vacuum = Server?.CellResyncVacuum ?? true,
        };

        public static int CellResyncConfirmRounds => Mathf.Clamp(Server?.CellResyncConfirmRounds ?? 2, 1, 10);

        public static float CellResyncCooldownSeconds => Mathf.Clamp(Server?.CellResyncCooldownMs ?? 15000, 0, 3600000) / 1000f;

        public static float CellResyncBudgetShare => Mathf.Clamp(Server?.CellResyncBudgetShare ?? 0.25f, 0.01f, 1f);

        public static bool CellResyncWorldEscalation => Server?.CellResyncWorldEscalation ?? false;

        public static float CellResyncEscalationPercent => Mathf.Clamp(Server?.CellResyncEscalationPercent ?? 25f, 1f, 100f);

        public static int CellResyncEscalationRounds => Mathf.Clamp(Server?.CellResyncEscalationRounds ?? 3, 1, 100);

        public static Dictionary<string, object> Describe()
        {
            var s = Server;
            return new Dictionary<string, object>
            {
                ["dupeWorldInterest"] = DupeWorldInterest,
                ["dupeOffWorldHz"] = DupeOffWorldHz,
                ["cellInterestSync"] = CellInterestSync,
                ["cellViewportIntervalMs"] = EffectiveCellViewportIntervalMs,
                ["cellViewedWorldIntervalMs"] = EffectiveCellViewedWorldIntervalMs,
                ["cellOtherWorldIntervalMs"] = EffectiveCellOtherWorldIntervalMs,
                ["cellBudgetBytesPerSecond"] = CellBudgetBytesPerSecond,
                ["cellBudgetSpeedScale"] = CellBudgetSpeedScales,
                ["cellBudgetNowBytesPerSecond"] = CellBudgetForSpeed(CurrentSpeedIndex),
                ["totalServerUploadCapBytesPerSecond"] = TotalServerUploadCapBytesPerSecond,
                ["dedicatedHighTick"] = UseDedicatedHighTickProfile,
                ["adaptiveInterpolation"] = AdaptiveInterpolationBuffer.AdaptiveEnabled,
                ["cellTemperatureThresholdK"] = s?.CellTemperatureThresholdK ?? 0f,
                ["cellMassRelativeThreshold"] = s?.CellMassRelativeThreshold ?? 0f,
                ["cellResync"] = CellResync,
                ["cellResyncIntervalMs"] = s?.CellResyncIntervalMs ?? 0,
                ["cellResyncBatchSize"] = CellResyncBatchSize,
                ["cellResyncRecheckMs"] = s?.CellResyncRecheckMs ?? 0,
                ["cellResyncMassTolerance"] = s?.CellResyncMassTolerance ?? 0f,
                ["cellResyncGasMassTolerance"] = s?.CellResyncGasMassTolerance ?? 0f,
                ["cellResyncTemperatureToleranceK"] = s?.CellResyncTemperatureToleranceK ?? 0f,
                ["cellResyncLiquidElements"] = s?.CellResyncLiquidElements ?? false,
                ["cellResyncGasElements"] = s?.CellResyncGasElements ?? false,
                ["cellResyncVacuum"] = s?.CellResyncVacuum ?? false,
                ["cellResyncConfirmRounds"] = CellResyncConfirmRounds,
                ["cellResyncCooldownMs"] = s?.CellResyncCooldownMs ?? 0,
                ["cellResyncBudgetShare"] = CellResyncBudgetShare,
                ["cellResyncWorldEscalation"] = CellResyncWorldEscalation,
                ["cellResyncEscalationPercent"] = CellResyncEscalationPercent,
                ["cellResyncEscalationRounds"] = CellResyncEscalationRounds,
                ["serverTickRate"] = GameServer.EffectiveTickRate.ToString(),
                ["simEdge"] = CellSimEdge,
                ["conduitEdge"] = ConduitSimEdge,
                ["logicTick"] = LogicTickSync,
                ["lowMass"] = CellLowMassFloor,
                ["reliableLatest"] = CellReliableLatest,
                ["cellDropPercent"] = CellDropPercent,
                ["hotCell"] = CellHotLane, // Slice 3a
                ["logicTickBundle"] = FeatureFlags.LogicTickBundle, // Slice 3c (in effect: a client shows the host's)
                ["clientFlush"] = ClientSimFlush.Mode,
                ["mirror"] = SimMirror.Describe(),
                ["simProbe"] = SimNativeProbe.Enabled,
                ["latProbe"] = SyncLatencyProbe.Enabled,
                // ---- Slice 3b: conduit freeze ----
                ["conduitFreeze"] = ConduitFreeze,
                ["conduitFine"] = ConduitFineTemperature,
                ["nativeMirror"] = FeatureFlags.ClientNativeMirror, // Slice 4a (in effect: a client shows the host's)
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
        /// viewportMs, worldMs, otherMs, budget (bytes/s, flat), budgetSpeed (0/1, dedicated speed scaling), tempK, massRel;
        /// chunk resync: resync, resyncMs, resyncBatch,
        /// resyncRecheckMs, resyncMass, resyncGasMass, resyncTempK, resyncLiquid, resyncGas, resyncConfirm, resyncCooldownMs,
        /// resyncShare, resyncWorld, resyncEscPct, resyncEscRounds; legacy (all M5 switches off) and m5 (all defaults).
        /// Integration switches (FeatureFlags, pushed to clients): rockets, storage, animqueue, teleport; features=0/1 (all of
        /// them plus resync). Phase 1 Sim-Edge (host): simedge, conduitedge, logictick, lowmass; Slice 3c (host, pushed to
        /// clients): logictickbundle; Phase 0/1 probes (each
        /// instance for itself): clientflush, mirror=off|b0|b1|g5:WORLD (client test switch), simprobe, latprobe, latshift.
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
                    s.CellResync = false;
                    continue;
                }
                if (arg == "m5")
                {
                    LiveOverrides.Clear();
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
                    s.CellResync = d.CellResync;
                    s.CellResyncIntervalMs = d.CellResyncIntervalMs;
                    s.CellResyncBatchSize = d.CellResyncBatchSize;
                    s.CellResyncRecheckMs = d.CellResyncRecheckMs;
                    s.CellResyncMassTolerance = d.CellResyncMassTolerance;
                    s.CellResyncGasMassTolerance = d.CellResyncGasMassTolerance;
                    s.CellResyncTemperatureToleranceK = d.CellResyncTemperatureToleranceK;
                    s.CellResyncLiquidElements = d.CellResyncLiquidElements;
                    s.CellResyncGasElements = d.CellResyncGasElements;
                    s.CellResyncVacuum = d.CellResyncVacuum;
                    s.CellResyncConfirmRounds = d.CellResyncConfirmRounds;
                    s.CellResyncCooldownMs = d.CellResyncCooldownMs;
                    s.CellResyncBudgetShare = d.CellResyncBudgetShare;
                    s.CellResyncWorldEscalation = d.CellResyncWorldEscalation;
                    s.CellResyncEscalationPercent = d.CellResyncEscalationPercent;
                    s.CellResyncEscalationRounds = d.CellResyncEscalationRounds;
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
                    case "dupehz": s.DupeOffWorldHz = number; LiveOverrides.Add("dupehz"); break;
                    case "cellinterest": s.CellInterestSync = flag; break;
                    case "viewportms": s.CellViewportIntervalMs = (int)number; LiveOverrides.Add("viewportms"); break;
                    case "worldms": s.CellViewedWorldIntervalMs = (int)number; LiveOverrides.Add("worldms"); break;
                    case "otherms": s.CellOtherWorldIntervalMs = (int)number; break;
                    case "budget": s.CellBudgetBytesPerSecond = (int)number; LiveOverrides.Add("budget"); break;
                    case "budgetspeed": CellBudgetSpeedScale = flag; break;
                    case "uploadcap": s.TotalServerUploadCapBytesPerSecond = (int)number; LiveOverrides.Add("uploadcap"); break;
                    case "adaptiveinterp": AdaptiveInterpolationBuffer.AdaptiveEnabled = flag; break;
                    case "tempk": s.CellTemperatureThresholdK = number; LiveOverrides.Add("tempk"); break;
                    case "massrel": s.CellMassRelativeThreshold = number; LiveOverrides.Add("massrel"); break;
                    case "resync": s.CellResync = flag; break;
                    case "resyncms": s.CellResyncIntervalMs = (int)number; break;
                    case "resyncbatch": s.CellResyncBatchSize = (int)number; break;
                    case "resyncrecheckms": s.CellResyncRecheckMs = (int)number; break;
                    case "resyncmass": s.CellResyncMassTolerance = number; break;
                    case "resyncgasmass": s.CellResyncGasMassTolerance = number; break;
                    case "resynctempk": s.CellResyncTemperatureToleranceK = number; break;
                    case "resyncliquid": s.CellResyncLiquidElements = flag; break;
                    case "resyncgas": s.CellResyncGasElements = flag; break;
                    case "resyncvacuum": s.CellResyncVacuum = flag; break;
                    case "resyncconfirm": s.CellResyncConfirmRounds = (int)number; break;
                    case "resynccooldownms": s.CellResyncCooldownMs = (int)number; break;
                    case "resyncshare": s.CellResyncBudgetShare = number; break;
                    case "resyncworld": s.CellResyncWorldEscalation = flag; break;
                    case "resyncescpct": s.CellResyncEscalationPercent = number; break;
                    case "resyncescrounds": s.CellResyncEscalationRounds = (int)number; break;
                    // Phase 1 Sim-Edge (host) and the Phase 0 probes (client-local: clientflush, mirror, simprobe).
                    case "simedge": CellSimEdge = flag; break;
                    case "conduitedge": ConduitSimEdge = flag; break;
                    case "logictick": LogicTickSync = flag; break;
                    case "lowmass": CellLowMassFloor = flag; break;
                    case "rl": CellReliableLatest = flag; break;
                    case "droppct": CellDropPercent = Mathf.Clamp((int)number, 0, 90); break;
                    case "hotcell": CellHotLane = flag; break; // Slice 3a
                    case "logictickbundle": FeatureFlags.SetHost(SyncFeature.LogicTickBundle, flag); break; // Slice 3c (host)
                    // clientflush=0 off | 1 (on) pipelined, one 0 s call per frame | 2 immediate, all missing calls at once
                    case "clientflush": ClientSimFlush.Mode = flag && number < 1f ? 1 : Mathf.Clamp((int)number, 0, 2); break;
                    case "mirror":
                    {
                        string err = SimMirror.SetMode(value);
                        if (err != null) return err;
                        break;
                    }
                    case "simprobe": SimNativeProbe.SetEnabled(flag); break;
                    case "latprobe": SyncLatencyProbe.Enabled = flag; break;
                    case "latshift": SyncLatencyProbe.SampleShift = Mathf.Clamp((int)number, 0, 12); break;
                    // ---- Slice 3b: conduit freeze (host: for every client; client: its own switch on top) ----
                    case "conduitfreeze": ConduitFreeze = flag; break;
                    case "conduitfine": ConduitFineTemperature = flag; break;
                    case "nativemirror": FeatureFlags.SetHost(SyncFeature.ClientNativeMirror, flag); break; // Slice 4a (host, pushed to clients)
                    // Integration feature switches (FeatureFlags; host-authoritative, pushed to clients).
                    case "rockets": FeatureFlags.SetHost(SyncFeature.RocketSync, flag); break;
                    case "storage": FeatureFlags.SetHost(SyncFeature.StorageReconcile, flag); break;
                    case "animqueue": FeatureFlags.SetHost(SyncFeature.AnimEventQueue, flag); break;
                    case "teleport": FeatureFlags.SetHost(SyncFeature.TeleportCut, flag); break;
                    case "features":
                        // features=off: every integration feature off, chunk resync included (the play-test-1 behaviour); on: back.
                        FeatureFlags.SetHost(SyncFeature.All, flag);
                        s.CellResync = flag;
                        break;
                    default: return $"unknown key '{key}'";
                }
            }
            return DescribeLine() + " " + FeatureFlags.Describe();
        }
    }
}
