using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using Shared.Profiling;
using Shared.SharedUniverse;
using System;
using System.Collections.Generic;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Real-time synchronization and .sav persistence of each planet's right-hand Pinned Resources panel
	/// (WorldInventory.pinnedResources and WorldInventory.notifyResources).
	///
	/// Without this, client pin/unpin/notify/clear-all clicks only mutated local WorldInventory lists and
	/// vanished on every reconnect because the host's .sav never recorded them. Reuses the existing
	/// PlayerDefaultsRequestPacket wire format (Protocol 36 compatible, zero wire break).
	/// </summary>
	internal static class WorldPinnedResourcesSync
	{
		private sealed class WorldPinShadow
		{
			public readonly HashSet<string> Pinned = new HashSet<string>(StringComparer.Ordinal);
			public readonly HashSet<string> Notify = new HashSet<string>(StringComparer.Ordinal);
		}

		private static readonly Dictionary<int, WorldPinShadow> Shadows = new Dictionary<int, WorldPinShadow>();
		private static readonly HashSet<string> CurrentPinnedScratch = new HashSet<string>(StringComparer.Ordinal);
		private static readonly HashSet<string> CurrentNotifyScratch = new HashSet<string>(StringComparer.Ordinal);
		private static readonly List<(string Tag, bool Present)> DeltaScratch = new List<(string, bool)>();
		private static bool _isApplyingRemote;

		public static void ResetOnLevelLoad()
		{
			Shadows.Clear();
			CurrentPinnedScratch.Clear();
			CurrentNotifyScratch.Clear();
			DeltaScratch.Clear();
			_isApplyingRemote = false;
		}

		internal static void OnWorldInventorySpawned(WorldInventory inventory)
		{
			if (inventory == null)
				return;
			var world = inventory.GetComponent<WorldContainer>();
			if (world == null)
				return;
			CaptureShadow(world.id, inventory);
		}

		private static WorldPinShadow CaptureShadow(int worldId, WorldInventory inventory)
		{
			if (!Shadows.TryGetValue(worldId, out var shadow))
			{
				shadow = new WorldPinShadow();
				Shadows[worldId] = shadow;
			}
			CopyTagsIntoSet(inventory.pinnedResources, shadow.Pinned);
			CopyTagsIntoSet(inventory.notifyResources, shadow.Notify);
			return shadow;
		}

		private static void CopyTagsIntoSet(List<Tag> source, HashSet<string> dest)
		{
			dest.Clear();
			if (source == null)
				return;
			for (int i = 0; i < source.Count; i++)
			{
				var t = source[i];
				if (t.IsValid && !string.IsNullOrEmpty(t.Name))
					dest.Add(t.Name);
			}
		}

		internal static void SyncActiveWorldChanges()
		{
			using var _ = Profiler.Scope();

			if (_isApplyingRemote || !MultiplayerSession.InActiveSession)
				return;
			if (ClusterManager.Instance == null)
				return;

			var world = ClusterManager.Instance.activeWorld;
			if (world == null || world.worldInventory == null)
				return;

			int worldId = world.id;
			var inv = world.worldInventory;

			if (!Shadows.TryGetValue(worldId, out var shadow))
			{
				// First observation (if OnSpawn ran before patch/session): anchor shadow without emitting diffs.
				CaptureShadow(worldId, inv);
				return;
			}

			CopyTagsIntoSet(inv.pinnedResources, CurrentPinnedScratch);
			CopyTagsIntoSet(inv.notifyResources, CurrentNotifyScratch);

			// 1. Pinned resources delta
			WorldPinnedResourceRules.ComputeDelta(
				shadow.Pinned,
				CurrentPinnedScratch,
				allowClearAll: true,
				DeltaScratch,
				out bool clearAllPinned);

			if (clearAllPinned)
			{
				shadow.Pinned.Clear();
				EmitLocalAction(worldId, PlayerDefaultsAction.ClearWorldPinnedResources, string.Empty, false);
			}
			else if (DeltaScratch.Count > 0)
			{
				for (int i = 0; i < DeltaScratch.Count; i++)
				{
					var (tag, present) = DeltaScratch[i];
					if (present) shadow.Pinned.Add(tag);
					else shadow.Pinned.Remove(tag);
					EmitLocalAction(worldId, PlayerDefaultsAction.SetWorldPinnedResource, tag, present);
				}
			}

			// 2. Notify resources delta
			WorldPinnedResourceRules.ComputeDelta(
				shadow.Notify,
				CurrentNotifyScratch,
				allowClearAll: false,
				DeltaScratch,
				out bool _);

			if (DeltaScratch.Count > 0)
			{
				for (int i = 0; i < DeltaScratch.Count; i++)
				{
					var (tag, present) = DeltaScratch[i];
					if (present) shadow.Notify.Add(tag);
					else shadow.Notify.Remove(tag);
					EmitLocalAction(worldId, PlayerDefaultsAction.SetWorldNotifyResource, tag, present);
				}
			}
		}

		private static void EmitLocalAction(int worldId, PlayerDefaultsAction action, string tagName, bool present)
		{
			var pkt = new PlayerDefaultsRequestPacket
			{
				SenderId = MultiplayerSession.LocalUserID,
				OwnerKey = PerPlayerOwnership.LocalKey ?? string.Empty,
				Action = action,
				Key = tagName ?? string.Empty,
				IntValue = worldId,
				BoolValue = present,
			};

			if (MultiplayerSession.IsHost)
			{
				if (MultiplayerSession.HasRemotePlayers)
					PacketSender.SendToAllClients(pkt, PacketSendMode.Reliable);
			}
			else
			{
				PacketSender.SendToHost(pkt, PacketSendMode.Reliable);
			}
		}

		internal static void HandlePacket(PlayerDefaultsRequestPacket req)
		{
			using var _ = Profiler.Scope();

			if (req == null || !WorldPinnedResourceRules.IsWorldPinnedAction(req.Action))
				return;
			if (ClusterManager.Instance == null)
				return;

			int worldId = req.IntValue;
			var world = ClusterManager.Instance.GetWorld(worldId);
			if (world == null || world.worldInventory == null)
				return;

			if (MultiplayerSession.IsHost)
			{
				ulong peerId = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : req.SenderId;
				string senderKey = null;
				if (peerId != 0 && PlayerIdentityService.TryGetPlayerKey(peerId, out string rawKey))
					PlayerDefaultsModel.TryNormalizeOwner(rawKey, out senderKey);

				bool isHostOrAdmin = peerId == 0
					|| peerId == MultiplayerSession.HostUserID
					|| (!string.IsNullOrEmpty(senderKey) && (ONI_Together.ServerMode.DedicatedServerConfig.Current?.IsAdminKey(senderKey) ?? false));

				string worldOwner = PerPlayerOwnership.OwnerOfWorld(worldId);
				if (!WorldPinnedResourceRules.CanEditWorldPins(isHostOrAdmin, worldOwner, senderKey))
				{
					DebugConsole.LogWarning($"[PinnedResources] Rejected {req.Action} on world {worldId} from peer={peerId} (owner={PlayerKey.Abbreviate(worldOwner ?? string.Empty)}).");
					return;
				}

				if (ApplyToWorldInventory(worldId, world.worldInventory, req.Action, req.Key, req.BoolValue))
				{
					DebugConsole.Log($"[PinnedResources] Host persisted {req.Action} world={worldId} tag='{req.Key}' present={req.BoolValue} (pinned={world.worldInventory.pinnedResources.Count}, notify={world.worldInventory.notifyResources.Count}).");
					// Rebroadcast so JoinReplayManager captures it for hot-joiners and co-op viewers stay in sync.
					PacketSender.SendToAllClients(new PlayerDefaultsRequestPacket
					{
						SenderId = peerId,
						OwnerKey = senderKey ?? string.Empty,
						Action = req.Action,
						Key = req.Key ?? string.Empty,
						IntValue = worldId,
						BoolValue = req.BoolValue,
					}, PacketSendMode.Reliable);
				}
			}
			else
			{
				if (ApplyToWorldInventory(worldId, world.worldInventory, req.Action, req.Key, req.BoolValue)
					&& ClusterManager.Instance.activeWorldId == worldId)
				{
					RefreshClientUi();
				}
			}
		}

		private static bool ApplyToWorldInventory(
			int worldId,
			WorldInventory inv,
			PlayerDefaultsAction action,
			string tagName,
			bool present)
		{
			bool prevApplying = _isApplyingRemote;
			_isApplyingRemote = true;
			try
			{
				bool changed = false;
				switch (action)
				{
					case PlayerDefaultsAction.ClearWorldPinnedResources:
						if (inv.pinnedResources != null && inv.pinnedResources.Count > 0)
						{
							inv.pinnedResources.Clear();
							changed = true;
						}
						break;

					case PlayerDefaultsAction.SetWorldPinnedResource:
						changed = ApplyTagListMutation(inv.pinnedResources, tagName, present);
						break;

					case PlayerDefaultsAction.SetWorldNotifyResource:
						changed = ApplyTagListMutation(inv.notifyResources, tagName, present);
						break;
				}

				CaptureShadow(worldId, inv);
				return changed;
			}
			finally
			{
				_isApplyingRemote = prevApplying;
			}
		}

		private static bool ApplyTagListMutation(List<Tag> list, string tagName, bool present)
		{
			if (list == null || !WorldPinnedResourceRules.IsValidTagName(tagName))
				return false;

			Tag tag = TagManager.Create(tagName);
			if (present)
			{
				if (list.Contains(tag) || list.Count >= WorldPinnedResourceRules.MaxEntriesPerWorld)
					return false;
				list.Add(tag);
				return true;
			}

			bool removed = false;
			for (int i = list.Count - 1; i >= 0; i--)
			{
				if (list[i] == tag || string.Equals(list[i].Name, tagName, StringComparison.Ordinal))
				{
					list.RemoveAt(i);
					removed = true;
				}
			}
			return removed;
		}

		private static void RefreshClientUi()
		{
			bool prevApplying = _isApplyingRemote;
			_isApplyingRemote = true;
			try
			{
				PinnedResourcesPanel.Instance?.Refresh();
				if (AllResourcesScreen.Instance != null && AllResourcesScreen.Instance.gameObject.activeInHierarchy)
					AllResourcesScreen.Instance.RefreshRows();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[PinnedResources] RefreshClientUi failed: {ex.Message}");
			}
			finally
			{
				_isApplyingRemote = prevApplying;
			}
		}

		// --- Harmony patches capturing every vanilla & UI-mod pin/unpin/notify/clear-all mutation ---

		[HarmonyPatch(typeof(WorldInventory), "OnSpawn")]
		internal static class WorldInventory_OnSpawn_PinShadowPatch
		{
			private static void Postfix(WorldInventory __instance)
			{
				try { OnWorldInventorySpawned(__instance); }
				catch (Exception ex) { DebugConsole.LogWarning($"[PinnedResources] WorldInventory.OnSpawn shadow failed: {ex.Message}"); }
			}
		}

		[HarmonyPatch(typeof(AllResourcesScreen), "RefreshPinnedState", new[] { typeof(Tag) })]
		internal static class AllResourcesScreen_RefreshPinnedState_SyncPatch
		{
			private static void Postfix()
			{
				try { SyncActiveWorldChanges(); }
				catch (Exception ex) { DebugConsole.LogWarning($"[PinnedResources] AllResourcesScreen sync failed: {ex.Message}"); }
			}
		}

		[HarmonyPatch(typeof(PinnedResourcesPanel), "UnPinAll")]
		internal static class PinnedResourcesPanel_UnPinAll_SyncPatch
		{
			private static void Postfix()
			{
				try { SyncActiveWorldChanges(); }
				catch (Exception ex) { DebugConsole.LogWarning($"[PinnedResources] UnPinAll sync failed: {ex.Message}"); }
			}
		}

		[HarmonyPatch(typeof(PinnedResourcesPanel), "SyncRows")]
		internal static class PinnedResourcesPanel_SyncRows_SyncPatch
		{
			private static void Postfix()
			{
				try { SyncActiveWorldChanges(); }
				catch (Exception ex) { DebugConsole.LogWarning($"[PinnedResources] SyncRows sync failed: {ex.Message}"); }
			}
		}
	}
}
