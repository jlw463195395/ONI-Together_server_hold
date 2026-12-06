using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Transport.Steamworks;
using Shared.Profiling;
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
	public class ConduitFlowSyncer : MonoBehaviour
	{
		public static ConduitFlowSyncer Instance { get; private set; }

		private const float SYNC_INTERVAL = 1.5f;        // delta cadence — matches WorldStateSyncer.GAS_SYNC_INTERVAL
		private const float FORCE_REFRESH_INTERVAL = 4.5f; // full re-emit cadence; 3x delta is the smallest spacing that does not duplicate the delta tick
		private const float INITIAL_DELAY = 5f;
		// 31 bytes/update including visual flow direction/element/mass. 35 updates
		// remain below Steam P2P's ~1200 byte unreliable MTU.
		private const int MAX_UPDATES_PER_PACKET = 35;
		private const float MASS_THRESHOLD = 0.01f;      // 10 g
		private const float TEMP_THRESHOLD = 0.5f;       // 0.5 K

		// Per-cell rate limit for the event-driven "empty→non-empty" fast path.
		// Matches SYNC_INTERVAL: if a cell already fired immediately within the
		// last interval, the next sweep tick is already scheduled and would
		// re-broadcast the same state anyway. Defers to invariant #2's "min
		// interval floor" requirement.
		private const float IMMEDIATE_RATE_LIMIT = 1.5f;

		private float _lastSyncTime;
		private float _lastForceRefresh;
		private bool _initialized;
		private float _initializationTime;

		// Shadow grids: track last-broadcast state per cell, per conduit type,
		// so delta ticks only send actual changes. Sized to Grid.CellCount on
		// first use. Force-refresh ticks ignore these and emit everything.
		private int[] _shadowGasElement;
		private float[] _shadowGasMass;
		private float[] _shadowGasTemp;
		private byte[] _shadowGasDirection;
		private int[] _shadowLiquidElement;
		private float[] _shadowLiquidMass;
		private float[] _shadowLiquidTemp;
		private byte[] _shadowLiquidDirection;

		// Fast-path state: separate per-cell immediate emit timestamps for gas and liquid
		// conduits (both conduit layers can coexist on the same cell), plus an accumulator
		// that LateUpdate flushes once per frame to coalesce bursts into Reliable packets.
		private float[] _lastImmediateEmitGas;
		private float[] _lastImmediateEmitLiquid;
		private int _forceRefreshCounter;
		private readonly List<ConduitCellUpdate> _pendingImmediate = new List<ConduitCellUpdate>(64);

		public static void ResetOnLevelLoad()
		{
			var inst = Instance;
			if (inst == null) return;
			inst._initialized = false;
			inst._lastSyncTime = 0f;
			inst._lastForceRefresh = 0f;
			inst._forceRefreshCounter = 0;
			inst._shadowGasElement = null;
			inst._shadowGasMass = null;
			inst._shadowGasTemp = null;
			inst._shadowGasDirection = null;
			inst._shadowLiquidElement = null;
			inst._shadowLiquidMass = null;
			inst._shadowLiquidTemp = null;
			inst._shadowLiquidDirection = null;
			inst._lastImmediateEmitGas = null;
			inst._lastImmediateEmitLiquid = null;
			inst._visitStamp = null;
			inst._visitGen = 0;
			inst._pendingImmediate.Clear();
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

			if (MultiplayerSession.ConnectedPlayers.Count == 0)
				return;

			if (!_initialized)
			{
				_initializationTime = Time.unscaledTime;
				_initialized = true;
				return;
			}

			if (Time.unscaledTime - _initializationTime < INITIAL_DELAY)
				return;

			if (Time.unscaledTime - _lastSyncTime <= SYNC_INTERVAL)
				return;

			_lastSyncTime = Time.unscaledTime;

			try
			{
				SyncConduits();
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ConduitFlowSyncer] SyncConduits failed: {ex}");
			}
		}

		private void SyncConduits()
		{
			using var _ = Profiler.Scope();

			if (Game.Instance == null) return;
			if (Grid.WidthInCells == 0 || Grid.HeightInCells == 0) return;

			var gasFlow = Game.Instance.gasConduitFlow;
			var liquidFlow = Game.Instance.liquidConduitFlow;
			if (gasFlow == null && liquidFlow == null) return;

			var ws = WorldStateSyncer.Instance;
			if (ws == null) return;

			// Lazy-init or re-allocate shadow arrays if Grid.CellCount changed after a save reload.
			if (_shadowGasElement == null || _shadowGasElement.Length != Grid.CellCount)
			{
				_shadowGasElement = new int[Grid.CellCount];
				_shadowGasMass = new float[Grid.CellCount];
				_shadowGasTemp = new float[Grid.CellCount];
				_shadowGasDirection = new byte[Grid.CellCount];
				_shadowLiquidElement = new int[Grid.CellCount];
				_shadowLiquidMass = new float[Grid.CellCount];
				_shadowLiquidTemp = new float[Grid.CellCount];
				_shadowLiquidDirection = new byte[Grid.CellCount];
				_lastImmediateEmitGas = new float[Grid.CellCount];
				_lastImmediateEmitLiquid = new float[Grid.CellCount];
				_visitStamp = new int[Grid.CellCount];
				_visitGen = 0;
				PrimeShadow(gasFlow, (int)ObjectLayer.GasConduit, _shadowGasElement, _shadowGasMass, _shadowGasTemp, _shadowGasDirection);
				PrimeShadow(liquidFlow, (int)ObjectLayer.LiquidConduit, _shadowLiquidElement, _shadowLiquidMass, _shadowLiquidTemp, _shadowLiquidDirection);
				_lastForceRefresh = Time.unscaledTime;
				return;
			}

			bool forceRefresh = (Time.unscaledTime - _lastForceRefresh) >= FORCE_REFRESH_INTERVAL;
			bool includeEmptyOnForce = false;
			if (forceRefresh)
			{
				_lastForceRefresh = Time.unscaledTime;
				includeEmptyOnForce = (++_forceRefreshCounter % 3) == 0;
			}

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

						bool hasGas = gasFlow != null && Grid.Objects[cell, gasLayer] != null;
						bool hasLiquid = liquidFlow != null && Grid.Objects[cell, liquidLayer] != null;
						if (!hasGas && !hasLiquid) continue;
						pipeCellsScanned++;

						ws.GetClientsViewingCell(cell, _recipientScratch, margin);
						if (_recipientScratch.Count == 0) continue;
						pipeCellsVisible++;

						_cellUpdateScratch.Clear();
						if (hasGas)
							MaybeQueueCell(gasFlow, cell, ConduitContentsPacket.CONDUIT_GAS,
								_shadowGasElement, _shadowGasMass, _shadowGasTemp, _shadowGasDirection,
								_cellUpdateScratch, forceRefresh, includeEmptyOnForce);
						if (hasLiquid)
							MaybeQueueCell(liquidFlow, cell, ConduitContentsPacket.CONDUIT_LIQUID,
								_shadowLiquidElement, _shadowLiquidMass, _shadowLiquidTemp, _shadowLiquidDirection,
								_cellUpdateScratch, forceRefresh, includeEmptyOnForce);

						if (_cellUpdateScratch.Count == 0)
							continue;

						foreach (ulong playerId in _recipientScratch)
						{
							if (!_perClientPackets.TryGetValue(playerId, out var clientPacket))
							{
								clientPacket = new ConduitContentsPacket();
								_perClientPackets[playerId] = clientPacket;
							}
							for (int u = 0; u < _cellUpdateScratch.Count; u++)
								clientPacket.Updates.Add(_cellUpdateScratch[u]);

							if (clientPacket.Updates.Count >= MAX_UPDATES_PER_PACKET)
							{
								PacketSender.SendToPlayer(playerId, clientPacket, PacketSendMode.Unreliable);
								totalSent += clientPacket.Updates.Count;
								_perClientPackets[playerId] = new ConduitContentsPacket();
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
				}
			}
			_perClientPackets.Clear();

			if (++_ticksSinceLog >= LOG_EVERY_N_TICKS && totalSent > 0)
			{
				_ticksSinceLog = 0;
				DebugConsole.Log($"[ConduitFlowSyncer] tick: pipes scanned={pipeCellsScanned}, visible={pipeCellsVisible}, updates sent={totalSent}, force={forceRefresh}");
			}
		}

		private readonly List<(ulong PlayerId, RectInt Rect)> _viewportListScratch = new List<(ulong, RectInt)>();
		private int[] _visitStamp;
		private int _visitGen;
		private readonly List<ConduitCellUpdate> _cellUpdateScratch = new List<ConduitCellUpdate>(2);
		private readonly Dictionary<ulong, ConduitContentsPacket> _perClientPackets = new Dictionary<ulong, ConduitContentsPacket>();

		private static void PrimeShadow(ConduitFlow flow, int objectLayer, int[] shadowEl, float[] shadowMass, float[] shadowTemp, byte[] shadowDirection)
		{
			if (flow == null) return;
			for (int cell = 0; cell < Grid.CellCount; cell++)
			{
				if (Grid.Objects[cell, objectLayer] == null) continue;
				var c = flow.GetContents(cell);
				shadowEl[cell] = (int)c.element;
				shadowMass[cell] = c.mass;
				shadowTemp[cell] = c.temperature;
				var conduit = flow.GetConduit(cell);
				if (conduit.idx != -1)
					shadowDirection[cell] = (byte)conduit.GetLastFlowInfo(flow).direction;
			}
		}

		// Emit the cell's contents if it changed since last broadcast, or
		// unconditionally during a force-refresh tick (catches packet drops).
		private static void MaybeQueueCell(ConduitFlow flow, int cell, byte conduitType,
			int[] shadowEl, float[] shadowMass, float[] shadowTemp, byte[] shadowDirection,
			List<ConduitCellUpdate> updates, bool forceRefresh, bool includeEmptyOnForce)
		{
			var c = flow.GetContents(cell);
			int el = (int)c.element;
			var conduit = flow.GetConduit(cell);
			var flowInfo = conduit.idx != -1
				? conduit.GetLastFlowInfo(flow)
				: ConduitFlow.ConduitFlowInfo.DEFAULT;
			byte direction = (byte)flowInfo.direction;

			if (!forceRefresh)
			{
				bool changed =
					el != shadowEl[cell]
					|| Mathf.Abs(c.mass - shadowMass[cell]) > MASS_THRESHOLD
					|| Mathf.Abs(c.temperature - shadowTemp[cell]) > TEMP_THRESHOLD
					|| direction != shadowDirection[cell];
				if (!changed) return;
			}
			else if (!includeEmptyOnForce && c.mass <= 0f && shadowEl[cell] == 0 && shadowMass[cell] <= 0f)
			{
				// Skip re-asserting still-empty cells on ordinary force ticks, but sweep them every 3rd force tick
				// (~13.5s) so a dropped non-empty -> empty packet cannot leave a ghost blob in a client's pipe forever.
				return;
			}

			shadowEl[cell] = el;
			shadowMass[cell] = c.mass;
			shadowTemp[cell] = c.temperature;
			shadowDirection[cell] = direction;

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

			if (Game.Instance == null) return;
			if (packet?.Updates == null || packet.Updates.Count == 0) return;

			var gasFlow = Game.Instance.gasConduitFlow;
			var liquidFlow = Game.Instance.liquidConduitFlow;

			foreach (var u in packet.Updates)
			{
				try
				{
					var flow = u.ConduitType == ConduitContentsPacket.CONDUIT_GAS ? gasFlow : liquidFlow;
					if (flow == null) continue;
					if (!Grid.IsValidCell(u.Cell)) continue;
					int layer = u.ConduitType == ConduitContentsPacket.CONDUIT_GAS
						? (int)ObjectLayer.GasConduit
						: (int)ObjectLayer.LiquidConduit;
					if (Grid.Objects[u.Cell, layer] == null) continue; // pipe not built yet on client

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
						soa.initialContents[conduit.idx] = syncedContents;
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
		}

		// Event-driven fast path: called from the AddElement Harmony Postfix
		// when a cell transitions empty → non-empty on the host. Per-cell rate
		// limit + end-of-frame coalescing keep steady-state flow on the sweep
		// (invariant #2 floor) while letting valve-open and pipe-connect
		// moments land within one Steam P2P RTT.
		public void EnqueueImmediate(int cell, byte conduitType, ConduitFlow.ConduitContents c)
		{
			try
			{
				if (!MultiplayerSession.IsHost) return;
				if (MultiplayerSession.ConnectedPlayers.Count == 0) return;
				if (!_initialized || Time.unscaledTime - _initializationTime < INITIAL_DELAY) return;
				float[] emitTimes = conduitType == ConduitContentsPacket.CONDUIT_GAS
					? _lastImmediateEmitGas
					: _lastImmediateEmitLiquid;
				if (emitTimes == null || !Grid.IsValidCell(cell) || cell >= emitTimes.Length) return;

				float now = Time.unscaledTime;
				if (now - emitTimes[cell] < IMMEDIATE_RATE_LIMIT) return;
				emitTimes[cell] = now;

				// Keep the sweep's shadow in lockstep so the next 1.5 s tick
				// doesn't re-broadcast the same state.
				int el = (int)c.element;
				if (conduitType == ConduitContentsPacket.CONDUIT_GAS)
				{
					_shadowGasElement[cell] = el;
					_shadowGasMass[cell] = c.mass;
					_shadowGasTemp[cell] = c.temperature;
					_shadowGasDirection[cell] = (byte)ConduitFlow.FlowDirections.None;
				}
				else
				{
					_shadowLiquidElement[cell] = el;
					_shadowLiquidMass[cell] = c.mass;
					_shadowLiquidTemp[cell] = c.temperature;
					_shadowLiquidDirection[cell] = (byte)ConduitFlow.FlowDirections.None;
				}

				_pendingImmediate.Add(new ConduitCellUpdate
				{
					Cell = cell,
					ConduitType = conduitType,
					Element = el,
					Mass = c.mass,
					Temperature = c.temperature,
					DiseaseIdx = c.diseaseIdx,
					DiseaseCount = c.diseaseCount,
					FlowDirection = (byte)ConduitFlow.FlowDirections.None,
					FlowElement = (int)c.element,
					FlowMass = 0f,
				});
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ConduitFlowSyncer] EnqueueImmediate failed for cell {cell}: {ex}");
			}
		}

		// End-of-frame flush: coalesces every empty→non-empty event accumulated
		// this frame into a single Reliable packet. Avoids fan-out under bursts
		// (e.g. a reservoir dumping into 50+ cells in one Sim200ms tick).
		private void LateUpdate()
		{
			if (_pendingImmediate.Count == 0) return;
			if (!MultiplayerSession.IsHost) return;

			try
			{
				if (_pendingImmediate.Count <= MAX_UPDATES_PER_PACKET)
				{
					var packet = new ConduitContentsPacket();
					packet.Updates.AddRange(_pendingImmediate);
					PacketSender.SendToAllClients(packet, PacketSendMode.Reliable);
				}
				else
				{
					// Honour the MTU cap even on bursts. Split into multiple
					// Reliable packets rather than one oversize fragmented one.
					for (int i = 0; i < _pendingImmediate.Count; i += MAX_UPDATES_PER_PACKET)
					{
						var packet = new ConduitContentsPacket();
						int end = System.Math.Min(i + MAX_UPDATES_PER_PACKET, _pendingImmediate.Count);
						for (int j = i; j < end; j++) packet.Updates.Add(_pendingImmediate[j]);
						PacketSender.SendToAllClients(packet, PacketSendMode.Reliable);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ConduitFlowSyncer] LateUpdate flush failed: {ex}");
			}
			finally
			{
				_pendingImmediate.Clear();
			}
		}
	}
}
