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

		/// <summary>True while a parked packet is dispatched again (it must not park itself a second time).</summary>
		internal static bool Replaying { get; private set; }

		internal static int Count => Queue.Count;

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

		/// <summary>The cell never opened: spawn in the first free cell above instead of entombing the drop.</summary>
		private static void MoveOutOfSolid(IPacket packet, int cell)
		{
			int target = cell;
			for (int i = 0; i < 4 && Grid.IsValidCell(target) && Grid.Solid[target]; i++)
				target = Grid.CellAbove(target);
			if (!Grid.IsValidCell(target) || Grid.Solid[target]) return;
			Vector3 position = Grid.CellToPosCCC(target, Grid.SceneLayer.Ore);
			float now = Time.realtimeSinceStartup;
			if (!LastWarnedByCell.TryGetValue(cell, out float last) || now - last >= WarnThrottleSeconds)
			{
				if (LastWarnedByCell.Count > 512)
					LastWarnedByCell.Clear();
				LastWarnedByCell[cell] = now;
				DebugConsole.LogWarning($"[DeferredDrops] cell {cell} stayed solid, spawning {packet.GetType().Name} at {target}");
			}
			switch (packet)
			{
				case WorldDamageSpawnResourcePacket drop: drop.Position = position; break;
				case SpawnPrefabPacket spawn: spawn.Position = position; break;
			}
		}

		private sealed class Runner : MonoBehaviour
		{
			private void Update() => Drain();
		}
	}
}
