using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.DuplicantActions;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	public static class StoragePatches
	{
        private static readonly System.Collections.Generic.List<Storage> StorageIndexBuffer = new System.Collections.Generic.List<Storage>(4);

        private static byte ResolveStorageIndex(Storage storage)
        {
            if (storage == null || storage.gameObject == null)
                return 0;
            StorageIndexBuffer.Clear();
            storage.gameObject.GetComponents(StorageIndexBuffer);
            int idx = StorageIndexBuffer.IndexOf(storage);
            StorageIndexBuffer.Clear();
            return idx > 0 && idx <= byte.MaxValue ? (byte)idx : (byte)0;
        }

        [HarmonyPatch(typeof(Storage), nameof(Storage.Remove))]
        public static class StorageRemovePatch
        {
            public static void Postfix(Storage __instance, GameObject go)
            {
                using var _ = Profiler.Scope();

                if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession) return;
                if (__instance == null || go == null) return;
                if (ONI_Together.SharedUniverse.PodMailService.MovingItems > 0
                    || ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(__instance.gameObject)
                    || ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(go)) return; // pod mail / live swap

                var storageIdentity = __instance.GetNetIdentity();
                if (storageIdentity == null || storageIdentity.NetId == 0) return;
                
                // If this is a duplicant's storage, notify clients to remove the carried item visual
                if (__instance.GetComponent<MinionBrain>() != null)
                {
                    var goIdentity = go.GetExistingNetIdentity();
                    bool isLivingCritter = go.GetComponent<CreatureBrain>() != null || go.GetComponent<Baggable>() != null;
                    int goNetId = (goIdentity != null) ? goIdentity.NetId : 0;
                    int remaining = __instance.items != null ? __instance.items.Count : 0;
                    int removedItemNetId = Shared.Sync.CritterVisibilityRules.ResolveDupeRemovedCarryNetId(isLivingCritter, goNetId, remaining);
                    PacketSender.SendToAllClients(new DuplicantCarryItemPacket
                    {
                        NetId = storageIdentity.NetId,
                        PickupableNetId = removedItemNetId,
                        IsCarrying = false
                    });
                }
                else
                {
                    var goIdentity = go.GetExistingNetIdentity();
                    int removedItemNetId = (goIdentity != null) ? goIdentity.NetId : 0;
                    var pe = go.GetComponent<PrimaryElement>();
                    PacketSender.SendToAllClients(new StorageItemPacket
                    {
                        NetId = removedItemNetId,
                        StorageNetId = storageIdentity.NetId,
                        StorageIndex = ResolveStorageIndex(__instance),
                        CanCreateOnClient = false,
                        DoDiseaseTransfer = false,
                        FxPrefix = Storage.FXPrefix.PickedUp,
                        ConsumedPrefabHash = go.PrefabID().GetHashCode(),
                        ConsumedAmount = pe?.Mass ?? 0f
                    });
                }
            }
        }

        // Edible.StartConsuming / StopConsuming: split food portions (such as 0.25-unit Berry Sludge)
        // have no NetworkIdentity when picked up (StorageStorePatch sends PickupableNetId=0), and are
        // deleted directly when consumed without always calling Storage.Remove. NEVER call GetNetIdentity()
        // here (which minted a bogus random NetId that failed to match the client's "{dupe}_0_CarriedItem" proxy!).
        private static void BroadcastClearCarriedFood(Edible edible, WorkerBase workerOverride = null)
        {
            if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || edible == null)
                return;

            var worker = workerOverride ?? edible.worker;
            if (worker == null)
                return;

            var dupeStorage = worker.GetComponent<Storage>();
            if (dupeStorage == null)
                return;

            var storageIdentity = dupeStorage.GetExistingNetIdentity();
            if (storageIdentity == null || storageIdentity.NetId == 0)
                return;

            var goIdentity = edible.gameObject.GetExistingNetIdentity();
            int consumedItemNetId = (goIdentity != null) ? goIdentity.NetId : 0;
            PacketSender.SendToAllClients(new DuplicantCarryItemPacket
            {
                NetId = storageIdentity.NetId,
                PickupableNetId = consumedItemNetId,
                IsCarrying = false
            });
        }

        [HarmonyPatch(typeof(Edible), nameof(Edible.StartConsuming))]
        public static class EdibleStopConsumingPatch
        {
            public static void Postfix(Edible __instance)
            {
                using var _ = Profiler.Scope();
                BroadcastClearCarriedFood(__instance);
            }
        }

        [HarmonyPatch(typeof(Edible), nameof(Edible.StopConsuming))]
        public static class EdibleFinishConsumingPatch
        {
            public static void Prefix(Edible __instance, WorkerBase worker)
            {
                using var _ = Profiler.Scope();
                BroadcastClearCarriedFood(__instance, worker);
            }
        }

        // Pickupable.OnCleanUp only fires when the object is destroyed. Items that are
        // reparented into Storage (seeds into planters, eggs into incubators, live
        // critters, non-stackable items) stay alive and never trigger OnCleanUp, so
        // clients keep rendering them on the ground.
        [HarmonyPatch(typeof(Storage), nameof(Storage.Store), new System.Type[] { typeof(GameObject), typeof(bool), typeof(bool), typeof(bool), typeof(bool) })]
        public static class StorageStorePatch
        {
            public static void Postfix(Storage __instance, GameObject go, GameObject __result, bool hide_popups, bool block_events, bool do_disease_transfer, bool is_deserializing)
            {
                using var _ = Profiler.Scope();
                try
                {
                    if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                        return;
                    // When Storage.Store merges go into an existing item inside storage, go is destroyed and __result is the surviving item.
                    var storedGo = __result != null ? __result : go;
                    if (storedGo == null || storedGo.IsNullOrDestroyed())
                        return;
                    if (SuitLockerEquipPacket.InHostCall > 0)
                        return; // a suit moving between a locker and a dupe; SuitLockerEquipPacket covers it
                    if (ONI_Together.SharedUniverse.PodMailService.MovingItems > 0
                        || ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(__instance.gameObject)
                        || ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(storedGo))
                        return; // pod mail / live swap
                    if (ONI_Together.Patches.World.SideScreen.IncubatorPatches_State.StoreBabyDepth > 0)
                        return; // EggIncubator_StoreBaby_Patch broadcasts SpawnPrefabPacket + ReceptacleOccupantPacket(StoreBaby)

                    if (is_deserializing)
                        return;

                    var storageIdentity = __instance.GetNetIdentity();
                    if (storageIdentity == null || storageIdentity.NetId == 0)
                        return;

                    bool isDupeStorage = __instance.GetComponent<MinionBrain>() != null;
                    var identity = isDupeStorage ? storedGo.GetExistingNetIdentity() : storedGo.GetNetIdentity();
                    if (!isDupeStorage && identity != null && identity.NetId == 0)
                        identity.RegisterIdentity();

                    var pe = storedGo.GetComponent<PrimaryElement>();
                    int itemNetId = (identity != null) ? identity.NetId : 0;
                    
                    // If this is a duplicant's storage, notify clients to show the item on their back
                    // Works even for container-origin items that may lack a NetworkIdentity
                    if (isDupeStorage)
                    {
                        var itemAnimCtrl = storedGo.GetComponentInChildren<KBatchedAnimController>();
                        var animFile = itemAnimCtrl?.AnimFiles?[0]?.name;
                        if (animFile != null)
                        {
                            PacketSender.SendToAllClients(new DuplicantCarryItemPacket
                            {
                                NetId = storageIdentity.NetId,
                                PickupableNetId = itemNetId,
                                AnimFileName = animFile,
                                ItemPrefabHash = storedGo.PrefabID().GetHashCode(),
                                IsCarrying = true
                            });
                        }
                    }
                    else
                    {
                        bool isConstructableStorage = __instance.GetComponent<Constructable>() != null;
                        bool isLivingCreature = storedGo.GetComponent<CreatureBrain>() != null
                            || storedGo.HasTag(GameTags.Creature);

                        // If a newly hatched/spawned creature is stored directly into a building storage
                        // (traps, drop-offs, etc.) before SpawnPrefabPacket was sent, announce it FIRST so
                        // clients always spawn the creature before receiving StorageItemPacket.
                        if (Shared.Sync.ReceptacleSyncRules.ShouldBroadcastCreatureBeforeStorage(
                            isDupeStorage,
                            isLivingCreature,
                            identity != null && identity.AnnouncedToClients))
                        {
                            ONI_Together.Misc.SpawnUtils.BroadcastSpawn(storedGo, isActive: true);
                            identity = storedGo.GetExistingNetIdentity();
                            itemNetId = (identity != null) ? identity.NetId : 0;
                        }

                        bool canCreate = itemNetId != 0
                            && pe != null
                            && pe.Mass > 0f
                            && !isLivingCreature
                            && storedGo.GetComponent<Health>() == null
                            && storedGo.GetComponent<MinionIdentity>() == null;

                        // Only mark AnnouncedToClients when StorageItemPacket can actually create the item on clients;
                        // marking un-creatable entities (critters/minions/0-mass) poisoned IncubationMonitor.SpawnBaby
                        // and CreatureMultiplayerInitializer, causing incubator-hatched babies to vanish on clients.
                        if (identity != null
                            && itemNetId != 0
                            && Shared.Sync.ReceptacleSyncRules.ShouldMarkStorageItemAnnounced(canCreate, isConstructableStorage))
                        {
                            identity.AnnouncedToClients = true;
                            identity.RemovalBroadcastSent = false;
                        }

                        PacketSender.SendToAllClients(new StorageItemPacket
                        {
                            NetId = itemNetId,
                            StorageNetId = storageIdentity.NetId,
                            StorageIndex = ResolveStorageIndex(__instance),
                            CanCreateOnClient = canCreate,
                            IsElement = canCreate && PickupablePatches.IsElementResource(storedGo, pe),
                            Temperature = pe?.Temperature ?? 0f,
                            DiseaseIndex = pe?.DiseaseIdx ?? byte.MaxValue,
                            DiseaseCount = pe?.DiseaseCount ?? 0,
                            DoDiseaseTransfer = do_disease_transfer,
                            FxPrefix = Storage.FXPrefix.Delivered,
                            ConsumedPrefabHash = storedGo.PrefabID().GetHashCode(),
                            ConsumedAmount = pe?.Mass ?? 0
                        });

                        if (storedGo.GetComponent<SuitTank>() != null || storedGo.GetComponent<Durability>() != null)
                        {
                            SuitTankSyncManager.NotifySuitStoredOnHost(storedGo);
                        }
                    }
                }
                catch (System.Exception ex)
                {
                    DebugConsole.LogError($"[StorageStorePatch] Exception: {ex}");
                }
            }
        }
    }
}
