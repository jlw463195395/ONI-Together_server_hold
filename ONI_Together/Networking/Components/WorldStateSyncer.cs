using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Trackers;
using ONI_Together.Networking.Transport.Steamworks;
using ONI_Together.Networking.Transport.External;
using System.Collections.Generic;
using Shared.Networking;
using Shared.Profiling;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	public class WorldStateSyncer : MonoBehaviour
	{
		public static WorldStateSyncer Instance { get; private set; }

		// A marker placed locally may not have reached the host when its next reconciliation
		// snapshot is taken; deleting it as a phantom made fresh player orders vanish.
		private const double LocalMarkerGraceSeconds = 3.0;
		internal static readonly RecentPlacementTracker RecentLocalDigs = new RecentPlacementTracker(LocalMarkerGraceSeconds);
		internal static readonly RecentPlacementTracker RecentLocalMops = new RecentPlacementTracker(LocalMarkerGraceSeconds);

		// Staggered sync - each sync runs every 5s but distributed across frames
		private const double STAGGERED_SYNC_INTERVAL = 1.0;
		private double _lastSyncTime;
		private int _syncCycleIndex = 0;

		// Gas/Liquid Sync - adaptive based on FPS
		private double _lastGasSyncTime;
		private const double GAS_SYNC_INTERVAL = 1.5; // Increased from 0.2s
		private double _effectiveGasInterval = GAS_SYNC_INTERVAL;

		// Grace period - skip syncs for first few seconds after world load
		private bool _initialized = false;
		private double _initializationTime;
		private const double INITIAL_DELAY = 5.0;

		// Game info update - runs regardless of client count for lobby browser
		private double _lastGameInfoTime;
		private const double GAME_INFO_INTERVAL = 5.0;

		private ushort[] _shadowElements;
		private float[] _shadowMass;
		private long _syncErrorCount;

		private readonly HashSet<int> _localDigsScratch = new HashSet<int>();
		private readonly HashSet<int> _remoteDigsScratch = new HashSet<int>();
		private readonly List<Diggable> _digsToRemoveScratch = new List<Diggable>();
		private readonly HashSet<int> _localMopsScratch = new HashSet<int>();
		private readonly HashSet<int> _remoteMopsScratch = new HashSet<int>();
		private readonly List<GameObject> _mopsToRemoveScratch = new List<GameObject>();

		// Rotating background scan - covers off-screen areas
		private const int BG_SCAN_CHUNK_SIZE = 32;
		private int _bgScanIndex = 0;

		// Pinned areas - always synced regardless of viewport
		private static readonly List<RectInt> _pinnedAreas = new List<RectInt>();

		public static void PinArea(int x, int y, int width, int height)
		{
			_pinnedAreas.Add(new RectInt(x, y, width, height));
		}

		public static void UnpinArea(int x, int y, int width, int height)
		{
			_pinnedAreas.RemoveAll(r => r.x == x && r.y == y && r.width == width && r.height == height);
		}

		public static void ClearPinnedAreas()
		{
			_pinnedAreas.Clear();
		}

		/// <summary>
		/// All the connected players viewports as updated by their Player Cursor Packet
		/// </summary>
		private readonly Dictionary<ulong, RectInt> _clientViewports = new Dictionary<ulong, RectInt>();

		public IReadOnlyDictionary<ulong, RectInt> ClientViewports => _clientViewports;

		private void Awake()
		{
			using var _ = Profiler.Scope();

			Instance = this;
		}

		public static void ResetOnLevelLoad()
		{
			_pinnedAreas.Clear();
			RecentLocalDigs.Clear();
			RecentLocalMops.Clear();
			var inst = Instance;
			if (inst == null) return;
			inst._initialized = false;
			inst._sandboxInitialized = false;
			inst._lastSyncTime = 0.0;
			inst._lastGasSyncTime = 0.0;
			inst._bgScanIndex = 0;
			inst._shadowElements = null;
			inst._shadowMass = null;
			inst._clientViewports.Clear();
		}

		/// <summary>P1-8: Starts cell sync immediately when a remote player becomes Ready.</summary>
		public static void NotifyPlayerReady(ulong playerId)
		{
			var inst = Instance;
			if (inst == null || !MultiplayerSession.IsHost)
				return;
			double now = MonotonicClock.Seconds;
			inst._initialized = true;
			inst._initializationTime = now - INITIAL_DELAY;
			inst._lastGasSyncTime = 0.0;
			if (ONI_Together.Networking.Synchronization.CellDeltaSyncer.Enabled)
				ONI_Together.Networking.Synchronization.CellDeltaSyncer.ForceViewportCatchUpForPlayer(playerId);
		}

		public void ForgetPlayer(ulong userId)
		{
			_clientViewports.Remove(userId);
		}

		public void UpdateClientView(ulong userId, int minX, int minY, int maxX, int maxY)
		{
			using var _ = Profiler.Scope();

			// Update or add
			_clientViewports[userId] = new RectInt(minX, minY, maxX - minX, maxY - minY);
		}

		public void GetClientsViewingCell(int cell, HashSet<ulong> recipients, int margin = 2)
		{
			using var _ = Profiler.Scope();

			recipients.Clear();
			if (!Grid.IsValidCell(cell))
				return;

			Grid.CellToXY(cell, out int x, out int y);
			foreach (var kvp in _clientViewports)
			{
				if (!MultiplayerSession.ConnectedPlayers.TryGetValue(kvp.Key, out var player) || player.Connection == null)
					continue;

				var rect = kvp.Value;
				if (x >= rect.xMin - margin
					&& x < rect.xMax + margin
					&& y >= rect.yMin - margin
					&& y < rect.yMax + margin)
				{
					recipients.Add(kvp.Key);
				}
			}
		}

		public bool IsCellVisibleToAnyClient(int cell, int margin = 2)
		{
			using var _ = Profiler.Scope();

			if (!Grid.IsValidCell(cell))
				return false;

			Grid.CellToXY(cell, out int x, out int y);
			foreach (var kvp in _clientViewports)
			{
				if (!MultiplayerSession.ConnectedPlayers.TryGetValue(kvp.Key, out var player) || player.Connection == null)
					continue;
				var rect = kvp.Value;
				if (x >= rect.xMin - margin
					&& x < rect.xMax + margin
					&& y >= rect.yMin - margin
					&& y < rect.yMax + margin)
				{
					return true;
				}
			}
			return false;
		}

		public void GetActiveClientViewports(List<(ulong PlayerId, RectInt Rect)> dest)
		{
			dest.Clear();
			foreach (var kvp in _clientViewports)
			{
				if (!MultiplayerSession.ConnectedPlayers.TryGetValue(kvp.Key, out var player) || player.Connection == null)
					continue;
				dest.Add((kvp.Key, kvp.Value));
			}
		}

		/// <summary>
		/// Uses the existing _clientViewports list to check if it is visible
		/// </summary>
        public bool IsCellInPlayerViewport(ulong userId, int cell, int margin = 2)
        {
            if (!_clientViewports.TryGetValue(userId, out var rect))
                return false;
            Grid.CellToXY(cell, out int x, out int y);
            return x >= rect.xMin - margin && x < rect.xMax + margin &&
                   y >= rect.yMin - margin && y < rect.yMax + margin;
        }

		/// <summary>
		/// Uses the existing _clientViewports list to check if it is visible
		/// </summary>
        public bool IsCellVisibleToAnyClientViewport(int cell, int margin = 2)
        {
            if (!Grid.IsValidCell(cell)) return false;
            Grid.CellToXY(cell, out int x, out int y);
            foreach (var kvp in _clientViewports)
            {
                if (!MultiplayerSession.ConnectedPlayers.TryGetValue(kvp.Key, out var player) || player.Connection == null)
                    continue;
                var rect = kvp.Value;
                if (x >= rect.xMin - margin && x < rect.xMax + margin &&
                    y >= rect.yMin - margin && y < rect.yMax + margin)
                    return true;
            }
            return false;
        }

        public static bool IsCellInRect(int cell, RectInt rect, int margin = 2)
        {
            Grid.CellToXY(cell, out int x, out int y);
            return x >= rect.xMin - margin && x < rect.xMax + margin &&
                   y >= rect.yMin - margin && y < rect.yMax + margin;
        }

        private static int _cachedViewportFrame = -1;
        private static int _cachedViewportMargin = -1;
        private static bool _cachedViewportValid;
        private static RectInt _cachedViewportRect;

        public static bool TryGetLocalViewport(out RectInt viewport, int margin = 2)
		{
			using var _ = Profiler.Scope();

			int frame = Time.frameCount;
			if (_cachedViewportFrame == frame && _cachedViewportMargin == margin)
			{
				viewport = _cachedViewportRect;
				return _cachedViewportValid;
			}

			viewport = default;
			if (Camera.main == null || Grid.WidthInCells == 0 || Grid.HeightInCells == 0)
			{
				_cachedViewportFrame = frame;
				_cachedViewportMargin = margin;
				_cachedViewportRect = default;
				_cachedViewportValid = false;
				return false;
			}

			int x1, y1, x2, y2;
			// Slice 4 (188, 2026-12-19): the game's own visible area (GridVisibleArea: Game.MainCamera with its own z) when it
			// has one; Camera.main with z 0 gave a headless OniMoono client a one-column rect away from its camera.
			var area = Game.MainCamera != null ? GridVisibleArea.GetVisibleArea() : default;
			if (area.Max.x > area.Min.x && area.Max.y > area.Min.y)
			{
				x1 = area.Min.x; y1 = area.Min.y;
				x2 = area.Max.x - 1; y2 = area.Max.y - 1;
			}
			else
			{
				Camera cam = Camera.main;
				Vector3 bl = cam.ViewportToWorldPoint(new Vector3(0, 0, 0));
				Vector3 tr = cam.ViewportToWorldPoint(new Vector3(1, 1, 0));
				Grid.PosToXY(bl, out x1, out y1);
				Grid.PosToXY(tr, out x2, out y2);
			}

			int boundMinX = 0;
			int boundMinY = 0;
			int boundMaxX = Grid.WidthInCells;
			int boundMaxY = Grid.HeightInCells;
			var activeWorld = ClusterManager.Instance?.activeWorld;
			if (activeWorld != null)
			{
				boundMinX = Mathf.Clamp(activeWorld.WorldOffset.x, 0, Grid.WidthInCells);
				boundMinY = Mathf.Clamp(activeWorld.WorldOffset.y, 0, Grid.HeightInCells);
				boundMaxX = Mathf.Clamp(activeWorld.WorldOffset.x + activeWorld.WorldSize.x, boundMinX, Grid.WidthInCells);
				boundMaxY = Mathf.Clamp(activeWorld.WorldOffset.y + activeWorld.WorldSize.y, boundMinY, Grid.HeightInCells);
			}

			x1 = Mathf.Clamp(x1 - margin, boundMinX, boundMaxX);
			y1 = Mathf.Clamp(y1 - margin, boundMinY, boundMaxY);
			x2 = Mathf.Clamp(x2 + margin, x1, boundMaxX);
			y2 = Mathf.Clamp(y2 + margin, y1, boundMaxY);

			viewport = new RectInt(x1, y1, Mathf.Max(0, x2 - x1), Mathf.Max(0, y2 - y1));
			bool valid = viewport.width > 0 && viewport.height > 0;
			_cachedViewportFrame = frame;
			_cachedViewportMargin = margin;
			_cachedViewportRect = viewport;
			_cachedViewportValid = valid;
			return valid;
		}

		private bool _lastSandboxEnabled = false;
		private bool _sandboxInitialized = false;

		public void NotifySandboxModeApplied(bool enabled)
		{
			_lastSandboxEnabled = enabled;
			_sandboxInitialized = true;
		}

		private void SyncSandboxMode()
		{
			if (SaveGame.Instance == null)
				return;

			if (!_sandboxInitialized)
			{
				_lastSandboxEnabled = SaveGame.Instance.sandboxEnabled;
				_sandboxInitialized = true;
				return;
			}

			if (SaveGame.Instance.sandboxEnabled == _lastSandboxEnabled)
				return;

			_lastSandboxEnabled = SaveGame.Instance.sandboxEnabled;

			// Bidirectional: host broadcasts to all, client requests to host (host will rebroadcast)
			if (MultiplayerSession.IsHost)
				PacketSender.SendToAll(new ONI_Together.Networking.Packets.Tools.Sandbox.SandboxModePacket(_lastSandboxEnabled));
			else
				PacketSender.SendToHost(new ONI_Together.Networking.Packets.Tools.Sandbox.SandboxModePacket(_lastSandboxEnabled));

			DebugConsole.Log($"[WorldStateSyncer] Synced sandbox mode change: {_lastSandboxEnabled} (IsHost={MultiplayerSession.IsHost})");
		}

		private void Update()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession)
				return;

			SyncSandboxMode();

			if (!MultiplayerSession.IsHost)
			{
				ONI_Together.Networking.Synchronization.WorldViewRegistry.ClientTick();
				return;
			}

			// Update game info even when no clients connected (for lobby browser)
			// This runs every 5 seconds regardless of client count
			double now = MonotonicClock.Seconds;
			if (now - _lastGameInfoTime > GAME_INFO_INTERVAL)
			{
				_lastGameInfoTime = now;
				SteamLobby.UpdateGameInfo();
				ExternalLobbyMetadata.UpdateGameInfo();
			}

			// Grace period after world load — anchor at host world start (not when the first player joins!)
			// so a server already running for >5s never blacks out cell sync for the first joining player.
			if (!_initialized)
			{
				_initializationTime = now;
				_initialized = true;
			}

			// Skip other syncs if no remote clients connected
			if (!MultiplayerSession.HasRemotePlayers)
				return;

			if (now - _initializationTime < INITIAL_DELAY)
				return;

			try
			{
				if (ONI_Together.Networking.Synchronization.CellDeltaSyncer.Enabled)
				{
					// M5: per-player cell deltas by interest. Dropping the legacy shadow means a switch
					// back to the legacy scan starts from the grid instead of a burst of stale changes.
					_shadowElements = null;
					_shadowMass = null;
					ONI_Together.Networking.Synchronization.CellDeltaSyncer.Tick();
				}
				else
				{
					ONI_Together.Networking.Synchronization.CellDeltaSyncer.Release();

					// Adaptive gas sync based on FPS and client count
					_effectiveGasInterval = GAS_SYNC_INTERVAL * GetSyncMultiplier();

					if (now - _lastGasSyncTime > _effectiveGasInterval)
					{
						_lastGasSyncTime = now;
						SyncGasLiquid();
					}
				}

				// Staggered syncs - one per second (each runs every 4s but distributed)
				// NOTE: Priorities and Disinfect removed - already synced via event-driven patches
				if (now - _lastSyncTime > STAGGERED_SYNC_INTERVAL)
				{
					_lastSyncTime = now;
					switch (_syncCycleIndex++ % 4)
					{
						case 0: SyncDigging(); break;
						case 1: SyncChores(); break;
						case 2: SyncResearchProgress(); break;
						case 3: SteamLobby.UpdateGameInfo(); break; // Update lobby metadata
					}
				}
			}
			catch (System.Exception ex)
			{
				long n = ++_syncErrorCount;
				if (n <= 5 || n % 100 == 0)
					DebugConsole.LogWarning($"[WorldStateSyncer] Update tick failed (#{n}): {ex.Message}");
			}
		}

		// --- Digging Logic ---

		private void SyncDigging()
		{
			using var _ = Profiler.Scope();

			long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			var digPacket = new DiggingStatePacket();

			try
			{
				foreach (var diggable in global::Components.Diggables.Items)
				{
					if (diggable == null) continue;
					int cell = Grid.PosToCell(diggable);
					if (Grid.IsValidCell(cell))
					{
						digPacket.DigCells.Add(cell);
					}
				}

				PacketSender.SendToAllClients(digPacket, PacketSendMode.Reliable);

				float elapsedMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
				SyncStats.RecordSync(SyncStats.Digging, digPacket.DigCells.Count, digPacket.DigCells.Count * 4, elapsedMs);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in SyncDigging: {ex.Message}");
			}
		}

		public void OnDiggingStateReceived(DiggingStatePacket packet)
		{
			using var _ = Profiler.Scope();

			try
			{
				_localDigsScratch.Clear();
				_remoteDigsScratch.Clear();
				_digsToRemoveScratch.Clear();
				double now = MonotonicClock.Seconds;
				RecentLocalDigs.Prune(now);

				for (int i = 0; i < packet.DigCells.Count; i++)
					_remoteDigsScratch.Add(packet.DigCells[i]);

				foreach (var diggable in global::Components.Diggables.Items)
				{
					if (diggable == null) continue;
					int cell = Grid.PosToCell(diggable);
					_localDigsScratch.Add(cell);
					if (!_remoteDigsScratch.Contains(cell) && !RecentLocalDigs.IsRecent(cell, now))
					{
						_digsToRemoveScratch.Add(diggable);
					}
				}

				// Remove Phantoms
				for (int i = 0; i < _digsToRemoveScratch.Count; i++)
				{
					_digsToRemoveScratch[i].gameObject.DeleteObject();
				}

				// Add Missing
				for (int i = 0; i < packet.DigCells.Count; i++)
				{
					int cell = packet.DigCells[i];
					if (!_localDigsScratch.Contains(cell)
						&& Grid.IsValidCell(cell)
						&& Grid.Solid[cell]
						&& Grid.Objects[cell, (int)ObjectLayer.DigPlacer] == null)
					{
						GameObject prefab = Assets.GetPrefab("DigPlacer");
						if (prefab != null)
						{
							Vector3 pos = Grid.CellToPosCBC(cell, Grid.SceneLayer.Move);
							GameObject go = Util.KInstantiate(prefab, pos);
							Grid.Objects[cell, (int)ObjectLayer.DigPlacer] = go;
							go.SetActive(true);
						}
					}
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in OnDiggingStateReceived: {ex.Message}");
			}
		}

		// --- Chore Logic (Mopping) ---

		private void SyncChores()
		{
			using var _ = Profiler.Scope();

			long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
			var chorePacket = new ChoreStatePacket();

			try
			{
				// Use our tracked mop placers
				lock (MopTracker.MopPlacers)
				{
					foreach (var go in MopTracker.MopPlacers)
					{
						if (go == null) continue;
						int cell = Grid.PosToCell(go);
						chorePacket.Chores.Add(new ChoreData { Cell = cell, Type = SyncedChoreType.Mop });
					}
				}

				PacketSender.SendToAllClients(chorePacket, PacketSendMode.Reliable);

				float elapsedMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
				SyncStats.RecordSync(SyncStats.Chores, chorePacket.Chores.Count, chorePacket.Chores.Count * 5, elapsedMs);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in SyncChores: {ex}");
			}
		}

		public void OnChoreStateReceived(ChoreStatePacket packet)
		{
			using var _ = Profiler.Scope();

			try
			{
				// Reconcile Mops (O(N+M) via reusable HashSet)
				_localMopsScratch.Clear();
				_remoteMopsScratch.Clear();
				_mopsToRemoveScratch.Clear();
				double now = MonotonicClock.Seconds;
				RecentLocalMops.Prune(now);

				for (int i = 0; i < packet.Chores.Count; i++)
				{
					var c = packet.Chores[i];
					if (c.Type == SyncedChoreType.Mop)
						_remoteMopsScratch.Add(c.Cell);
				}

				lock (MopTracker.MopPlacers)
				{
					foreach (var go in MopTracker.MopPlacers)
					{
						if (go == null) continue;
						int cell = Grid.PosToCell(go);
						_localMopsScratch.Add(cell);

						if (!_remoteMopsScratch.Contains(cell) && !RecentLocalMops.IsRecent(cell, now))
						{
							_mopsToRemoveScratch.Add(go);
						}
					}
				}

				// Removal Phase
				for (int i = 0; i < _mopsToRemoveScratch.Count; i++)
				{
					_mopsToRemoveScratch[i].DeleteObject();
				}

				// Addition Phase
				foreach (int cell in _remoteMopsScratch)
				{
					if (!_localMopsScratch.Contains(cell)
						&& Grid.IsValidCell(cell)
						&& Grid.Objects[cell, (int)ObjectLayer.MopPlacer] == null)
					{
						var mopPrefab = Assets.GetPrefab(new Tag("MopPlacer"));
						if (mopPrefab != null)
						{
							GameObject placer = Util.KInstantiate(mopPrefab);
							Vector3 position = Grid.CellToPosCBC(cell, MopTool.Instance.visualizerLayer);
							position.z -= 0.15f;
							placer.transform.SetPosition(position);
							Grid.Objects[cell, (int)ObjectLayer.MopPlacer] = placer;
							placer.SetActive(true);
							// Keep the prefab's default priority. Copying the local tool priority here
							// went back to the host through PrioritizablePatch and overwrote the original.
						}
					}
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in OnChoreStateReceived: {ex.Message}");
			}
		}

		// --- Research Logic ---
		private void SyncResearch()
		{
			using var _ = Profiler.Scope();

			if (Db.Get().Techs == null || Research.Instance == null) return;

			try
			{
				var packet = new ResearchStatePacket();

				// Include the current active research
				var activeResearch = Research.Instance.GetActiveResearch();
				packet.ActiveTechId = activeResearch?.tech?.Id ?? string.Empty;

				// Include the research queue
				try
				{
					var queueField = HarmonyLib.AccessTools.Field(typeof(Research), "queuedTech");
					if (queueField != null)
					{
						var queue = queueField.GetValue(Research.Instance) as System.Collections.IList;
						if (queue != null)
						{
							foreach (var item in queue)
							{
								var techInstance = item as TechInstance;
								if (techInstance?.tech != null)
								{
									packet.QueuedTechIds.Add(techInstance.tech.Id);
								}
							}
						}
					}
				}
				catch { }

				if (Db.Get().Techs != null)
				{
					foreach (var tech in Db.Get().Techs.resources)
					{
						var techInst = Research.Instance.Get(tech);
						if (techInst != null && techInst.IsComplete())
						{
							packet.UnlockedTechIds.Add(tech.Id);
						}
					}
				}

				PacketSender.SendToAllClients(packet, PacketSendMode.Unreliable);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in SyncResearch: {ex.Message}");
			}
		}

		// --- Research Progress Logic ---
		private void SyncResearchProgress()
		{
			using var _ = Profiler.Scope();

			if (Research.Instance == null) return;

			// M6 per-player research: every player's tech with exact points per research type.
			var perPlayer = ONI_Together.SharedUniverse.PlayerResearchState.Instance;
			if (perPlayer != null && perPlayer.IsPerPlayer)
			{
				perPlayer.Broadcast(reliable: false);
				return;
			}

			var sw = System.Diagnostics.Stopwatch.StartNew();
			try
			{
				var activeResearch = Research.Instance.GetActiveResearch();
				if (activeResearch == null || activeResearch.tech == null) return;

				var techInstance = activeResearch;
				var tech = techInstance.tech;

				// Calculate total progress percentage
				float totalCost = 0f;
				float totalProgress = 0f;

				foreach (var researchType in tech.costsByResearchTypeID.Keys)
				{
					float cost = tech.costsByResearchTypeID[researchType];
					float points = techInstance.progressInventory.PointsByTypeID.ContainsKey(researchType)
						? techInstance.progressInventory.PointsByTypeID[researchType]
						: 0f;

					totalCost += cost;
					totalProgress += Mathf.Min(points, cost);
				}

				float progressPercent = totalCost > 0 ? totalProgress / totalCost : 0f;

				var packet = new ResearchProgressPacket
				{
					TechId = tech.Id,
					Progress = progressPercent
				};

				PacketSender.SendToAllClients(packet, PacketSendMode.Unreliable);

				sw.Stop();
				SyncStats.RecordSync(SyncStats.Research, 1, 20, sw.ElapsedMilliseconds);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in SyncResearchProgress: {ex.Message}");
			}
		}

		// --- Priorities Logic (NOT USED - synced via event-driven patches) ---
		private void SyncPriorities()
		{
			using var _ = Profiler.Scope();

			try
			{
				var packet = new PrioritizeStatePacket();

				foreach (var identity in NetworkIdentityRegistry.AllIdentities)
				{
					if (identity == null) continue;

					var prioritizable = identity.GetComponent<Prioritizable>();
					if (prioritizable != null && prioritizable.IsPrioritizable())
					{
						var output = prioritizable.GetMasterPriority();

						packet.Priorities.Add(new PrioritizeStatePacket.PriorityData
						{
							NetId = identity.NetId,
							PriorityClass = (int)output.priority_class,
							PriorityValue = output.priority_value
						});
					}
				}

				if (packet.Priorities.Count > 0)
					PacketSender.SendToAllClients(packet, PacketSendMode.Unreliable);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in SyncPriorities: {ex.Message}");
			}
		}

	private System.Reflection.FieldInfo _disinfectChoreField;

	// --- Disinfect Logic (NOT USED - synced via event-driven patches) ---
		private void SyncDisinfectImpl()
		{
			using var _ = Profiler.Scope();

			try
			{
				// Use our tracker
				lock (DisinfectTracker.Disinfectables)
				{
					if (DisinfectTracker.Disinfectables.Count == 0) return;

					if (_disinfectChoreField == null)
					{
						_disinfectChoreField = typeof(Disinfectable).GetField("chore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
					}

					var packet = new DisinfectStatePacket();
					foreach (var disinfectable in DisinfectTracker.Disinfectables)
					{
						if (disinfectable == null) continue;

						object chore = _disinfectChoreField?.GetValue(disinfectable);
						if (chore != null)
						{
							int cell = Grid.PosToCell(disinfectable);
							packet.DisinfectCells.Add(cell);
						}
					}

					if (packet.DisinfectCells.Count > 0)
						PacketSender.SendToAllClients(packet, PacketSendMode.Unreliable);
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in SyncDisinfectImpl: {ex.Message}");
			}
		}

		public void OnDisinfectStateReceived(DisinfectStatePacket packet)
		{
			using var _ = Profiler.Scope();

			try
			{
				lock (DisinfectTracker.Disinfectables)
				{
					if (DisinfectTracker.Disinfectables.Count == 0) return;

					if (_disinfectChoreField == null)
					{
						_disinfectChoreField = typeof(Disinfectable).GetField("chore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
					}

					foreach (var disinfectable in DisinfectTracker.Disinfectables)
					{
						if (disinfectable == null) continue;
						int cell = Grid.PosToCell(disinfectable);

						object chore = _disinfectChoreField?.GetValue(disinfectable);
						bool isMarked = chore != null;

						if (packet.DisinfectCells.Contains(cell))
						{
							if (!isMarked)
							{
								disinfectable.MarkForDisinfect();
							}
						}
						else
						{
							if (isMarked)
							{
								disinfectable.Trigger((int)GameHashes.Cancel, null);
							}
						}
					}
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[WorldStateSyncer] Error in OnDisinfectStateReceived: {ex.Message}");
			}
		}
		// --- Gas and Liquid Logic ---
		private void SyncGasLiquid()
		{
			using var _ = Profiler.Scope();

			var sw = System.Diagnostics.Stopwatch.StartNew();
			int cellsScanned = 0;

			if (Grid.WidthInCells == 0 || Grid.HeightInCells == 0) return;

			// Initialize or re-allocate Shadow Grid if needed (e.g. after save reload to a differently sized map)
			if (_shadowElements == null || _shadowElements.Length != Grid.CellCount)
			{
				_shadowElements = new ushort[Grid.CellCount];
				_shadowMass = new float[Grid.CellCount];

				// First run: Copy current state to avoid sending entire map!
				for (int i = 0; i < Grid.CellCount; i++)
				{
					_shadowElements[i] = Grid.ElementIdx[i];
					_shadowMass[i] = Grid.Mass[i];
				}
				return; // Wait for next tick to sync *changes*
			}

			// Add local player viewport
			if (CursorManager.Instance != null && Camera.main != null)
			{
				Camera cam = Camera.main;
				Vector3 bl = cam.ViewportToWorldPoint(new Vector3(0, 0, 0));
				Vector3 tr = cam.ViewportToWorldPoint(new Vector3(1, 1, 0));
				Grid.PosToXY(bl, out int x1, out int y1);
				Grid.PosToXY(tr, out int x2, out int y2);

				// Add margin
				int margin = 2;
				x1 = Mathf.Max(0, x1 - margin);
				y1 = Mathf.Max(0, y1 - margin);
				x2 = Mathf.Min(Grid.WidthInCells, x2 + margin);
				y2 = Mathf.Min(Grid.HeightInCells, y2 + margin);

				cellsScanned += (x2 - x1) * (y2 - y1);
				ScanArea(x1, y1, x2, y2);
			}

			// Scan Client Viewports
			foreach (var kvp in _clientViewports)
			{
				var rect = kvp.Value;
				int x1 = Mathf.Max(0, rect.xMin - 2);
				int y1 = Mathf.Max(0, rect.yMin - 2);
				int x2 = Mathf.Min(Grid.WidthInCells, rect.xMax + 2);
				int y2 = Mathf.Min(Grid.HeightInCells, rect.yMax + 2);

				cellsScanned += (x2 - x1) * (y2 - y1);
				ScanArea(x1, y1, x2, y2);
			}

			// Scan pinned areas
			foreach (var rect in _pinnedAreas)
			{
				int px1 = Mathf.Max(0, rect.xMin);
				int py1 = Mathf.Max(0, rect.yMin);
				int px2 = Mathf.Min(Grid.WidthInCells, rect.xMax);
				int py2 = Mathf.Min(Grid.HeightInCells, rect.yMax);
				cellsScanned += (px2 - px1) * (py2 - py1);
				ScanArea(px1, py1, px2, py2);
			}

			// Rotating background scan - covers entire map over ~30 seconds
			if (_shadowElements != null)
			{
				int chunksX = Mathf.Max(1, Mathf.CeilToInt((float)Grid.WidthInCells / BG_SCAN_CHUNK_SIZE));
				int chunksY = Mathf.Max(1, Mathf.CeilToInt((float)Grid.HeightInCells / BG_SCAN_CHUNK_SIZE));
				int totalChunks = chunksX * chunksY;

				int chunkX = (_bgScanIndex % chunksX) * BG_SCAN_CHUNK_SIZE;
				int chunkY = (_bgScanIndex / chunksX) * BG_SCAN_CHUNK_SIZE;

				int bgX2 = Mathf.Min(chunkX + BG_SCAN_CHUNK_SIZE, Grid.WidthInCells);
				int bgY2 = Mathf.Min(chunkY + BG_SCAN_CHUNK_SIZE, Grid.HeightInCells);

				cellsScanned += (bgX2 - chunkX) * (bgY2 - chunkY);
				ScanArea(chunkX, chunkY, bgX2, bgY2);

				_bgScanIndex = (_bgScanIndex + 1) % totalChunks;
			}

			// Flush the batcher
			int packetSize = ONI_Together.Misc.World.WorldUpdateBatcher.Flush();

			sw.Stop();
			SyncStats.RecordSync(SyncStats.Gas, cellsScanned, packetSize, (float)sw.Elapsed.TotalMilliseconds);
		}

		/// <summary>
		/// Adaptive sync frequency based on FPS and client count.
		/// Returns multiplier: 1.0 (normal) to 6.0 (heavy load).
		/// </summary>
		private float GetSyncMultiplier()
		{
			float multiplier = 1f;

			// FPS factor
			float fps = 1f / Mathf.Max(Time.unscaledDeltaTime, 0.001f);
			if (fps < 20f) multiplier *= 3f;
			else if (fps < 30f) multiplier *= 2f;
			else if (fps < 45f) multiplier *= 1.5f;

			// Client count factor
			int clients = MultiplayerSession.RemotePlayerCount;
			if (clients > 4) multiplier *= 2f;
			else if (clients > 2) multiplier *= 1.5f;

			return Mathf.Min(multiplier, 6f);
		}

		private void ScanArea(int x1, int y1, int x2, int y2)
		{
			using var _ = Profiler.Scope();

			for (int y = y1; y < y2; y++)
			{
				for (int x = x1; x < x2; x++)
				{
					int cell = y * Grid.WidthInCells + x;
					if (!Grid.IsValidCell(cell)) continue;

					ushort currentElement = Grid.ElementIdx[cell];
					float currentMass = Grid.Mass[cell];

					bool elementChanged = currentElement != _shadowElements[cell];
					bool changed = elementChanged || Mathf.Abs(currentMass - _shadowMass[cell]) > 0.01f; // 10g threshold

					if (changed)
					{
						// Update Shadow
						_shadowElements[cell] = currentElement;
						_shadowMass[cell] = currentMass;

						// Queue for Network (element transitions sent Reliable to prevent ghost tiles/desyncs)
						ONI_Together.Misc.World.WorldUpdateBatcher.Queue(new WorldUpdatePacket.CellUpdate
						{
							Cell = cell,
							ElementIdx = currentElement,
							Mass = currentMass,
							Temperature = Grid.Temperature[cell],
							DiseaseIdx = Grid.DiseaseIdx[cell],
							DiseaseCount = Grid.DiseaseCount[cell]
						}, reliable: elementChanged);
					}
				}
			}
		}
	}
}
