using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Architecture;
using System.Collections.Generic;
using System.IO;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Host -> clients: remove a tracked ground item by NetId.
	/// 4 bytes per item. WorldDamageSpawnResourcePacket already assigns matching NetIds
	/// via identity.OverrideNetId(NetId), so client registry lookup is reliable.
	/// Keep this packet immediate so the PR does not depend on the separate
	/// bulk-flush fix branch to dispatch small pickup bursts.
	/// </summary>
	public class GroundItemPickedUpPacket : IPacket
	{
		internal static bool IsApplying;

		private static readonly PendingRemovals PendingPickupNetIds = new PendingRemovals(nameof(GroundItemPickedUpPacket));

		public int NetId;

		public static bool TryConsumePending(int netId)
		{
			using var _ = Profiler.Scope();
			return PendingPickupNetIds.Remove(netId);
		}

		public static bool HasPending(int netId) => PendingPickupNetIds.Contains(netId);

		/// <summary>The queued removal belonged to an older object with this NetId; a newer spawn replaces it.</summary>
		public static void SupersedePending(int netId) => PendingPickupNetIds.Supersede(netId);

		public static void ClearPending()
		{
			using var _ = Profiler.Scope();
			int n = PendingPickupNetIds.Count;
			PendingPickupNetIds.Clear();
			DebugConsole.Log($"[PendingPickup] cleared count={n}");
		}

		internal static Dictionary<string, object> DescribePending() => PendingRemovals.Describe();

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			// Exists first: a removal of an item this client never had is counted by PendingRemovals, not as a registry failure.
			if (!NetworkIdentityRegistry.Exists(NetId) || !NetworkIdentityRegistry.TryGetComponent<Pickupable>(NetId, out var pickupable))
			{
				PendingPickupNetIds.Add(NetId);
				return;
			}

			bool prevApplying = IsApplying;
			IsApplying = true;
			try
			{
				Utils.DestroyReplicatedItem(pickupable.gameObject);
			}
			finally
			{
				IsApplying = prevApplying;
			}
		}
	}

	/// <summary>
	/// Client: NetIds the host removed (picked up, stored, destroyed) before this client spawned them. A spawn
	/// that arrives later (DeferredDrops holds a drop up to 3 s while its cell is still solid here) consumes the
	/// entry instead of creating the item. Play test 2026-11-30: 150+ such removals per session, almost all for
	/// items the host never broadcast (spawned straight into a storage, e.g. the split a duplicant takes from a
	/// stack: PickupableOnSpawnPatch skips items with a storage), so their spawn never comes. Reliable packets
	/// share one ordered channel, so a pickup cannot overtake the spawn it follows. Entries now expire after
	/// 60 s instead of staying for the whole session, and one summary per minute replaces the per-item warning.
	/// </summary>
	internal sealed class PendingRemovals
	{
		private const float ExpirySeconds = 60f;
		private const float SummaryInterval = 60f;
		private static long _queued, _consumed, _expired, _superseded;
		private static int _window;
		private static float _lastSummary;
		private readonly string _name;
		private readonly Dictionary<int, float> _ids = new Dictionary<int, float>();
		private readonly List<int> _scratch = new List<int>();
		private float _lastExpire;

		public PendingRemovals(string name) { _name = name; }

		public int Count => _ids.Count;

		public void Add(int netId)
		{
			float now = UnityEngine.Time.unscaledTime;
			if (now - _lastExpire > 10f)
			{
				_lastExpire = now;
				Expire(now);
			}
			_ids[netId] = now;
			_queued++;
			_window++;
			if (_queued <= 3)
				DebugConsole.LogWarning($"[{_name}] Pickupable NetId {netId} not yet registered; queued pending removal");
			else if (now - _lastSummary > SummaryInterval)
			{
				DebugConsole.LogWarning($"[PendingPickup] {_window} removals of items this client never spawned since the last summary (total {_queued}, consumed by a late spawn {_consumed}, superseded by a newer object {_superseded}, expired {_expired})");
				_window = 0;
				_lastSummary = now;
			}
		}

		public bool Remove(int netId)
		{
			if (!_ids.Remove(netId)) return false;
			_consumed++;
			return true;
		}

		public bool Contains(int netId) => _ids.ContainsKey(netId);

		/// <summary>Drops the entry without counting it as consumed: it belonged to an older object with this NetId.</summary>
		public void Supersede(int netId)
		{
			if (_ids.Remove(netId))
				_superseded++;
		}

		public void Clear() => _ids.Clear();

		private void Expire(float now)
		{
			_scratch.Clear();
			foreach (var kv in _ids)
				if (now - kv.Value > ExpirySeconds) _scratch.Add(kv.Key);
			foreach (int id in _scratch) _ids.Remove(id);
			_expired += _scratch.Count;
		}

		public static Dictionary<string, object> Describe() => new Dictionary<string, object>
		{
			["queued"] = _queued,
			["consumedByLateSpawn"] = _consumed,
			["supersededByNewerObject"] = _superseded,
			["expired"] = _expired,
		};
	}
}
