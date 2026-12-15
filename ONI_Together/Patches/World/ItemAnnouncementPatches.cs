using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Loose items stay host-authoritative after they spawn. Found with the 188 entity journal:
	///  - an item that spawned inside a storage (a split a dupe takes, a fabricator product the
	///    fabricator stores) is never announced by Pickupable.OnSpawn, and when a dupe later drops
	///    it the client never learns it exists; items the client knows stayed where they were picked up;
	///  - clients merged piles that landed on each other (Pickupable.TryAbsorb on landing) on their
	///    own, so the absorbed pile was gone on the client while the host kept it (or merged the other way).
	/// Now the host announces every item that leaves a storage into the world and the new mass of a pile
	/// that absorbed another one; clients never merge loose piles themselves and take position and mass
	/// from an announcement of an item they already have.
	/// </summary>
	internal static class ItemAnnouncements
	{
		/// <summary>Host: tells the clients that this loose item exists, where it is and what it weighs.</summary>
		internal static void Announce(Pickupable pickupable, bool ignoreRailTransferGuard = false)
		{
			if (!MultiplayerSession.IsHostInSession || pickupable == null || pickupable.storage != null) return;
			if (SolidConduitSyncHelper.IsOnSolidConduit(pickupable)) return;
			if (!ignoreRailTransferGuard && SolidConduitSyncHelper.InSolidConduitTransferDepth > 0) return;
			var go = pickupable.gameObject;
			if (go == null || go.IsNullOrDestroyed()) return;
			if (go.GetComponent<CreatureBrain>() != null || go.GetComponent<Health>() != null || go.GetComponent<MinionIdentity>() != null || go.GetComponent<RemoteWorker>() != null) return;
			if (!go.TryGetComponent<KPrefabID>(out var kpid)) return;
			// SuitLocker.EquipTo drops the suit out of the locker only to put it on the duplicant; announcing that
			// drop made clients take it out of their locker before SuitLockerEquipPacket could equip it.
			if (kpid.HasTag(GameTags.Equipped) || (SuitLockerEquipPacket.InHostCall > 0 && go.GetComponent<Equippable>() != null)) return;

			var identity = go.AddOrGet<NetworkIdentity>();
			if (identity.NetId == 0) identity.RegisterIdentity();
			if (identity.NetId == 0) return;

			var pe = go.GetComponent<PrimaryElement>();
			bool substance = PickupablePatches.IsElementResource(go, pe);
			SpawnPrefabPacket packet;
			if (substance)
			{
				packet = new SpawnPrefabPacket(identity.NetId, pe.Element.id.GetHashCode(), go.transform.position,
					pe.Mass, pe.Temperature, pe.DiseaseIdx, pe.DiseaseCount, pe.Element.id.ToString());
			}
			else
			{
				packet = new SpawnPrefabPacket(identity.NetId, kpid.PrefabTag.GetHashCode(), go.transform.position, kpid.PrefabTag.Name) { IsActive = go.activeSelf };
				packet.SetPrimaryData(pe);
			}
			identity.AnnouncedToClients = true;
			identity.RemovalBroadcastSent = false;
			go.GetComponent<ONI_Together.Networking.OxySync.Components.StatusItemsSyncer>()?.MarkAllDirty();
			PacketSender.SendToAllClients(packet);
			ONI_Together.Networking.Synchronization.EntityReconciler.MarkChanged(Grid.PosToCell(go));
		}

		/// <summary>Client: an announcement of a loose item this client already has moves it and sets its mass.</summary>
		internal static void ApplyToKnownItem(GameObject go, Vector3 position, bool hasElementData, float mass, float temperature)
		{
			if (!go.TryGetComponent<Pickupable>(out var pickupable)) return;
			if (go.GetComponent<CreatureBrain>() != null || go.GetComponent<Health>() != null || go.GetComponent<MinionIdentity>() != null || go.GetComponent<RemoteWorker>() != null) return;
			// A suit a duplicant wears here is moved by the suit state (SuitStateApplier), not by item announcements:
			// this used to re-enable its sprite and pull it to the host's position while it stayed equipped.
			if (go.HasTag(GameTags.Equipped)) return;
			// Clients keep stored items now (StorageItemPacket); the host announces only loose ones, so this one was
			// dropped there (deconstruction, emptying, a fabricator's output).
			if (pickupable.storage != null)
			{
				if (ONI_Together.Networking.Synchronization.DeferredDrops.Replaying) return;
				if (pickupable.storage.GetComponent<MinionIdentity>() != null) return;
				if (pickupable.storage.items != null && pickupable.storage.items.Contains(go))
					pickupable.storage.Drop(go, do_disease_transfer: false);
				if (pickupable.storage != null)
					pickupable.Trigger((int)GameHashes.OnStore, null);
				if (pickupable.storage != null) return;
			}
			if (hasElementData && mass > 0f && go.TryGetComponent<PrimaryElement>(out var pe))
			{
				pe.Mass = mass;
				if (temperature > 0f) pe.Temperature = temperature;
			}
			// Re-enable visual if previously hidden while in transit from a building storage / SolidTransferArm.
			if (go.TryGetComponent<KAnimControllerBase>(out var kbac) && kbac != null && !kbac.enabled)
				kbac.enabled = true;
			int cell = Grid.PosToCell(position);
			if (!Grid.IsValidCell(cell)) return;
			// perf/motion A-F12: a short correction glides (the faller comes back at its end) instead of a teleport.
			if (cell != Grid.PosToCell(go) && ONI_Together.Networking.Synchronization.ScatterGlide.MoveTo(go, pickupable, position))
				return;
			if (!GameComps.Fallers.Has(go)) GameComps.Fallers.Add(go, Vector2.zero);
		}
	}

	/// <summary>Host: every drop path (Drop, DropAll, DropSome, ...) ends in Storage.MakeWorldActive.</summary>
	[HarmonyPatch(typeof(Storage), "MakeWorldActive")]
	internal static class Storage_MakeWorldActive_AnnouncePatch
	{
		private static void Postfix(GameObject go)
		{
			if (!MultiplayerSession.IsHostInSession || go == null || go.IsNullOrDestroyed()) return;
			try
			{
				if (go.GetComponent<CreatureBrain>() != null || go.HasTag(GameTags.Creature))
				{
					// Released from a trap / critter cargo bay / incubator via Storage.DropAll -> MakeWorldActive:
					// re-announce its NetId & world position so clients call storage.Drop and make it visible again.
					if (go.TryGetComponent<NetworkIdentity>(out var id) && id.NetId != 0 && go.TryGetComponent<KPrefabID>(out var kpid))
					{
						var tag = kpid.PrefabTag;
						PacketSender.SendToAllClients(new SpawnPrefabPacket(id.NetId, tag.GetHashCode(), go.transform.position, tag.Name) { IsActive = true });
					}
					return;
				}
				if (go.TryGetComponent<Pickupable>(out var pickupable)) ItemAnnouncements.Announce(pickupable);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[Storage_MakeWorldActive_AnnouncePatch] {ex}");
			}
		}
	}

	/// <summary>Host: the pile that absorbed another one has a new mass (and explicitly removes the absorbed pile on clients).</summary>
	[HarmonyPatch(typeof(Pickupable), "Absorb")]
	internal static class Pickupable_Absorb_AnnouncePatch
	{
		private static void Prefix(Pickupable __instance, Pickupable pickupable)
		{
			if (!MultiplayerSession.IsHostInSession || __instance == null || __instance.storage != null || pickupable == null) return;
			if (pickupable == __instance || pickupable.wasAbsorbed || pickupable.storage != null) return;
			if (pickupable.GetComponent<CreatureBrain>() != null || pickupable.GetComponent<Health>() != null || pickupable.GetComponent<MinionIdentity>() != null) return;
			var otherId = pickupable.GetExistingNetIdentity();
			if (otherId != null && otherId.NetId != 0 && !otherId.RemovalBroadcastSent)
			{
				otherId.RemovalBroadcastSent = true;
				PacketSender.SendToAllClients(new GroundItemPickedUpPacket { NetId = otherId.NetId });
			}
		}

		private static void Postfix(Pickupable __instance)
		{
			if (!MultiplayerSession.IsHostInSession || __instance == null || __instance.storage != null) return;
			try { ItemAnnouncements.Announce(__instance); }
			catch (System.Exception ex) { DebugConsole.LogError($"[Pickupable_Absorb_AnnouncePatch] {ex}"); }
		}
	}

	/// <summary>Client: loose piles do not merge here; the host merges them and says so.</summary>
	[HarmonyPatch(typeof(Pickupable), nameof(Pickupable.TryAbsorb))]
	internal static class Pickupable_TryAbsorb_ClientPatch
	{
		private static bool Prefix(Pickupable __instance, Pickupable other, ref bool __result)
		{
			if (!MultiplayerSession.IsClient || __instance.storage != null || other == null || other.storage != null)
				return true;
			__result = false;
			return false;
		}
	}
}

