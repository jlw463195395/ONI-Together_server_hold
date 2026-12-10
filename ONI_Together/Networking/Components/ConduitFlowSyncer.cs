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
		private float[] _lastImmediateEmitGas;
		private float[] _lastImmediateEmitLiquid;
		private int _forceRefreshCounter;
		private readonly Dictionary<ulong, List<ConduitCellUpdate>> _pendingImmediateByClient = new Dictionary<ulong, List<ConduitCellUpdate>>();
		private readonly Stack<List<ConduitCellUpdate>> _immediateListPool = new Stack<List<ConduitCellUpdate>>();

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

		public static void ResetOnLevelLoad()
		{
			var inst = Instance;
			if (inst == null) return;
			inst._initialized = false;
			inst._lastSyncTime = 0f;
			inst._lastForceRefresh = 0f;
			inst._forceRefreshCounter = 0;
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
				_lastImmediateEmitGas = new float[count];
				_lastImmediateEmitLiquid = new float[count];
				_visitStamp = new int[count];
				_visitGen = 0;
				_lastForceRefresh = Time.unscaledTime;
			}

			PruneDisconnectedShadows();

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

						foreach (ulong playerId in _recipientScratch)
						{
							var shadow = GetOrCreateClientShadow(playerId);
							_cellUpdateScratch.Clear();

							if (hasGas)
								MaybeQueueSlot(cell, slot, ConduitContentsPacket.CONDUIT_GAS, gasContents, gasFlowInfo,
									shadow.GasElement, shadow.GasMass, shadow.GasTemp, shadow.GasDirection,
									_cellUpdateScratch, forceRefresh, includeEmptyOnForce);
							if (hasLiquid)
								MaybeQueueSlot(cell, slot, ConduitContentsPacket.CONDUIT_LIQUID, liquidContents, liquidFlowInfo,
									shadow.LiquidElement, shadow.LiquidMass, shadow.LiquidTemp, shadow.LiquidDirection,
									_cellUpdateScratch, forceRefresh, includeEmptyOnForce);

							if (_cellUpdateScratch.Count == 0)
								continue;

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
		private static void MaybeQueueSlot(int cell, int slot, byte conduitType,
			in ConduitFlow.ConduitContents c, in ConduitFlow.ConduitFlowInfo flowInfo,
			int[] shadowEl, float[] shadowMass, float[] shadowTemp, byte[] shadowDirection,
			List<ConduitCellUpdate> updates, bool forceRefresh, bool includeEmptyOnForce)
		{
			int el = (int)c.element;
			byte direction = (byte)flowInfo.direction;

			if (!forceRefresh)
			{
				bool changed =
					el != shadowEl[slot]
					|| Mathf.Abs(c.mass - shadowMass[slot]) > MASS_THRESHOLD
					|| Mathf.Abs(c.temperature - shadowTemp[slot]) > TEMP_THRESHOLD
					|| direction != shadowDirection[slot];
				if (!changed) return;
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
		// when a cell transitions empty → non-empty on the host. Scoped to
		// clients currently viewing the cell so off-screen bursts do not waste
		// bandwidth or corrupt other clients' per-client shadows.
		public void EnqueueImmediate(int cell, byte conduitType, ConduitFlow.ConduitContents c)
		{
			try
			{
				if (!MultiplayerSession.IsHost) return;
				if (MultiplayerSession.ConnectedPlayers.Count == 0) return;
				if (!_initialized || Time.unscaledTime - _initializationTime < INITIAL_DELAY) return;
				if (_cellToPipeSlot == null || !Grid.IsValidCell(cell) || cell >= _cellToPipeSlot.Length) return;

				float[] emitTimes = conduitType == ConduitContentsPacket.CONDUIT_GAS
					? _lastImmediateEmitGas
					: _lastImmediateEmitLiquid;
				if (emitTimes == null || cell >= emitTimes.Length) return;

				var ws = WorldStateSyncer.Instance;
				if (ws == null) return;
				ws.GetClientsViewingCell(cell, _recipientScratch, 2);
				if (_recipientScratch.Count == 0) return;

				float now = Time.unscaledTime;
				if (now - emitTimes[cell] < IMMEDIATE_RATE_LIMIT) return;
				emitTimes[cell] = now;

				int slot = GetOrAssignPipeSlot(cell);
				int el = (int)c.element;
				var update = new ConduitCellUpdate
				{
					Cell = cell,
					ConduitType = conduitType,
					Element = el,
					Mass = c.mass,
					Temperature = c.temperature,
					DiseaseIdx = c.diseaseIdx,
					DiseaseCount = c.diseaseCount,
					FlowDirection = (byte)ConduitFlow.FlowDirections.None,
					FlowElement = el,
					FlowMass = 0f,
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
						shadow.GasDirection[slot] = (byte)ConduitFlow.FlowDirections.None;
					}
					else
					{
						shadow.LiquidElement[slot] = el;
						shadow.LiquidMass[slot] = c.mass;
						shadow.LiquidTemp[slot] = c.temperature;
						shadow.LiquidDirection[slot] = (byte)ConduitFlow.FlowDirections.None;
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

					if (list.Count <= MAX_UPDATES_PER_PACKET)
					{
						var packet = new ConduitContentsPacket();
						packet.Updates.AddRange(list);
						PacketSender.SendToPlayer(playerId, packet, PacketSendMode.Reliable);
					}
					else
					{
						for (int i = 0; i < list.Count; i += MAX_UPDATES_PER_PACKET)
						{
							var packet = new ConduitContentsPacket();
							int end = Math.Min(i + MAX_UPDATES_PER_PACKET, list.Count);
							for (int j = i; j < end; j++) packet.Updates.Add(list[j]);
							PacketSender.SendToPlayer(playerId, packet, PacketSendMode.Reliable);
						}
					}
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
