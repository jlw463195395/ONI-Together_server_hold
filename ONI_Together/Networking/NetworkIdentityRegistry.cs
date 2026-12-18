using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Patches.Navigation;
using System;
using System.Collections.Generic;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking
{
	public static class NetworkIdentityRegistry
	{
		private static readonly Dictionary<int, NetworkIdentity> identities = new Dictionary<int, NetworkIdentity>();
		// Live objects carrying a NetId another live object holds the slot for (a building replaced in place spawns
		// its successor before the old one is destroyed); one takes the slot when the holder leaves.
		private static readonly Shared.Sync.IdentityShadowTable<NetworkIdentity> shadowed = new Shared.Sync.IdentityShadowTable<NetworkIdentity>();
		public static long ShadowPromotions;
		private static readonly System.Random rng = new System.Random();

		private static int _lookupFailCount = 0;
		private static float _lastFailLogTime = 0f;

		// Lookup failures by the packet being dispatched (PacketHandler / BulkSenderPacket set DispatchContext).
		// The old once-per-second log printed whichever id failed when the second rolled over, so the same few
		// ids "repeated every second" although ~18 lookups/s failed (play test 2026-11-30). Now: the first three
		// failures, then one summary per 30 s naming the packets; netstats "lookupFailures" has the totals.
		private const float FailSummaryInterval = 30f;
		private const int MaxFailContexts = 48;
		private sealed class FailStats { public long Total; public int Window; public int LastNetId; }
		private static readonly Dictionary<string, FailStats> FailsByContext = new Dictionary<string, FailStats>();
		private static int _windowFailures;

		/// <summary>Name of the packet whose OnDispatched is running (null outside packet dispatch).</summary>
		public static string DispatchContext;

		public static int Count => identities?.Count ?? 0;

		public static int Register(NetworkIdentity entity)
		{
			using var _ = Profiler.Scope();

			int id, attempt = 0;
			do
			{
				id = Guid.NewGuid().GetHashCode() + attempt++;
			} while (identities.ContainsKey(id));

			identities[id] = entity;
			return id;
		}

		public static void Unregister(int netId)
		{
			using var _ = Profiler.Scope();

			identities.Remove(netId);
			PlayAnimPacket.ForgetNetId(netId);
			ONI_Together.Patches.World.SideScreen.Door_SetWorldState_Patch.ForgetNetId(netId);
			Overlay.NetIdActivityTracker.Instance?.Forget(netId);
			PromoteShadow(netId, null);
		}

		public static void Unregister(int netId, NetworkIdentity owner)
		{
			using var _ = Profiler.Scope();

			if (identities.TryGetValue(netId, out var existing) && !ReferenceEquals(existing, owner))
			{
				shadowed.Remove(netId, owner);
				return;
			}

			identities.Remove(netId);
			PlayAnimPacket.ForgetNetId(netId);
			ONI_Together.Patches.World.SideScreen.Door_SetWorldState_Patch.ForgetNetId(netId);
			Overlay.NetIdActivityTracker.Instance?.Forget(netId);
			PromoteShadow(netId, owner);
		}

		private static void PromoteShadow(int netId, NetworkIdentity leaving)
		{
			if (netId == 0)
				return;
			var next = shadowed.TakeLive(netId, candidate =>
				!ReferenceEquals(candidate, leaving)
				&& !candidate.IsNullOrDestroyed()
				&& !candidate.gameObject.IsNullOrDestroyed()
				&& candidate.NetId == netId);
			if (next == null)
				return;
			identities[netId] = next;
			ShadowPromotions++;
		}


		public static void RegisterExisting(NetworkIdentity entity, int netId)
		{
			using var _ = Profiler.Scope();

			if (!identities.TryGetValue(netId, out var existing)
				|| existing.IsNullOrDestroyed()
				|| existing.gameObject.IsNullOrDestroyed())
			{
				identities[netId] = entity;
			}
			else if (!ReferenceEquals(existing, entity))
			{
				shadowed.Add(netId, entity);
			}
		}

		public static void RemoveFromShadow(int netId, NetworkIdentity entity)
		{
			if (netId != 0 && entity != null)
				shadowed.Remove(netId, entity);
		}

		/// <summary>
		/// Places <paramref name="entity"/> into <paramref name="netId"/>'s primary slot, demoting any live occupant
		/// back into the shadow table without calling ClearNetId (used during load-time re-keying of 3-way collisions).
		/// </summary>
		public static void ClaimSlot(NetworkIdentity entity, int netId)
		{
			if (entity == null || netId == 0)
				return;
			shadowed.Remove(netId, entity);
			if (identities.TryGetValue(netId, out var existing)
				&& !ReferenceEquals(existing, entity)
				&& !existing.IsNullOrDestroyed()
				&& !existing.gameObject.IsNullOrDestroyed())
			{
				shadowed.Add(netId, existing);
			}
			identities[netId] = entity;
		}

		public static void RegisterOverride(NetworkIdentity entity, int netId)
		{
			using var _ = Profiler.Scope();

			shadowed.Remove(netId, entity);
			if (identities.TryGetValue(netId, out var existing))
			{
				if (!ReferenceEquals(existing, entity))
				{
					DebugConsole.LogWarning($"[NetEntityRegistry] Overwriting existing entity for NetId {netId}");
					if (existing != null && existing.NetId == netId)
						existing.ClearNetId();
					shadowed.Remove(netId, existing);
					identities[netId] = entity;
				}
			}
			else
			{
				identities.Add(netId, entity);
			}
		}
		public static bool Exists(int netId) => identities.ContainsKey(netId);

		/// <summary>Returns a snapshot of all currently live non-zero NetIds for collision-free live swap deduplication.</summary>
		public static List<int> SnapshotLiveNetIds()
		{
			var ids = new List<int>(identities.Count);
			foreach (var kv in identities)
			{
				if (kv.Key != 0 && kv.Value != null && !kv.Value.IsNullOrDestroyed() && !kv.Value.gameObject.IsNullOrDestroyed())
					ids.Add(kv.Key);
			}
			return ids;
		}

		/// <summary>Sweeps any destroyed Unity objects from the primary table after a live single-world swap teardown.</summary>
		public static int PurgeDestroyedEntries()
		{
			var dead = new List<int>();
			foreach (var kv in identities)
			{
				if (kv.Value == null || kv.Value.IsNullOrDestroyed() || kv.Value.gameObject.IsNullOrDestroyed())
					dead.Add(kv.Key);
			}
			for (int i = 0; i < dead.Count; i++)
			{
				identities.Remove(dead[i]);
				PromoteShadow(dead[i], null);
			}
			return dead.Count;
		}

		/// <summary>The different, live object that holds the slot of <paramref name="netId"/>, if any.</summary>
		public static bool TryGetOtherLiveHolder(int netId, NetworkIdentity self, out NetworkIdentity holder)
		{
			holder = null;
			if (!identities.TryGetValue(netId, out var existing)
				|| ReferenceEquals(existing, self)
				|| existing.IsNullOrDestroyed()
				|| existing.gameObject.IsNullOrDestroyed())
				return false;
			holder = existing;
			return true;
		}

		/// <summary>
		/// Re-index every live NetworkIdentity in the scene under the NetId it carries.
		/// NetworkConfig.Stop clears this registry, but the objects of a loaded world stay,
		/// and RegisterIdentity is guarded by IsRegistered, so after a server restart in the
		/// same world the host resolved nothing: Count went from 5318 to 0 in the log and
		/// crept back only with newly spawned objects until the save was reloaded.
		/// Inactive objects are included: items inside storages are inactive and are
		/// addressed by NetId too. Returns the number of entries.
		/// </summary>
		public static int RebuildFromScene()
		{
			using var _ = Profiler.Scope();

			identities.Clear();
			shadowed.Clear();
			_lookupFailCount = 0;

			int collisions = 0;
			var collided = new List<NetworkIdentity>();
			// Sorted by instance id, so two live objects with one id resolve the same way
			// on every rebuild (the older object, which registered first, wins).
			foreach (var identity in UnityEngine.Object.FindObjectsByType<NetworkIdentity>(FindObjectsInactive.Include, FindObjectsSortMode.InstanceID))
			{
				if (identity == null || identity.NetId == 0) continue;
				if (identities.ContainsKey(identity.NetId)) { collisions++; shadowed.Add(identity.NetId, identity); collided.Add(identity); continue; }
				identities[identity.NetId] = identity;
			}

			int healed = HealBuildingCollisions(collided);
			if (collisions > 0)
				DebugConsole.LogWarning($"[NetEntityRegistry] {collisions} objects share a NetId with another live object; {healed} building(s) moved to their own deterministic NetId, the first one found keeps the id otherwise");

			return identities.Count;
		}

		/// <summary>
		/// Two buildings in one NetId (an old save, see NetIdCollisionRule): the instance order above differs between
		/// machines (snapshot c366: the host kept GasConduit, the clients LiquidConduit), so the building that does not
		/// own the id by its deterministic formula moves to its own one. The NetId is saved, so later saves (and the
		/// clients that load them) carry the fix.
		/// </summary>
		private static int HealBuildingCollisions(List<NetworkIdentity> collided)
		{
			int healed = 0;
			foreach (var other in collided)
			{
				try
				{
					if (other.IsNullOrDestroyed() || other.gameObject.IsNullOrDestroyed() || other.GetComponent<Building>() == null) continue;
					int shared = other.NetId;
					if (!identities.TryGetValue(shared, out var holder) || holder == null || ReferenceEquals(holder, other)
						|| holder.IsNullOrDestroyed() || holder.GetComponent<Building>() == null) continue;
					int holderOwn = NetIdHelper.GetDeterministicBuildingId(holder.gameObject);
					int otherOwn = NetIdHelper.GetDeterministicBuildingId(other.gameObject);
					switch (Shared.Sync.NetIdCollisionRule.Decide(shared, holderOwn, otherOwn, identities.ContainsKey))
					{
						case Shared.Sync.NetIdCollisionFix.MoveOther:
							shadowed.Remove(shared, other);
							DebugConsole.Log($"[NetEntityRegistry] {other.gameObject.name} shared NetId {shared} with {holder.gameObject.name}; moving it to its own {otherOwn}");
							other.OverrideNetId(otherOwn);
							healed++;
							break;
						case Shared.Sync.NetIdCollisionFix.MoveHolder:
							DebugConsole.Log($"[NetEntityRegistry] {holder.gameObject.name} held NetId {shared} of {other.gameObject.name}; moving it to its own {holderOwn}");
							// Leaving the slot promotes the shadowed owner into it (Unregister -> PromoteShadow).
							holder.OverrideNetId(holderOwn);
							healed++;
							break;
					}
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[NetEntityRegistry] NetId collision heal failed: {ex.Message}");
				}
			}
			return healed;
		}



		[API_Method]
		public static bool TryGetGameObject(int netId, out GameObject gameObject)
		{
			using var _ = Profiler.Scope();

			gameObject = null;
			if (!TryGet(netId, out var identity))
				return false;
			if (identity.IsNullOrDestroyed() || identity.gameObject.IsNullOrDestroyed())
				return false;

			gameObject = identity.gameObject;
			return true;
		}

		/// <summary>
		/// Silent registry lookup for internal routing/filtering (e.g., LiveWorldSwap ack-wait broadcast filter):
		/// never mutates lookup failure counters or logs warnings when an entity is absent.
		/// </summary>
		internal static bool TryGetQuiet(int netId, out NetworkIdentity entity)
		{
			if (!identities.TryGetValue(netId, out entity))
				return false;
			if (entity.IsNullOrDestroyed() || entity.gameObject.IsNullOrDestroyed())
			{
				entity = null;
				return false;
			}
			return true;
		}

		public static bool TryGet(int netId, out NetworkIdentity entity)
		{
			using var _ = Profiler.Scope();

			bool found = identities.TryGetValue(netId, out entity);
			if (!found)
			{
				_lookupFailCount++;
				RecordFailure(netId);
				if (_lookupFailCount <= 3)
				{
					_lastFailLogTime = Time.unscaledTime;
					DebugConsole.LogWarning($"[Registry] Lookup failed (#{_lookupFailCount}): NetId {netId} not found ({DispatchContext ?? "no packet"}). Count: {identities.Count}");
				}
				else if (Time.unscaledTime - _lastFailLogTime > FailSummaryInterval)
				{
					_lastFailLogTime = Time.unscaledTime;
					LogFailureSummary();
				}
			}
			
			if (entity.IsNullOrDestroyed() || entity.gameObject.IsNullOrDestroyed())
			{
				identities.Remove(netId);
				entity = null;
				PromoteShadow(netId, null);
				if (found && identities.TryGetValue(netId, out var promoted))
				{
					entity = promoted;
					return true;
				}
				return false;
			}
			
			return found;
		}

		private static void RecordFailure(int netId)
		{
			_windowFailures++;
			string key = DispatchContext ?? "(no packet)";
			if (!FailsByContext.TryGetValue(key, out var stats))
			{
				if (FailsByContext.Count >= MaxFailContexts)
					key = "(other)";
				if (!FailsByContext.TryGetValue(key, out stats))
					FailsByContext[key] = stats = new FailStats();
			}
			stats.Total++;
			stats.Window++;
			stats.LastNetId = netId;
		}

		private static void LogFailureSummary()
		{
			var parts = new List<string>();
			foreach (var kv in FailsByContext)
			{
				if (kv.Value.Window == 0) continue;
				parts.Add($"{kv.Key} x{kv.Value.Window} (last NetId {kv.Value.LastNetId})");
				kv.Value.Window = 0;
			}
			parts.Sort(StringComparer.Ordinal);
			DebugConsole.LogWarning($"[Registry] {_windowFailures} lookup failures since the last summary (total {_lookupFailCount}, registered {identities.Count}): {string.Join("; ", parts)}");
			_windowFailures = 0;
		}

		/// <summary>netstats "lookupFailures": failed lookups by the packet that made them.</summary>
		public static Dictionary<string, object> DescribeFailures()
		{
			var byPacket = new Dictionary<string, object>();
			foreach (var kv in FailsByContext)
				byPacket[kv.Key] = new Dictionary<string, object> { ["count"] = kv.Value.Total, ["lastNetId"] = kv.Value.LastNetId };
			return new Dictionary<string, object> { ["total"] = _lookupFailCount, ["byPacket"] = byPacket };
		}

		public static void ResetFailureStats()
		{
			FailsByContext.Clear();
			_windowFailures = 0;
		}

		[API_Method]
		public static bool TryGetComponent<T>(int netId, out T component)
		{
			using var _ = Profiler.Scope();

			component = default(T);
			if (!TryGet(netId, out var ni))
				return false;
			if(ni.gameObject.IsNullOrDestroyed())
				return false;
			return ni.gameObject.TryGetComponent<T>(out component);
		}
		public static bool TryGetComponent<T>(NetworkIdentity ni, out T component)
		{
			using var _ = Profiler.Scope();

			component = default(T);
			if (ni.IsNullOrDestroyed() || ni.gameObject.IsNullOrDestroyed())
				return false;
			return ni.gameObject.TryGetComponent<T>(out component);
		}

		public static void Clear()
		{
			using var _ = Profiler.Scope();

			identities.Clear();
			shadowed.Clear();
			_lookupFailCount = 0;
			ResetFailureStats();
			// TODO Rope into 1
			GroundItemPickedUpPacket.ClearPending();
			StorageItemPacket.ClearPending();
			ONI_Together.Networking.OxySync.Packets.SyncVarHold.Reset();

			PlayAnimPacket.ClearState();
			ColonyDiagnostic_Patches.ClearState();
			ONI_Together.Patches.World.SideScreen.Door_SetWorldState_Patch.ClearCache();
		}

		public static IEnumerable<NetworkIdentity> AllIdentities => identities.Values;
	}
}
