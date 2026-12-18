using System;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using ONI_Together.Rockets;
using ONI_Together.Scripts.Creatures;
using ONI_Together.Scripts.Duplicants;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World;

public class SpawnPrefabPacket : IPacket, ONI_Together.Networking.Packets.Architecture.IEventLanePacket
{
    public static bool ProcessingIncoming;

    public int NetId;
    public int Hash;
    public string PrefabName = string.Empty;
    public Vector3 Position;
    public bool IsActive = true;

    public bool HasElementData = false;
    public float Mass;
    public float Temperature;
    public byte DiseaseIndex;
    public int DiseaseCount;

    public SpawnPrefabPacket() { }

    public SpawnPrefabPacket(int netId, int hash, Vector3 position, string prefabName = null)
    {
        NetId = netId;
        Hash = hash;
        PrefabName = prefabName ?? string.Empty;
        Position = position;
        HasElementData = false;
    }
    
    public SpawnPrefabPacket(int netId, int hash, Vector3 position, float mass, float temperature, byte diseaseIndex, int diseaseCount, string prefabName = null)
    {
        NetId = netId;
        Hash = hash;
        PrefabName = prefabName ?? string.Empty;
        Position = position;
        HasElementData = true;
        Mass = mass;
        Temperature = temperature;
        DiseaseIndex = diseaseIndex;
        DiseaseCount = diseaseCount;
    }
    
    public void Serialize(BinaryWriter writer)
    {
        using var _ = Profiler.Scope();

        writer.Write(NetId);
        writer.Write(Hash);
        writer.Write(PrefabName ?? string.Empty);
        writer.Write(Position);
        writer.Write(IsActive);
        writer.Write(HasElementData);
        writer.Write(Mass);
        writer.Write(Temperature);
        writer.Write(DiseaseIndex);
        writer.Write(DiseaseCount);
    }

    public void Deserialize(BinaryReader reader)
    {
        using var _ = Profiler.Scope();

        NetId = reader.ReadInt32();
        Hash = reader.ReadInt32();
        PrefabName = reader.ReadString();
        Position = reader.ReadVector3();
        IsActive = reader.ReadBoolean();
        HasElementData = reader.ReadBoolean();
        Mass = reader.ReadSingle();
        Temperature = reader.ReadSingle();
        DiseaseIndex = reader.ReadByte();
        DiseaseCount = reader.ReadInt32();
    }

    /// <summary>
    /// A prefab item (a harvested crop, meat, a molt) has a mass and temperature of its own too.
    /// Sent without them the clients spawn the prefab at its defaults.
    /// </summary>
    public void SetPrimaryData(PrimaryElement primaryElement)
    {
        if (primaryElement == null) return;

        Mass = primaryElement.Mass;
        Temperature = primaryElement.Temperature;
        DiseaseIndex = primaryElement.DiseaseIdx;
        DiseaseCount = primaryElement.DiseaseCount;
    }

    private void ApplyPrimaryData(GameObject go, bool addDisease)
    {
        // Element resources get theirs from SpawnResource
        if (HasElementData || Mass <= 0f || go == null) return;

        var primaryElement = go.GetComponent<PrimaryElement>();
        if (primaryElement == null) return;

        primaryElement.Mass = Mass;
        if (Temperature > 0f)
            primaryElement.Temperature = Temperature;
        if (addDisease && DiseaseIndex != byte.MaxValue && DiseaseCount > 0)
            primaryElement.AddDisease(DiseaseIndex, DiseaseCount, "Multiplayer Sync");
    }

