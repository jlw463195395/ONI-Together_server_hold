#nullable enable
using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Packets.Social;
using ONI_Together.Networking.Packets.World;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Scoped guard for zero-disruption live in-place Home Planet rollback.
	/// Suppresses ONLY teardown/respawn side-effects and broadcasts originating from the swapping planet W
	/// while leaving other running planets (W_other) completely untouched across coroutine frame yields.
	/// </summary>
	internal static class LiveWorldSwapGuard
	{
		private static readonly HashSet<int> _destroyingInstanceIds = new HashSet<int>();
		private static readonly HashSet<int> _spawningInstanceIds = new HashSet<int>();

		public static bool IsSwapping { get; private set; }
		public static int SwappingWorldId { get; private set; } = -1;
		public static WorldRect SwappingRect { get; private set; }
		public static bool InSyncWorkScope { get; private set; }
		public static bool IsSpawningPhase { get; private set; }

		public static void BeginSwap(int worldId, WorldRect rect)
		{
			_destroyingInstanceIds.Clear();
			_spawningInstanceIds.Clear();
			SwappingWorldId = worldId;
			SwappingRect = rect;
			IsSwapping = true;
			InSyncWorkScope = false;
			IsSpawningPhase = false;
		}

		public static void SetSyncWorkScope(bool active)
		{
			InSyncWorkScope = IsSwapping && active;
		}

		public static void SetSpawningPhase(bool active)
		{
			IsSpawningPhase = IsSwapping && active;
		}

		public static void TrackDestroying(GameObject? go)
		{
			if (go == null)
				return;
			_destroyingInstanceIds.Add(go.GetInstanceID());
		}

		public static void TrackSpawning(GameObject? go)
		{
			if (go == null)
				return;
			_spawningInstanceIds.Add(go.GetInstanceID());
		}

		public static bool IsDestroyingSwapObject(UnityEngine.Object? obj)
		{
			if (!IsSwapping || obj == null || _destroyingInstanceIds.Count == 0)
				return false;
			if (obj is GameObject go)
				return _destroyingInstanceIds.Contains(go.GetInstanceID());
			if (obj is Component c)
			{
				try { return c.gameObject != null && _destroyingInstanceIds.Contains(c.gameObject.GetInstanceID()); }
				catch { return false; }
			}
			return false;
		}

		public static bool IsSpawningSwapObject(UnityEngine.Object? obj)
		{
			if (!IsSwapping || obj == null)
				return false;
			if (IsSpawningPhase)
				return true;
			if (_spawningInstanceIds.Count == 0)
				return false;
			if (obj is GameObject go)
				return _spawningInstanceIds.Contains(go.GetInstanceID());
			if (obj is Component c)
			{
				try { return c.gameObject != null && _spawningInstanceIds.Contains(c.gameObject.GetInstanceID()); }
				catch { return false; }
			}
			return false;
		}

		public static bool IsTrackedSwapObject(UnityEngine.Object? obj)
		{
			if (!IsSwapping || obj == null)
				return false;
			if (InSyncWorkScope)
				return true;
			if (IsDestroyingSwapObject(obj) || IsSpawningSwapObject(obj))
				return true;
			try
			{
				GameObject? go = obj as GameObject ?? (obj as Component)?.gameObject;
				if (go != null)
				{
					var pos = go.transform.position;
					if ((pos.x != 0f || pos.y != 0f) && SwappingRect.ContainsPosition(pos.x, pos.y))
						return true;
				}
			}
			catch { }
			return false;
		}

		public static bool ShouldSuppressCell(int cell)
		{
			if (!IsSwapping || !Grid.IsValidCell(cell))
				return false;
			return SwappingRect.ContainsCell(cell, Grid.WidthInCells);
		}

		public static bool ShouldSuppressTile(int x, int y)
		{
			return IsSwapping && SwappingRect.ContainsTile(x, y);
		}

		public static bool IsControlPacketAllowedDuringSyncScope(IPacket? packet)
		{
			return packet is ChatMessagePacket
				|| packet is PlayerCursorPacket
				|| packet is PingPacket
				|| packet is WorldCyclePacket
				|| packet is WorldTimelineNoticePacket
				|| packet is WorldTimelineStatePacket
				|| packet is SingleWorldSwapChunkPacket
				|| packet is SingleWorldSwapAckPacket
				|| packet is SingleWorldRollbackResultPacket;
		}

		public static void EndSwap()
		{
			IsSwapping = false;
			InSyncWorkScope = false;
			IsSpawningPhase = false;
			SwappingWorldId = -1;
			SwappingRect = default;
			_destroyingInstanceIds.Clear();
			_spawningInstanceIds.Clear();
		}

		private static readonly AccessTools.FieldRef<KPrefabIDTracker, Dictionary<int, KPrefabID>>? KPrefabIdMapRef =
			TryCreateKPrefabIdMapRef();

		private static AccessTools.FieldRef<KPrefabIDTracker, Dictionary<int, KPrefabID>>? TryCreateKPrefabIdMapRef()
		{
			try { return AccessTools.FieldRefAccess<KPrefabIDTracker, Dictionary<int, KPrefabID>>("prefabIdMap"); }
			catch { return null; }
		}

		internal static Dictionary<int, KPrefabID>? TryGetKPrefabIdMap(KPrefabIDTracker? tracker)
		{
			if (tracker == null || KPrefabIdMapRef == null)
				return null;
			try { return KPrefabIdMapRef(tracker); }
			catch { return null; }
		}

		internal static int PurgeDestroyedKPrefabIdEntries()
		{
			var map = TryGetKPrefabIdMap(KPrefabIDTracker.Get());
			if (map == null || map.Count == 0)
				return 0;

			List<int>? stale = null;
			foreach (var kv in map)
			{
				if (kv.Value == null || kv.Value.IsNullOrDestroyed())
				{
					stale ??= new List<int>();
					stale.Add(kv.Key);
				}
			}
			if (stale == null)
				return 0;
			for (int i = 0; i < stale.Count; i++)
				map.Remove(stale[i]);
			return stale.Count;
		}

		internal static HashSet<int> SnapshotLiveKPrefabIds()
		{
			var live = new HashSet<int>();
			var map = TryGetKPrefabIdMap(KPrefabIDTracker.Get());
			if (map == null || map.Count == 0)
				return live;

			List<int>? stale = null;
			foreach (var kv in map)
			{
				if (kv.Value == null || kv.Value.IsNullOrDestroyed())
				{
					stale ??= new List<int>();
					stale.Add(kv.Key);
				}
				else if (kv.Key != 0 && kv.Key != -1)
				{
					live.Add(kv.Key);
				}
			}
			if (stale != null)
			{
				for (int i = 0; i < stale.Count; i++)
					map.Remove(stale[i]);
			}
			return live;
		}
	}

	/// <summary>
	/// Prevents teardown side-effects (SimCellOccupier async vacuum replace, Storage.DropAll,
	/// Conduit/SolidConduit spills) strictly on entities belonging to a planet undergoing live in-place swap.
	/// All targets are concrete non-generic methods (100% Moono .NET 10 safe).
	/// </summary>
	internal static class LiveWorldSwapTeardownPatches
	{
		[HarmonyPatch(typeof(SimCellOccupier), nameof(SimCellOccupier.DestroySelf))]
		internal static class SimCellOccupier_DestroySelf_Guard
		{
			private static bool Prefix(SimCellOccupier __instance)
			{
				if (!LiveWorldSwapGuard.IsSwapping || __instance == null)
					return true;
				return !LiveWorldSwapGuard.IsDestroyingSwapObject(__instance.gameObject);
			}
		}

		[HarmonyPatch(typeof(Storage), "OnQueueDestroyObject")]
		internal static class Storage_OnQueueDestroyObject_Guard
		{
			private static bool Prefix(Storage __instance)
			{
				if (!LiveWorldSwapGuard.IsSwapping || __instance == null)
					return true;
				if (!LiveWorldSwapGuard.IsDestroyingSwapObject(__instance.gameObject))
					return true;
				__instance.items?.Clear();
				return false;
			}
		}

		[HarmonyPatch(
			typeof(Storage),
			nameof(Storage.DropAll),
			new[] { typeof(Vector3), typeof(bool), typeof(bool), typeof(Vector3), typeof(bool), typeof(List<GameObject>) })]
		internal static class Storage_DropAll_Guard
		{
			private static bool Prefix(Storage __instance)
			{
				if (!LiveWorldSwapGuard.IsSwapping || __instance == null)
					return true;
				if (!LiveWorldSwapGuard.IsDestroyingSwapObject(__instance.gameObject))
					return true;
				__instance.items?.Clear();
				return false;
			}
		}

		[HarmonyPatch(typeof(Equipment), nameof(Equipment.UnequipAll))]
		internal static class Equipment_UnequipAll_Guard
		{
			private static bool Prefix(Equipment __instance)
			{
				if (!LiveWorldSwapGuard.IsSwapping || __instance == null)
					return true;
				return !LiveWorldSwapGuard.IsDestroyingSwapObject(__instance.gameObject);
			}
		}

		[HarmonyPatch(typeof(Ownables), nameof(Ownables.UnassignAll))]
		internal static class Ownables_UnassignAll_Guard
		{
			private static bool Prefix(Ownables __instance)
			{
				if (!LiveWorldSwapGuard.IsSwapping || __instance == null)
					return true;
				return !LiveWorldSwapGuard.IsDestroyingSwapObject(__instance.gameObject);
			}
		}

		[HarmonyPatch(typeof(NameDisplayScreen), "OnEquipmentAdded")]
		internal static class NameDisplayScreen_OnEquipmentAdded_Guard
		{
			private static bool Prefix()
			{
				// Phase 4 activates MinionAssignablesProxy before KSerialization restores target_instance_id
				// and before OnSpawn() calls RestoreTargetFromInstanceID(). Phase 5 registers all respawned
				// Equipment with NameDisplayScreen cleanly once OnSpawn() completes.
				return !LiveWorldSwapGuard.IsSpawningPhase;
			}
		}

		[HarmonyPatch(typeof(ConduitFlow), nameof(ConduitFlow.EmptyConduit))]
		internal static class ConduitFlow_EmptyConduit_Guard
		{
			private static bool Prefix(int cell)
			{
				return !LiveWorldSwapGuard.ShouldSuppressCell(cell);
			}
		}

		[HarmonyPatch(typeof(SolidConduitFlow), nameof(SolidConduitFlow.EmptyConduit))]
		internal static class SolidConduitFlow_EmptyConduit_Guard
		{
			private static bool Prefix(int cell)
			{
				return !LiveWorldSwapGuard.ShouldSuppressCell(cell);
			}
		}

		/// <summary>
		/// Guards KPrefabIDTracker.Register against zombie destroyed KPrefabID entries left behind by inactive
		/// Storage items or prior teardowns. Vanilla logs <c>prefabIdMap[id].gameObject</c> on ContainsKey, which
		/// throws <c>UnityEngine.Component.ThrowDestroyed()</c> (NullReferenceException) on OniMoono.
		/// </summary>
		[HarmonyPatch(typeof(KPrefabIDTracker), nameof(KPrefabIDTracker.Register))]
		internal static class KPrefabIDTracker_Register_Guard
		{
			private static bool Prefix(KPrefabIDTracker __instance, KPrefabID instance)
			{
				if (__instance == null || instance == null || instance.InstanceID == -1)
					return true;
				var map = LiveWorldSwapGuard.TryGetKPrefabIdMap(__instance);
				if (map == null)
					return true;
				if (map.TryGetValue(instance.InstanceID, out var existing))
				{
					if (ReferenceEquals(existing, instance))
						return false;
					if (existing == null || existing.IsNullOrDestroyed())
						map.Remove(instance.InstanceID);
				}
				return true;
			}
		}

		/// <summary>
		/// Prevents a destroyed duplicate/evicted KPrefabID from unregistering a different live entity that now
		/// owns the same InstanceID in KPrefabIDTracker.
		/// </summary>
		[HarmonyPatch(typeof(KPrefabIDTracker), nameof(KPrefabIDTracker.Unregister))]
		internal static class KPrefabIDTracker_Unregister_Guard
		{
			private static bool Prefix(KPrefabIDTracker __instance, KPrefabID instance)
			{
				if (__instance == null || instance == null || instance.InstanceID == -1)
					return true;
				var map = LiveWorldSwapGuard.TryGetKPrefabIdMap(__instance);
				if (map == null)
					return true;
				if (map.TryGetValue(instance.InstanceID, out var existing)
					&& existing != null
					&& !existing.IsNullOrDestroyed()
					&& !ReferenceEquals(existing, instance))
				{
					return false;
				}
				return true;
			}
		}

		/// <summary>
		/// Suppresses Klei's fatal ReportErrorDialog and crashed-pause lock while a recoverable LiveWorldSwap is in
		/// progress: any exception inside the 5-phase swap is caught by LiveWorldSwapService and recovered via solo
		/// Hot-Join (client) or spliced-save reload (host). Without this guard, an internal Debug.LogError inside
		/// KSerialization spawns ReportErrorDialog whose OnDestroy() later calls App.QuitCode(1) during fallback reload.
		/// </summary>
		[HarmonyPatch(typeof(KCrashReporter), "HandleLog", new[] { typeof(string), typeof(string), typeof(LogType) })]
		internal static class KCrashReporter_HandleLog_LiveSwapGuard
		{
			private static bool Prefix(LogType type)
			{
				if (LiveWorldSwapGuard.IsSwapping && (type == LogType.Error || type == LogType.Exception))
					return false;
				return true;
			}
		}
	}
}
