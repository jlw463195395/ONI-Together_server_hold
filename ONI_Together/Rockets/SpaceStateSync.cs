using System.Collections.Generic;
using System.Linq;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Rockets;
using TUNING;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// The starmap from the host: fog of war (ClusterFogOfWarManager reveal points, including telescope and scanner reveals,
	/// and the discovered worlds), space POIs (harvestable capacity, artifact charge; their recharge, harvest and artifact
	/// pick use UnityEngine.Random or run per frame) and the starmap hex inventories (items floating in a hex). Clients do
	/// not reveal, recharge, harvest or spawn artifacts themselves (<see cref="RocketFlightPatches"/>).
	/// </summary>
	internal static class SpaceStateSync
	{
		private const float FogSeconds = 1f;
		private const float SpaceSeconds = 2f;
		private const float SpaceRefreshSeconds = 30f;
		private const int MaxRevealEvents = 64;

		/// <summary>Client: applying the host's starmap (the reveal / self-destroy prefixes let calls through).</summary>
		internal static int HostDirected;

		internal static int FogSent, FogReceived, FogCellsApplied, FogRemoved, WorldsDiscovered, SpaceSent, SpaceReceived, PoiUpdates, PoiMissing, PoiRemoved, InventoryUpdates;

		private static readonly Dictionary<long, float> FogSentTable = new Dictionary<long, float>();
		private static readonly HashSet<int> DiscoveredSent = new HashSet<int>();
		private static float _fogAt, _spaceAt, _spaceRefreshAt;
		private static ulong _spaceFingerprint;

		internal static string Describe() =>
			$"space fog sent={FogSent} received={FogReceived} cells={FogCellsApplied} removed={FogRemoved} discovered={WorldsDiscovered} | "
			+ $"pois sent={SpaceSent} received={SpaceReceived} updates={PoiUpdates} missing={PoiMissing} removed={PoiRemoved} inventories={InventoryUpdates}";

		internal static void Reset()
		{
			FogSentTable.Clear();
			DiscoveredSent.Clear();
			_spaceFingerprint = 0;
		}

		private static ClusterFogOfWarManager.Instance Fog() =>
			SaveGame.Instance != null ? SaveGame.Instance.GetSMI<ClusterFogOfWarManager.Instance>() : null;

		// --- host ---

		internal static void OnClientReady(ulong connectionId)
		{
			var fog = Fog();
			if (fog != null)
			{
				var table = Table(fog);
				var update = new FogUpdate { Full = true, Cells = FogDiff.Changed(new Dictionary<long, float>(), table), DiscoveredWorlds = Discovered() };
				PacketSender.SendToPlayer(connectionId, new ClusterFogPacket { Update = update });
				FogSent++;
			}
			PacketSender.SendToPlayer(connectionId, new SpaceStatePacket { Update = SpaceSnapshot() });
			SpaceSent++;
		}

		internal static void HostTick()
		{
			float now = Time.unscaledTime;
			if (now >= _fogAt)
			{
				_fogAt = now + FogSeconds;
				var fog = Fog();
				if (fog != null)
				{
					var table = Table(fog);
					var changed = FogDiff.Changed(FogSentTable, table);
					var discovered = Discovered();
					bool worldsChanged = !DiscoveredSent.SetEquals(discovered);
					if (changed.Count > 0 || worldsChanged)
					{
						PacketSender.SendToAllClients(new ClusterFogPacket { Update = new FogUpdate { Cells = changed, DiscoveredWorlds = discovered } });
						FogSent++;
						foreach (var cell in changed)
							FogSentTable[Hex.Key(cell.Q, cell.R)] = cell.Points;
						DiscoveredSent.Clear();
						DiscoveredSent.UnionWith(discovered);
					}
				}
			}
			if (now >= _spaceAt)
			{
				_spaceAt = now + SpaceSeconds;
				var snapshot = SpaceSnapshot();
				ulong fingerprint = snapshot.Fingerprint();
				if (fingerprint != _spaceFingerprint || now >= _spaceRefreshAt)
				{
					_spaceFingerprint = fingerprint;
					_spaceRefreshAt = now + SpaceRefreshSeconds;
					PacketSender.SendToAllClients(new SpaceStatePacket { Update = snapshot });
					SpaceSent++;
				}
			}
		}

		private static Dictionary<long, float> Table(ClusterFogOfWarManager.Instance fog)
		{
			var table = new Dictionary<long, float>();
			if (fog.m_revealPointsByCell != null)
				foreach (var entry in fog.m_revealPointsByCell)
					table[Hex.Key(entry.Key.Q, entry.Key.R)] = entry.Value;
			return table;
		}

		private static List<int> Discovered()
		{
			var list = new List<int>();
			if (ClusterManager.Instance != null)
				foreach (var world in ClusterManager.Instance.WorldContainers)
					if (world != null && world.IsDiscovered && !world.IsModuleInterior)
						list.Add(world.id);
			list.Sort();
			return list;
		}

		/// <summary>Every space POI and hex inventory as this machine has them (the TestHarness prints the client's too).</summary>
		internal static SpaceStateUpdate SpaceSnapshot() => SpaceSnapshot(null);

		private static SpaceStateUpdate SpaceSnapshot(List<StateMachine.Instance> owners)
		{
			var update = new SpaceStateUpdate();
			if (ClusterGrid.Instance == null)
				return update;
			foreach (var entry in ClusterGrid.Instance.cellContents)
			{
				if (entry.Value == null)
					continue;
				foreach (var entity in entry.Value)
				{
					if (entity == null)
						continue;
					var harvestable = entity.GetSMI<HarvestablePOIStates.Instance>();
					if (harvestable != null)
					{
						update.Pois.Add(new PoiState { Q = entity.Location.Q, R = entity.Location.R, Kind = PoiKind.Harvestable, Value = harvestable.poiCapacity });
						owners?.Add(harvestable);
					}
					var artifact = entity.GetSMI<ArtifactPOIStates.Instance>();
					if (artifact != null)
					{
						update.Pois.Add(new PoiState
						{
							Q = entity.Location.Q,
							R = entity.Location.R,
							Kind = PoiKind.Artifact,
							Value = artifact.poiCharge,
							Harvests = artifact.numHarvests,
							Artifact = artifact.artifactToHarvest ?? string.Empty,
						});
						owners?.Add(artifact);
					}
				}
			}
			foreach (var entry in StarmapHexCellInventory.AllInventories.OrderBy(e => e.Key.Q).ThenBy(e => e.Key.R))
			{
				if (entry.Value == null || entry.Value.Items == null || entry.Value.Items.Count == 0)
					continue;
				var inventory = new HexInventoryState { Q = entry.Key.Q, R = entry.Key.R };
				foreach (var item in entry.Value.Items)
					if (item != null && inventory.Items.Count < HexInventoryState.MaxItems)
						inventory.Items.Add(new HexItem { Id = item.ID.Name ?? string.Empty, Mass = item.Mass, State = (byte)item.StateMask });
				update.Inventories.Add(inventory);
			}
			return update;
		}

		// --- client ---

		internal static void OnFog(FogUpdate update)
		{
			RocketSyncRunner.Ensure();
			if (!RocketSyncSwitch.On)
				return;
			FogReceived++;
			var fog = Fog();
			if (fog == null || fog.m_revealPointsByCell == null)
				return;
			var table = fog.m_revealPointsByCell;
			float threshold = ROCKETRY.CLUSTER_FOW.POINTS_TO_REVEAL;
			var revealed = new List<AxialI>();
			var grid = ClusterGrid.Instance;
			foreach (var cell in update.Cells)
			{
				var hex = new AxialI(cell.R, cell.Q);
				table.TryGetValue(hex, out float before);
				if (System.Math.Abs(before - cell.Points) < 0.0001f && table.ContainsKey(hex))
					continue;
				table[hex] = cell.Points;
				FogCellsApplied++;
				// Only hexes of this cluster grid are announced: the reveal handlers look the hex up (GetAsteroidAtCell,
				// GetRevealCompleteFraction), and an off-grid hex is a KeyNotFound or a logged error (crash dialog).
				if (FogDiff.NewlyRevealed(before, cell.Points, threshold) && grid != null && grid.IsValidCell(hex))
					revealed.Add(hex);
			}
			if (update.Full)
			{
				var local = new Dictionary<long, float>();
				foreach (var entry in table)
					local[Hex.Key(entry.Key.Q, entry.Key.R)] = entry.Value;
				foreach (long key in FogDiff.LocalOnly(local, update.Cells))
				{
					table.Remove(new AxialI(Hex.R(key), Hex.Q(key)));
					FogRemoved++;
				}
			}
			HostDirected++;
			try
			{
				// What RevealLocation / EarnRevealPointsForLocation announce (the map, travelers' paths, "world detected").
				// Each event redraws the whole starmap (ClusterMapScreen), so hexes without an asteroid share one event;
				// an asteroid's own hex gets its event (AsteroidGridEntity compares the hex: "world detected").
				bool shared = false;
				int events = 0;
				foreach (var hex in revealed)
				{
					bool asteroid = ClusterGrid.Instance != null && ClusterGrid.Instance.GetAsteroidAtCell(hex) != null;
					if (asteroid && events < MaxRevealEvents)
					{
						Game.Instance.BoxingTrigger(-1991583975, hex);
						events++;
					}
					else if (!asteroid && !shared)
					{
						Game.Instance.BoxingTrigger(-1991583975, hex);
						shared = true;
					}
				}
				if (ClusterManager.Instance != null)
					foreach (int id in update.DiscoveredWorlds)
					{
						var world = ClusterManager.Instance.GetWorld(id);
						if (world != null && !world.IsDiscovered)
						{
							world.SetDiscovered(reveal_surface: true);
							WorldsDiscovered++;
						}
					}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[Rockets] Fog update not announced: {ex.Message}");
			}
			finally
			{
				HostDirected--;
			}
		}

		internal static void OnSpace(SpaceStateUpdate update)
		{
			RocketSyncRunner.Ensure();
			if (!RocketSyncSwitch.On)
				return;
			SpaceReceived++;
			if (ClusterGrid.Instance == null)
				return;
			var owners = new List<StateMachine.Instance>();
			var local = SpaceSnapshot(owners);
			var plan = PoiPlanner.Plan(update.Pois, local.Pois);
			HostDirected++;
			try
			{
				foreach (var pair in plan.Update)
				{
					var host = pair.Key;
					var mine = local.Pois[pair.Value];
					if (owners[pair.Value] is HarvestablePOIStates.Instance harvestable)
					{
						if (System.Math.Abs(mine.Value - host.Value) > 0.001f)
						{
							harvestable.poiCapacity = host.Value;
							PoiUpdates++;
						}
					}
					else if (owners[pair.Value] is ArtifactPOIStates.Instance artifact)
					{
						if (System.Math.Abs(mine.Value - host.Value) > 0.0001f || mine.Harvests != host.Harvests || mine.Artifact != host.Artifact)
						{
							artifact.poiCharge = host.Value;
							artifact.numHarvests = host.Harvests;
							artifact.artifactToHarvest = string.IsNullOrEmpty(host.Artifact) ? null : host.Artifact;
							PoiUpdates++;
						}
					}
				}
				PoiMissing = plan.Missing.Count;
				foreach (int index in plan.Extra)
				{
					// Only spent one-off artifact POIs go away on the host; anything else extra is just counted.
					if (owners[index] is ArtifactPOIStates.Instance artifact && artifact.gameObject != null)
					{
						Util.KDestroyGameObject(artifact.gameObject);
						PoiRemoved++;
					}
				}
				ApplyInventories(update.Inventories);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[Rockets] Space state not applied: {ex.Message}");
			}
			finally
			{
				HostDirected--;
			}
		}

		private static void ApplyInventories(List<HexInventoryState> host)
		{
			var hostKeys = new HashSet<long>();
			foreach (var state in host)
			{
				hostKeys.Add(state.Key);
				var inventory = ClusterGrid.Instance.AddOrGetHexCellInventory(new AxialI(state.R, state.Q));
				if (inventory == null || SameItems(inventory, state))
					continue;
				inventory.Items.Clear();
				foreach (var item in state.Items)
				{
					if (string.IsNullOrEmpty(item.Id))
						continue;
					var copy = new StarmapHexCellInventory.SerializedItem(new Tag(item.Id), item.Mass, (Element.State)item.State);
					inventory.Items.Add(copy);
				}
				inventory.Trigger((int)GameHashes.OnStorageChange, null);
				InventoryUpdates++;
			}
			foreach (var entry in StarmapHexCellInventory.AllInventories.ToList())
			{
				if (entry.Value == null || entry.Value.Items == null || entry.Value.Items.Count == 0 || hostKeys.Contains(Hex.Key(entry.Key.Q, entry.Key.R)))
					continue;
				entry.Value.Items.Clear();
				entry.Value.Trigger((int)GameHashes.OnStorageChange, null);
				InventoryUpdates++;
			}
		}

		private static bool SameItems(StarmapHexCellInventory inventory, HexInventoryState state)
		{
			if (inventory.Items.Count != state.Items.Count)
				return false;
			for (int i = 0; i < state.Items.Count; i++)
			{
				var mine = inventory.Items[i];
				var host = state.Items[i];
				if (mine == null || mine.ID.Name != host.Id || System.Math.Abs(mine.Mass - host.Mass) > 0.001f || (byte)mine.StateMask != host.State)
					return false;
			}
			return true;
		}

		/// <summary>TestHarness: revealed / peeked hex counts and an order-free sum of the reveal table.</summary>
		internal static string FogSummary(out int revealed, out long digest)
		{
			revealed = 0;
			digest = 0;
			var fog = Fog();
			if (fog == null || fog.m_revealPointsByCell == null)
				return "fog=none";
			int peeked = 0;
			float threshold = ROCKETRY.CLUSTER_FOW.POINTS_TO_REVEAL;
			foreach (var entry in fog.m_revealPointsByCell)
			{
				if (entry.Value >= threshold)
					revealed++;
				else if (entry.Value > 0f)
					peeked++;
				digest += (Hex.Key(entry.Key.Q, entry.Key.R) * 31 + (long)System.Math.Round(entry.Value * 100f)) * 1000003L;
			}
			return $"fog revealed={revealed} peeked={peeked} cells={fog.m_revealPointsByCell.Count} digest={digest:x}";
		}
	}
}
