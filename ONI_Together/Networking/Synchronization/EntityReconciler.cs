using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Patches.World;
using Shared.Sync;
using Shared.Time;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// Bounded reconciliation of completed buildings and loose items, per 16x16 chunk. Every 2 s the
	/// host sends digests of 48 chunks (chunks that changed and have been quiet for 2 s first, a quarter
	/// of the budget walks the whole map); a client whose own digest differs asks for at most 4 chunks
	/// per digest, each chunk at most every 10 s, and the host answers with what is in them. The client
	/// then builds missing buildings with the host's material, orientation, temperature and facade
	/// (the BuildCompletePacket path, unlike the disabled BuildingSyncer), removes buildings and items
	/// the host does not have, spawns missing items under the host's NetId and moves known ones.
	/// Construction sites, critters and rocket interiors are left alone; stored items are StorageReconciler's.
	/// </summary>
	internal static partial class EntityReconciler
	{
		private const double DigestIntervalSeconds = 2.0;
		private const int ChunksPerDigest = 48;
		private const double SettleSeconds = 2;
		private const double ResyncCooldownSeconds = 10;
		private const int ChunksPerRequest = 4;

		/// <summary>Host switch (TestHarness "recon off" measures the raw divergence).</summary>
		internal static bool Enabled = true;

		private static DigestSchedule _schedule;
		private static int _scheduleCells;
		private static double _nextDigest;
		private static readonly List<int> Batch = new List<int>();
		private static readonly ResyncPlanner Planner = new ResyncPlanner(ResyncCooldownSeconds, ChunksPerRequest);
		private static GameObject _runner;

		internal static int DigestsSent, DigestsChecked, Mismatches, Requests, StatesSent, StatesApplied, Built, Removed, Spawned, Moved;

		internal static string Describe() =>
			$"d{DigestsSent}/{DigestsChecked}-mm{Mismatches}-req{Requests}-st{StatesSent}/{StatesApplied}-built{Built}-removed{Removed}-spawned{Spawned}-moved{Moved}";

		internal static void EnsureRunner()
		{
			if (_runner != null) return;
			_runner = new GameObject("ONI_Together_EntityReconciler");
			Object.DontDestroyOnLoad(_runner);
			_runner.AddComponent<Runner>();
		}

		/// <summary>Host: something in this cell changed; its chunk goes into one of the next digests.</summary>
		internal static void MarkChanged(int cell)
		{
			if (_schedule == null || !MultiplayerSession.IsHostInSession || !Grid.IsValidCell(cell)) return;
			_schedule.MarkChanged(EntityDigest.ChunkOf(cell, Grid.WidthInCells), MonotonicClock.Seconds);
		}

		private static void HostTick()
		{
			if (!Enabled || !MultiplayerSession.IsHostInSession || Grid.WidthInCells == 0 || !Utils.IsInGame()) return;
			if (_scheduleCells != Grid.CellCount)
			{
				_scheduleCells = Grid.CellCount;
				_schedule = new DigestSchedule(EntityDigest.ChunkCount(Grid.WidthInCells, Grid.HeightInCells), SettleSeconds);
			}
			double now = MonotonicClock.Seconds;
			if (!MultiplayerSession.SessionHasPlayers || now < _nextDigest) return;
			_nextDigest = now + DigestIntervalSeconds;
			_schedule.Next(ChunksPerDigest, now, Batch);
			var digests = Compute(Batch);
			var packet = new EntityDigestPacket { GridWidth = Grid.WidthInCells };
			foreach (int chunk in Batch)
			{
				packet.Chunks.Add(chunk);
				packet.Hashes.Add(digests[chunk].Hash);
				packet.Counts.Add(digests[chunk].Count);
			}
			PacketSender.SendToAllClients(packet);
			DigestsSent++;
			StorageReconciler.HostDigest(Batch);
		}

		internal static void OnDigest(EntityDigestPacket packet)
		{
			if (MultiplayerSession.IsHost || packet.GridWidth != Grid.WidthInCells || !Utils.IsInGame()) return;
			var local = Compute(packet.Chunks);
			for (int i = 0; i < packet.Chunks.Count; i++)
			{
				var d = local[packet.Chunks[i]];
				bool match = d.Hash == packet.Hashes[i] && d.Count == packet.Counts[i];
				if (!match) Mismatches++;
				Planner.Observe(packet.Chunks[i], match);
			}
			DigestsChecked++;
			var request = Planner.Take(MonotonicClock.Seconds);
			if (request.Count == 0) return;
			Requests++;
			PacketSender.SendToHost(new EntityResyncRequestPacket { RequesterId = MultiplayerSession.LocalUserID, Chunks = request });
		}

		internal static void OnResyncRequest(EntityResyncRequestPacket packet)
		{
			if (!MultiplayerSession.IsHost || Grid.WidthInCells == 0) return;
			foreach (int chunk in packet.Chunks.Take(ChunksPerRequest))
			{
				PacketSender.SendToPlayer(packet.RequesterId, BuildState(chunk));
				StatesSent++;
			}
		}

		// --- what a chunk holds (the same filter on both sides) ---

		internal static bool InReplicatedWorld(GameObject go)
		{
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(go.GetMyWorldId()) : null;
			return world == null || !world.IsModuleInterior;
		}

		private static bool Counts(BuildingComplete building)
		{
			return building != null && building.Def != null && building.gameObject.activeInHierarchy
				&& building.GetComponent<RocketModuleCluster>() == null && InReplicatedWorld(building.gameObject);
		}

		internal static bool Counts(Pickupable item, out NetworkIdentity identity) => Counts(item, out identity, out _);

		private static bool Counts(Pickupable item, out NetworkIdentity identity, out PrimaryElement primaryElement)
		{
			identity = null;
			primaryElement = null;
			if (item == null || item.storage != null || !item.gameObject.activeInHierarchy || item.IsEntombed) return false;
			var go = item.gameObject;
			if (go.GetComponent<CreatureBrain>() != null || go.GetComponent<Health>() != null || go.GetComponent<MinionIdentity>() != null || go.GetComponent<RemoteWorker>() != null) return false;
			if (!go.TryGetComponent<KPrefabID>(out _) || !go.TryGetComponent(out primaryElement) || go.name.Contains("Locator")) return false;
			identity = go.GetExistingNetIdentity();
			return identity != null && identity.NetId != 0 && InReplicatedWorld(go);
		}

		private static int OrientationOf(Component c)
		{
			var rotatable = c.GetComponent<Rotatable>();
			return (int)(rotatable != null ? rotatable.GetOrientation() : Orientation.Neutral);
		}

		private static Dictionary<int, ChunkDigest> Compute(List<int> chunks)
		{
			var result = new Dictionary<int, ChunkDigest>(chunks.Count);
			foreach (int chunk in chunks) result[chunk] = default;
			int width = Grid.WidthInCells;
			var buildings = global::Components.BuildingCompletes.Items;
			for (int i = 0; i < buildings.Count; i++)
			{
				var building = buildings[i];
				if (building == null || building.Def == null) continue;
				int cell = Grid.PosToCell(building);
				int chunk = EntityDigest.ChunkOf(cell, width);
				if (!result.TryGetValue(chunk, out var d)) continue;
				if (!Counts(building)) continue;
				d.Add(EntityDigest.Building(cell, building.PrefabID().GetHashCode(), OrientationOf(building), (int)building.Def.ObjectLayer));
				result[chunk] = d;
			}
			var pickupables = global::Components.Pickupables.Items;
			for (int i = 0; i < pickupables.Count; i++)
			{
				var item = pickupables[i];
				if (item == null || item.storage != null) continue;
				int cell = Grid.PosToCell(item);
				int chunk = EntityDigest.ChunkOf(cell, width);
				if (!result.TryGetValue(chunk, out var d)) continue;
				if (!Counts(item, out var identity, out var pe)) continue;
				d.Add(EntityDigest.Item(identity.NetId, item.PrefabID().GetHashCode(), cell, pe.Mass));
				result[chunk] = d;
			}
			return result;
		}

		private sealed class Runner : MonoBehaviour
		{
			private static long _tickErrors;

			// An exception escaping Update shows ONI's crash screen, and a storage state that keeps failing at the head of
			// StorageReconciler's queue would throw every frame: log it as a warning (rate-limited) instead.
			private void Update()
			{
				try { HostTick(); }
				catch (System.Exception ex) { TickFailed("host digest", ex); }
				try { StorageReconciler.ClientTick(); }
				catch (System.Exception ex) { TickFailed("storage apply", ex); }
			}

			private static void TickFailed(string what, System.Exception ex)
			{
				if (++_tickErrors <= 5 || _tickErrors % 600 == 0)
					DebugConsole.LogWarning($"[EntityReconciler] {what} failed (#{_tickErrors}): {ex}");
			}
		}
	}
}
