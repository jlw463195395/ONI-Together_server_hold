using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using ONI_Together.Networking.Transport.Steamworks;
using ONI_Together.SharedUniverse;
using Shared.Profiling;
using Shared.Sync;
using Shared.Time;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	// Periodic sync of pipe (gas + liquid) contents from host to clients.
	// Client sim is frozen (per oni-architecture.md), so pipes show stale or
	// empty contents to clients without an explicit host push.
	//
	// Design notes:
	// - Scans the full map each tick, not just the host's viewport — clients
	//   can be looking at pipes the host has scrolled off-screen, and those
	//   still need to sync (invariant #1 still satisfied via per-cell client
	//   viewport check before any send).
	// - Delta-driven on the fast path (1.5 s) for low bandwidth, but a force
	//   refresh tick re-emits all visible pipe contents every FORCE_REFRESH
	//   seconds so dropped unreliable packets self-heal. Mirrors the
	//   BuildingSyncer "full-state, unreliable, periodic" pattern called out
	//   in oni-architecture.md.
	// - Per-packet update cap chosen to keep on-wire size under Steam P2P's
	//   ~1200 byte MTU for unreliable, so fragmentation does not amplify drops.
	// - Solid rails are out of scope for this iteration: SolidConduitFlow
	//   contents reference a host-local pickupable handle that does not
	//   round-trip through serialisation.
	// - Slice 3b (2026-12-18): clients freeze their gas/liquid pipes (ConduitClientFreeze); the tick-edge scans' packets
	//   carry the tick (ConduitTickHeader) and moving viewers that got nothing this tick get a pulse, so the client's visual
	//   phase follows the host's ticks; fine 0.1 K cells around pipe thermo sensors / thermo regulators.
	public class ConduitFlowSyncer : MonoBehaviour
	{
		public static ConduitFlowSyncer Instance { get; private set; }

		private const double INITIAL_DELAY = 5.0;
		// Protocol 39: compact entries (about 8-9 B instead of 31); a packet fills up to ConduitContentsPacket.FullBytes of
		// estimated size (unreliable ones stay under the 1000 B chunking line, where losing a chunk lost the whole packet).
		private const float MASS_THRESHOLD = 0.01f;      // 10 g
		private const float TEMP_THRESHOLD = 0.5f;       // 0.5 K

		// Phase 1.3 conduit tick edge (2026-12-18): gas and liquid contents only move inside ConduitFlow.Sim200ms, once per
		// second of game time (1/2/3 Hz at 1x/2x/3x, gas and liquid on different steps), so each flow's viewport pipes are
		// scanned on the frame it ticks (ConduitFlow_Sim200ms_SyncPatch) instead of by a 0.5-1.5 s timer that could not
		// see a tick for up to a full interval and re-sent unchanged pipes every 1.5-4.5 s. The timer stays the fallback
		// while no tick arrives (pause, edges off). Dropped unreliable updates heal on the next change or the force refresh.
		private const double EDGE_ACTIVE_WINDOW_SECONDS = 2.5;
		private const double EDGE_FORCE_REFRESH_SECONDS = 6.0;
		public const int CONDUIT_MASK_GAS = 1;
		public const int CONDUIT_MASK_LIQUID = 2;

		private double _lastSyncTime;
		private double _lastForceRefreshGas;
		private double _lastForceRefreshLiquid;
		private int _forceRefreshCounterGas;
		private int _forceRefreshCounterLiquid;
		private double _lastEdgeTime = double.NegativeInfinity;
		private long _edgeScans, _timerScans, _edgeErrors;
		private bool _initialized;
		private double _initializationTime;

		// Dense pipe-cell slot map: maps only cells that actually have gas or liquid pipes
		// into compact indices [0.._pipeSlotCount), keeping per-client shadows ~200 KB instead of ~5 MB.
		private sealed class ClientConduitShadow
		{
			public int[] GasElement;
			public float[] GasMass;
			public float[] GasTemp;
			public byte[] GasDirection;
			public int[] LiquidElement;
			public float[] LiquidMass;
			public float[] LiquidTemp;
			public byte[] LiquidDirection;
			// Slice 3b: frozen clients keep the host's flow info until the host changes it, so the moved mass is tracked too.
			public float[] GasFlowMass;
			public float[] LiquidFlowMass;

			public ClientConduitShadow(int capacity)
			{
				Allocate(capacity);
			}

			private void Allocate(int capacity)
			{
				GasElement = new int[capacity];
				GasMass = new float[capacity];
				GasTemp = new float[capacity];
				GasDirection = new byte[capacity];
				LiquidElement = new int[capacity];
				LiquidMass = new float[capacity];
				LiquidTemp = new float[capacity];
				LiquidDirection = new byte[capacity];
				GasFlowMass = new float[capacity];
				LiquidFlowMass = new float[capacity];
			}

			public void EnsureCapacity(int minCapacity)
			{
				if (GasElement.Length >= minCapacity)
					return;
				int newCap = GasElement.Length;
				while (newCap < minCapacity)
					newCap *= 2;
				Array.Resize(ref GasElement, newCap);
				Array.Resize(ref GasMass, newCap);
				Array.Resize(ref GasTemp, newCap);
				Array.Resize(ref GasDirection, newCap);
				Array.Resize(ref LiquidElement, newCap);
				Array.Resize(ref LiquidMass, newCap);
				Array.Resize(ref LiquidTemp, newCap);
				Array.Resize(ref LiquidDirection, newCap);
				Array.Resize(ref GasFlowMass, newCap);
				Array.Resize(ref LiquidFlowMass, newCap);
			}
		}

		private const int INITIAL_PIPE_SLOT_CAPACITY = 256;
		private int[] _cellToPipeSlot;
		private int _pipeSlotCount;
		private int _pipeSlotCapacity;
		private readonly Dictionary<ulong, ClientConduitShadow> _clientShadows = new Dictionary<ulong, ClientConduitShadow>();
		private readonly List<ulong> _stalePlayersScratch = new List<ulong>();

		// Fast-path state: separate per-cell immediate emit timestamps for gas and liquid
		// conduits (both conduit layers can coexist on the same cell), plus per-client queues
		// that LateUpdate flushes once per frame to coalesce bursts into Reliable packets.
		private double[] _lastImmediateEmitGas;
		private double[] _lastImmediateEmitLiquid;
		private readonly Dictionary<ulong, List<ConduitCellUpdate>> _pendingImmediateByClient = new Dictionary<ulong, List<ConduitCellUpdate>>();
		private readonly Stack<List<ConduitCellUpdate>> _immediateListPool = new Stack<List<ConduitCellUpdate>>();

		// ---- Slice 3b: conduit freeze (host) ----
		// Every packet of a tick-edge scan carries the flow, the per-flow tick sequence and the host's elapsedTime remainder
		// (ConduitTickHeader); a client viewing a moving pipe that got nothing this tick gets a header-only pulse. Every
		// packet also carries the host's freeze flag (conduitfreeze=1 and conduitedge=1); when it changes, or a paused world
		// resumes, the shadows are cleared so every client gets the full view again (and with it the new flag).
		/// <summary>Set by ConduitFreezePatches while a ticking ConduitFlow.Sim200ms runs on the host (bit 1 gas, 2 liquid).</summary>
		internal static int HostTickFlowMask;
		private readonly byte[] _tickSeq = new byte[2];
		private bool _scanTickEdge;
		private bool _scanLiquid;
		private byte _scanSeq;
		private byte _scanRemainderQ;
		private bool _scanHostFreeze;
		private bool _lastHostFreeze = true;
		private ulong _pausedWorldMask;
		private readonly HashSet<ulong> _sentThisScan = new HashSet<ulong>();
		private readonly HashSet<ulong> _movingThisScan = new HashSet<ulong>();
		private readonly long[] _hostTicks = new long[2];
		private readonly long[] _hostMovingTicks = new long[2];
		private readonly long[] _hostTickEdgeSends = new long[2];
		private readonly long[] _hostPulses = new long[2];
		private long _fineSends, _flowMassSends, _immediateSuppressed, _freezeFlagResends, _resumeResends;

		internal static bool HostFreezeFlag => HighTickSettings.ConduitFreeze && HighTickSettings.ConduitSimEdge;

		private ConduitContentsPacket NewScanPacket()
		{
			var p = new ConduitContentsPacket();
			p.Tick.HostFreeze = _scanHostFreeze;
			if (_scanTickEdge)
			{
				p.Tick.TickEdge = true;
				p.Tick.Liquid = _scanLiquid;
				p.Tick.Seq = _scanSeq;
				p.Tick.RemainderQ = _scanRemainderQ;
			}
			return p;
		}

		internal void ResetFreezeCounters()
		{
			Array.Clear(_hostTicks, 0, 2);
			Array.Clear(_hostMovingTicks, 0, 2);
			Array.Clear(_hostTickEdgeSends, 0, 2);
			Array.Clear(_hostPulses, 0, 2);
			_fineSends = _flowMassSends = _immediateSuppressed = _freezeFlagResends = _resumeResends = 0;
		}

		internal Dictionary<string, object> DescribeFreezeHost(double elapsed)
		{
			Dictionary<string, object> Flow(int i) => new Dictionary<string, object>
			{
				["ticks"] = _hostTicks[i],
				["ticksPerSec"] = elapsed > 1e-6 ? Math.Round(_hostTicks[i] / elapsed, 3) : 0.0,
				["movingTicks"] = _hostMovingTicks[i],
				["tickEdgeSends"] = _hostTickEdgeSends[i],
				["pulses"] = _hostPulses[i],
				["fineCells"] = i == 0 ? ConduitFineCellRegistry.GasCount : ConduitFineCellRegistry.LiquidCount,
			};
			return new Dictionary<string, object>
			{
				["freezeFlag"] = HostFreezeFlag,
				["fineThreshold"] = HighTickSettings.ConduitFineTemperature,
				["gas"] = Flow(0),
				["liquid"] = Flow(1),
				["pulses"] = _hostPulses[0] + _hostPulses[1],
				["tickEdgeSends"] = _hostTickEdgeSends[0] + _hostTickEdgeSends[1],
				["fineSources"] = ConduitFineCellRegistry.SourceCount,
				["fineSends"] = _fineSends,
				["flowMassSends"] = _flowMassSends,
				["immediateSuppressed"] = _immediateSuppressed,
				["freezeFlagResends"] = _freezeFlagResends,
				["resumeResends"] = _resumeResends,
			};
		}

		/// <summary>Bit per paused world id below 64 (WorldTimelineService); 0 when no world is paused.</summary>
		private static ulong PausedWorldMask()
		{
			if (!WorldTimelineService.HasAnyPausedWorld || ClusterManager.Instance == null) return 0UL;
			ulong mask = 0UL;
			foreach (var w in ClusterManager.Instance.WorldContainers)
			{
				if (w == null) continue;
				int id = w.id;
				if (id >= 0 && id < 64 && WorldTimelineService.IsWorldPaused(id))
					mask |= 1UL << id;
			}
			return mask;
		}
		// ---- end Slice 3b ----

		public static void ForgetPlayer(ulong playerId)
		{
			var inst = Instance;
			if (inst == null) return;
			inst._clientShadows.Remove(playerId);
			if (inst._pendingImmediateByClient.TryGetValue(playerId, out var list))
			{
				list.Clear();
				inst._immediateListPool.Push(list);
				inst._pendingImmediateByClient.Remove(playerId);
			}
		}

		/// <summary>Hot-join / targeted resync / first-join helper: clears this client's conduit shadow and forces immediate next-tick push.</summary>
		public static void ForceRefreshForPlayer(ulong playerId)
		{
			var inst = Instance;
			if (inst == null || !MultiplayerSession.IsHost)
				return;
			inst._clientShadows.Remove(playerId);
			inst._initialized = true;
			inst._initializationTime = MonotonicClock.Seconds - INITIAL_DELAY;
			inst._lastSyncTime = 0.0;
		}

		/// <summary>Clears conduit pipe slot shadows after a live in-place planet swap.</summary>
		public static void OnWorldLiveSwapped(int worldId)
		{
			ConduitFineCellRegistry.MarkDirty(); // Slice 4: W's thermo sensors / regulators were respawned
			var inst = Instance;
			if (inst == null)
				return;
			inst._clientShadows.Clear();
			inst._lastSyncTime = 0.0;
			inst._lastForceRefreshGas = 0.0;
			inst._lastForceRefreshLiquid = 0.0;
			inst._gasShown.Clear();
			inst._liquidShown.Clear();
		}

		// Protocol 39, client: the host frame of the contents each pipe cell shows; older (out-of-order) contents are dropped.
		// Slice 3b: also the element and mass the host gave the cell, in the freeze epoch they were applied in, so a later
		// host value that finds something else there counts a local change overwritten by the host (a phase fight).
		private struct ShownCell
		{
			public uint Frame;
			public int Element;
			public float Mass;
			public int Epoch;
			// The host's flow info for the cell: a pipe network rebuild on the client (any pipe built or removed) resets every
			// conduit's lastFlowInfo, and the host does not resend unchanged cells; frozen clients restore it from here.
			public byte Direction;
			public int FlowElement;
			public float FlowMass;
		}

		/// <summary>
		/// Slice 3b, frozen client, after ConduitFlow.OnUtilityNetworksRebuilt: SOAInfo was rebuilt with no flow info; put the
		/// host's last flow info back on every pipe this epoch has tracked (not on paused worlds' pipes, which show still).
		/// </summary>
		internal void RestoreFlowInfoAfterRebuild(ConduitFlow flow)
		{
			try
			{
				if (flow?.soaInfo == null || Game.Instance == null) return;
				bool liquid = ReferenceEquals(flow, Game.Instance.liquidConduitFlow);
				var shownCells = liquid ? _liquidShown : _gasShown;
				if (shownCells.Count == 0) return;
				int epoch = ConduitClientFreeze.Epoch;
				var soa = flow.soaInfo;
				bool anyPaused = WorldTimelineService.HasAnyPausedWorld;
				int restored = 0;
				for (int i = 0; i < soa.conduits.Count; i++)
				{
					int cell = soa.cells[i];
					if (!shownCells.TryGetValue(cell, out var s) || s.Epoch != epoch) continue;
					if (!ConduitFreezeRules.IsMoving(s.Direction, s.FlowMass)) continue;
					if (anyPaused && WorldTimelineService.IsCellPaused(cell)) continue;
					var current = soa.conduits[i].GetContents(flow);
					var moved = new ConduitFlow.ConduitContents((SimHashes)s.FlowElement, s.FlowMass, current.temperature, current.diseaseIdx, current.diseaseCount);
					soa.SetLastFlowInfo(i, (ConduitFlow.FlowDirections)s.Direction, ref moved);
					restored++;
				}
				ConduitClientFreeze.CountRebuild(restored);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[ConduitFlowSyncer] flow info restore after a pipe rebuild failed: {ex.Message}");
			}
		}
		private readonly Dictionary<int, ShownCell> _gasShown = new Dictionary<int, ShownCell>();
		private readonly Dictionary<int, ShownCell> _liquidShown = new Dictionary<int, ShownCell>();
		public static long StaleConduitEntries;

		public static void ResetOnLevelLoad()
		{
			ConduitClientFreeze.ResetOnLevelLoad(); // Slice 3b
			HostTickFlowMask = 0;
			var inst = Instance;
			if (inst == null) return;
			// Protocol 39: another session's host frames (a restarted host counts from 0 again).
			inst._gasShown.Clear();
			inst._liquidShown.Clear();
			inst._lastHostFreeze = true;
			inst._pausedWorldMask = 0UL;
			inst._sentThisScan.Clear();
			inst._movingThisScan.Clear();
			inst._initialized = false;
			inst._lastSyncTime = 0.0;
			inst._lastForceRefreshGas = 0.0;
			inst._lastForceRefreshLiquid = 0.0;
			inst._forceRefreshCounterGas = 0;
			inst._forceRefreshCounterLiquid = 0;
			inst._lastEdgeTime = double.NegativeInfinity;
			inst._cellToPipeSlot = null;
			inst._pipeSlotCount = 0;
			inst._pipeSlotCapacity = 0;
			inst._clientShadows.Clear();
			inst._stalePlayersScratch.Clear();
			inst._lastImmediateEmitGas = null;
			inst._lastImmediateEmitLiquid = null;
			inst._visitStamp = null;
			inst._visitGen = 0;
			foreach (var list in inst._pendingImmediateByClient.Values)
			{
				list.Clear();
				inst._immediateListPool.Push(list);
			}
			inst._pendingImmediateByClient.Clear();
		}

		private int GetOrAssignPipeSlot(int cell)
		{
			int slot = _cellToPipeSlot[cell];
			if (slot >= 0)
				return slot;

			slot = _pipeSlotCount++;
			_cellToPipeSlot[cell] = slot;
			if (slot >= _pipeSlotCapacity)
			{
				int newCap = Math.Max(INITIAL_PIPE_SLOT_CAPACITY, _pipeSlotCapacity * 2);
				while (newCap <= slot)
					newCap *= 2;
				_pipeSlotCapacity = newCap;
			}
			return slot;
		}

		private ClientConduitShadow GetOrCreateClientShadow(ulong playerId)
		{
			int cap = Math.Max(INITIAL_PIPE_SLOT_CAPACITY, _pipeSlotCapacity);
			if (!_clientShadows.TryGetValue(playerId, out var shadow))
			{
				shadow = new ClientConduitShadow(cap);
				_clientShadows[playerId] = shadow;
			}
			else if (shadow.GasElement.Length < cap)
			{
				shadow.EnsureCapacity(cap);
			}
			return shadow;
		}

		private void PruneDisconnectedShadows()
		{
			if (_clientShadows.Count == 0) return;
			_stalePlayersScratch.Clear();
			foreach (ulong playerId in _clientShadows.Keys)
			{
				if (!MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var player) || player.Connection == null)
					_stalePlayersScratch.Add(playerId);
			}
			for (int i = 0; i < _stalePlayersScratch.Count; i++)
				ForgetPlayer(_stalePlayersScratch[i]);
			_stalePlayersScratch.Clear();
		}

		// Reusable scratch HashSet so the per-cell visibility check does not
		// allocate. GetClientsViewingCell clears it for us.
		private readonly HashSet<ulong> _recipientScratch = new HashSet<ulong>();

		// Throttled stats — log first N then sample, per coding-guidelines.
		private int _ticksSinceLog;
		private const int LOG_EVERY_N_TICKS = 20;

		private void Awake()
		{
			using var _ = Profiler.Scope();

			Instance = this;
		}

		private void Update()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
				return;

			double now = MonotonicClock.Seconds;
			// P1-8: Anchor post-load grace period at host world start, not when the first player connects.
			if (!_initialized)
			{
				_initializationTime = now;
				_initialized = true;
			}

			if (!MultiplayerSession.HasRemotePlayers)
				return;

			if (now - _initializationTime < INITIAL_DELAY)
				return;

			// Phase 1.3: while conduit ticks drive the scans, the timer only covers what changes between ticks (pause).
			if (HighTickSettings.ConduitSimEdge && Shared.Sync.SimEdgeRules.EdgeActive(now, _lastEdgeTime, EDGE_ACTIVE_WINDOW_SECONDS))
				return;

			double syncInterval = HighTickSettings.ConduitSyncIntervalSeconds;
			if (now - _lastSyncTime <= syncInterval)
				return;

			_lastSyncTime = now;

			try
			{
				_timerScans++;
				SyncConduits(now, syncInterval * 3.0, CONDUIT_MASK_GAS | CONDUIT_MASK_LIQUID);
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ConduitFlowSyncer] SyncConduits failed: {ex}");
			}
		}

		/// <summary>
		/// Host, ConduitFlow.Sim200ms postfix on the call that moved <paramref name="flow"/>'s contents (Phase 1.3): scans
		/// that flow's pipes in every client viewport now, inside StepTheSim, so pipes go out with the step they moved in.
		/// </summary>
		public void OnHostConduitTick(ConduitFlow flow)
		{
			try
			{
				if (flow == null || Game.Instance == null || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
					return;
				int mask = ReferenceEquals(flow, Game.Instance.gasConduitFlow) ? CONDUIT_MASK_GAS
					: ReferenceEquals(flow, Game.Instance.liquidConduitFlow) ? CONDUIT_MASK_LIQUID : 0;
				if (mask == 0)
					return;
				double now = MonotonicClock.Seconds;
				if (!_initialized)
				{
					_initializationTime = now;
					_initialized = true;
				}
				if (!MultiplayerSession.HasRemotePlayers || now - _initializationTime < INITIAL_DELAY)
					return;
				_lastEdgeTime = now;
				_edgeScans++;
				// Slice 3b: the tick's sequence and elapsedTime remainder go into every packet of this scan (and the pulses).
				int fi = mask == CONDUIT_MASK_LIQUID ? 1 : 0;
				_hostTicks[fi]++;
				byte seq = unchecked(++_tickSeq[fi]);
				SyncConduits(now, EDGE_FORCE_REFRESH_SECONDS, mask, true, fi == 1, seq, ConduitFreezeRules.QuantizeRemainder(flow.elapsedTime));
			}
			catch (Exception ex)
			{
				_edgeErrors++;
				if (_edgeErrors <= 5 || _edgeErrors % 100 == 0)
					DebugConsole.LogError($"[ConduitFlowSyncer] conduit tick sync failed (#{_edgeErrors}): {ex}");
			}
		}

		public Dictionary<string, object> DescribeEdge() => new Dictionary<string, object>
		{
			["enabled"] = HighTickSettings.ConduitSimEdge,
			["edgeScans"] = _edgeScans,
			["timerScans"] = _timerScans,
			["errors"] = _edgeErrors,
			["lastEdgeAgeS"] = double.IsNegativeInfinity(_lastEdgeTime) ? -1.0 : Math.Round(MonotonicClock.Seconds - _lastEdgeTime, 3),
			["pipeSlots"] = _pipeSlotCount,
			["clients"] = _clientShadows.Count,
		};

		private void SyncConduits(double now, double forceRefreshInterval, int typeMask,
			bool tickEdge = false, bool liquidTick = false, byte tickSeq = 0, byte tickRemainderQ = 0)
		{
			using var _ = Profiler.Scope();

			if (Game.Instance == null) return;
			if (Grid.WidthInCells == 0 || Grid.HeightInCells == 0) return;

			var gasFlow = (typeMask & CONDUIT_MASK_GAS) != 0 ? Game.Instance.gasConduitFlow : null;
			var liquidFlow = (typeMask & CONDUIT_MASK_LIQUID) != 0 ? Game.Instance.liquidConduitFlow : null;
			if (gasFlow == null && liquidFlow == null) return;

			var ws = WorldStateSyncer.Instance;
			if (ws == null) return;

			// ---- Slice 3b: conduit freeze ----
			_scanTickEdge = tickEdge;
			_scanLiquid = liquidTick;
			_scanSeq = tickSeq;
			_scanRemainderQ = tickRemainderQ;
			_scanHostFreeze = HostFreezeFlag;
			_sentThisScan.Clear();
			_movingThisScan.Clear();
			if (_scanHostFreeze != _lastHostFreeze)
			{
				// Clients learn the flag from conduit packets: resend everything in view (also a clean start for the new mode).
				_lastHostFreeze = _scanHostFreeze;
				_clientShadows.Clear();
				_freezeFlagResends++;
				DebugConsole.Log($"[ConduitFlowSyncer] client pipe freeze {(_scanHostFreeze ? "on" : "off")} (conduitfreeze={HighTickSettings.ConduitFreeze} conduitedge={HighTickSettings.ConduitSimEdge}): full resend");
			}
			ulong pausedMask = PausedWorldMask();
			if ((_pausedWorldMask & ~pausedMask) != 0UL)
			{
				// A world resumed: its pipes were not scanned while paused and frozen clients showed them still; resend.
				_clientShadows.Clear();
				_resumeResends++;
			}
			_pausedWorldMask = pausedMask;
			bool fineOn = HighTickSettings.ConduitFineTemperature;
			if (fineOn)
				ConduitFineCellRegistry.EnsureFresh(now);
			// ---- end Slice 3b ----

			// Lazy-init or re-allocate dense pipe slot map if Grid.CellCount changed after a save reload.
			if (_cellToPipeSlot == null || _cellToPipeSlot.Length != Grid.CellCount)
			{
				int count = Grid.CellCount;
				_cellToPipeSlot = new int[count];
				for (int i = 0; i < count; i++)
					_cellToPipeSlot[i] = -1;
				_pipeSlotCount = 0;
				_pipeSlotCapacity = INITIAL_PIPE_SLOT_CAPACITY;
				_clientShadows.Clear();
				_lastImmediateEmitGas = new double[count];
				_lastImmediateEmitLiquid = new double[count];
				_visitStamp = new int[count];
				_visitGen = 0;
				_lastForceRefreshGas = now;
				_lastForceRefreshLiquid = now;
			}

			PruneDisconnectedShadows();

			// Each flow has its own force refresh: on conduit ticks only one of them is scanned per call.
			bool forceGas = false, forceLiquid = false, emptyGas = false, emptyLiquid = false;
			if (gasFlow != null && now - _lastForceRefreshGas >= forceRefreshInterval)
			{
				_lastForceRefreshGas = now;
				forceGas = true;
				emptyGas = (++_forceRefreshCounterGas % 3) == 0;
			}
			if (liquidFlow != null && now - _lastForceRefreshLiquid >= forceRefreshInterval)
			{
				_lastForceRefreshLiquid = now;
				forceLiquid = true;
				emptyLiquid = (++_forceRefreshCounterLiquid % 3) == 0;
			}
			bool forceRefresh = forceGas || forceLiquid;

			_viewportListScratch.Clear();
			ws.GetActiveClientViewports(_viewportListScratch);
			if (_viewportListScratch.Count == 0)
				return;

			bool dedup = _viewportListScratch.Count > 1;
			int gen = 0;
			if (dedup)
			{
				if (_visitStamp == null || _visitStamp.Length != Grid.CellCount)
					_visitStamp = new int[Grid.CellCount];
				gen = ++_visitGen;
				if (gen == 0)
				{
					Array.Clear(_visitStamp, 0, _visitStamp.Length);
					gen = _visitGen = 1;
				}
			}
			int totalSent = 0;
			int pipeCellsScanned = 0;
			int pipeCellsVisible = 0;
			int gasLayer = (int)ObjectLayer.GasConduit;
			int liquidLayer = (int)ObjectLayer.LiquidConduit;
			int gridW = Grid.WidthInCells;
			int gridH = Grid.HeightInCells;
			const int margin = 2;

			for (int v = 0; v < _viewportListScratch.Count; v++)
			{
				var rect = _viewportListScratch[v].Rect;
				int minX = Mathf.Max(0, rect.xMin - margin);
				int maxX = Mathf.Min(gridW - 1, rect.xMax + margin - 1);
				int minY = Mathf.Max(0, rect.yMin - margin);
				int maxY = Mathf.Min(gridH - 1, rect.yMax + margin - 1);

				for (int y = minY; y <= maxY; y++)
				{
					int rowBase = y * gridW;
					for (int x = minX; x <= maxX; x++)
					{
						int cell = rowBase + x;
						if (dedup)
						{
							if (_visitStamp[cell] == gen)
								continue;
							_visitStamp[cell] = gen;
						}

						if (WorldTimelineService.HasAnyPausedWorld && WorldTimelineService.IsCellPaused(cell))
							continue;

						bool hasGas = gasFlow != null && Grid.Objects[cell, gasLayer] != null;
						bool hasLiquid = liquidFlow != null && Grid.Objects[cell, liquidLayer] != null;
						if (!hasGas && !hasLiquid) continue;
						pipeCellsScanned++;

						ws.GetClientsViewingCell(cell, _recipientScratch, margin);
						if (_recipientScratch.Count == 0) continue;
						pipeCellsVisible++;

						int slot = GetOrAssignPipeSlot(cell);

						ConduitFlow.ConduitContents gasContents = default;
						ConduitFlow.ConduitFlowInfo gasFlowInfo = ConduitFlow.ConduitFlowInfo.DEFAULT;
						if (hasGas)
						{
							gasContents = gasFlow.GetContents(cell);
							var conduit = gasFlow.GetConduit(cell);
							if (conduit.idx != -1)
								gasFlowInfo = conduit.GetLastFlowInfo(gasFlow);
						}

						ConduitFlow.ConduitContents liquidContents = default;
						ConduitFlow.ConduitFlowInfo liquidFlowInfo = ConduitFlow.ConduitFlowInfo.DEFAULT;
						if (hasLiquid)
						{
							liquidContents = liquidFlow.GetContents(cell);
							var conduit = liquidFlow.GetConduit(cell);
							if (conduit.idx != -1)
								liquidFlowInfo = conduit.GetLastFlowInfo(liquidFlow);
						}

						// Slice 3b: 0.1 K cells next to pipe thermo sensors / thermo regulators; does the ticked flow move here?
						bool fineGas = fineOn && hasGas && ConduitFineCellRegistry.IsFine(cell, false);
						bool fineLiquid = fineOn && hasLiquid && ConduitFineCellRegistry.IsFine(cell, true);
						bool movingHere = tickEdge && (liquidTick
							? hasLiquid && ConduitFreezeRules.IsMoving((byte)liquidFlowInfo.direction, liquidFlowInfo.contents.mass)
							: hasGas && ConduitFreezeRules.IsMoving((byte)gasFlowInfo.direction, gasFlowInfo.contents.mass));

						foreach (ulong playerId in _recipientScratch)
						{
							if (ONI_Together.SharedUniverse.LiveWorldSwapService.HasAnyPendingClientAcks
								&& ONI_Together.SharedUniverse.LiveWorldSwapService.IsClientPendingSwapForCell(playerId, cell))
								continue;
							if (movingHere)
								_movingThisScan.Add(playerId);
							var shadow = GetOrCreateClientShadow(playerId);
							_cellUpdateScratch.Clear();

							if (hasGas)
								MaybeQueueSlot(cell, slot, ConduitContentsPacket.CONDUIT_GAS, gasContents, gasFlowInfo,
									shadow.GasElement, shadow.GasMass, shadow.GasTemp, shadow.GasDirection, shadow.GasFlowMass,
									_cellUpdateScratch, forceGas, emptyGas, fineGas);
							if (hasLiquid)
								MaybeQueueSlot(cell, slot, ConduitContentsPacket.CONDUIT_LIQUID, liquidContents, liquidFlowInfo,
									shadow.LiquidElement, shadow.LiquidMass, shadow.LiquidTemp, shadow.LiquidDirection, shadow.LiquidFlowMass,
									_cellUpdateScratch, forceLiquid, emptyLiquid, fineLiquid);

							if (_cellUpdateScratch.Count == 0)
								continue;

							if (!_perClientPackets.TryGetValue(playerId, out var clientPacket))
							{
								clientPacket = NewScanPacket();
								_perClientPackets[playerId] = clientPacket;
							}
							for (int u = 0; u < _cellUpdateScratch.Count; u++)
								clientPacket.Add(_cellUpdateScratch[u]);

							if (clientPacket.IsFull)
							{
								PacketSender.SendToPlayer(playerId, clientPacket, PacketSendMode.Unreliable);
								totalSent += clientPacket.Updates.Count;
								_sentThisScan.Add(playerId);
								_perClientPackets[playerId] = NewScanPacket();
							}
						}
					}
				}
			}

			foreach (var kvp in _perClientPackets)
			{
				if (kvp.Value.Updates.Count > 0)
				{
					PacketSender.SendToPlayer(kvp.Key, kvp.Value, PacketSendMode.Unreliable);
					totalSent += kvp.Value.Updates.Count;
					_sentThisScan.Add(kvp.Key);
				}
			}
			_perClientPackets.Clear();

			// ---- Slice 3b: tick-edge pulses ----
			// A homogeneous loop in steady flow changes nothing, so nothing above went to its viewers: they still need the tick
			// to re-phase (a header-only packet, unreliable like the contents: a lost one costs one tick of waiting).
			if (tickEdge)
			{
				int fi = liquidTick ? 1 : 0;
				foreach (ulong playerId in _movingThisScan)
				{
					if (!ConduitFreezeRules.ShouldSendPulse(true, _scanHostFreeze, true, _sentThisScan.Contains(playerId)))
						continue;
					PacketSender.SendToPlayer(playerId, NewScanPacket(), PacketSendMode.Unreliable);
					_hostPulses[fi]++;
					_sentThisScan.Add(playerId);
				}
				_hostTickEdgeSends[fi] += _sentThisScan.Count;
				if (_movingThisScan.Count > 0)
					_hostMovingTicks[fi]++;
			}
			_scanTickEdge = false;
			// ---- end Slice 3b ----

			if (++_ticksSinceLog >= LOG_EVERY_N_TICKS && totalSent > 0)
			{
				_ticksSinceLog = 0;
				DebugConsole.Log($"[ConduitFlowSyncer] tick: pipes scanned={pipeCellsScanned}, visible={pipeCellsVisible}, slots={_pipeSlotCount}, clients={_clientShadows.Count}, updates sent={totalSent}, force={forceRefresh}");
			}
		}

		private readonly List<(ulong PlayerId, RectInt Rect)> _viewportListScratch = new List<(ulong, RectInt)>();
		private int[] _visitStamp;
		private int _visitGen;
		private readonly List<ConduitCellUpdate> _cellUpdateScratch = new List<ConduitCellUpdate>(2);
		private readonly Dictionary<ulong, ConduitContentsPacket> _perClientPackets = new Dictionary<ulong, ConduitContentsPacket>();

		// Emit the cell's contents for a specific client if it changed since that client's last shadow,
		// or unconditionally during a force-refresh tick (catches packet drops).
		// Slice 3b: the moved mass counts as a change too (frozen clients keep the host's flow info until it changes), and a
		// fine cell (next to a pipe thermo sensor or a thermo regulator / aquatuner) goes out from 0.1 K instead of 0.5 K.
		private void MaybeQueueSlot(int cell, int slot, byte conduitType,
			in ConduitFlow.ConduitContents c, in ConduitFlow.ConduitFlowInfo flowInfo,
			int[] shadowEl, float[] shadowMass, float[] shadowTemp, byte[] shadowDirection, float[] shadowFlowMass,
			List<ConduitCellUpdate> updates, bool forceRefresh, bool includeEmptyOnForce, bool fine)
		{
			int el = (int)c.element;
			byte direction = (byte)flowInfo.direction;
			float flowMass = direction != 0 ? flowInfo.contents.mass : 0f;

			if (!forceRefresh)
			{
				var shown = new ConduitSlotState { Element = shadowEl[slot], Mass = shadowMass[slot], Temperature = shadowTemp[slot], Direction = shadowDirection[slot], FlowMass = shadowFlowMass[slot] };
				var now = new ConduitSlotState { Element = el, Mass = c.mass, Temperature = c.temperature, Direction = direction, FlowMass = flowMass };
				var change = ConduitFreezeRules.Compare(shown, now, fine);
				if (change == ConduitSlotChange.None) return;
				if (change == ConduitSlotChange.FineOnly)
					_fineSends++;
				else if (el == shown.Element && direction == shown.Direction && Mathf.Abs(c.mass - shown.Mass) <= MASS_THRESHOLD
					&& Mathf.Abs(c.temperature - shown.Temperature) <= TEMP_THRESHOLD)
					_flowMassSends++; // only the moved mass changed (sent since Slice 3b)
			}
			else if (!includeEmptyOnForce && c.mass <= 0f && shadowEl[slot] == 0 && shadowMass[slot] <= 0f)
			{
				// Skip re-asserting still-empty cells on ordinary force ticks, but sweep them every 3rd force tick
				// (~13.5s) so a dropped non-empty -> empty packet cannot leave a ghost blob in a client's pipe forever.
				return;
			}

			shadowEl[slot] = el;
			shadowMass[slot] = c.mass;
			shadowTemp[slot] = c.temperature;
			shadowDirection[slot] = direction;
			shadowFlowMass[slot] = flowMass;

			updates.Add(new ConduitCellUpdate
			{
				Cell = cell,
				ConduitType = conduitType,
				Element = el,
				Mass = c.mass,
				Temperature = c.temperature,
				DiseaseIdx = c.diseaseIdx,
				DiseaseCount = c.diseaseCount,
				FlowDirection = direction,
				FlowElement = (int)flowInfo.contents.element,
				FlowMass = flowInfo.contents.mass,
			});
		}

		// Client-side apply. Called from ConduitContentsPacket.OnDispatched.
		// Uses the publicised ConduitFlow.SetContents for a direct overwrite —
		// no Remove + Add side effects, no in-flight delta loss.
		public void OnContentsReceived(ConduitContentsPacket packet)
		{
			using var _ = Profiler.Scope();

			if (Game.Instance == null || packet == null) return;

			// ---- Slice 3b: conduit freeze ----
			// The host's flag comes with every packet; a frozen client's first packet of a new host tick re-phases that flow
			// (lastUpdateTime, elapsedTime, frame start of every pipe) before the tick's contents are applied.
			ConduitClientFreeze.OnHostFlag(packet.Tick.HostFreeze);
			bool frozen = ConduitClientFreeze.Active;
			int epoch = ConduitClientFreeze.Epoch;
			ConduitFlow tickFlow = null;
			bool runUpdatersAfter = false;
			bool empty = packet.Updates == null || packet.Updates.Count == 0;
			if (frozen && packet.Tick.TickEdge)
			{
				tickFlow = packet.Tick.Liquid ? Game.Instance.liquidConduitFlow : Game.Instance.gasConduitFlow;
				if (tickFlow != null)
					ConduitClientFreeze.OnTickEdge(tickFlow, packet.Tick.Liquid, packet.Tick.Seq, packet.Tick.RemainderQ, empty, out runUpdatersAfter);
			}
			if (empty)
			{
				if (runUpdatersAfter) ConduitClientFreeze.RunUpdatersNow(tickFlow);
				return;
			}
			// ---- end Slice 3b ----

			var gasFlow = Game.Instance.gasConduitFlow;
			var liquidFlow = Game.Instance.liquidConduitFlow;

			foreach (var u in packet.Updates)
			{
				try
				{
					var flow = u.ConduitType == ConduitContentsPacket.CONDUIT_GAS ? gasFlow : liquidFlow;
					if (flow == null) continue;
					if (!Grid.IsValidCell(u.Cell)) continue;
					var shownCells = u.ConduitType == ConduitContentsPacket.CONDUIT_GAS ? _gasShown : _liquidShown;
					bool hadShown = shownCells.TryGetValue(u.Cell, out var shown);
					if (hadShown && packet.HostFrame < shown.Frame)
					{
						StaleConduitEntries++;
						continue;
					}
					int layer = u.ConduitType == ConduitContentsPacket.CONDUIT_GAS
						? (int)ObjectLayer.GasConduit
						: (int)ObjectLayer.LiquidConduit;
					if (Grid.Objects[u.Cell, layer] == null)
					{
						shownCells[u.Cell] = new ShownCell { Frame = packet.HostFrame, Epoch = -1 };
						continue; // pipe not built yet on client
					}

					// Slice 3b: the cell no longer holds the host's last value (in this freeze epoch): a local change, overwritten now.
					bool tracked = hadShown && shown.Epoch == epoch;
					if (tracked)
					{
						// The grid node holds element and mass (GetContents(int) adds temperature and can log an error).
						var current = flow.grid[u.Cell].contents;
						if (ConduitFreezeRules.IsLocalChange(shown.Element, shown.Mass, (int)current.element, current.mass))
							ConduitClientFreeze.CountLocalOverwrite(frozen);
					}
					shownCells[u.Cell] = new ShownCell
					{
						Frame = packet.HostFrame, Element = u.Element, Mass = u.Mass, Epoch = epoch,
						Direction = u.FlowDirection, FlowElement = u.FlowElement, FlowMass = u.FlowDirection != 0 ? u.FlowMass : 0f,
					};

					var syncedContents = new ConduitFlow.ConduitContents(
						(SimHashes)u.Element,
						u.Mass,
						u.Temperature,
						u.DiseaseIdx,
						u.DiseaseCount);
					flow.SetContents(u.Cell, syncedContents);

					// ConduitFlowVisualizer animates from SOA lastFlowInfo rather than
					// the grid contents. Apply both pieces of state on frozen clients.
					var conduit = flow.GetConduit(u.Cell);
					if (conduit.idx != -1)
					{
						var soa = flow.soaInfo;
						// Slice 3b: a frozen client's frame start normally changes only at the host's ticks (matching vanilla's
						// BeginFrame) so neighbour arrivals do not double-render. Out-of-tick updates (paused/force/immediate)
						// and in-place empties/drains/element-swaps with no outgoing flow must sync initialContents right away
						// so emptied stationary pipes never leave a permanent ghost liquid/gas blob.
						var init = soa.initialContents[conduit.idx];
						if (ConduitFreezeRules.ShouldSyncInitialContents(
							frozen, tracked, packet.Tick.TickEdge, u.FlowDirection, u.Element, u.Mass, (int)init.element, init.mass))
						{
							soa.initialContents[conduit.idx] = syncedContents;
						}
						soa.ResetLastFlowInfo(conduit.idx);
						if (u.FlowDirection != (byte)ConduitFlow.FlowDirections.None && u.FlowMass > 0f)
						{
							var movedContents = new ConduitFlow.ConduitContents(
								(SimHashes)u.FlowElement,
								u.FlowMass,
								u.Temperature,
								u.DiseaseIdx,
								u.DiseaseCount);
							soa.SetLastFlowInfo(conduit.idx, (ConduitFlow.FlowDirections)u.FlowDirection, ref movedContents);
						}
					}
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[ConduitFlowSyncer] apply failed for cell {u.Cell}: {ex}");
				}
			}
			if (runUpdatersAfter) ConduitClientFreeze.RunUpdatersNow(tickFlow); // Slice 3b: the client's tick, on the host's contents
		}

		// Event-driven fast path: called from the AddElement Harmony Postfix
		// when a cell transitions empty → non-empty on the host. Scoped to
		// clients currently viewing the cell so off-screen bursts do not waste
		// bandwidth or corrupt other clients' per-client shadows.
		public void EnqueueImmediate(int cell, byte conduitType, ConduitFlow.ConduitContents c)
		{
			try
			{
				if (!MultiplayerSession.IsHost) return;
				if (!MultiplayerSession.HasRemotePlayers) return;
				double now = MonotonicClock.Seconds;
				if (!_initialized || now - _initializationTime < INITIAL_DELAY) return;
				if (_cellToPipeSlot == null || !Grid.IsValidCell(cell) || cell >= _cellToPipeSlot.Length) return;
				// Slice 3b: inside a ticking ConduitFlow.Sim200ms (updaters: pump outputs refilled after the network moved them
				// empty) the tick-edge scan at its end sends these cells with their real flow info; an immediate entry (direction
				// None, sent later in LateUpdate with the same host frame) would stop their balls on frozen clients.
				int typeBit = conduitType == ConduitContentsPacket.CONDUIT_GAS ? CONDUIT_MASK_GAS : CONDUIT_MASK_LIQUID;
				if (HighTickSettings.ConduitSimEdge && (HostTickFlowMask & typeBit) != 0)
				{
					_immediateSuppressed++;
					return;
				}

				double[] emitTimes = conduitType == ConduitContentsPacket.CONDUIT_GAS
					? _lastImmediateEmitGas
					: _lastImmediateEmitLiquid;
				if (emitTimes == null || cell >= emitTimes.Length) return;

				var ws = WorldStateSyncer.Instance;
				if (ws == null) return;
				ws.GetClientsViewingCell(cell, _recipientScratch, 2);
				if (_recipientScratch.Count == 0) return;

				double immediateLimit = HighTickSettings.ConduitSyncIntervalSeconds;
				if (now - emitTimes[cell] < immediateLimit) return;
				emitTimes[cell] = now;

				int slot = GetOrAssignPipeSlot(cell);
				int el = (int)c.element;
				// Slice 3b: the cell's real last flow info (what left it in the last tick), not None: a cell refilled between
				// ticks (a thermo aquatuner's output, filled from its own Sim200ms) still shows its moving ball on frozen clients.
				var flowNow = conduitType == ConduitContentsPacket.CONDUIT_GAS ? Game.Instance?.gasConduitFlow : Game.Instance?.liquidConduitFlow;
				var lastFlow = ConduitFlow.ConduitFlowInfo.DEFAULT;
				if (flowNow != null)
				{
					var conduit = flowNow.GetConduit(cell);
					if (conduit.idx != -1)
						lastFlow = conduit.GetLastFlowInfo(flowNow);
				}
				byte flowDirection = (byte)lastFlow.direction;
				float flowMass = flowDirection != 0 ? lastFlow.contents.mass : 0f;
				var update = new ConduitCellUpdate
				{
					Cell = cell,
					ConduitType = conduitType,
					Element = el,
					Mass = c.mass,
					Temperature = c.temperature,
					DiseaseIdx = c.diseaseIdx,
					DiseaseCount = c.diseaseCount,
					FlowDirection = flowDirection,
					FlowElement = flowDirection != 0 ? (int)lastFlow.contents.element : el,
					FlowMass = flowMass,
				};

				foreach (ulong playerId in _recipientScratch)
				{
					// Keep only each recipient's shadow in lockstep so other clients still get the
					// current state when they pan to this cell later.
					var shadow = GetOrCreateClientShadow(playerId);
					if (conduitType == ConduitContentsPacket.CONDUIT_GAS)
					{
						shadow.GasElement[slot] = el;
						shadow.GasMass[slot] = c.mass;
						shadow.GasTemp[slot] = c.temperature;
						shadow.GasDirection[slot] = flowDirection;
						shadow.GasFlowMass[slot] = flowMass;
					}
					else
					{
						shadow.LiquidElement[slot] = el;
						shadow.LiquidMass[slot] = c.mass;
						shadow.LiquidTemp[slot] = c.temperature;
						shadow.LiquidDirection[slot] = flowDirection;
						shadow.LiquidFlowMass[slot] = flowMass;
					}

					if (!_pendingImmediateByClient.TryGetValue(playerId, out var list))
					{
						list = _immediateListPool.Count > 0 ? _immediateListPool.Pop() : new List<ConduitCellUpdate>(16);
						_pendingImmediateByClient[playerId] = list;
					}
					list.Add(update);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ConduitFlowSyncer] EnqueueImmediate failed for cell {cell}: {ex}");
			}
		}

		// End-of-frame flush: coalesces every empty→non-empty event accumulated
		// this frame per viewing client into MTU-safe Reliable packets.
		private void LateUpdate()
		{
			if (_pendingImmediateByClient.Count == 0) return;
			if (!MultiplayerSession.IsHost)
			{
				foreach (var list in _pendingImmediateByClient.Values)
				{
					list.Clear();
					_immediateListPool.Push(list);
				}
				_pendingImmediateByClient.Clear();
				return;
			}

			try
			{
				foreach (var kvp in _pendingImmediateByClient)
				{
					ulong playerId = kvp.Key;
					var list = kvp.Value;
					if (list.Count == 0) continue;

					var packet = new ConduitContentsPacket();
					packet.Tick.HostFreeze = HostFreezeFlag; // Slice 3b: not a tick edge
					for (int j = 0; j < list.Count; j++)
					{
						packet.Add(list[j]);
						if (packet.IsFull)
						{
							PacketSender.SendToPlayer(playerId, packet, PacketSendMode.Reliable);
							packet = new ConduitContentsPacket();
							packet.Tick.HostFreeze = HostFreezeFlag;
						}
					}
					if (packet.Updates.Count > 0)
						PacketSender.SendToPlayer(playerId, packet, PacketSendMode.Reliable);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ConduitFlowSyncer] LateUpdate flush failed: {ex}");
			}
			finally
			{
				foreach (var list in _pendingImmediateByClient.Values)
				{
					list.Clear();
					_immediateListPool.Push(list);
				}
				_pendingImmediateByClient.Clear();
			}
		}
	}
}
