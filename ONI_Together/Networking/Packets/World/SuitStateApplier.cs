using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Synchronization;
using Shared.Sync;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Where a suit is (worn by a duplicant, in a storage, loose), and on clients the moves that put the local copy
	/// where the host has it. Every move here replays a change the host already made, so nothing in it is sent back:
	/// unassignments run with <see cref="AssignmentPacket.IsApplying"/> and the side-screen packets suppressed.
	/// </summary>
	internal static class SuitStateApplier
	{
		private static readonly List<Storage> StorageBuffer = new List<Storage>(4);
		private static int _warnings;

		internal static GameObject GetWearer(Equippable equippable)
		{
			if (equippable == null || equippable.IsNullOrDestroyed())
				return null;
			var owner = equippable.assignee != null ? equippable.assignee.GetSoleOwner() : null;
			var proxy = owner != null ? owner.GetComponent<MinionAssignablesProxy>() : null;
			if (proxy == null && equippable.transform.parent != null)
				proxy = equippable.transform.parent.GetComponent<MinionAssignablesProxy>();
			return proxy != null ? proxy.GetTargetGameObject() : null;
		}

		internal static int StorageIndexOf(Storage storage)
		{
			StorageBuffer.Clear();
			storage.gameObject.GetComponents(StorageBuffer);
			int index = StorageBuffer.IndexOf(storage);
			StorageBuffer.Clear();
			return index >= 0 && index <= byte.MaxValue ? index : -1;
		}

		/// <summary>
		/// Where <paramref name="go"/> is on this side. The host gives a holder without a NetId one (a building's is
		/// deterministic, so the client's copy has the same); a client only reads what is there.
		/// </summary>
		internal static SuitLocation Describe(GameObject go)
		{
			if (go == null || go.IsNullOrDestroyed())
				return SuitLocation.Unknown;
			var equippable = go.GetComponent<Equippable>();
			if (equippable != null && equippable.isEquipped)
			{
				var wearer = GetWearer(equippable);
				if (wearer == null || wearer.GetComponent<MinionIdentity>() == null)
					return SuitLocation.Unknown;
				var wearerId = wearer.GetExistingNetIdentity();
				return wearerId != null && wearerId.NetId != 0 ? SuitLocation.Worn(wearerId.NetId) : SuitLocation.Unknown;
			}
			var pickupable = go.GetComponent<Pickupable>();
			var storage = pickupable != null ? pickupable.storage : null;
			if (storage != null && !storage.IsNullOrDestroyed())
			{
				var holderId = MultiplayerSession.IsHost && storage.GetComponent<MinionIdentity>() == null
					? storage.gameObject.GetNetIdentity()
					: storage.gameObject.GetExistingNetIdentity();
				int holderNetId = holderId != null ? holderId.NetId : 0;
				if (storage.GetComponent<MinionIdentity>() != null)
					return SuitLocation.Carried(holderNetId);
				int index = StorageIndexOf(storage);
				return holderNetId != 0 && index >= 0 ? SuitLocation.Stored(holderNetId, (byte)index) : SuitLocation.Unknown;
			}
			return SuitLocation.Loose;
		}

		internal static string FacadeOf(GameObject go)
		{
			var facade = go != null ? go.GetComponent<EquippableFacade>() : null;
			return facade != null && !string.IsNullOrEmpty(facade.FacadeID) ? facade.FacadeID : string.Empty;
		}

		/// <summary>
		/// Client: moves (or creates) the suit <paramref name="netId"/> to the host's location. Returns the local suit
		/// afterwards (null when there is none). Never throws.
		/// </summary>
		internal static GameObject Apply(int netId, GameObject go, SuitLocation host, int prefabHash, string facadeId)
		{
			try
			{
				bool exists = go != null && !go.IsNullOrDestroyed();
				// The NetId names something else here (a collision): move nothing.
				if (exists && (go.GetComponent<Equippable>() == null || (prefabHash != 0 && go.PrefabID().GetHashCode() != prefabHash)))
					return go;
				var steps = SuitLocationPlanner.Plan(host, exists, exists ? Describe(go) : SuitLocation.Unknown);
				if (steps == SuitFixSteps.None)
				{
					if (exists) ApplyFacade(go, facadeId);
					return exists ? go : null;
				}

				// Resolve the destination first, so a wearer or holder this client does not have leaves the suit alone.
				MinionIdentity wearer = null;
				Storage holder = null;
				if (steps.Has(SuitFixSteps.Equip) && !TryResolveWearer(host.OwnerNetId, out wearer))
					return exists ? go : null;
				if (steps.Has(SuitFixSteps.Store) && !TryResolveStorage(host.OwnerNetId, host.StorageIndex, out holder))
					return exists ? go : null;

				bool assignmentWasApplying = AssignmentPacket.IsApplying;
				bool configWasApplying = BuildingConfigPacket.IsApplyingPacket;
				AssignmentPacket.IsApplying = true;
				BuildingConfigPacket.IsApplyingPacket = true;
				StorageReconciler.Applying++;
				try
				{
					if (steps.Has(SuitFixSteps.Create))
					{
						var at = wearer != null ? wearer.transform.GetPosition() : holder.transform.GetPosition();
						go = Create(netId, prefabHash, at);
						if (go == null)
							return null;
					}
					ApplyFacade(go, facadeId);

					var equippable = go.GetComponent<Equippable>();
					if (steps.Has(SuitFixSteps.Unequip) && equippable != null && equippable.isEquipped)
						equippable.Unassign();
					if (steps.Has(SuitFixSteps.LeaveStorage))
						LeaveStorage(go);
					if (steps.Has(SuitFixSteps.Store) && holder != null && !holder.IsNullOrDestroyed())
					{
						if (holder.TryGetComponent<SuitLocker>(out var targetLocker))
							EvictExistingLockerOutfit(targetLocker, holder, go);
						holder.Store(go, hide_popups: true, block_events: false, do_disease_transfer: false);
						if (targetLocker != null)
							RefreshLockerSuitSymbol(targetLocker);
					}
					if (steps.Has(SuitFixSteps.Equip))
						EquipOn(equippable, wearer);
				}
				finally
				{
					StorageReconciler.Applying--;
					AssignmentPacket.IsApplying = assignmentWasApplying;
					BuildingConfigPacket.IsApplyingPacket = configWasApplying;
				}
				return go != null && !go.IsNullOrDestroyed() ? go : null;
			}
			catch (System.Exception ex)
			{
				Warn($"apply {host} to NetId {netId} failed: {ex.Message}");
				return go != null && !go.IsNullOrDestroyed() ? go : null;
			}
		}

		/// <summary>Client: the host's duplicant wears no suit; take off the one this client still has on it.</summary>
		internal static void TakeOffSuit(Equipment equipment)
		{
			if (equipment == null || equipment.IsNullOrDestroyed() || equipment.destroyed)
				return;
			var worn = equipment.GetAssignable(Db.Get().AssignableSlots.Suit);
			if (worn != null)
			{
				var wornGo = worn.gameObject;
				DetachForStorage(wornGo);
				DestroyStaleSuitCopyIfNeeded(wornGo);
			}
		}

		private static void EvictExistingLockerOutfit(SuitLocker locker, Storage holder, GameObject incoming)
		{
			var existing = locker != null ? locker.GetStoredOutfit() : null;
			if (existing == null || existing.IsNullOrDestroyed() || ReferenceEquals(existing.gameObject, incoming))
				return;
			var oldGo = existing.gameObject;
			holder.Drop(oldGo, do_disease_transfer: false);
			DestroyStaleSuitCopyIfNeeded(oldGo);
		}

		/// <summary>
		/// Removes an evicted/replaced client suit copy immediately when reconcilers will never clean it up
		/// (NetId == 0, rocket interior excluded from EntityReconciler/StorageReconciler, or never heard from host).
		/// </summary>
		private static void DestroyStaleSuitCopyIfNeeded(GameObject suitGo)
		{
			if (suitGo == null || suitGo.IsNullOrDestroyed())
				return;
			var id = suitGo.GetExistingNetIdentity();
			int oldNetId = id != null ? id.NetId : 0;
			bool shouldDestroy = oldNetId == 0
				|| !EntityReconciler.InReplicatedWorld(suitGo)
				|| !SuitTankSyncManager.WasRecentlyHeard(oldNetId);
			if (!shouldDestroy)
				return;
			if (id != null && oldNetId != 0)
				NetworkIdentityRegistry.Unregister(oldNetId, id);
			ONI_Together.Misc.Utils.DestroyReplicatedItem(suitGo);
		}

		/// <summary>Client: a suit about to be put into a storage comes off the duplicant first (the host's was unequipped).</summary>
		internal static void DetachForStorage(GameObject go)
		{
			var equippable = go != null ? go.GetComponent<Equippable>() : null;
			if (equippable == null || !equippable.isEquipped)
				return;
			bool assignmentWasApplying = AssignmentPacket.IsApplying;
			bool configWasApplying = BuildingConfigPacket.IsApplyingPacket;
			AssignmentPacket.IsApplying = true;
			BuildingConfigPacket.IsApplyingPacket = true;
			try { equippable.Unassign(); }
			catch (System.Exception ex) { Warn($"unequip before storing {go.name} failed: {ex.Message}"); }
			finally
			{
				AssignmentPacket.IsApplying = assignmentWasApplying;
				BuildingConfigPacket.IsApplyingPacket = configWasApplying;
			}
		}

		private static void LeaveStorage(GameObject go)
		{
			var pickupable = go.GetComponent<Pickupable>();
			if (pickupable != null && pickupable.storage != null && !pickupable.storage.IsNullOrDestroyed())
				pickupable.storage.Drop(go, do_disease_transfer: false);
		}

		/// <summary>As SuitLocker.EquipTo does it: off the previous owner, assigned to the duplicant, then equipped.</summary>
		private static void EquipOn(Equippable equippable, MinionIdentity wearer)
		{
			if (equippable == null || wearer == null || wearer.IsNullOrDestroyed())
				return;
			var equipment = wearer.GetEquipment();
			if (equipment == null || equipment.destroyed)
				return;
			var identity = equipment.GetComponent<IAssignableIdentity>();
			if (identity == null)
				return;

			var current = equippable.slot != null ? equipment.GetAssignable(equippable.slot) : null;
			if (current != null && current != equippable)
			{
				var oldGo = current.gameObject;
				current.Unassign(); // the suit this duplicant wears here but not on the host
				DestroyStaleSuitCopyIfNeeded(oldGo);
			}
			if (equippable.assignee != null && equippable.assignee != identity)
				equippable.Unassign();

			LeaveStorage(equippable.gameObject);
			// Assignable's precondition wants the suit on the duplicant's world.
			equippable.transform.SetPosition(wearer.transform.GetPosition());
			if (equippable.assignee != identity)
				equippable.Assign(identity);
			if (equippable.TryGetComponent<EquippableWorkable>(out var workable))
				workable.CancelChore("Manual equip");
			if (equippable.assignee != identity)
			{
				Warn($"{equippable.name} could not be assigned to {wearer.name}");
				return;
			}
			if (!equippable.isEquipped)
				equipment.Equip(equippable);
		}

		private static GameObject Create(int netId, int prefabHash, Vector3 position)
		{
			if (netId == 0 || prefabHash == 0 || NetworkIdentityRegistry.Exists(netId))
				return null;
			var prefab = Assets.TryGetPrefab(new Tag(prefabHash));
			if (prefab == null || prefab.GetComponent<Equippable>() == null)
				return null;
			// A removal parked for this NetId is older than the host's state that names the suit.
			GroundItemPickedUpPacket.TryConsumePending(netId);
			StorageItemPacket.TryConsumePending(netId);
			var go = GameUtil.KInstantiate(prefab, position, Grid.SceneLayer.Ore);
			if (go == null)
				return null;
			var identity = go.AddOrGet<NetworkIdentity>();
			identity.NetId = netId;
			go.SetActive(true);
			if (identity.NetId != netId || !NetworkIdentityRegistry.TryGet(netId, out var registered) || !ReferenceEquals(registered, identity))
				identity.OverrideNetId(netId);
			return go;
		}

		private static void ApplyFacade(GameObject go, string facadeId)
		{
			if (string.IsNullOrEmpty(facadeId) || go == null || !go.TryGetComponent<Equippable>(out var equippable))
				return;
			if (FacadeOf(go) == facadeId || Db.GetEquippableFacades().TryGet(facadeId) == null)
				return;
			EquippableFacade.AddFacadeToEquippable(equippable, facadeId);
			if (equippable.isEquipped)
			{
				var wearer = GetWearer(equippable);
				var accessorizer = wearer != null ? wearer.GetComponent<WearableAccessorizer>() : null;
				if (accessorizer != null)
					accessorizer.ApplyEquipment(equippable, equippable.GetBuildOverride());
			}
			var pickupable = go.GetComponent<Pickupable>();
			if (pickupable != null && pickupable.storage != null && pickupable.storage.TryGetComponent<SuitLocker>(out var locker))
				RefreshLockerSuitSymbol(locker);
		}

		/// <summary>The suit drawn inside a locker is a symbol override taken when its charging state starts; redo it.</summary>
		internal static void RefreshLockerSuitSymbol(SuitLocker locker)
		{
			if (locker == null || locker.IsNullOrDestroyed())
				return;
			var outfit = locker.GetStoredOutfit();
			var overrides = locker.GetComponent<SymbolOverrideController>();
			var anim = outfit != null ? outfit.GetComponent<KBatchedAnimController>() : null;
			if (overrides == null || anim == null || anim.AnimFiles == null || anim.AnimFiles.Length == 0 || anim.AnimFiles[0] == null)
				return;
			var symbol = anim.AnimFiles[0].GetData().build.GetSymbol("suit");
			overrides.TryRemoveSymbolOverride("suit_swap");
			if (symbol != null)
				overrides.AddSymbolOverride("suit_swap", symbol);
		}

		private static bool TryResolveWearer(int netId, out MinionIdentity wearer)
		{
			wearer = null;
			return netId != 0 && NetworkIdentityRegistry.Exists(netId)
				&& NetworkIdentityRegistry.TryGetComponent(netId, out wearer)
				&& wearer != null && !wearer.IsNullOrDestroyed() && wearer.isSpawned;
		}

		private static bool TryResolveStorage(int holderNetId, byte index, out Storage storage)
		{
			storage = null;
			if (holderNetId == 0 || !NetworkIdentityRegistry.Exists(holderNetId) || !NetworkIdentityRegistry.TryGetGameObject(holderNetId, out var holder) || holder == null)
				return false;
			if (holder.GetComponent<MinionIdentity>() != null)
				return false;
			StorageBuffer.Clear();
			holder.GetComponents(StorageBuffer);
			if (index < StorageBuffer.Count)
				storage = StorageBuffer[index];
			StorageBuffer.Clear();
			return storage != null && !storage.IsNullOrDestroyed();
		}

		private static void Warn(string message)
		{
			if (++_warnings <= 20 || _warnings % 200 == 0)
				DebugConsole.LogWarning($"[SuitState] {message} (#{_warnings})");
		}
	}
}