namespace ONI_Together.Patches.World
{
	/// <summary>Host: a partial take leaves the pile lighter; clients only learned about full takes.</summary>
	[HarmonyPatch(typeof(Pickupable), nameof(Pickupable.Take))]
	internal static class Pickupable_Take_AnnounceRestPatch
	{
		private static void Postfix(Pickupable __instance, Pickupable __result)
		{
			if (!MultiplayerSession.IsHostInSession || __instance == null || __result == __instance || __instance.storage != null) return;
			if (__instance.TotalAmount <= 0f) return;
			try { ItemAnnouncements.Announce(__instance); }
			catch (System.Exception ex) { DebugConsole.LogError($"[Pickupable_Take_AnnounceRestPatch] {ex}"); }
		}
	}

	/// <summary>
	/// Client: plants and rot do not make items here; the host spawns and announces them. Seen in the
	/// 188 journal as client-only WoodLog / ColdWheatSeed (Crop.SpawnConfiguredFruit from the synced
	/// plant state), RotPile (Rottable's Spoiled state, synced from the host) and ToxicSand
	/// (RotPile.ConvertToElement), each next to the host's announced copy.
	/// </summary>
	[HarmonyPatch]
	internal static class ClientLocalItemSpawnPatches
	{
		[HarmonyPatch(typeof(Crop), nameof(Crop.SpawnConfiguredFruit))]
		[HarmonyPrefix]
		private static bool SpawnConfiguredFruit() => !MultiplayerSession.IsClient;

		[HarmonyPatch(typeof(Crop), nameof(Crop.SpawnSomeFruit))]
		[HarmonyPrefix]
		private static bool SpawnSomeFruit() => !MultiplayerSession.IsClient;

		[HarmonyPatch(typeof(RotPile), "ConvertToElement")]
		[HarmonyPrefix]
		private static bool ConvertToElement() => !MultiplayerSession.IsClient;

		/// <summary>The caller still sets the pile up this frame; Unity destroys it at the end of the frame.</summary>
		[HarmonyPatch(typeof(Scenario), nameof(Scenario.SpawnPrefab), new[] { typeof(int), typeof(int), typeof(int), typeof(string), typeof(Grid.SceneLayer) })]
		[HarmonyPostfix]
		private static void DiscardLocalRotPile(GameObject __result, string name)
		{
			if (!MultiplayerSession.IsClient || __result == null || name != "RotPile") return;
			__result.DeleteObject();
		}
	}
}
