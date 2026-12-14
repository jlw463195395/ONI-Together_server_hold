using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using Shared.Sync;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// Client: a drop the host spawned in a cell that is still solid here waits until the cell opens.
	/// The host announces a dig drop (WorldDamageSpawnResourcePacket, then SpawnPrefabPacket from
	/// Pickupable.OnSpawn) before the dig itself (DigCompletePacket from Diggable.OnStopWork). Spawned
	/// into the still solid cell, the drop was entombed and EntombedItemManager.Sim33ms added its mass
	/// back to the cell and destroyed it, so the client lost it (188 journal, Corallium).
	/// </summary>
	internal static class DeferredDrops
	{
		private const double MaxWaitSeconds = 3;
		private const int MaxQueued = 512;
		private static readonly CellGatedQueue<IPacket> Queue = new CellGatedQueue<IPacket>(MaxQueued, MaxWaitSeconds);
		private static readonly List<(IPacket Item, int Cell, bool Expired)> Ready = new List<(IPacket, int, bool)>();
		private static readonly Dictionary<int, float> LastWarnedByCell = new Dictionary<int, float>();
		private const float WarnThrottleSeconds = 600f;
		private static Runner _runner;

		public static void ResetOnLevelLoad()
		{
			Queue.Clear();
			Ready.Clear();
			LastWarnedByCell.Clear();
		}

		/// <summary>True while a parked packet is dispatched again (it must not park itself a second time).</summary>
		internal static bool Replaying { get; private set; }

		internal static int Count => Queue.Count;

		/// <summary>True while a spawn of <paramref name="netId"/> waits here (a removal queued meanwhile is that spawn's).</summary>
		internal static bool IsParked(int netId)
		{
			if (netId == 0 || Queue.Count == 0) return false;
			return Queue.Any(p => (p is SpawnPrefabPacket s && s.NetId == netId)
				|| (p is WorldDamageSpawnResourcePacket d && d.NetId == netId));
		}

		/// <summary>
		/// Client, before a spawn of <paramref name="netId"/> is applied: drops the removals of an older object with
		/// that NetId and says whether the spawned object must be discarded (a removal that arrived while this very
		/// spawn was parked). See <see cref="PendingRemovalRules"/>.
		/// </summary>
		internal static bool ResolvePendingRemoval(int netId)
		{
			if (netId == 0) return false;
			bool pending = GroundItemPickedUpPacket.HasPending(netId) || StorageItemPacket.HasPending(netId);
			var outcome = PendingRemovalRules.Decide(Replaying, pending, !Replaying && IsParked(netId));
			switch (outcome)
			{
				case PendingRemovalRules.SpawnOutcome.DiscardRemoved:
					GroundItemPickedUpPacket.TryConsumePending(netId);
					StorageItemPacket.TryConsumePending(netId);
					return true;
				case PendingRemovalRules.SpawnOutcome.SupersedeAndSpawn:
					GroundItemPickedUpPacket.SupersedePending(netId);
					StorageItemPacket.SupersedePending(netId);
					return false;
				default:
					return false;
			}
		}

		/// <summary>Parks the packet when its cell is solid on this client; the caller then returns.</summary>
		internal static bool DeferWhileSolid(IPacket packet, Vector3 position)
		{
			if (Replaying || !MultiplayerSession.IsClient) return false;
			int cell = Grid.PosToCell(position);
			if (!Grid.IsValidCell(cell) || !Grid.Solid[cell]) return false;
			if (!Queue.Enqueue(packet, cell, Time.realtimeSinceStartup)) return false;
			if (_runner == null)
			{
				var go = new GameObject("ONI_Together_DeferredDrops");
				Object.DontDestroyOnLoad(go);
				_runner = go.AddComponent<Runner>();
			}
			return true;
		}

		private static void Drain()
		{
			if (Queue.Count == 0) return;
			if (!MultiplayerSession.IsClient || Grid.WidthInCells == 0)
			{
				Queue.Clear();
				return;
			}
			Ready.Clear();
			Queue.Drain(cell => Grid.IsValidCell(cell) && !Grid.Solid[cell], Time.realtimeSinceStartup, Ready);
			foreach (var (packet, cell, expired) in Ready)
			{
				if (expired) MoveOutOfSolid(packet, cell);
				Replaying = true;
				try { packet.OnDispatched(); }
				catch (System.Exception ex) { DebugConsole.LogError($"[DeferredDrops] {packet.GetType().Name} failed: {ex}"); }
				finally { Replaying = false; }
			}
		}

		/// <summary>The cell never opened: spawn in the first free in-world cell nearby instead of entombing the drop.</summary>
		private static void MoveOutOfSolid(IPacket packet, int cell)
		{
			if (!Grid.IsValidCell(cell)) return;
			byte worldIdx = Grid.WorldIdx[cell];
			if (worldIdx == ClusterManager.INVALID_WORLD_IDX) return;

			int target = FindNearbyOpenCellInWorld(cell, worldIdx);
			if (!Grid.IsValidCell(target)) return;

			Vector3 position = Grid.CellToPosCCC(target, Grid.SceneLayer.Ore);
			float now = Time.realtimeSinceStartup;
			if (!LastWarnedByCell.TryGetValue(cell, out float last) || now - last >= WarnThrottleSeconds)
			{
				if (LastWarnedByCell.Count > 512)
					LastWarnedByCell.Clear();
				LastWarnedByCell[cell] = now;
				if (DebugConsole.VerboseEnabled)
					DebugConsole.LogVerbose($"[DeferredDrops] cell {cell} stayed solid, spawning {packet.GetType().Name} at {target}");
			}
			switch (packet)
			{
				case WorldDamageSpawnResourcePacket drop: drop.Position = position; break;
				case SpawnPrefabPacket spawn: spawn.Position = position; break;
			}
		}

		private static bool IsOpenInSameWorld(int candidate, byte worldIdx)
		{
			return Grid.IsValidCell(candidate)
				&& !Grid.Solid[candidate]
				&& Grid.WorldIdx[candidate] == worldIdx
				&& Grid.WorldIdx[candidate] != ClusterManager.INVALID_WORLD_IDX;
		}

		private static int FindNearbyOpenCellInWorld(int cell, byte worldIdx)
		{
			int probe = cell;
			for (int i = 0; i < 4; i++)
			{
				probe = Grid.CellAbove(probe);
				if (!Grid.IsValidCell(probe) || Grid.WorldIdx[probe] != worldIdx)
					break;
				if (!Grid.Solid[probe])
					return probe;
			}

			int left = Grid.CellLeft(cell);
			if (IsOpenInSameWorld(left, worldIdx)) return left;
			int right = Grid.CellRight(cell);
			if (IsOpenInSameWorld(right, worldIdx)) return right;
			int below = Grid.CellBelow(cell);
			if (IsOpenInSameWorld(below, worldIdx)) return below;
			return Grid.InvalidCell;
		}

		private sealed class Runner : MonoBehaviour
		{
			private void Update() => Drain();
		}
	}
}
