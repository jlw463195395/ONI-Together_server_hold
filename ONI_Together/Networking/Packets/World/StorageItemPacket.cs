using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Architecture;
using System.Collections.Generic;
using System.IO;
using Shared.Profiling;
using UnityEngine;
using static Storage;
using Klei;
using Shared.Interfaces.Networking;
using System.ComponentModel;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// Modified version of GroundItemPickedUpPacket
    /// </summary>
    public class StorageItemPacket : IPacket
    {
        internal static bool IsApplying;

        private static readonly PendingRemovals PendingPickupNetIds = new PendingRemovals("StoreItemPacket");
        private static readonly List<Storage> StorageResolveBuffer = new List<Storage>(4);

        public int NetId;
        public int StorageNetId;
        public FXPrefix FxPrefix;
        public bool DoDiseaseTransfer;

        public int ConsumedPrefabHash;
        public float ConsumedAmount; // Mass / Units

        // Protocol 22: target multi-storage slot index & optional in-place creation metadata
        // so split chunks and container-created chunks (AddOre/AddLiquid/AddGasChunk) replicate immediately.
        public byte StorageIndex;
        public bool CanCreateOnClient;
        public bool HidePopups;
        public bool IsElement;
        public float Temperature;
        public byte DiseaseIndex = byte.MaxValue;
        public int DiseaseCount;

        public static bool TryConsumePending(int netId)
        {
            using var _ = Profiler.Scope();
            return PendingPickupNetIds.Remove(netId);
        }

        public static bool HasPending(int netId) => PendingPickupNetIds.Contains(netId);

        /// <summary>The queued store belonged to an older object with this NetId; a newer spawn replaces it.</summary>
        public static void SupersedePending(int netId) => PendingPickupNetIds.Supersede(netId);

        public static void ClearPending()
        {
            using var _ = Profiler.Scope();
            int n = PendingPickupNetIds.Count;
            PendingPickupNetIds.Clear();
            DebugConsole.Log($"[PendingPickup] cleared count={n}");
        }

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();
            writer.Write(NetId);
            writer.Write(StorageNetId);
            writer.Write((int)FxPrefix);
            writer.Write(DoDiseaseTransfer);

            writer.Write(ConsumedPrefabHash);
            writer.Write(ConsumedAmount);

            writer.Write(StorageIndex);
            writer.Write(CanCreateOnClient);
            if (CanCreateOnClient)
            {
                writer.Write(IsElement);
                writer.Write(Temperature);
                writer.Write(DiseaseIndex);
                writer.Write(DiseaseCount);
                writer.Write(HidePopups);
            }
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();
            NetId = reader.ReadInt32();
            StorageNetId = reader.ReadInt32();
            FxPrefix = (FXPrefix)reader.ReadInt32();
            DoDiseaseTransfer = reader.ReadBoolean();

            ConsumedPrefabHash = reader.ReadInt32();
            ConsumedAmount = reader.ReadSingle();

            StorageIndex = reader.ReadByte();
            CanCreateOnClient = reader.ReadBoolean();
            if (CanCreateOnClient)
            {
                IsElement = reader.ReadBoolean();
                Temperature = reader.ReadSingle();
                DiseaseIndex = reader.ReadByte();
                DiseaseCount = reader.ReadInt32();
                HidePopups = reader.ReadBoolean();
            }
            else
            {
                IsElement = false;
                Temperature = 0f;
                DiseaseIndex = byte.MaxValue;
                DiseaseCount = 0;
                HidePopups = false;
            }
        }

        private static bool TryResolveStorage(int storageNetId, byte storageIndex, out Storage storage)
        {
            storage = null;
            if (storageNetId == 0 || !NetworkIdentityRegistry.Exists(storageNetId))
                return false;
            if (!NetworkIdentityRegistry.TryGetGameObject(storageNetId, out var holderGo) || holderGo == null)
                return false;

            StorageResolveBuffer.Clear();
            holderGo.GetComponents(StorageResolveBuffer);
            if (StorageResolveBuffer.Count == 0)
                return false;

            if (storageIndex >= StorageResolveBuffer.Count)
            {
                StorageResolveBuffer.Clear();
                return false;
            }

            storage = StorageResolveBuffer[storageIndex];
            StorageResolveBuffer.Clear();
            return storage != null;
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();
            bool prevApplying = IsApplying;
            IsApplying = true;
            try
            {
                DispatchInner();
            }
            finally
            {
                IsApplying = prevApplying;
            }
        }

        private void DispatchInner()
        {
            // FX Only
            if (NetId == 0)
            {
                if (!TryResolveStorage(StorageNetId, StorageIndex, out var container))
                    return;

                if (PopFXManager.Instance != null && ConsumedPrefabHash != 0)
                {
                    DisplayFX(null, container); // FX Only
                }
                return;
            }

            if (!NetworkIdentityRegistry.Exists(NetId) || !NetworkIdentityRegistry.TryGetComponent<Pickupable>(NetId, out var pickupable))
            {
                bool storageResolved = TryResolveStorage(StorageNetId, StorageIndex, out var targetStorage);
                // Removals from storage (PickedUp) never park in PendingPickupNetIds (an item removed from
                // storage may be transferred or dropped rather than destroyed).
                if (FxPrefix == FXPrefix.PickedUp)
                {
                    if (storageResolved && PopFXManager.Instance != null && ConsumedPrefabHash != 0)
                        DisplayFX(null, targetStorage);
                    return;
                }

                // Protocol 22: if the item was created directly in storage or split on the host,
                // create it directly in the target Storage[StorageIndex] under the host's NetId.
                if (storageResolved
                    && CanCreateOnClient
                    && ConsumedPrefabHash != 0
                    && ConsumedAmount > 0f
                    && targetStorage.GetComponent<MinionIdentity>() == null
                    && targetStorage.GetComponent<SolidTransferArm>() == null)
                {
                    var created = ONI_Together.Networking.Synchronization.StorageReconciler.CreateFromStorePacket(
                        targetStorage, NetId, ConsumedPrefabHash, IsElement, ConsumedAmount, Temperature, DiseaseIndex, DiseaseCount);
                    if (created != null)
                    {
                        DisplayFX(created, targetStorage);
                        return;
                    }
                }

                // Only park in PendingPickupNetIds when the target storage exists on this client;
                // unresolved holders converge via StorageReconciler once spawned, avoiding 60s expired entries.
                if (storageResolved)
                    PendingPickupNetIds.Add(NetId);
                return;
            }

            bool hasBaggable = pickupable.TryGetComponent<Baggable>(out var baggable);
            bool isLivingCritter = pickupable.TryGetComponent<CreatureBrain>(out _) || hasBaggable;
            bool isLivingEntity = isLivingCritter
                || pickupable.GetComponent<Health>() != null
                || pickupable.GetComponent<MinionIdentity>() != null;

            if (!TryResolveStorage(StorageNetId, StorageIndex, out var storage))
            {
                if (DebugConsole.VerboseEnabled)
                    DebugConsole.LogVerbose($"[StoreItemPacket] No storage found with NetID: {StorageNetId} (index {StorageIndex})");
                if (FxPrefix != FXPrefix.PickedUp && !isLivingEntity)
                    Utils.DestroyReplicatedItem(pickupable.gameObject); // Still destroy loose pickupable
                return;
            }

            DisplayFX(pickupable.gameObject, storage);

            // Immediate removal from a non-minion storage so consumed/transferred/dropped items
            // do not linger in client storage UI/meters waiting up to 10s for StorageReconciler.
            if (FxPrefix == FXPrefix.PickedUp)
            {
                if (storage.GetComponent<MinionIdentity>() == null && pickupable.storage == storage)
                {
                    storage.Remove(pickupable.gameObject, do_disease_transfer: false);
                    if (pickupable.transform.parent == storage.transform)
                        pickupable.transform.SetParent(null);
                    // Storage.Remove alone leaves pickupable.storage pointing at the old building Storage,
                    // which caused PickupItemPacket (storage == null check) to skip destroying items taken onto
                    // SolidConduit rails and left FallMonitor disabled so eggs floated permanently on the ceiling.
                    pickupable.Trigger((int)GameHashes.OnStore, null);
                    if (!isLivingEntity && pickupable.TryGetComponent<KAnimControllerBase>(out var removedAnim) && removedAnim != null)
                        removedAnim.enabled = false;
                    BuildingMeterVisualSyncManager.RefreshStorageBackedMeters(storage.gameObject);
                }
                return;
            }

            // Living critters (e.g. wrangled hatchlings delivered to a Critter Drop-Off or trap)
            // must NEVER be destroyed on clients: the host re-releases the same GameObject without
            // re-spawning it, so destroying it here makes the critter vanish permanently on clients.
            if (isLivingCritter)
            {
                if (storage.TryGetComponent<CreatureDeliveryPoint>(out _))
                {
                    ONI_Together.Networking.OxySync.Components.OxySyncEntityPositionHandler.RestoreLivingCritterVisual(
                        pickupable.gameObject,
                        storage.transform.position,
                        freeWrangled: true);
                }
                else
                {
                    if (hasBaggable && baggable != null)
                        baggable.SetVisible(false);
                    pickupable.gameObject.SetActive(false);
                }
                return;
            }

            // A suit locker keeps its suit on the client too: a dupe takes it out again later
            // (SuitLockerEquipPacket), so it has to be there.
            if (storage.GetComponent<SuitLocker>() != null && pickupable.GetComponent<Equippable>() != null)
            {
                if (pickupable.storage == storage)
                    return;
                SuitStateApplier.DetachForStorage(pickupable.gameObject);
                if (pickupable.storage != null)
                    pickupable.storage.Drop(pickupable.gameObject, true);
                storage.Store(pickupable.gameObject, true);
                return;
            }

            // The client keeps the item in the storage, under the host's NetId, so fabricator inputs, construction
            // materials and building buffers are there too (it used to be destroyed: every storage but the suit
            // locker's looked empty here). StorageReconciler corrects what the client's own merging does differently.
            if (storage.GetComponent<MinionIdentity>() == null)
            {
                bool isTransientSweeper = storage.GetComponent<SolidTransferArm>() != null;
                if (pickupable.storage == storage)
                {
                    // Host merged another chunk into this already-stored item; mirror the updated mass/temp/germs
                    // and notify event-driven listeners (IrrigationMonitor / FertilizationMonitor).
                    if (ApplyPrimaryElementState(pickupable.gameObject, storage, triggerStorageChange: true))
                        BuildingMeterVisualSyncManager.RefreshStorageBackedMeters(storage.gameObject);
                    if (isTransientSweeper && pickupable.TryGetComponent<KAnimControllerBase>(out var existingArmAnim) && existingArmAnim != null)
                        existingArmAnim.enabled = false;
                    return;
                }
                if (!isTransientSweeper && pickupable.TryGetComponent<KAnimControllerBase>(out var destAnim) && destAnim != null && !destAnim.enabled)
                    destAnim.enabled = true;
                if (pickupable.storage != null && pickupable.storage.items != null && pickupable.storage.items.Contains(pickupable.gameObject))
                {
                    pickupable.storage.Transfer(pickupable.gameObject, storage, block_events: false, hide_popups: true);
                }
                else
                {
                    if (pickupable.storage != null)
                        pickupable.Trigger((int)GameHashes.OnStore, null);
                    storage.Store(pickupable.gameObject, hide_popups: true, block_events: false, do_disease_transfer: DoDiseaseTransfer);
                }
                if (isTransientSweeper && pickupable.TryGetComponent<KAnimControllerBase>(out var armAnim) && armAnim != null)
                    armAnim.enabled = false;
                ApplyPrimaryElementState(pickupable.gameObject, storage, triggerStorageChange: true);
                BuildingMeterVisualSyncManager.RefreshStorageBackedMeters(storage.gameObject);
                return;
            }

            HandleDiseaseTransfer(pickupable.gameObject, storage);
            if (!isLivingEntity)
                Utils.DestroyReplicatedItem(pickupable.gameObject);
        }

        private bool ApplyPrimaryElementState(GameObject itemGo, Storage storage, bool triggerStorageChange)
        {
            if (itemGo == null || itemGo.IsNullOrDestroyed() || !itemGo.TryGetComponent<PrimaryElement>(out var pe))
                return false;

            bool massChanged = false;
            if (ConsumedAmount > 0f && Mathf.Abs(pe.Mass - ConsumedAmount) > 0.0001f)
            {
                pe.Mass = ConsumedAmount;
                massChanged = true;
            }
            if (Temperature > 0f && Mathf.Abs(pe.Temperature - Temperature) > 0.01f)
                pe.Temperature = Temperature;
            if (CanCreateOnClient && (pe.DiseaseIdx != DiseaseIndex || pe.DiseaseCount != DiseaseCount))
            {
                if (pe.DiseaseCount > 0)
                    pe.ModifyDiseaseCount(-pe.DiseaseCount, "Multiplayer storage sync");
                if (DiseaseIndex != byte.MaxValue && DiseaseCount > 0)
                    pe.AddDisease(DiseaseIndex, DiseaseCount, "Multiplayer storage sync");
            }
            if (triggerStorageChange && massChanged && storage != null && !storage.IsNullOrDestroyed())
                storage.Trigger((int)GameHashes.OnStorageChange, itemGo);
            return massChanged;
        }

        public void DisplayFX(GameObject pickupable, Storage storage)
        {
            if (HidePopups || PopFXManager.Instance == null || ConsumedPrefabHash == 0)
                return;
            Tag prefabTag = new Tag(ConsumedPrefabHash);
            GameObject prefab = Assets.TryGetPrefab(prefabTag);
            if (prefab != null)
            {
                LocString locString;
                Sprite sprite;
                if (FxPrefix == FXPrefix.Delivered)
                {
                    // Added too storage
                    locString = global::STRINGS.UI.DELIVERED;
                    sprite = PopFXManager.Instance.sprite_Plus;
                }
                else
                {
                    // Taken from storage
                    locString = global::STRINGS.UI.PICKEDUP;
                    sprite = PopFXManager.Instance.sprite_Negative;
                }

                float amount = Mathf.Max(0f, ConsumedAmount);
                if (pickupable != null)
                {
                    PrimaryElement component = pickupable.GetComponent<PrimaryElement>();
                    if (component != null)
                        amount = Assets.IsTagCountable(prefabTag) ? component.Units : component.Mass;
                }

                string text = Assets.IsTagCountable(prefabTag)
                    ? string.Format(locString, Mathf.Max(1, Mathf.RoundToInt(amount)), prefab.GetProperName())
                    : string.Format(locString, GameUtil.GetFormattedMass(amount), prefab.GetProperName());

                PopFXManager.Instance.SpawnFX(
                    Def.GetUISprite(prefab).first, sprite,
                    text, storage.transform, Vector3.zero);
            }
        }

        public void HandleDiseaseTransfer(GameObject go, Storage storage)
        {
            if(!DoDiseaseTransfer) return;
            if (go == null || storage == null) return;

            PrimaryElement primaryElement = storage.primaryElement;
            // Match Storage.TransferDiseaseWithObject: some storages have no primary element.
            if (primaryElement == null) return;
            PrimaryElement component = go.GetComponent<PrimaryElement>();
            if(!(component == null))
            {
                SimUtil.DiseaseInfo invalid = SimUtil.DiseaseInfo.Invalid;
                invalid.idx = component.DiseaseIdx;
                invalid.count = (int)((float)component.DiseaseCount * 0.05f);
                SimUtil.DiseaseInfo invalid2 = SimUtil.DiseaseInfo.Invalid;
                invalid2.idx = primaryElement.DiseaseIdx;
                invalid2.count = (int)((float)primaryElement.DiseaseCount * 0.05f);
                component.ModifyDiseaseCount(-invalid.count, "Storage.TransferDiseaseWithObject");
                primaryElement.ModifyDiseaseCount(-invalid2.count, "Storage.TransferDiseaseWithObject");
                if (invalid.count > 0)
                {
                    primaryElement.AddDisease(invalid.idx, invalid.count, "Storage.TransferDiseaseWithObject");
                }

                if (invalid2.count > 0)
                {
                    component.AddDisease(invalid2.idx, invalid2.count, "Storage.TransferDiseaseWithObject");
                }
            }
        }
    }
}