    public void OnDispatched()
    {
        using var _ = Profiler.Scope();

        if (MultiplayerSession.IsHost) return;

        ProcessingIncoming = true;
        try
        {
            // A removal queued before this (fresh) spawn belonged to an older object with the same deterministic
            // NetId; only one that arrived while this spawn was parked in DeferredDrops is this object's.
            bool removedWhileParked = DeferredDrops.ResolvePendingRemoval(NetId);

            // If already registered with this NetId on client, do not spawn a duplicate.
            // Check Exists() first so brand-new spawns do not record false Registry lookup failures.
            if (NetId != 0 && NetworkIdentityRegistry.Exists(NetId) && NetworkIdentityRegistry.TryGet(NetId, out var existing) && existing != null)
            {
                // A drop is announced when the host spawns it and again from Pickupable.OnSpawn,
                // the game sets its mass and temperature in between
                if (existing.TryGetComponent<KPrefabID>(out var prefabId) && prefabId.PrefabTag.GetHashCode() == Hash)
                {
                    // Host released a living critter from a trap / cargo bay / drop-off / storage via MakeWorldActive.
                    if (existing.GetComponent<CreatureBrain>() != null || existing.HasTag(GameTags.Creature))
                    {
                        if (existing.TryGetComponent<Pickupable>(out var creaturePickup)
                            && creaturePickup.storage != null
                            && creaturePickup.storage.GetComponent<MinionIdentity>() == null)
                        {
                            creaturePickup.storage.Drop(existing.gameObject, do_disease_transfer: false);
                        }
                        if (IsActive)
                        {
                            OxySyncEntityPositionHandler.RestoreLivingCritterVisual(existing.gameObject, Position, freeWrangled: true);
                            if (existing.TryGetComponent<OxySyncEntityPositionHandler>(out var posHandler) && posHandler != null)
                                posHandler.SnapToAuthoritativePosition(Position);
                        }
                        return;
                    }
                    ApplyPrimaryData(existing.gameObject, addDisease: false);
                    // Host re-announcements (item dropped from a storage, pile that absorbed another) carry position and mass.
                    ONI_Together.Patches.World.ItemAnnouncements.ApplyToKnownItem(existing.gameObject, Position, HasElementData, Mass, Temperature);
                }
                return;
            }

            // A drop in a cell this client has not dug yet would be entombed and lost (DeferredDrops).
            if (HasElementData && DeferredDrops.DeferWhileSolid(this, Position))
                return;

            GameObject go = null;
            if (HasElementData)
            {
                Element element = null;
                if (!string.IsNullOrEmpty(PrefabName))
                    element = ElementLoader.FindElementByName(PrefabName);
                if (element == null)
                    element = ElementLoader.GetElement(new Tag(Hash));

                if (element != null && element.substance != null)
                {
                    if (element.IsLiquid)
                        go = LiquidSourceManager.Instance.CreateChunk(element.id, Mass, Temperature, DiseaseIndex, DiseaseCount, Position)?.gameObject;
                    else if (element.IsGas)
                        go = GasSourceManager.Instance.CreateChunk(element.id, Mass, Temperature, DiseaseIndex, DiseaseCount, Position)?.gameObject;
                    else
                        go = element.substance.SpawnResource(Position, Mass, Temperature, DiseaseIndex, DiseaseCount, prevent_merge: true);
                }
            }
            
            if (go == null)
            {
                GameObject prefab = null;
                string lookupName = PrefabName;
                if (!string.IsNullOrEmpty(lookupName) && lookupName.Contains("|"))
                    lookupName = lookupName.Split('|')[0];

                if (!string.IsNullOrEmpty(lookupName))
                    prefab = Assets.TryGetPrefab(new Tag(lookupName));
                if (prefab == null && Hash != 0)
                    prefab = Assets.TryGetPrefab(new Tag(Hash));

                if (prefab == null)
                {
                    DebugConsole.LogWarning($"[SpawnPrefabPacket] Prefab not found (Name: '{PrefabName}', Hash: {Hash})");
                    return;
                }

                // Client rocket interiors: if the template already spawned the interior door, adopt the host NetId onto it.
                if (prefab.GetComponent<ClustercraftInteriorDoor>() != null)
                {
                    int doorCell = Grid.PosToCell(Position);
                    if (RocketInteriorSync.TryAdoptHostDoorNetId(doorCell, NetId))
                        return;
                }

                // If this is a building prefab, it must be constructed via BuildingDef.Build to properly initialize PrimaryElement
                if (prefab.TryGetComponent<Building>(out var buildingComp) || prefab.GetComponent<BuildingComplete>() != null)
                {
                    BuildingDef def = buildingComp != null ? buildingComp.Def : Assets.GetBuildingDef(prefab.name.Replace("Complete", ""));
                    if (def != null)
                    {
                        int cell = Grid.PosToCell(Position);
                        if (Grid.IsValidCell(cell))
                        {
                            go = def.Build(cell, Orientation.Neutral, null, def.DefaultElements(), Temperature > 0 ? Temperature : 293.15f, playsound: false, GameClock.Instance.GetTime());
                        }
                    }
                }

                if (go == null)
                {
                    // If this is a duplicant prefab, instantiate using MinionStartingStats.Deliver
                    if (prefab.GetComponent<MinionIdentity>() != null || prefab.HasTag(GameTags.BaseMinion) || (PrefabName != null && PrefabName.StartsWith("Minion", StringComparison.OrdinalIgnoreCase)))
                    {
                        string personalityId = null;
                        string dupeName = null;
                        int voiceIdx = -1;

                        if (!string.IsNullOrEmpty(PrefabName) && PrefabName.Contains("|"))
                        {
                            var parts = PrefabName.Split('|');
                            if (parts.Length > 1) personalityId = parts[1];
                            if (parts.Length > 2) dupeName = parts[2];
                            if (parts.Length > 3 && int.TryParse(parts[3], out int v)) voiceIdx = v;
                        }
                        else if (!string.IsNullOrEmpty(PrefabName) && !string.Equals(PrefabName, "Minion", StringComparison.OrdinalIgnoreCase))
                        {
                            personalityId = PrefabName;
                        }

                        Personality personality = null;
                        if (!string.IsNullOrEmpty(personalityId))
                        {
                            personality = Db.Get()?.Personalities?.TryGet(personalityId);
                            if (personality == null)
                                personality = Db.Get()?.Personalities?.TryGet(new HashedString(personalityId));
                        }
                        if (personality == null && Db.Get()?.Personalities?.resources != null && Db.Get().Personalities.resources.Count > 0)
                        {
                            personality = Db.Get().Personalities.resources[0];
                        }

                        if (personality != null)
                        {
                            var stats = new MinionStartingStats(personality);
                            if (!string.IsNullOrEmpty(dupeName))
                                stats.Name = dupeName;
                            if (voiceIdx >= 0)
                                stats.voiceIdx = voiceIdx;

                            go = stats.Deliver(Position);
                        }
                        if (go == null)
                        {
                            go = Util.KInstantiate(prefab, Position);
                            go.SetActive(IsActive);
                        }

                        var netIdComp = go.AddOrGet<NetworkIdentity>();
                        netIdComp.OverrideNetId(NetId);
                    }
                    else
                    {
                        go = Util.KInstantiate(prefab, Position);
                        var netIdComp = go.AddOrGet<NetworkIdentity>();
                        netIdComp.NetId = NetId;
                        go.SetActive(IsActive);
                        netIdComp.OverrideNetId(NetId);
                        ApplyPrimaryData(go, addDisease: true);
                    }
                }
            }
            
            if (go != null)
            {
                var identity = go.AddOrGet<NetworkIdentity>();
                if (identity.NetId != NetId)
                    identity.OverrideNetId(NetId);

                if (go.GetComponent<MinionIdentity>() != null || go.HasTag(GameTags.BaseMinion))
                {
                    go.AddOrGet<OxySyncEntityPositionHandler>();
                    go.AddOrGet<AnimStateSyncer>();
                    go.AddOrGet<MinionMultiplayerInitializer>();
                }
                else if (go.GetComponent<CreatureBrain>() != null || go.HasTag(GameTags.Creature) || go.GetComponent<RemoteWorker>() != null)
                {
                    go.AddOrGet<OxySyncEntityPositionHandler>();
                    go.AddOrGet<AnimStateSyncer>();
                    go.AddOrGet<ONI_Together.Networking.OxySync.Components.VitalStatsSyncer>();
                    go.AddOrGet<CreatureMultiplayerInitializer>();
                }

                if (DebugConsole.VerboseEnabled)
                    DebugConsole.LogVerbose($"[SpawnPrefabPacket] Spawned entity '{go.name}' (NetId: {NetId}) at {Position}");
                
                // Race condition guard: ONLY for loose substance/ore ground resources, NEVER destroy living creatures / plants / minions / buildings!
                if (HasElementData || go.GetComponent<ElementChunk>() != null || go.GetComponent<SubstanceChunk>() != null)
                {
                    if (removedWhileParked)
                    {
                        if (DebugConsole.VerboseEnabled)
                            DebugConsole.LogVerbose($"[SpawnPrefabPacket] Consumed pending pickup for resource NetId {NetId}");
                        Utils.DestroyReplicatedItem(go);
                    }
                }
            }
        }
        catch (Exception ex)
        {
            DebugConsole.LogError($"[SpawnPrefabPacket] Exception spawning prefab (Name='{PrefabName}', Hash={Hash}, NetId={NetId}): {ex}");
        }
        finally
        {
            ProcessingIncoming = false;
        }
    }
}