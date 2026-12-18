using ONI_Together.DebugTools;
using ONI_Together.Networking.Synchronization;
using ONI_Together.SharedUniverse;
using Shared.Sync;
using Shared.Time;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	/// <summary>
	/// Slice 3b (2026-12-18), client: gas and liquid pipes are frozen. ConduitFlow.Sim200ms (ConduitFreezePatches) no longer
	/// moves contents: it advances elapsedTime and, once per 1 s tick, runs the conduit updaters with every pipe write
	/// (AddElement / RemoveElement) turned into a dry run, so consumers, dispensers, sensors, valves and vents keep their
	/// status, logic and animation from the host's contents without changing them. The visual phase belongs to the host:
	/// the first packet of each host tick (contents or a pulse) sets lastUpdateTime to its arrival time, elapsedTime to the
	/// host's remainder and the frame start (initialContents, the host's BeginFrame) to the pre-tick contents of every pipe.
	/// Vanilla's lastUpdateTime write never runs while frozen, so ConduitFlowVisualizer's ContinuousLerpPercent follows the
	/// host's ticks only. Freezing needs the local switch (synccfg conduitfreeze, default on) and the host's flag (every
	/// conduit packet). Unfreezing resumes the local simulation from the current contents; nothing is restored.
	/// </summary>
	internal static class ConduitClientFreeze
	{
		internal static readonly ConduitFreezeSwitch Switch = new ConduitFreezeSwitch();
		private static ConduitPhaseTracker _gasPhase;
		private static ConduitPhaseTracker _liquidPhase;
		private static float _gasPhaseSet = float.NaN;
		private static float _liquidPhaseSet = float.NaN;
		private static readonly ConduitPhaseErrorStats PhaseErrors = new ConduitPhaseErrorStats();
		private static readonly Comparison<ConduitFlow.ConduitUpdater> ByPriority = (a, b) => (int)a.priority - (int)b.priority;

		private static double _since = MonotonicClock.Seconds;
		private static long _frozenTicksGas, _frozenTicksLiquid, _rephasesGas, _rephasesLiquid, _pulses, _tickEdgePackets;
		private static long _ignoredOldTicks, _updaterRunsAtRephase, _updaterErrors, _localPhaseResets;
		private static long _localOverwritesFrozen, _localOverwritesUnfrozen, _dryAdds, _dryRemoves, _initFrames;
		private static double _initMsSum, _initMsMax;

		internal static int Epoch => Switch.Epoch;

		/// <summary>Freezing in effect on this machine now (a client in a session, the local switch and the host's flag on).</summary>
		internal static bool Active
		{
			get
			{
				Refresh();
				return Switch.Active;
			}
		}

		internal static void Refresh()
		{
			int t = Switch.Update(MultiplayerSession.IsClientOrLoadingMultiplayer && !MultiplayerSession.IsHost, HighTickSettings.ConduitFreeze);
			if (t == 0) return;
			// A new mode: the phase errors and local-change baselines of the old one do not carry over (new epoch on freeze).
			_gasPhase.Reset();
			_liquidPhase.Reset();
			_gasPhaseSet = _liquidPhaseSet = float.NaN;
			DebugConsole.Log($"[ConduitFreeze] client pipes {(t > 0 ? "frozen (host ticks drive the visual phase)" : "unfrozen (local simulation from the current contents)")}: local={HighTickSettings.ConduitFreeze} host={Switch.HostFlag}");
		}

		internal static void OnHostFlag(bool hostFreeze)
		{
			Switch.HostFlag = hostFreeze;
			Refresh();
		}

		internal static bool IsGameFlow(ConduitFlow flow)
		{
			var game = Game.Instance;
			return flow != null && game != null && (ReferenceEquals(flow, game.gasConduitFlow) || ReferenceEquals(flow, game.liquidConduitFlow));
		}

		/// <summary>Pipes of <paramref name="flow"/> are frozen here: no local movement, pipe writes are dry runs.</summary>
		internal static bool ShouldFreeze(ConduitFlow flow) => flow != null && Active && IsGameFlow(flow);

		private static bool IsLiquid(ConduitFlow flow) => ReferenceEquals(flow, Game.Instance?.liquidConduitFlow);

		/// <summary>The current tick of a flow (the last re-phase): its packets keep the frame start the re-phase took.</summary>
		internal static bool IsCurrentTick(bool liquid, byte seq)
		{
			var t = liquid ? _liquidPhase : _gasPhase;
			return t.HasTick && t.LastSeq == seq;
		}

		/// <summary>ConduitFlow.Sim200ms on a frozen client: the clock only, and the conduit updaters on the tick.</summary>
		internal static void FrozenSim200ms(ConduitFlow flow, float dt)
		{
			bool liquid = IsLiquid(flow);
			CheckForeignPhaseWrite(flow, liquid);
			if (!ConduitFreezeRules.AdvanceFrozen(ref flow.elapsedTime, dt))
				return;
			if (liquid) _frozenTicksLiquid++; else _frozenTicksGas++;
			// The host's BeginFrame clears the flow of paused worlds' pipes (their networks do not run): show them still too.
			if (WorldTimelineService.HasAnyPausedWorld)
				ResetPausedCells(flow);
			RunUpdaters(flow);
		}

		/// <summary>
		/// A tick-edge packet. Only the first packet of a new host tick re-phases: lastUpdateTime = now, elapsedTime = the host's
		/// remainder, frame start = the pre-tick contents of every pipe. <paramref name="runUpdatersAfter"/>: the client's own
		/// tick was still ahead, so the updaters run once the packet's contents are applied.
		/// </summary>
		internal static bool OnTickEdge(ConduitFlow flow, bool liquid, byte seq, byte remainderQ, bool pulse, out bool runUpdatersAfter)
		{
			runUpdatersAfter = false;
			_tickEdgePackets++;
			ref ConduitPhaseTracker tracker = ref (liquid ? ref _liquidPhase : ref _gasPhase);
			if (!tracker.IsNewTick(seq))
			{
				if (ConduitFreezeRules.TickDelta(tracker.LastSeq, seq) < 0) _ignoredOldTicks++;
				return false;
			}
			CheckForeignPhaseWrite(flow, liquid);
			float now = Time.time;
			float interval = tracker.Accept(seq, now, out int delta);
			if (!float.IsNaN(interval))
				PhaseErrors.Add(ConduitFreezeRules.PhaseError(interval, delta));
			float before = flow.elapsedTime;
			flow.elapsedTime = ConduitFreezeRules.RephaseElapsed(ConduitFreezeRules.DequantizeRemainder(remainderQ));
			flow.lastUpdateTime = now;
			if (liquid) { _liquidPhaseSet = now; _rephasesLiquid++; } else { _gasPhaseSet = now; _rephasesGas++; }
			if (pulse) _pulses++;
			InitializeFrame(flow);
			runUpdatersAfter = ConduitFreezeRules.RunUpdatersAtRephase(before);
			return true;
		}

		/// <summary>The updaters a re-phase owes (OnTickEdge's runUpdatersAfter), after the tick's contents are in.</summary>
		internal static void RunUpdatersNow(ConduitFlow flow)
		{
			if (!ShouldFreeze(flow)) return;
			_updaterRunsAtRephase++;
			RunUpdaters(flow);
		}

		/// <summary>Only re-phases write lastUpdateTime while frozen; anything else doing it is a phase fight.</summary>
		private static void CheckForeignPhaseWrite(ConduitFlow flow, bool liquid)
		{
			float set = liquid ? _liquidPhaseSet : _gasPhaseSet;
			if (float.IsNaN(set) || flow.lastUpdateTime == set) return;
			_localPhaseResets++;
			if (liquid) _liquidPhaseSet = flow.lastUpdateTime; else _gasPhaseSet = flow.lastUpdateTime;
		}

		/// <summary>The host's SOAInfo.BeginFrame for the visual: frame start = the contents now (empty below 0 kg).</summary>
		private static void InitializeFrame(ConduitFlow flow)
		{
			long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			var soa = flow.soaInfo;
			var conduits = soa.conduits;
			bool anyPaused = WorldTimelineService.HasAnyPausedWorld;
			for (int i = 0; i < conduits.Count; i++)
			{
				var contents = conduits[i].GetContents(flow);
				if (contents.mass <= 0f)
					contents = ConduitFlow.ConduitContents.Empty;
				soa.initialContents[i] = contents;
				if (anyPaused && WorldTimelineService.IsCellPaused(soa.cells[i]))
					soa.lastFlowInfo[i] = ConduitFlow.ConduitFlowInfo.DEFAULT;
			}
			double ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			_initFrames++;
			_initMsSum += ms;
			if (ms > _initMsMax) _initMsMax = ms;
		}

		private static void ResetPausedCells(ConduitFlow flow)
		{
			var soa = flow.soaInfo;
			var conduits = soa.conduits;
			for (int i = 0; i < conduits.Count; i++)
			{
				if (!WorldTimelineService.IsCellPaused(soa.cells[i])) continue;
				var contents = conduits[i].GetContents(flow);
				soa.initialContents[i] = contents.mass > 0f ? contents : ConduitFlow.ConduitContents.Empty;
				soa.lastFlowInfo[i] = ConduitFlow.ConduitFlowInfo.DEFAULT;
			}
		}

		/// <summary>
		/// Vanilla's updater loop of ConduitFlow.Sim200ms (dt 1 s, priority order). WorldTimelineSimPatches has already taken
		/// paused worlds' updaters out of the list for this call. Pipe writes inside are dry runs (ShouldFreeze).
		/// </summary>
		private static void RunUpdaters(ConduitFlow flow)
		{
			var list = flow.conduitUpdaters;
			if (list == null || list.Count == 0) return;
			if (flow.dirtyConduitUpdaters)
				list.Sort(ByPriority);
			// Inside Sim200ms the paused worlds' updaters are out of the list already; a re-phase runs outside it.
			bool anyPaused = WorldTimelineService.HasAnyPausedWorld;
			for (int k = 0; k < list.Count; k++)
			{
				try
				{
					var callback = list[k].callback;
					if (callback == null || (anyPaused && WorldTimelineService.IsObjectPaused(callback.Target)))
						continue;
					callback(1f);
				}
				catch (Exception ex)
				{
					if (++_updaterErrors <= 5 || _updaterErrors % 200 == 0)
						DebugConsole.LogWarning($"[ConduitFreeze] frozen conduit updater failed (#{_updaterErrors}): {ex.Message}");
				}
			}
		}

		/// <summary>ConduitFlow.AddElement on a frozen client: the mass vanilla would accept, nothing written.</summary>
		internal static float DryAdd(ConduitFlow flow, int cell, SimHashes element, float mass)
		{
			_dryAdds++;
			if (!Grid.IsValidCell(cell) || !flow.HasConduit(cell)) return 0f;
			var contents = flow.GetConduit(cell).GetContents(flow);
			return ConduitFreezeRules.DryAddMass((int)contents.element, contents.mass, (int)SimHashes.Vacuum, (int)element, mass, flow.MaxMass);
		}

		/// <summary>ConduitFlow.RemoveElement on a frozen client: what vanilla would hand out, nothing written.</summary>
		internal static ConduitFlow.ConduitContents DryRemove(ConduitFlow flow, ConduitFlow.Conduit conduit, float delta)
		{
			_dryRemoves++;
			if (conduit.idx == -1) return ConduitFlow.ConduitContents.Empty;
			var contents = conduit.GetContents(flow);
			float removed = ConduitFreezeRules.DryRemoveMass(contents.mass, delta);
			float remaining = contents.mass - removed;
			if (remaining <= 0f) return contents;
			var result = contents;
			result.RemoveMass(remaining);
			int remainingGerms = (int)(remaining / contents.mass * contents.diseaseCount);
			result.diseaseCount = contents.diseaseCount - remainingGerms;
			return result;
		}

		internal static void CountLocalOverwrite(bool frozen)
		{
			if (frozen) _localOverwritesFrozen++; else _localOverwritesUnfrozen++;
		}

		private static long _rebuilds, _rebuildRestored;

		internal static void CountRebuild(int restored)
		{
			_rebuilds++;
			_rebuildRestored += restored;
		}

		internal static long PhaseFights => _localOverwritesFrozen + _localPhaseResets;

		internal static void ResetOnLevelLoad()
		{
			Switch.ResetHostFlag();
			_gasPhase.Reset();
			_liquidPhase.Reset();
			_gasPhaseSet = _liquidPhaseSet = float.NaN;
			ConduitFineCellRegistry.MarkDirty();
		}

		internal static void ResetCounters()
		{
			_since = MonotonicClock.Seconds;
			_frozenTicksGas = _frozenTicksLiquid = _rephasesGas = _rephasesLiquid = _pulses = _tickEdgePackets = 0;
			_ignoredOldTicks = _updaterRunsAtRephase = _updaterErrors = _localPhaseResets = 0;
			_localOverwritesFrozen = _localOverwritesUnfrozen = _dryAdds = _dryRemoves = _initFrames = 0;
			_rebuilds = _rebuildRestored = 0;
			_initMsSum = _initMsMax = 0.0;
			PhaseErrors.Reset();
			ConduitFlowSyncer.Instance?.ResetFreezeCounters();
		}

		private static double PerSec(long n, double elapsed) => elapsed > 1e-6 ? Math.Round(n / elapsed, 3) : 0.0;

		/// <summary>netstats "conduitFreeze" (both roles; the host's own counters under "host").</summary>
		internal static Dictionary<string, object> Describe()
		{
			Refresh();
			double elapsed = MonotonicClock.Seconds - _since;
			float now = Time.time;
			Dictionary<string, object> Flow(long frozenTicks, long rephases, in ConduitPhaseTracker t) => new Dictionary<string, object>
			{
				["frozenTicks"] = frozenTicks,
				["rephases"] = rephases,
				["rephasesPerSec"] = PerSec(rephases, elapsed),
				["lastRephaseAgeGameS"] = t.HasTick ? Math.Round(now - t.LastRephaseTime, 3) : -1.0,
			};
			var d = new Dictionary<string, object>
			{
				["role"] = MultiplayerSession.IsHost ? "host" : MultiplayerSession.IsClientOrLoadingMultiplayer ? "client" : "none",
				["active"] = Switch.Active,
				["localSwitch"] = HighTickSettings.ConduitFreeze,
				["hostFlag"] = Switch.HostFlag,
				["epoch"] = Switch.Epoch,
				["turnedOn"] = Switch.TurnedOn,
				["turnedOff"] = Switch.TurnedOff,
				["elapsedS"] = Math.Round(elapsed, 2),
				["gas"] = Flow(_frozenTicksGas, _rephasesGas, _gasPhase),
				["liquid"] = Flow(_frozenTicksLiquid, _rephasesLiquid, _liquidPhase),
				["rephases"] = _rephasesGas + _rephasesLiquid,
				["tickEdgePackets"] = _tickEdgePackets,
				["pulses"] = _pulses,
				["ignoredOldTicks"] = _ignoredOldTicks,
				["updaterRunsAtRephase"] = _updaterRunsAtRephase,
				["updaterErrors"] = _updaterErrors,
				["phaseErrorMs"] = new Dictionary<string, object>
				{
					["n"] = PhaseErrors.Count,
					["meanAbs"] = Math.Round(PhaseErrors.MeanAbs * 1000.0, 1),
					["maxAbs"] = Math.Round(PhaseErrors.MaxAbs * 1000.0, 1),
					["late"] = PhaseErrors.Late,
					["early"] = PhaseErrors.Early,
					["over250"] = PhaseErrors.OverLarge,
					["stalled"] = Math.Round(PhaseErrors.StalledSeconds * 1000.0, 1),
				},
				["phaseFights"] = PhaseFights,
				["localOverwritesFrozen"] = _localOverwritesFrozen,
				["localOverwritesUnfrozen"] = _localOverwritesUnfrozen,
				["localPhaseResets"] = _localPhaseResets,
				["staleEntries"] = ConduitFlowSyncer.StaleConduitEntries,
				["dryAdds"] = _dryAdds,
				["dryRemoves"] = _dryRemoves,
				["initFrames"] = _initFrames,
				["initMsMean"] = _initFrames > 0 ? Math.Round(_initMsSum / _initFrames, 4) : 0.0,
				["initMsMax"] = Math.Round(_initMsMax, 4),
				["rebuilds"] = _rebuilds,
				["rebuildFlowRestored"] = _rebuildRestored,
			};
			if (MultiplayerSession.IsHost)
				d["host"] = ConduitFlowSyncer.Instance?.DescribeFreezeHost(elapsed);
			return d;
		}
	}

	/// <summary>
	/// Slice 3b, host: pipe cells that use the 0.1 K temperature threshold. Sources are the pipe thermo sensors
	/// (ConduitTemperatureSensor: its own cell and the four around it on its conduit layer) and the thermo regulator /
	/// thermo aquatuner (AirConditioner: its input and output port cells and their neighbours), the devices whose
	/// decisions and readings depend on the pipe temperature. Registered at spawn on every machine (a listen host loads
	/// its save before it hosts); destroyed sources drop out at the next rebuild (dirty, or every 5 s).
	/// </summary>
	internal static class ConduitFineCellRegistry
	{
		private static readonly HashSet<KMonoBehaviour> Sources = new HashSet<KMonoBehaviour>();
		private static readonly HashSet<int> GasCells = new HashSet<int>();
		private static readonly HashSet<int> LiquidCells = new HashSet<int>();
		private static readonly int[] Scratch = new int[5];
		private static bool _dirty = true;
		private static double _nextRebuild;

		internal static int GasCount => GasCells.Count;
		internal static int LiquidCount => LiquidCells.Count;
		internal static int SourceCount => Sources.Count;

		internal static void Register(KMonoBehaviour source)
		{
			if (source != null && Sources.Add(source)) _dirty = true;
		}

		internal static void Unregister(KMonoBehaviour source)
		{
			if (source != null && Sources.Remove(source)) _dirty = true;
		}

		internal static void MarkDirty() => _dirty = true;

		internal static bool IsFine(int cell, bool liquid) => liquid ? LiquidCells.Count > 0 && LiquidCells.Contains(cell) : GasCells.Count > 0 && GasCells.Contains(cell);

		internal static void EnsureFresh(double now)
		{
			if (!_dirty && now < _nextRebuild) return;
			_dirty = false;
			_nextRebuild = now + 5.0;
			GasCells.Clear();
			LiquidCells.Clear();
			Sources.RemoveWhere(s => s == null);
			if (Grid.WidthInCells <= 0 || Grid.HeightInCells <= 0) return;
			foreach (var source in Sources)
			{
				try
				{
					if (source is ConduitTemperatureSensor sensor)
						Mark(Grid.PosToCell(sensor), sensor.conduitType);
					else if (source is AirConditioner ac && ac.TryGetComponent<Building>(out var building))
					{
						var type = ac.isLiquidConditioner ? ConduitType.Liquid : ConduitType.Gas;
						Mark(building.GetUtilityInputCell(), type);
						Mark(building.GetUtilityOutputCell(), type);
					}
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[ConduitFreeze] fine cell source skipped: {ex.Message}");
				}
			}
		}

		private static void Mark(int cell, ConduitType type)
		{
			if (!Grid.IsValidCell(cell)) return;
			var set = type == ConduitType.Liquid ? LiquidCells : type == ConduitType.Gas ? GasCells : null;
			if (set == null) return;
			int n = ConduitFreezeRules.FineNeighborhood(cell, Grid.WidthInCells, Grid.HeightInCells, Scratch);
			for (int i = 0; i < n; i++)
				set.Add(Scratch[i]);
		}
	}

	/// <summary>
	/// TestHarness "pipes" (Slice 3b): pipes [NAME] (freeze counters -> pipes_NAME.json) | pipes find [WORLD] (the 16x16
	/// chunk with the most moving pipe cells: "best=CELL world=W ...") | pipes view (moving pipe cells in the camera area).
	/// </summary>
	internal static class ConduitFreezeHarness
	{
		internal static string Run(string[] a, Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "now";
			switch (sub)
			{
				case "find":
					return Find(a.Length > 2 ? int.Parse(a[2]) : -1);
				case "view":
					return View();
				default:
				{
					var d = ConduitClientFreeze.Describe();
					string path = writeJson("pipes_" + sub, d);
					return $"active={d["active"]} hostFlag={d["hostFlag"]} rephases={d["rephases"]} pulses={d["pulses"]} phaseFights={d["phaseFights"]} -> {path}";
				}
			}
		}

		private static string Find(int world)
		{
			var game = Game.Instance;
			if (game == null || Grid.WidthInCells <= 0) return "no game";
			var chunks = new Dictionary<long, int>();
			var perWorld = new Dictionary<int, int[]>();
			int width = Grid.WidthInCells;
			for (int f = 0; f < 2; f++)
			{
				var flow = f == 0 ? game.gasConduitFlow : game.liquidConduitFlow;
				if (flow?.soaInfo == null) continue;
				var soa = flow.soaInfo;
				for (int i = 0; i < soa.conduits.Count; i++)
				{
					var info = soa.lastFlowInfo[i];
					if (!ConduitFreezeRules.IsMoving((byte)info.direction, info.contents.mass)) continue;
					int cell = soa.cells[i];
					int w = Grid.WorldIdx[cell];
					if (!perWorld.TryGetValue(w, out var counts)) perWorld[w] = counts = new int[2];
					counts[f]++;
					if (world >= 0 && w != world) continue;
					int x = cell % width, y = cell / width;
					long key = ((long)w << 40) | ((long)(x / 16) << 20) | (long)(y / 16);
					chunks.TryGetValue(key, out int n);
					chunks[key] = n + 1;
				}
			}
			long best = -1;
			int bestCount = 0;
			foreach (var kv in chunks)
				if (kv.Value > bestCount) { best = kv.Key; bestCount = kv.Value; }
			var worlds = new List<string>();
			foreach (var kv in perWorld)
				worlds.Add($"w{kv.Key}:gas={kv.Value[0]},liquid={kv.Value[1]}");
			if (best < 0) return $"best=-1 world=-1 moving=0 worlds=[{string.Join(" ", worlds)}]";
			int bw = (int)(best >> 40), cx = (int)((best >> 20) & 0xFFFFF) * 16 + 8, cy = (int)(best & 0xFFFFF) * 16 + 8;
			int center = Grid.XYToCell(Math.Min(cx, width - 1), Math.Min(cy, Grid.HeightInCells - 1));
			return $"best={center} world={bw} moving={bestCount} worlds=[{string.Join(" ", worlds)}]";
		}

		private static string View()
		{
			var game = Game.Instance;
			if (game == null) return "no game";
			var area = GridVisibleArea.GetVisibleArea();
			int[] total = new int[2], filled = new int[2], moving = new int[2];
			for (int f = 0; f < 2; f++)
			{
				var flow = f == 0 ? game.gasConduitFlow : game.liquidConduitFlow;
				if (flow?.soaInfo == null) continue;
				var soa = flow.soaInfo;
				for (int i = 0; i < soa.conduits.Count; i++)
				{
					int cell = soa.cells[i];
					Grid.CellToXY(cell, out int x, out int y);
					if (x < area.Min.x || x > area.Max.x || y < area.Min.y || y > area.Max.y) continue;
					total[f]++;
					if (soa.conduits[i].GetContents(flow).mass > 0f) filled[f]++;
					var info = soa.lastFlowInfo[i];
					if (ConduitFreezeRules.IsMoving((byte)info.direction, info.contents.mass)) moving[f]++;
				}
			}
			return $"area={area.Min.x},{area.Min.y}..{area.Max.x},{area.Max.y} gas={total[0]}/{filled[0]}/{moving[0]} liquid={total[1]}/{filled[1]}/{moving[1]} (pipes/filled/moving) moving={moving[0] + moving[1]} active={ConduitClientFreeze.Active}";
		}
	}
}
