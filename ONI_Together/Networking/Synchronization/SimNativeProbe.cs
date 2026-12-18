using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using HarmonyLib;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Phase 0 gate probe (2026-12-18; off unless "synccfg simprobe=1" or a "simprobe" command). Answers on a real game:
    /// G1 does a 0 s native call put a ModifyCell into the Grid and the native liquid texture; G2 is numFramesProcessed
    /// above 0 on such a call (vanilla runs World.UpdateCellInfo, the callback release and the nav update only then);
    /// G3 (with "mirror=b1") does a cell outside every active region take a message; G4 what one 0 s call costs.
    /// Read through the GameDataUpdate pointer BackwallManager.UpdateFromSim already receives inside StepTheSim.
    /// </summary>
    internal static class SimNativeProbe
    {
        public static bool Enabled { get; private set; }
        private static bool _inCall, _gotData;
        private static int _frames, _solid, _subst, _callbacks, _falling, _liquid;

        // [0] = dt 0 (idle frame or flush), [1] = native step
        private static readonly long[] Calls = new long[2], Processed = new long[2], NoData = new long[2], FramesSum = new long[2];
        private static readonly long[] SolidSum = new long[2], SubstSum = new long[2], CallbackSum = new long[2], FallingSum = new long[2], LiquidSum = new long[2];
        private static readonly double[] MsSum = new double[2], MsMax = new double[2];
        private static int _pendingCallbacksLast, _pendingCallbacksMax, _lastFrames = -1;

        private struct Watch
        {
            public int Cell, Calls, SeenAfterCalls, CallbackAfterCalls;
            public ushort Element;
            public float Mass;
            public long IssuedAt, SeenAt, CallbackAt;
            public bool Active, Seen, CallbackRequested, CallbackFired;
            public string SeenState;
        }

        /// <summary>The ModifyCell completion callback of "simprobe modify ... cb": Klei.CallbackInfo.Release runs it from
        /// World.UpdateCellInfo, i.e. only on a native call with numFramesProcessed &gt; 0 (the B0 question).</summary>
        private static void OnProbeCallback()
        {
            if (!_watch.Active || _watch.CallbackFired) return;
            _watch.CallbackFired = true;
            _watch.CallbackAt = Stopwatch.GetTimestamp();
            _watch.CallbackAfterCalls = _watch.Calls;
        }

        private static Watch _watch;

        public static void SetEnabled(bool on)
        {
            if (on && !Enabled) Reset();
            Enabled = on;
        }

        public static void Reset()
        {
            for (int i = 0; i < 2; i++)
            {
                Calls[i] = Processed[i] = NoData[i] = FramesSum[i] = SolidSum[i] = SubstSum[i] = CallbackSum[i] = FallingSum[i] = LiquidSum[i] = 0;
                MsSum[i] = MsMax[i] = 0;
            }
            _pendingCallbacksLast = _pendingCallbacksMax = 0;
            _lastFrames = -1;
            SimMirror.Frames = 0;
        }

        public static void BeginCall()
        {
            _inCall = true;
            _gotData = false;
        }

        public static unsafe void OnGameData(Sim.GameDataUpdate* data)
        {
            if (!_inCall || data == null) return;
            _gotData = true;
            _frames = data->numFramesProcessed;
            _solid = data->numSolidInfo;
            _subst = data->numSubstanceChangeInfo;
            _callbacks = data->numCallbackInfo;
            _falling = data->numSpawnFallingLiquidInfo;
            _liquid = data->numLiquidChangeInfo;
        }

        public static void EndCall(bool step, long start, long end)
        {
            if (_watch.Active) CheckWatch(end);
            if (!_inCall) return;
            _inCall = false;
            if (!Enabled || start == 0L) return;
            int b = step ? 1 : 0;
            Calls[b]++;
            double ms = (end - start) * 1000.0 / Stopwatch.Frequency;
            MsSum[b] += ms;
            if (ms > MsMax[b]) MsMax[b] = ms;
            if (!_gotData) { NoData[b]++; return; }
            _lastFrames = _frames;
            if (_frames > 0) Processed[b]++;
            FramesSum[b] += _frames;
            SolidSum[b] += _solid;
            SubstSum[b] += _subst;
            CallbackSum[b] += _callbacks;
            FallingSum[b] += _falling;
            LiquidSum[b] += _liquid;
            // Callbacks wait in Game.callbackInfo until a call with numFramesProcessed > 0 (the B0 trap when it never comes).
            _pendingCallbacksLast = Game.Instance?.callbackInfo?.Count ?? 0;
            if (_pendingCallbacksLast > _pendingCallbacksMax) _pendingCallbacksMax = _pendingCallbacksLast;
        }

        private static void CheckWatch(long now)
        {
            if (!Grid.IsValidCell(_watch.Cell)) return;
            _watch.Calls++;
            if (_watch.Seen) return;
            if (Grid.ElementIdx[_watch.Cell] != _watch.Element) return;
            if (Math.Abs(Grid.Mass[_watch.Cell] - _watch.Mass) > Math.Max(0.002f, _watch.Mass * 0.02f)) return;
            _watch.Seen = true;
            _watch.SeenAt = now;
            _watch.SeenAfterCalls = _watch.Calls;
            _watch.SeenState = ReadCell(_watch.Cell);
        }

        /// <summary>The Grid and the native textures at one cell (what G1/G3 compare before and after).</summary>
        public static unsafe string ReadCell(int cell)
        {
            if (!Grid.IsValidCell(cell)) return "invalid cell";
            var e = Grid.Element[cell];
            string liquid = PropertyTextures.externalLiquidTex != IntPtr.Zero ? Marshal.ReadInt32(PropertyTextures.externalLiquidTex, cell * 4).ToString("X8") : "-";
            string liquidData = PropertyTextures.externalLiquidDataTex != IntPtr.Zero ? Marshal.ReadInt32(PropertyTextures.externalLiquidDataTex, cell * 4).ToString("X8") : "-";
            string sun = Grid.exposedToSunlight != null ? Grid.exposedToSunlight[cell].ToString(CultureInfo.InvariantCulture) : "-";
            return string.Format(CultureInfo.InvariantCulture, "elem={0} mass={1:G5} temp={2:F1} solid={3} sun={4} rad={5:F1} liquidTex={6} liquidData={7}",
                e != null ? e.id.ToString() : Grid.ElementIdx[cell].ToString(), Grid.Mass[cell], Grid.Temperature[cell], Grid.Solid[cell], sun, Grid.Radiation[cell], liquid, liquidData);
        }

        /// <summary>"simprobe modify CELL ELEMENT KG [TEMPK] [flush] [cb]": a local ModifyCell, optionally followed by one 0 s
        /// call, optionally with a completion callback (whether and when native processing releases it).</summary>
        private static string Modify(string[] a)
        {
            if (a.Length < 5) return "usage: simprobe modify CELL ELEMENT KG [TEMPK] [flush] [cb]";
            int cell = int.Parse(a[2], CultureInfo.InvariantCulture);
            if (!Grid.IsValidCell(cell)) return $"invalid cell {cell}";
            if (!Enum.TryParse(a[3], true, out SimHashes hash)) return $"unknown element {a[3]}";
            var element = ElementLoader.FindElementByHash(hash);
            if (element == null) return $"element {a[3]} not loaded";
            float mass = float.Parse(a[4], CultureInfo.InvariantCulture);
            float temp = a.Length > 5 && a[5] != "flush" && a[5] != "cb" ? float.Parse(a[5], CultureInfo.InvariantCulture) : element.defaultValues.temperature;
            bool flush = Array.IndexOf(a, "flush") > 0;
            bool callback = Array.IndexOf(a, "cb") > 0 && Game.Instance != null;
            SetEnabled(true);
            string before = ReadCell(cell);
            _watch = new Watch { Cell = cell, Element = element.idx, Mass = mass, IssuedAt = Stopwatch.GetTimestamp(), Active = true, CallbackRequested = callback };
            int callbackIdx = callback ? Game.Instance.callbackManager.Add(new Game.CallbackInfo(OnProbeCallback)).index : -1;
            using (ClientSimWriteFilter.Enter(Shared.Sync.MirrorWriteScope.Test)) // Slice 4a: a probe write
                SimMessages.ModifyCell(cell, element.idx, temp, mass, byte.MaxValue, 0, SimMessages.ReplaceType.Replace, false, callbackIdx);
            string flushed = "";
            if (flush && Game.Instance != null)
            {
                Game.Instance.UnsafeSim200ms(0f);
                flushed = $" flushFrames={_lastFrames} seen={_watch.Seen}";
            }
            string cb = callback ? $" callbackFired={_watch.CallbackFired}" : "";
            return $"modify cell={cell} {hash} {mass}kg {temp}K before[{before}] after[{ReadCell(cell)}]{flushed}{cb}";
        }

        /// <summary>"simprobe findgas": a gas cell without buildings near the camera centre (a test cell for modify), as "cell=N ...".</summary>
        private static string FindGasCell()
        {
            var cam = Camera.main;
            if (cam == null || Grid.CellCount <= 0) return "no camera";
            int center = Grid.PosToCell(cam.transform.position);
            if (!Grid.IsValidCell(center)) return "camera outside the grid";
            Grid.CellToXY(center, out int cx, out int cy);
            for (int r = 0; r <= 24; r++)
            {
                for (int dy = -r; dy <= r; dy++)
                {
                    for (int dx = -r; dx <= r; dx++)
                    {
                        if (Math.Max(Math.Abs(dx), Math.Abs(dy)) != r) continue;
                        int cell = Grid.XYToCell(cx + dx, cy + dy);
                        if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] != Grid.WorldIdx[center]) continue;
                        var e = Grid.Element[cell];
                        if (e == null || !e.IsGas || Grid.Solid[cell] || Grid.HasDoor[cell]) continue;
                        if (Grid.Objects[cell, (int)ObjectLayer.Building] != null || Grid.Objects[cell, (int)ObjectLayer.FoundationTile] != null) continue;
                        return $"cell={cell} {ReadCell(cell)}";
                    }
                }
            }
            return "no gas cell within 24 cells of the camera centre";
        }

        /// <summary>TestHarness "simprobe": on | off | reset | cell CELL | modify ... | findgas | (no argument / dump) the counters.</summary>
        public static string Execute(string[] a)
        {
            string sub = a.Length > 1 ? a[1] : "";
            switch (sub)
            {
                case "on": SetEnabled(true); return "simprobe on";
                case "off": SetEnabled(false); return "simprobe off";
                case "reset": Reset(); ClientSimFlush.Reset(); return "simprobe reset";
                case "cell": return ReadCell(int.Parse(a[2], CultureInfo.InvariantCulture));
                case "modify": return Modify(a);
                case "findgas": return FindGasCell();
                default: return Summary();
            }
        }

        public static string Summary()
        {
            string B(int i) => string.Format(CultureInfo.InvariantCulture, "calls={0} processed={1} noData={2} avgMs={3:F3} maxMs={4:F3}",
                Calls[i], Processed[i], NoData[i], Calls[i] > 0 ? MsSum[i] / Calls[i] : 0.0, MsMax[i]);
            return $"simprobe enabled={Enabled} mirror={SimMirror.Describe()} | dt0 {B(0)} | step {B(1)} | pendingCallbacks={_pendingCallbacksLast} (max {_pendingCallbacksMax})"
                + string.Format(CultureInfo.InvariantCulture, " | flush on={0} mode={1} n={2} p50={3:F3} p95={4:F3} max={5:F3}ms stepFrameSkips={6} callFrameSkips={7}",
                    ClientSimFlush.Enabled, ClientSimFlush.Mode, ClientSimFlush.Stats.Flushes, ClientSimFlush.RecentPercentile(0.5), ClientSimFlush.RecentPercentile(0.95), ClientSimFlush.MaxMs,
                    ClientSimFlush.StepFrameSkips, ClientSimFlush.CallFrameSkips);
        }

        public static Dictionary<string, object> Describe()
        {
            Dictionary<string, object> Bucket(int i) => new Dictionary<string, object>
            {
                ["calls"] = Calls[i], ["processed"] = Processed[i], ["noData"] = NoData[i], ["framesSum"] = FramesSum[i],
                ["avgMs"] = Calls[i] > 0 ? Math.Round(MsSum[i] / Calls[i], 4) : 0.0, ["maxMs"] = Math.Round(MsMax[i], 4),
                ["solidInfo"] = SolidSum[i], ["substanceChange"] = SubstSum[i], ["callbacks"] = CallbackSum[i],
                ["fallingLiquid"] = FallingSum[i], ["liquidChange"] = LiquidSum[i],
            };
            var w = _watch;
            return new Dictionary<string, object>
            {
                ["enabled"] = Enabled,
                ["mirror"] = SimMirror.Describe(),
                ["mirrorFrames"] = SimMirror.Frames,
                ["dummyCell"] = SimMirror.DummyCell,
                ["dt0"] = Bucket(0),
                ["step"] = Bucket(1),
                ["pendingCallbacksLast"] = _pendingCallbacksLast,
                ["pendingCallbacksMax"] = _pendingCallbacksMax,
                ["flush"] = new Dictionary<string, object>
                {
                    ["enabled"] = ClientSimFlush.Enabled, ["flushes"] = ClientSimFlush.Stats.Flushes, ["skipped"] = ClientSimFlush.Stats.Skipped,
                    ["consumed"] = ClientSimFlush.Stats.Consumed, ["failures"] = ClientSimFlush.Failures,
                    ["mode"] = ClientSimFlush.Mode,
                    ["stepFrameSkips"] = ClientSimFlush.StepFrameSkips,
                    ["callFrameSkips"] = ClientSimFlush.CallFrameSkips,
                    ["totalMs"] = Math.Round(ClientSimFlush.TotalMs, 3), ["maxMs"] = Math.Round(ClientSimFlush.MaxMs, 4),
                    ["p50Ms"] = Math.Round(ClientSimFlush.RecentPercentile(0.5), 4), ["p95Ms"] = Math.Round(ClientSimFlush.RecentPercentile(0.95), 4),
                },
                ["watch"] = !w.Active ? null : new Dictionary<string, object>
                {
                    ["cell"] = w.Cell, ["seen"] = w.Seen, ["nativeCallsUntilSeen"] = w.SeenAfterCalls, ["nativeCallsSoFar"] = w.Calls,
                    ["msUntilSeen"] = w.Seen ? Math.Round((w.SeenAt - w.IssuedAt) * 1000.0 / Stopwatch.Frequency, 3) : -1.0,
                    ["seenState"] = w.SeenState, ["now"] = ReadCell(w.Cell),
                    ["callbackRequested"] = w.CallbackRequested, ["callbackFired"] = w.CallbackFired,
                    ["nativeCallsUntilCallback"] = w.CallbackFired ? w.CallbackAfterCalls : -1,
                    ["msUntilCallback"] = w.CallbackFired ? Math.Round((w.CallbackAt - w.IssuedAt) * 1000.0 / Stopwatch.Frequency, 3) : -1.0,
                },
            };
        }
    }

    [HarmonyPatch(typeof(BackwallManager), nameof(BackwallManager.UpdateFromSim))]
    internal static class BackwallManager_UpdateFromSim_ProbePatch
    {
        private static unsafe void Postfix(Sim.GameDataUpdate* data)
        {
            if (SimNativeProbe.Enabled)
                SimNativeProbe.OnGameData(data);
        }
    }
}
