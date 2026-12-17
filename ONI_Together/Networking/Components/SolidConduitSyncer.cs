using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Transport.Steamworks;
using ONI_Together.Patches.World;
using Shared.Profiling;
using Shared.Sync;
using Shared.Time;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	/// <summary>
	/// Host -> Client synchronization of SolidConduitFlow rail contents, flow directions, and tick edges.
	///
	/// Design:
	/// - Driven directly on the exact frame SolidConduitFlow.Sim200ms advances a 1.0 game-second step on the host,
	///   plus a 1.5 s fallback sweep in Update() so clients panning to stationary rails or viewing paused worlds
	///   converge immediately.
	/// - Uses a dense per-rail-cell slot map and per-client shadow arrays (mirroring ConduitFlowSyncer) with
	///   per-client viewport culling (margin 4).
	/// - Client side maintains an identity-less visual Pickupable pool and applies updates directly into
	///   Game.Instance.solidConduitFlow so vanilla RenderEveryTick (60 FPS smooth lerp), SolidConduitFlowVisualizer
	///   (F11 conveyor overlay baskets), and rail inspection tooltips all work natively with zero ghost ground drops.
	/// </summary>
	public class SolidConduitSyncer : MonoBehaviour
	{
		public static SolidConduitSyncer Instance { get; private set; }

		private const double INITIAL_DELAY = 3.0;
		private const double FALLBACK_SYNC_INTERVAL = 1.5;
		private const double FORCE_REFRESH_INTERVAL = 6.0;
		private const int VIEWPORT_MARGIN = 4;
		private const int LOG_EVERY_N_TICKS = 30;

		private sealed class ClientRailShadow
		{
			public SolidConduitSlotSnapshot[] Slots;

			public ClientRailShadow(int capacity)
			{
				Slots = new SolidConduitSlotSnapshot[capacity];
			}

			public void EnsureCapacity(int minCapacity)
			{
				if (Slots.Length >= minCapacity)
					return;
				int newCap = Slots.Length;
				while (newCap < minCapacity)
					newCap *= 2;
				Array.Resize(ref Slots, newCap);
			}
		}

		private struct VisualKey : IEquatable<VisualKey>
		{
			public readonly bool IsElement;
			public readonly int KeyHash;

			public VisualKey(bool isElement, int keyHash)
			{
				IsElement = isElement;
				KeyHash = keyHash;
			}

			public bool Equals(VisualKey other) => IsElement == other.IsElement && KeyHash == other.KeyHash;
			public override bool Equals(object obj) => obj is VisualKey other && Equals(other);
			public override int GetHashCode() => (KeyHash * 397) ^ (IsElement ? 1 : 0);
		}

		private const int INITIAL_RAIL_SLOT_CAPACITY = 128;

		// Host state
		private bool _initialized;
		private double _initializationTime;
		private double _lastSyncTime;
		private double _lastForceRefresh;
		private int _forceRefreshCounter;
		private int[] _cellToRailSlot;
		private int _railSlotCount;
		private int _railSlotCapacity;
		private int[] _visitStamp;
		private int _visitGen;
		private int _ticksSinceLog;

		private readonly Dictionary<ulong, ClientRailShadow> _clientShadows = new Dictionary<ulong, ClientRailShadow>();
		private readonly List<ulong> _stalePlayersScratch = new List<ulong>();
		private readonly List<(ulong PlayerId, RectInt Rect)> _viewportListScratch = new List<(ulong, RectInt)>();
		private readonly HashSet<ulong> _recipientScratch = new HashSet<ulong>();
		private readonly Dictionary<ulong, SolidConduitContentsPacket> _perClientPackets = new Dictionary<ulong, SolidConduitContentsPacket>();
		private readonly Dictionary<ulong, int> _perClientPacketsSentThisTick = new Dictionary<ulong, int>();
		private readonly HashSet<ulong> _clientsWithVisibleMoving = new HashSet<ulong>();

		// Client state: identity-less visual pool & ownership tracking
		private readonly HashSet<Pickupable> _clientOwnedVisuals = new HashSet<Pickupable>();
		private readonly Dictionary<Pickupable, VisualKey> _clientVisualKeys = new Dictionary<Pickupable, VisualKey>();
		private readonly Dictionary<VisualKey, Stack<Pickupable>> _visualPool = new Dictionary<VisualKey, Stack<Pickupable>>();
		private int _totalPooledCount;
		private int _applyErrors;

		private void Awake()
		{
			using var _ = Profiler.Scope();
			Instance = this;
		}

		public static void ForgetPlayer(ulong playerId)
		{
			var inst = Instance;
			if (inst == null) return;
			inst._clientShadows.Remove(playerId);
			inst._perClientPackets.Remove(playerId);
			inst._perClientPacketsSentThisTick.Remove(playerId);
			inst._clientsWithVisibleMoving.Remove(playerId);
		}

		/// <summary>Hot-join / targeted resync / first-join helper: clears this client's shadow and forces immediate next-tick push.</summary>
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

		/// <summary>
		/// Purges client-side rail visuals inside <paramref name="rect"/> (before teardown) or clears host
		/// shadows (after swap) so live in-place Home Planet rollback leaves zero stale conveyor items.
		/// </summary>
		public static void OnWorldLiveSwapped(Shared.SharedUniverse.WorldRect rect, bool clearClientVisualsInRect)
		{
			var inst = Instance;
			if (inst == null)
				return;

			if (clearClientVisualsInRect && !MultiplayerSession.IsHost)
			{
				var flow = Game.Instance != null ? Game.Instance.solidConduitFlow : null;
				if (flow != null && Grid.WidthInCells > 0 && Grid.HeightInCells > 0)
				{
					int minX = Math.Max(0, rect.OffsetX);
					int maxX = Math.Min(Grid.WidthInCells, rect.MaxXExclusive);
					int minY = Math.Max(0, rect.OffsetY);
					int maxY = Math.Min(Grid.HeightInCells, rect.MaxYExclusive);
					int width = Grid.WidthInCells;
					for (int y = minY; y < maxY; y++)
					{
						int row = y * width;
						for (int x = minX; x < maxX; x++)
						{
							int cell = row + x;
							var contents = flow.GetContents(cell);
							if (contents.pickupableHandle.IsValid())
								inst.ClearCellOnClientInternal(flow, cell);
						}
					}
				}
			}

			inst._clientShadows.Clear();
			inst._lastSyncTime = 0.0;
			inst._lastForceRefresh = 0.0;
		}

		public static void ResetOnLevelLoad()
		{
			var inst = Instance;
			if (inst == null) return;

			inst._initialized = false;
			inst._lastSyncTime = 0.0;
			inst._lastForceRefresh = 0.0;
			inst._forceRefreshCounter = 0;
			inst._cellToRailSlot = null;
			inst._railSlotCount = 0;
			inst._railSlotCapacity = 0;
			inst._visitStamp = null;
			inst._visitGen = 0;
			inst._ticksSinceLog = 0;
			inst._applyErrors = 0;

			inst._clientShadows.Clear();
			inst._stalePlayersScratch.Clear();
			inst._viewportListScratch.Clear();
			inst._recipientScratch.Clear();
			inst._perClientPackets.Clear();
			inst._perClientPacketsSentThisTick.Clear();
			inst._clientsWithVisibleMoving.Clear();

			inst.DestroyAllPooledVisuals();
			inst._clientOwnedVisuals.Clear();
			inst._clientVisualKeys.Clear();
		}

		private void DestroyAllPooledVisuals()
		{
			foreach (var stack in _visualPool.Values)
			{
				while (stack.Count > 0)
				{
					var p = stack.Pop();
					if (p != null && p.gameObject != null && !p.gameObject.IsNullOrDestroyed())
						Util.KDestroyGameObject(p.gameObject);
				}
			}
			_visualPool.Clear();
			_totalPooledCount = 0;
		}

		private int GetOrAssignRailSlot(int cell)
		{
			int slot = _cellToRailSlot[cell];
			if (slot >= 0)
				return slot;

			slot = _railSlotCount++;
			_cellToRailSlot[cell] = slot;
			if (slot >= _railSlotCapacity)
			{
				int newCap = Math.Max(INITIAL_RAIL_SLOT_CAPACITY, _railSlotCapacity * 2);
				while (newCap <= slot)
					newCap *= 2;
				_railSlotCapacity = newCap;
			}
			return slot;
		}

		private ClientRailShadow GetOrCreateClientShadow(ulong playerId)
		{
			int cap = Math.Max(INITIAL_RAIL_SLOT_CAPACITY, _railSlotCapacity);
			if (!_clientShadows.TryGetValue(playerId, out var shadow))
			{
				shadow = new ClientRailShadow(cap);
				_clientShadows[playerId] = shadow;
			}
			else if (shadow.Slots.Length < cap)
			{
				shadow.EnsureCapacity(cap);
			}
			return shadow;
		}

		private void PruneDisconnectedShadows()
		{
			if (_clientShadows.Count == 0)
				return;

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

		/// <summary>
		/// Called from SolidConduitFlow.Sim200ms Postfix on the exact frame the host advanced a 1.0 s rail tick.
		/// </summary>
		internal void OnHostSolidConduitTick(SolidConduitFlow flow)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost || !MultiplayerSession.HasRemotePlayers)
				return;

			double now = MonotonicClock.Seconds;
			if (!_initialized)
			{
				_initializationTime = now;
				_initialized = true;
			}
			if (now - _initializationTime < INITIAL_DELAY)
				return;

			_lastSyncTime = now;
			try
			{
				SyncSolidConduits(flow, now, isTickEdge: true);
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[SolidConduitSyncer] OnHostSolidConduitTick failed: {ex}");
			}
		}

		private void Update()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
				return;

			double now = MonotonicClock.Seconds;
			if (!_initialized)
			{
				_initializationTime = now;
				_initialized = true;
			}

			if (!MultiplayerSession.HasRemotePlayers)
				return;

			if (now - _initializationTime < INITIAL_DELAY)
				return;

			if (now - _lastSyncTime < FALLBACK_SYNC_INTERVAL)
				return;

			_lastSyncTime = now;

			var flow = Game.Instance?.solidConduitFlow;
			if (flow == null)
				return;

			try
			{
				SyncSolidConduits(flow, now, isTickEdge: false);
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[SolidConduitSyncer] Fallback Update sync failed: {ex}");
			}
		}

		private void SyncSolidConduits(SolidConduitFlow flow, double now, bool isTickEdge)
		{
			using var _ = Profiler.Scope();

			if (flow == null || Game.Instance == null)
				return;
			if (Grid.WidthInCells == 0 || Grid.HeightInCells == 0)
				return;

			var ws = WorldStateSyncer.Instance;
			if (ws == null)
				return;

			if (_cellToRailSlot == null || _cellToRailSlot.Length != Grid.CellCount)
			{
				int count = Grid.CellCount;
				_cellToRailSlot = new int[count];
				for (int i = 0; i < count; i++)
					_cellToRailSlot[i] = -1;
				_railSlotCount = 0;
				_railSlotCapacity = INITIAL_RAIL_SLOT_CAPACITY;
				_clientShadows.Clear();
				_visitStamp = new int[count];
				_visitGen = 0;
				_lastForceRefresh = now;
			}

			PruneDisconnectedShadows();

			bool forceRefresh = (now - _lastForceRefresh) >= FORCE_REFRESH_INTERVAL;
			bool includeEmptyOnForce = false;
			if (forceRefresh)
			{
				_lastForceRefresh = now;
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

			_perClientPackets.Clear();
			_perClientPacketsSentThisTick.Clear();
			_clientsWithVisibleMoving.Clear();

			int totalSent = 0;
			int railCellsScanned = 0;
			int railCellsVisible = 0;
			int solidLayer = (int)ObjectLayer.SolidConduit;
			int gridW = Grid.WidthInCells;
			int gridH = Grid.HeightInCells;

			for (int v = 0; v < _viewportListScratch.Count; v++)
			{
				var rect = _viewportListScratch[v].Rect;
				int minX = Mathf.Max(0, rect.xMin - VIEWPORT_MARGIN);
				int maxX = Mathf.Min(gridW - 1, rect.xMax + VIEWPORT_MARGIN - 1);
				int minY = Mathf.Max(0, rect.yMin - VIEWPORT_MARGIN);
				int maxY = Mathf.Min(gridH - 1, rect.yMax + VIEWPORT_MARGIN - 1);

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

						if (Grid.Objects[cell, solidLayer] == null)
							continue;
						var conduit = flow.GetConduit(cell);
						if (conduit.idx == -1)
							continue;

						railCellsScanned++;

						ws.GetClientsViewingCell(cell, _recipientScratch, VIEWPORT_MARGIN);
						if (_recipientScratch.Count == 0)
							continue;
						railCellsVisible++;

						int slot = GetOrAssignRailSlot(cell);
						var snapshot = SampleCell(flow, conduit, cell, out string prefabName, out int elementHash);

						foreach (ulong playerId in _recipientScratch)
						{
							if (ONI_Together.SharedUniverse.LiveWorldSwapService.HasAnyPendingClientAcks
								&& ONI_Together.SharedUniverse.LiveWorldSwapService.IsClientPendingSwapForCell(playerId, cell))
								continue;
							if (snapshot.FlowDirection != SolidConduitCellFlags.FlowNone)
								_clientsWithVisibleMoving.Add(playerId);

							var shadow = GetOrCreateClientShadow(playerId);
							if (!SolidConduitSyncRules.ShouldEmitSlot(in shadow.Slots[slot], in snapshot, forceRefresh, includeEmptyOnForce))
								continue;

							shadow.Slots[slot] = snapshot;

							if (!_perClientPackets.TryGetValue(playerId, out var clientPacket))
							{
								_perClientPacketsSentThisTick.TryGetValue(playerId, out int alreadySent);
								clientPacket = new SolidConduitContentsPacket
								{
									IsTickEdge = SolidConduitSyncRules.PacketGetsTickEdge(isTickEdge, alreadySent),
								};
								_perClientPackets[playerId] = clientPacket;
							}

							bool hasDisease = snapshot.HasItem && snapshot.DiseaseIdx != byte.MaxValue && snapshot.DiseaseCount > 0;
							clientPacket.Updates.Add(new SolidConduitCellUpdate
							{
								Cell = cell,
								Flags = SolidConduitCellFlags.Pack(
									snapshot.FlowDirection,
									snapshot.HasItem,
									snapshot.IsElement,
									hasDisease,
									snapshot.InitialOccupied),
								ElementHash = elementHash,
								PrefabName = prefabName,
								Units = snapshot.Units,
								Temperature = snapshot.Temperature,
								DiseaseIdx = snapshot.DiseaseIdx,
								DiseaseCount = snapshot.DiseaseCount,
							});

							if (clientPacket.Updates.Count >= SolidConduitSyncRules.MaxUpdatesPerPacket)
							{
								PacketSender.SendToPlayer(playerId, clientPacket, PacketSendMode.Reliable);
								totalSent += clientPacket.Updates.Count;
								_perClientPacketsSentThisTick.TryGetValue(playerId, out int countSent);
								_perClientPacketsSentThisTick[playerId] = countSent + 1;
								_perClientPackets.Remove(playerId);
							}
						}
					}
				}
			}

			foreach (var kvp in _perClientPackets)
			{
				if (kvp.Value.Updates.Count > 0)
				{
					PacketSender.SendToPlayer(kvp.Key, kvp.Value, PacketSendMode.Reliable);
					totalSent += kvp.Value.Updates.Count;
					_perClientPacketsSentThisTick.TryGetValue(kvp.Key, out int countSent);
					_perClientPacketsSentThisTick[kvp.Key] = countSent + 1;
				}
			}
			_perClientPackets.Clear();

			// Emit a tiny 5-byte tick-edge pulse for clients viewing a homogeneous moving loop with 0 cell deltas
			// so RenderEveryTick resets lastUpdateTime and keeps 60 FPS continuous sliding uninterrupted.
			if (isTickEdge && _clientsWithVisibleMoving.Count > 0)
			{
				foreach (ulong playerId in _clientsWithVisibleMoving)
				{
					_perClientPacketsSentThisTick.TryGetValue(playerId, out int sentCount);
					if (SolidConduitSyncRules.ShouldSendTickEdgePulse(isTickEdge: true, anyVisibleMoving: true, anyPacketAlreadySentForTick: sentCount > 0))
					{
						PacketSender.SendToPlayer(playerId, new SolidConduitContentsPacket { IsTickEdge = true }, PacketSendMode.Reliable);
					}
				}
			}

			if (++_ticksSinceLog >= LOG_EVERY_N_TICKS && totalSent > 0)
			{
				_ticksSinceLog = 0;
				DebugConsole.Log($"[SolidConduitSyncer] tick: rails scanned={railCellsScanned}, visible={railCellsVisible}, slots={_railSlotCount}, clients={_clientShadows.Count}, updates sent={totalSent}, force={forceRefresh}");
			}
		}

		private static SolidConduitSlotSnapshot SampleCell(
			SolidConduitFlow flow,
			SolidConduitFlow.Conduit conduit,
			int cell,
			out string prefabName,
			out int elementHash)
		{
			prefabName = null;
			elementHash = 0;

			var contents = flow.GetContents(cell);
			var lastFlowInfo = conduit.GetLastFlowInfo(flow);
			var initialContents = conduit.GetInitialContents(flow);

			byte flowDir = SolidConduitCellFlags.ClampFlowDirection((int)lastFlowInfo.direction);
			bool initialOccupied = initialContents.pickupableHandle.IsValid();

			Pickupable pickupable = contents.pickupableHandle.IsValid()
				? flow.GetPickupable(contents.pickupableHandle)
				: null;

			if (pickupable == null || pickupable.gameObject == null || pickupable.gameObject.IsNullOrDestroyed())
			{
				return new SolidConduitSlotSnapshot
				{
					HasItem = false,
					FlowDirection = flowDir,
					InitialOccupied = initialOccupied,
					DiseaseIdx = byte.MaxValue,
				};
			}

			var go = pickupable.gameObject;
			var pe = go.GetComponent<PrimaryElement>();
			bool isElement = PickupablePatches.IsElementResource(go, pe);

			if (isElement)
			{
				elementHash = (int)pe.ElementID;
			}
			else if (go.TryGetComponent<KPrefabID>(out var kpid))
			{
				prefabName = kpid.PrefabTag.Name;
			}
			else
			{
				return new SolidConduitSlotSnapshot
				{
					HasItem = false,
					FlowDirection = flowDir,
					InitialOccupied = initialOccupied,
					DiseaseIdx = byte.MaxValue,
				};
			}

			float units = pe != null ? pe.Units : 1f;
			float temp = pe != null ? pe.Temperature : 293.15f;
			byte diseaseIdx = pe != null ? pe.DiseaseIdx : byte.MaxValue;
			int diseaseCount = pe != null && diseaseIdx != byte.MaxValue ? pe.DiseaseCount : 0;

			return new SolidConduitSlotSnapshot
			{
				HasItem = true,
				IsElement = isElement,
				ItemKeyHash = SolidConduitSyncRules.ComputeItemKeyHash(isElement, elementHash, prefabName),
				Units = units,
				Temperature = temp,
				DiseaseIdx = diseaseIdx,
				DiseaseCount = diseaseCount,
				FlowDirection = flowDir,
				InitialOccupied = initialOccupied,
			};
		}

		// --- Client-side application ---

		public void OnContentsReceived(SolidConduitContentsPacket packet)
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost || Game.Instance == null || packet == null)
				return;

			var flow = Game.Instance.solidConduitFlow;
			if (flow == null)
				return;

			if (packet.IsTickEdge || (flow.freedHandles != null && flow.freedHandles.Count > 64))
			{
				if (packet.IsTickEdge)
					flow.lastUpdateTime = Time.time;
				FlushFreedHandles(flow);
			}

			var updates = packet.Updates;
			if (updates == null || updates.Count == 0)
				return;

			int solidLayer = (int)ObjectLayer.SolidConduit;

			// Pass 1: apply item presence/type/mass/temperature/germs into grid cells first so
			// destination handles exist when Pass 2 updates lastFlowInfo & initialContents.
			for (int i = 0; i < updates.Count; i++)
			{
				var u = updates[i];
				try
				{
					if (!Grid.IsValidCell(u.Cell))
						continue;
					if (Grid.Objects[u.Cell, solidLayer] == null)
						continue;
					var conduit = flow.GetConduit(u.Cell);
					if (conduit.idx == -1)
						continue;

					if (u.HasItem)
						ApplyOccupiedCell(flow, u);
					else
						ClearCellOnClientInternal(flow, u.Cell);
				}
				catch (Exception ex)
				{
					if (++_applyErrors <= 5 || _applyErrors % 200 == 0)
						DebugConsole.LogWarning($"[SolidConduitSyncer] Pass1 apply failed cell={u.Cell} (#{_applyErrors}): {ex.Message}");
				}
			}

			// Pass 2: apply flow direction & initialContents for 60 FPS RenderEveryTick lerp and F11 overlay baskets.
			var soa = flow.soaInfo;
			for (int i = 0; i < updates.Count; i++)
			{
				var u = updates[i];
				try
				{
					if (!Grid.IsValidCell(u.Cell))
						continue;
					var conduit = flow.GetConduit(u.Cell);
					if (conduit.idx == -1)
						continue;

					var prevDir = soa.GetLastFlowInfo(conduit.idx).direction;
					var newDir = (SolidConduitFlow.FlowDirection)u.FlowDirection;
					soa.SetLastFlowInfo(conduit.idx, newDir);

					// When a moving cell stops (prevDir != None -> None), snap the destination cell's visual
					// cleanly to tile center so it does not stay frozen at e.g. 0.92 lerp progress.
					if (prevDir != SolidConduitFlow.FlowDirection.None && newDir == SolidConduitFlow.FlowDirection.None)
					{
						int oldDestCell = SolidConduitFlow.GetCellFromDirection(u.Cell, prevDir);
						if (Grid.IsValidCell(oldDestCell))
						{
							var oldDestContents = flow.GetContents(oldDestCell);
							if (oldDestContents.pickupableHandle.IsValid())
							{
								var destPickup = flow.GetPickupable(oldDestContents.pickupableHandle);
								if (destPickup != null && destPickup.transform != null)
									destPickup.transform.SetPosition(Grid.CellToPosCCC(oldDestCell, Grid.SceneLayer.SolidConduitContents));
							}
						}
					}

					// Keep initialContents handle genuinely valid (never fabricate a fake HandleVector index).
					if (u.InitialOccupied)
					{
						var curContents = flow.GetContents(u.Cell);
						if (curContents.pickupableHandle.IsValid())
						{
							soa.initialContents[conduit.idx] = curContents;
						}
						else if (newDir != SolidConduitFlow.FlowDirection.None)
						{
							int destCell = SolidConduitFlow.GetCellFromDirection(u.Cell, newDir);
							var destContents = Grid.IsValidCell(destCell) ? flow.GetContents(destCell) : SolidConduitFlow.emptyContents;
							soa.initialContents[conduit.idx] = destContents.pickupableHandle.IsValid()
								? destContents
								: SolidConduitFlow.emptyContents;
						}
						else
						{
							soa.initialContents[conduit.idx] = SolidConduitFlow.emptyContents;
						}
					}
					else
					{
						soa.initialContents[conduit.idx] = SolidConduitFlow.emptyContents;
					}
				}
				catch (Exception ex)
				{
					if (++_applyErrors <= 5 || _applyErrors % 200 == 0)
						DebugConsole.LogWarning($"[SolidConduitSyncer] Pass2 apply failed cell={u.Cell} (#{_applyErrors}): {ex.Message}");
				}
			}
		}

		private static void FlushFreedHandles(SolidConduitFlow flow)
		{
			if (flow.freedHandles == null || flow.freedHandles.Count == 0)
				return;

			for (int i = 0; i < flow.freedHandles.Count; i++)
				flow.conveyorPickupables.Free(flow.freedHandles[i]);
			flow.freedHandles.Clear();
		}

		private void ApplyOccupiedCell(SolidConduitFlow flow, in SolidConduitCellUpdate u)
		{
			int keyHash = SolidConduitSyncRules.ComputeItemKeyHash(u.IsElement, u.ElementHash, u.PrefabName);
			var incomingKey = new VisualKey(u.IsElement, keyHash);

			var existingContents = flow.GetContents(u.Cell);
			if (existingContents.pickupableHandle.IsValid())
			{
				var existing = flow.GetPickupable(existingContents.pickupableHandle);
				if (existing != null && existing.gameObject != null && !existing.gameObject.IsNullOrDestroyed())
				{
					bool isOwned = _clientOwnedVisuals.Contains(existing);
					bool hasNid = existing.GetExistingNetIdentity() != null;
					bool hasKey = _clientVisualKeys.TryGetValue(existing, out var existingKey);

					if (hasKey && SolidConduitSyncRules.CanReuseVisualInPlace(
						isOwned, hasNid, existingKey.IsElement, existingKey.KeyHash, u.IsElement, keyHash))
					{
						ApplyPrimaryValues(existing.gameObject, u);
						EnsureOverlayState(flow, existing);
						return;
					}
				}

				// Different type or save-deserialized copy: clear cleanly before placing the new rail visual.
				ClearCellOnClientInternal(flow, u.Cell);
			}

			var pickupable = AcquireClientVisual(incomingKey, u);
			if (pickupable == null)
				return;

			// Place into SolidConduitFlow without letting Fallers/Physics activate.
			RemovePhysicsComponents(pickupable.gameObject);
			pickupable.prevent_absorb_until_stored = true;
			flow.SetContents(u.Cell, pickupable);
			SolidConduitSyncHelper.MarkOnRail(pickupable);
			EnsureOverlayState(flow, pickupable);
		}

		/// <summary>
		/// Safely clears any mirrored visual in <paramref name="cell"/> on a client (e.g. rail deconstructed or emptied).
		/// Pools identity-less client visuals and cleanly destroys save-loaded rail items without dropping them onto the floor.
		/// </summary>
		internal static void ClearCellOnClient(int cell)
		{
			var flow = Game.Instance?.solidConduitFlow;
			if (flow == null || !Grid.IsValidCell(cell))
				return;

			if (Instance != null)
			{
				Instance.ClearCellOnClientInternal(flow, cell);
				return;
			}

			var fallback = flow.RemovePickupable(cell);
			if (fallback != null && fallback.gameObject != null && !fallback.gameObject.IsNullOrDestroyed())
			{
				SolidConduitSyncHelper.UnmarkOnRail(fallback);
				Utils.DestroyReplicatedItem(fallback.gameObject);
			}
		}

		private void ClearCellOnClientInternal(SolidConduitFlow flow, int cell)
		{
			var contents = flow.GetContents(cell);
			if (!contents.pickupableHandle.IsValid())
				return;

			var old = flow.RemovePickupable(cell);
			if (old == null)
				return;

			SolidConduitSyncHelper.UnmarkOnRail(old);

			var go = old.gameObject;
			if (go == null || go.IsNullOrDestroyed())
			{
				_clientOwnedVisuals.Remove(old);
				_clientVisualKeys.Remove(old);
				return;
			}

			bool isOwned = _clientOwnedVisuals.Contains(old);
			bool hasNid = old.GetExistingNetIdentity() != null;
			bool hasKey = _clientVisualKeys.TryGetValue(old, out var key);
			int keyCount = hasKey && _visualPool.TryGetValue(key, out var existingStack) ? existingStack.Count : 0;

			if (hasKey && SolidConduitSyncRules.CanPoolClientRailVisual(isOwned, hasNid, _totalPooledCount, keyCount))
			{
				RemovePhysicsComponents(go);
				if (go.TryGetComponent<KBatchedAnimController>(out var kbac) && kbac != null)
					flow.ClearOverlayVisualization(kbac);
				if (go.TryGetComponent<KSelectable>(out var sel) && sel != null)
					sel.IsSelectable = false;
				if (go.TryGetComponent<SaveLoadRoot>(out var slr) && slr != null)
					slr.SetRegistered(false);

				go.SetActive(false);

				if (!_visualPool.TryGetValue(key, out var stack))
				{
					stack = new Stack<Pickupable>(8);
					_visualPool[key] = stack;
				}
				stack.Push(old);
				_totalPooledCount++;
			}
			else
			{
				_clientOwnedVisuals.Remove(old);
				_clientVisualKeys.Remove(old);
				Utils.DestroyReplicatedItem(go);
			}
		}

		private Pickupable AcquireClientVisual(VisualKey key, in SolidConduitCellUpdate u)
		{
			if (_visualPool.TryGetValue(key, out var stack))
			{
				while (stack.Count > 0)
				{
					var pooled = stack.Pop();
					if (_totalPooledCount > 0)
						_totalPooledCount--;

					if (pooled == null || pooled.gameObject == null || pooled.gameObject.IsNullOrDestroyed())
					{
						_clientOwnedVisuals.Remove(pooled);
						_clientVisualKeys.Remove(pooled);
						continue;
					}

					var go = pooled.gameObject;
					go.transform.SetPosition(Grid.CellToPosCCC(u.Cell, Grid.SceneLayer.SolidConduitContents));
					go.SetActive(true);
					ApplyPrimaryValues(go, u);
					return pooled;
				}
			}

			return SpawnClientVisual(key, u);
		}

		private Pickupable SpawnClientVisual(VisualKey key, in SolidConduitCellUpdate u)
		{
			Vector3 pos = Grid.CellToPosCCC(u.Cell, Grid.SceneLayer.SolidConduitContents);
			float safeUnits = Mathf.Max(0.0001f, u.Units);
			float safeTemp = u.Temperature > 0f ? u.Temperature : 293.15f;
			byte diseaseIdx = u.HasDisease ? u.DiseaseIdx : byte.MaxValue;
			int diseaseCount = u.HasDisease ? u.DiseaseCount : 0;

			GameObject go = null;
			PickupablePatches.SuppressClientIdentityDepth++;
			ClearablePatches.SuppressItemPackets++;
			try
			{
				if (u.IsElement)
				{
					var element = ElementLoader.FindElementByHash((SimHashes)u.ElementHash);
					if (element == null || element.substance == null)
						return null;

					if (element.IsLiquid)
					{
						go = LiquidSourceManager.Instance.CreateChunk(element.id, safeUnits, safeTemp, diseaseIdx, diseaseCount, pos)?.gameObject;
					}
					else if (element.IsGas)
					{
						go = GasSourceManager.Instance.CreateChunk(element.id, safeUnits, safeTemp, diseaseIdx, diseaseCount, pos)?.gameObject;
					}
					else
					{
						go = element.substance.SpawnResource(pos, safeUnits, safeTemp, diseaseIdx, diseaseCount, prevent_merge: true, forceTemperature: false, manual_activation: true);
						if (go != null)
						{
							if (go.TryGetComponent<Pickupable>(out var p))
								p.prevent_absorb_until_stored = true;
							element.substance.ActivateSubstanceGameObject(go, diseaseIdx, diseaseCount);
						}
					}
				}
				else
				{
					if (string.IsNullOrEmpty(u.PrefabName))
						return null;
					var prefab = Assets.TryGetPrefab(new Tag(u.PrefabName));
					if (prefab == null)
						return null;

					go = GameUtil.KInstantiate(prefab, pos, Grid.SceneLayer.SolidConduitContents);
					if (go == null)
						return null;

					if (go.TryGetComponent<Pickupable>(out var p))
						p.prevent_absorb_until_stored = true;
					go.SetActive(true);
				}

				if (go == null)
					return null;

				// Guarantee zero NetworkIdentity registration on client-only rail visuals even if a prefab
				// component attached one during OnPrefabInit/OnSpawn.
				StripNetworkIdentity(go);

				ApplyPrimaryValues(go, u);
				RemovePhysicsComponents(go);

				if (!go.TryGetComponent<Pickupable>(out var pickupable) || pickupable == null || go.GetComponent<KBatchedAnimController>() == null)
				{
					Util.KDestroyGameObject(go);
					return null;
				}

				_clientOwnedVisuals.Add(pickupable);
				_clientVisualKeys[pickupable] = key;
				return pickupable;
			}
			finally
			{
				ClearablePatches.SuppressItemPackets--;
				PickupablePatches.SuppressClientIdentityDepth--;
			}
		}

		internal static void StripNetworkIdentity(GameObject go)
		{
			if (go == null || go.IsNullOrDestroyed())
				return;

			if (go.TryGetComponent<NetworkIdentity>(out var nid) && nid != null)
			{
				if (nid.NetId != 0)
					NetworkIdentityRegistry.Unregister(nid.NetId, nid);
				UnityEngine.Object.DestroyImmediate(nid);
			}
		}

		private static void ApplyPrimaryValues(GameObject go, in SolidConduitCellUpdate u)
		{
			if (!go.TryGetComponent<PrimaryElement>(out var pe) || pe == null)
				return;

			float safeUnits = Mathf.Max(0.0001f, u.Units);
			if (Mathf.Abs(pe.Units - safeUnits) > 0.0001f)
				pe.Units = safeUnits;
			if (u.Temperature > 0f && Mathf.Abs(pe.Temperature - u.Temperature) > 0.01f)
				pe.Temperature = u.Temperature;

			byte targetDiseaseIdx = u.HasDisease ? u.DiseaseIdx : byte.MaxValue;
			int targetDiseaseCount = u.HasDisease ? u.DiseaseCount : 0;
			if (pe.DiseaseIdx != targetDiseaseIdx || pe.DiseaseCount != targetDiseaseCount)
			{
				if (pe.DiseaseCount > 0)
					pe.ModifyDiseaseCount(-pe.DiseaseCount, "SolidConduitSyncer");
				if (targetDiseaseIdx != byte.MaxValue && targetDiseaseCount > 0)
					pe.AddDisease(targetDiseaseIdx, targetDiseaseCount, "SolidConduitSyncer");
			}
		}

		private static void EnsureOverlayState(SolidConduitFlow flow, Pickupable pickupable)
		{
			if (pickupable == null || !pickupable.TryGetComponent<KBatchedAnimController>(out var kbac) || kbac == null)
				return;

			if (!kbac.enabled)
				kbac.enabled = true;

			if (flow.viewingConduits)
				flow.ApplyOverlayVisualization(kbac);
			else
				flow.ClearOverlayVisualization(kbac);
		}

		private static void RemovePhysicsComponents(GameObject go)
		{
			if (go == null)
				return;
			if (GameComps.Fallers.Has(go))
				GameComps.Fallers.Remove(go);
			if (GameComps.Gravities.Has(go))
				GameComps.Gravities.Remove(go);
		}
	}
}
