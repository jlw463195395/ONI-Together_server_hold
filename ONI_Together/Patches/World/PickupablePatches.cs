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

                    // Skip if already in container/storage BEFORE attaching/registering a NetworkIdentity
                    // (StorageStorePatch handles real-time stored item replication with StorageIndex).
                    if (__instance.storage != null)
                        return;

                    var identity = __instance.gameObject.GetNetIdentity();

                    if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                        return;

                    // Skip during world loading / save deserialization / hard sync
                    if (Game.Instance == null || !Game.Instance.isSpawned || GameServerHardSync.IsHardSyncInProgress)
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

        [HarmonyPatch(typeof(Pickupable), nameof(Pickupable.Take))]
        public static class PickupableTakePatch
        {
            public static void Postfix(Pickupable __instance)
            {
                using var _ = Profiler.Scope();
                try
                {
                    if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                        return;

                    if (__instance == null || __instance.TotalAmount > 0f)
                        return;

                    if (__instance.GetComponent<CreatureBrain>() != null || 
                        __instance.GetComponent<Health>() != null || 
                        __instance.GetComponent<MinionIdentity>() != null)
                        return;

                    var identity = __instance.GetExistingNetIdentity();
                    if (identity == null || identity.NetId == 0 || !identity.AnnouncedToClients || identity.RemovalBroadcastSent)
                        return;
                    identity.RemovalBroadcastSent = true;
                    PacketSender.SendToAllClients(new PickupItemPacket { NetId = identity.NetId });
                }
                catch (System.Exception ex)
                {
                    DebugConsole.LogError($"[PickupableTakePatch] Exception: {ex}");
                }
            }
        }

        [HarmonyPatch(typeof(Pickupable), nameof(Pickupable.TakeUnit))]
        public static class PickupableTakeUnitPatch
        {
            public static void Postfix(Pickupable __instance)
            {
                using var _ = Profiler.Scope();
                try
                {
                    if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                        return;

                    if (__instance == null || __instance.TotalAmount > 0f)
                        return;

                    if (__instance.GetComponent<CreatureBrain>() != null || 
                        __instance.GetComponent<Health>() != null || 
                        __instance.GetComponent<MinionIdentity>() != null)
                        return;

                    var identity = __instance.GetExistingNetIdentity();
                    if (identity == null || identity.NetId == 0 || !identity.AnnouncedToClients || identity.RemovalBroadcastSent)
                        return;
                    identity.RemovalBroadcastSent = true;
                    PacketSender.SendToAllClients(new PickupItemPacket { NetId = identity.NetId });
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

            public static void Postfix(Pickupable __instance)
            {
                using var _ = Profiler.Scope();
                try
                {
                    if (__instance == null || __instance.gameObject == null)
                        return;

                    // Do not treat critters, minions, remote workers, or plants as ground pickup items
                    if (__instance.GetComponent<CreatureBrain>() != null || 
                        __instance.GetComponent<Health>() != null || 
                        __instance.GetComponent<MinionIdentity>() != null ||
                        __instance.GetComponent<RemoteWorker>() != null ||
                        __instance.name.Contains("TargetLocator"))
                        return;

                    if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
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

                    if (!identity.AnnouncedToClients || identity.RemovalBroadcastSent)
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
