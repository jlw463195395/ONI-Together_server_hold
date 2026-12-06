using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Opens every home's starting base when a shared-universe game spawns on the host (or offline): worldgen stamped the
	/// base templates, but WorldGenSpawner keeps their entities pending until the cells are revealed and the world is
	/// discovered, and DoReveal reveals only the start world. Without this the five other homes have no printing pod
	/// (188, first new universe: pods on w0 only) and every claim is refused. The circle the start world gets
	/// (<see cref="HomeBaseRules"/>) is spawned the way <c>WorldGenSpawner.Spawnable.Spawn</c> does, without revealing
	/// the fog or discovering the world; claims do that later (<see cref="StartingCrewSpawner.MarkDiscovered"/>).
	/// Clients load the host's save, in which these entities already exist with the host's NetIds, so they skip this.
	/// </summary>
	[HarmonyPatch(typeof(WorldGenSpawner), nameof(WorldGenSpawner.OnSpawn))]
	internal static class HomeBaseSpawner
	{
		/// <summary>Spawnable.Spawn triggers this on the new object with its Prefab data.</summary>
		private const int WorldGenSpawnedEvent = 1119167081;

		public static void Postfix(WorldGenSpawner __instance)
		{
			try
			{
				OpenHomes(__instance);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[SharedUniverse] Opening the home bases failed: {ex}");
			}
		}

		/// <returns>The number of homes opened now.</returns>
		internal static int OpenHomes(WorldGenSpawner spawner)
		{
			if (spawner == null || WorldImmigrationState.IsClientRoleNow())
				return 0;
			if (!SharedUniverseLayout.IsSharedUniverseCluster(SharedUniverseState.CurrentClusterId()))
				return 0;
			var cluster = ClusterManager.Instance;
			if (cluster == null)
				return 0;

			var spawnables = new List<WorldGenSpawner.Spawnable>();
			var pending = new List<PendingSpawn>();
			foreach (var s in spawner.GetSpawnables())
			{
				if (s == null || s.isSpawned || !Grid.IsValidCell(s.cell))
					continue;
				Grid.CellToXY(s.cell, out int x, out int y);
				spawnables.Add(s);
				pending.Add(new PendingSpawn(s.spawnInfo.id, x, y, Grid.WorldIdx[s.cell], WaitsForDigging(s)));
			}

			int opened = 0;
			var placed = new List<GameObject>();
			foreach (var world in cluster.WorldContainers)
			{
				if (world == null || world.IsModuleInterior || !SharedUniverseLayout.IsHomeWorld(world.worldName))
					continue;
				var selected = HomeBaseRules.SelectBase(pending, world.id);
				if (selected.Count == 0)
					continue;
				int spawned = 0, failed = 0;
				string pod = "?";
				foreach (int i in selected)
				{
					if (pending[i].Id == HomeBaseRules.PrintingPodId) pod = $"{pending[i].X},{pending[i].Y}";
					GameObject go = Spawn(spawnables[i]);
					if (go != null) { spawned++; placed.Add(go); }
					else failed++;
				}
				opened++;
				DebugConsole.Log($"[SharedUniverse] Opened the base of w{world.id} {world.worldName}: {spawned} entities within {HomeBaseRules.BaseRadius} cells of the printing pod at {pod}"
					+ (failed > 0 ? $", {failed} placed nothing" : string.Empty) + ".");
			}
			if (placed.Count > 0)
				SharedUniverseRunner.Ensure().StartCoroutine(FinishWorldGenBranches(placed));
			return opened;
		}

		/// <summary>
		/// Trees of a worldgen spawn go to PlantBranchGrower's worldgen state and grow their branches on render ticks
		/// (WorldGenUpdate), which had not happened yet when the host, paused for the first join, wrote the save that client
		/// loaded; both sides then grew their own (188: 24 ForestTreeBranch at the same spots with different NetIds). Grow
		/// them now, the way WorldGenUpdate does, once the trunks have started (realtime: the game may be paused).
		/// </summary>
		private static System.Collections.IEnumerator FinishWorldGenBranches(List<GameObject> placed)
		{
			yield return null;
			yield return null;
			int trees = 0, branches = 0;
			foreach (var go in placed)
			{
				if (go == null)
					continue;
				var smi = go.GetSMI<PlantBranchGrower.Instance>();
				if (smi == null || !smi.IsInsideState(smi.sm.worldgen))
					continue;
				trees++;
				for (int i = 0; i < 64 && smi.SpawnRandomBranch(UnityEngine.Random.Range(0f, 1f)); i++)
					branches++;
				smi.GoTo(smi.sm.defaultState);
			}
			if (trees > 0)
				DebugConsole.Log($"[SharedUniverse] Grew the worldgen branches of {trees} home-base trees now: {branches} branches.");
		}

		/// <summary>Printing pods worldgen still holds back on a world (TestHarness "worlds"; 0 once a home is opened).</summary>
		internal static int CountPendingPods(int worldId)
		{
			var spawner = SaveGame.Instance != null ? SaveGame.Instance.worldGenSpawner : null;
			return spawner != null ? spawner.GetSpawnablesWithTag(new Tag(HomeBaseRules.PrintingPodId), worldId).Count : 0;
		}

		/// <summary>WorldGenSpawner.Spawnable.TrySpawn: items and burrowers inside solid cells wait until the cell is dug out.</summary>
		private static bool WaitsForDigging(WorldGenSpawner.Spawnable s)
		{
			var mob = ProcGen.SettingsCache.mobs?.GetMob(s.spawnInfo.id);
			Tag tag = mob != null && mob.prefabName != null ? new Tag(mob.prefabName) : new Tag(s.spawnInfo.id);
			GameObject prefab = Assets.GetPrefab(tag);
			if (prefab == null)
				return false;
			bool buried = (prefab.GetComponent<Pickupable>() != null && !prefab.HasTag(GameTags.Creatures.Digger))
				|| prefab.GetDef<BurrowMonitor.Def>() != null;
			return buried && Grid.Solid[s.cell];
		}

		/// <summary>WorldGenSpawner.Spawnable.Spawn (private): place through the type's callback, activate, announce, free.</summary>
		private static GameObject Spawn(WorldGenSpawner.Spawnable s)
		{
			GameObject go = WorldGenSpawner.Spawnable.GetSpawnableCallback(s.spawnInfo.type)(s.spawnInfo, 0);
			if (go != null && (bool)go)
			{
				go.SetActive(true);
				go.Trigger(WorldGenSpawnedEvent, s.spawnInfo);
			}
			s.FreeResources();
			return go != null && (bool)go ? go : null;
		}
	}
}
