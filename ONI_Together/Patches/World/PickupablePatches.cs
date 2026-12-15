using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	public static class PickupablePatches
	{
        /// <summary>
        /// Depth counter for host-side outer spawn patches that broadcast their own spawn packet,
        /// suppressing redundant inner PickupableOnSpawn / ScenarioSpawnPrefab broadcasts.
        /// </summary>
        public static int SuppressSpawnBroadcastDepth;

        /// <summary>
        /// Depth counter for client-side mirrored internal gas/oxygen chunks (suit tanks, bionic oxygen tanks)
        /// so <see cref="PickupableOnSpawnPatch"/> does not attach bogus client-local <see cref="NetworkIdentity"/>s.
        /// </summary>
        public static int SuppressClientIdentityDepth;

        /// <summary>
        /// True when <paramref name="go"/> is a raw element resource chunk — either solid ore (<see cref="ElementChunk"/>)
        /// or a bottled liquid/gas (<see cref="SubstanceChunk"/>). Both are sibling KMonoBehaviours in ONI.
        /// </summary>
        public static bool IsElementResource(GameObject go, PrimaryElement pe)
        {
            return go != null
                && pe != null
                && pe.Element != null
                && pe.Mass > 0f
                && pe.ElementID != SimHashes.Creature
                && pe.ElementID != SimHashes.Void
                && (go.GetComponent<ElementChunk>() != null || go.GetComponent<SubstanceChunk>() != null);
        }

        [HarmonyPatch(typeof(Pickupable), nameof(Pickupable.OnSpawn))]
        public static class PickupableOnSpawnPatch
        {
            public static void Postfix(Pickupable __instance)
            {
                using var _ = Profiler.Scope();
                try
                {
                    if (__instance == null || __instance.gameObject == null)
                        return;

                    // Do not treat living critters, minions, remote workers, or TargetLocators as loose substance/ore items
                    if (__instance.GetComponent<CreatureBrain>() != null || 
                        __instance.GetComponent<Health>() != null || 
                        __instance.GetComponent<MinionIdentity>() != null ||
                        __instance.GetComponent<RemoteWorker>() != null ||
                        __instance.name.Contains("TargetLocator"))
                        return;

                    // Skip if already in container/storage or riding on a solid conveyor rail BEFORE attaching/registering a NetworkIdentity
                    // (StorageStorePatch handles stored item replication; SolidConduitSyncer handles rail visuals).
                    if (__instance.storage != null || SolidConduitSyncHelper.IsOnSolidConduit(__instance))
                        return;

                    if (MultiplayerSession.IsClient && SuppressClientIdentityDepth > 0)
                        return;

                    if (MultiplayerSession.IsHost && SolidConduitSyncHelper.InSolidConduitTransferDepth > 0)
                        return;

                    var identity = __instance.gameObject.GetNetIdentity();

                    if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                        return;

                    // Skip during world loading / save deserialization / hard sync / live single-world swap
                    if (Game.Instance == null || !Game.Instance.isSpawned || GameServerHardSync.IsHardSyncInProgress
                        || ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(__instance.gameObject))
                        return;

                    // Skip if triggered by packet dispatch or suppressed by an outer explicit broadcaster
                    if (SpawnPrefabPacket.ProcessingIncoming || WorldDamageSpawnResourcePacket.ProcessingIncoming || SuppressSpawnBroadcastDepth > 0)
                        return;

                    if (identity == null)
                        return;

                    if (identity.SuppressNextOnSpawnBroadcast)
                    {
                        identity.SuppressNextOnSpawnBroadcast = false;
                        return;
                    }

                    if (identity.NetId == 0)
                        identity.RegisterIdentity();

                    if (identity.NetId == 0)
                        return;

                    // Check if it is a substance resource (solid ElementChunk ore or liquid/gas SubstanceChunk)
                    var pe = __instance.GetComponent<PrimaryElement>();
                    bool isSubstance = IsElementResource(__instance.gameObject, pe);

                    if (isSubstance)
                    {
                        var packet = new SpawnPrefabPacket(
                            identity.NetId,
                            pe.Element.id.GetHashCode(),
                            __instance.transform.position,
                            pe.Mass,
                            pe.Temperature,
                            pe.DiseaseIdx,
                            pe.DiseaseCount,
                            pe.Element.id.ToString()
                        );
                        identity.AnnouncedToClients = true;
                        PacketSender.SendToAllClients(packet);
                    }
                    else
                    {
                        var tag = __instance.PrefabID();
                        var packet = new SpawnPrefabPacket(
                            identity.NetId,
                            tag.GetHashCode(),
                            __instance.transform.position,
                            tag.Name
                        )
                        {
                            IsActive = __instance.gameObject.activeSelf
                        };
                        packet.SetPrimaryData(pe);
                        identity.AnnouncedToClients = true;
                        PacketSender.SendToAllClients(packet);
                    }
                }
                catch (System.Exception ex)
                {
                    DebugConsole.LogError($"[PickupableOnSpawnPatch] Exception: {ex}");
                }
            }
        }

        // `TakeUnit` is not patched separately: it delegates directly to `Take`, so a patch on it
        // would fire a duplicate check/packet for the same pickup.
        [HarmonyPatch(typeof(Pickupable), nameof(Pickupable.Take))]
        public static class PickupableTakePatch
        {
            public static void Postfix(Pickupable __instance, Pickupable __result)
            {
                using var _ = Profiler.Scope();
                try
                {
                    if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                        return;

                    if (SuitLockerEquipPacket.InHostCall > 0 || ONI_Together.SharedUniverse.PodMailService.MovingItems > 0
                        || ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(__instance.gameObject))
                        return;

                    if (__instance == null || __result == null)
                        return;

                    if (SolidConduitSyncHelper.IsOnSolidConduit(__instance))
                        return;

                    if (__instance.GetComponent<CreatureBrain>() != null || 
                        __instance.GetComponent<Health>() != null || 
                        __instance.GetComponent<MinionIdentity>() != null)
                        return;

                    var identity = __instance.GetExistingNetIdentity();
                    if (identity == null || identity.NetId == 0 || !identity.AnnouncedToClients || identity.RemovalBroadcastSent)
                        return;

                    bool sourceRemains = __result != __instance && __instance.TotalAmount > 0f;
                    if (!sourceRemains)
                        identity.RemovalBroadcastSent = true;

                    PacketSender.SendToAllClients(new PickupItemPacket
                    {
                        NetId = identity.NetId,
                        UnitsTaken = __result.TotalAmount,
                        UnitsRemaining = sourceRemains ? __instance.TotalAmount : 0f,
                        SourceRemains = sourceRemains,
                    });
                }
                catch (System.Exception ex)
                {
                    DebugConsole.LogError($"[PickupableTakePatch] Exception: {ex}");
                }
            }
        }

        [HarmonyPatch(typeof(Pickupable), nameof(Pickupable.OnCleanUp))]
        public static class PickupableCleanedUpPatch
        {
            private static long _skipCount;

            // Pickupable.OnCleanUp calls storage.Remove first, so the holder and rail state are read before it runs.
            public static void Prefix(Pickupable __instance, out (Storage Holder, bool OnRail) __state)
            {
                __state = __instance != null
                    ? (__instance.storage, SolidConduitSyncHelper.IsOnSolidConduit(__instance))
                    : (null, false);
            }

            public static void Postfix(Pickupable __instance, (Storage Holder, bool OnRail) __state)
            {
                using var _ = Profiler.Scope();
                try
                {
                    if (__instance == null || __instance.gameObject == null)
                        return;

                    SolidConduitSyncHelper.UnmarkOnRail(__instance);

                    // Do not treat critters, minions, remote workers, or plants as ground pickup items
                    if (__instance.GetComponent<CreatureBrain>() != null || 
                        __instance.GetComponent<Health>() != null || 
                        __instance.GetComponent<MinionIdentity>() != null ||
                        __instance.GetComponent<RemoteWorker>() != null ||
                        __instance.name.Contains("TargetLocator"))
                        return;

                    if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession
                        || ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(__instance.gameObject))
                        return;

                    // OnCleanUp runs inside OnDestroy, so never create an identity here.
                    var identity = __instance.GetExistingNetIdentity();
                    if (identity == null || identity.NetId == 0)
                    {
                        _skipCount++;
                        if (DebugConsole.VerboseEnabled && _skipCount % 100 == 0)
                        {
                            DebugConsole.LogVerbose($"[PickupablePatches] Skipped {_skipCount} cleanup sync events for unnetworked pickups");
                        }
                        return;
                    }

                    var holder = __state.Holder != null ? __state.Holder : __instance.storage;
                    bool inStorage = (holder != null && !holder.IsNullOrDestroyed()) || __state.OnRail;
                    if (!Shared.Sync.RemovalBroadcastRules.ShouldBroadcastGroundRemoval(
                            identity.AnnouncedToClients,
                            identity.RemovalBroadcastSent,
                            inStorage,
                            holderIsEquipment: holder != null && !holder.IsNullOrDestroyed() && holder.GetComponent<Equippable>() != null))
                        return;

                    identity.RemovalBroadcastSent = true;
                    PacketSender.SendToAllClients(new GroundItemPickedUpPacket { NetId = identity.NetId });
                }
                catch (System.Exception ex)
                {
                    DebugConsole.LogError($"[PickupableCleanedUpPatch] Exception: {ex}");
                }
            }
        }
    }
}
