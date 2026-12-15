using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Profiling;
using System.Collections;
using Shared.Helpers;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    public enum PlantLifecycleOperation : byte
    {
        Spawn = 0,
        Remove = 1,
    }

    public struct PlantData
    {
        public int PlantNetId;
        public int ReceptacleNetId;
        public int Cell;
        public string PlantPrefabTag;
        public float Maturity;
        public bool IsWilting;
        public bool IsHarvestReady;
        public bool IsWild;
    }

    [SkipSaveFileSerialization]
    [FixedInterestGroup]
    public class PlantLifecycleSyncer : NetworkBehaviour
    {
        public static PlantLifecycleSyncer Instance { get; private set; }

        public static bool IsApplyingState = false;

        private const double LIVE_EVENT_DELAY = 2.0;

        private bool _initialized;
        private double _initializationTime;

        public static bool CanBroadcast =>
            Instance != null &&
            Instance._initialized &&
            Shared.Time.MonotonicClock.Seconds - Instance._initializationTime >= LIVE_EVENT_DELAY &&
            MultiplayerSession.InActiveSession &&
            MultiplayerSession.IsHost &&
            MultiplayerSession.HasRemotePlayers &&
            !GameServerHardSync.IsHardSyncInProgress;

        public override void OnSpawn()
        {
            // Set NetId and InterestGroup BEFORE base.OnSpawn() so OxySyncManager registers
            // this behaviour under a non-zero deterministic NetId (BehaviourLookupIndex rejects 0).
            NetId = Shared.Helpers.DeterministicHash.Hash32(nameof(PlantLifecycleSyncer));
            InterestGroup = -1;
            base.OnSpawn();
            Instance = this;
            _initializationTime = Shared.Time.MonotonicClock.Seconds;
            _initialized = true;
        }

        public static void RegisterNetId(GameObject parent = null)
        {
            var root = parent == null ? Game.Instance.gameObject : parent;
            if (Instance == null)
            {
                var syncerRoot = new GameObject("PlantLifecycleSyncer");
                syncerRoot.transform.SetParent(root.transform);
                Instance = syncerRoot.AddComponent<PlantLifecycleSyncer>();
            }
            Instance.NetId = Shared.Helpers.DeterministicHash.Hash32(nameof(PlantLifecycleSyncer));
            Instance.InterestGroup = -1;
        }

        public override void OnCleanUp()
        {
            if (Instance == this)
                Instance = null;

            base.OnCleanUp();
        }

        public void BroadcastSpawn(Growing growing, SingleEntityReceptacle receptacleOverride = null)
        {
            BroadcastSpawn(growing != null ? growing.gameObject : null, receptacleOverride);
        }

        public void BroadcastSpawn(GameObject plantGo, SingleEntityReceptacle receptacleOverride = null)
        {
            using var _ = Profiler.Scope();

            if (!CanBroadcast || plantGo == null)
                return;

            // A branch lives with its trunk: report trunk and slot, never a stand-alone plant (PlantBranchSync).
            if (receptacleOverride == null && PlantBranchSync.IsBranch(plantGo))
            {
                if (PlantBranchSync.TryDescribe(plantGo, out var branch))
                    CallClientRpc(nameof(RpcSpawnBranch), branch.BranchNetId, branch.TrunkNetId, branch.TrunkCell, branch.BranchCell,
                        branch.Slot, branch.Prefab ?? string.Empty, branch.Maturity);
                return;
            }

            if (!TryBuildPlantData(plantGo, out var data, receptacleOverride))
                return;

            CallClientRpc(nameof(RpcSpawnPlant),
                data.PlantNetId, data.ReceptacleNetId, data.Cell,
                data.PlantPrefabTag ?? string.Empty,
                data.Maturity, data.IsWilting, data.IsHarvestReady, data.IsWild);
        }

        public void BroadcastRemove(Growing growing)
        {
            BroadcastRemove(growing != null ? growing.gameObject : null);
        }

        public void BroadcastRemove(GameObject plantGo)
        {
            using var _ = Profiler.Scope();

            if (!CanBroadcast || plantGo == null)
                return;

            // By NetId or by trunk and slot: the generic removal falls back to the receptacle's occupant, which for the
            // branch of a planted tree is the trunk.
            if (PlantBranchSync.IsBranch(plantGo))
            {
                if (PlantBranchSync.TryDescribe(plantGo, out var branch))
                    CallClientRpc(nameof(RpcRemoveBranch), branch.BranchNetId, branch.TrunkNetId, branch.TrunkCell, branch.BranchCell,
                        branch.Slot, branch.Prefab ?? string.Empty);
                return;
            }

            if (!TryBuildPlantData(plantGo, out var data))
                return;

            CallClientRpc(nameof(RpcRemovePlant),
                data.PlantNetId, data.ReceptacleNetId, data.Cell,
                data.PlantPrefabTag ?? string.Empty,
                data.Maturity, data.IsWilting, data.IsHarvestReady, data.IsWild);
        }

        [ClientRpc(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private void RpcSpawnPlant(int plantNetId, int receptacleNetId, int cell,
            string plantPrefabTag, float maturity, bool isWilting, bool isHarvestReady, bool isWild)
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsHost || Grid.WidthInCells == 0)
                return;

            var data = new PlantData
            {
                PlantNetId = plantNetId,
                ReceptacleNetId = receptacleNetId,
                Cell = cell,
                PlantPrefabTag = plantPrefabTag,
                Maturity = maturity,
                IsWilting = isWilting,
                IsHarvestReady = isHarvestReady,
                IsWild = isWild
            };

            if (HandleSpawnPlant(data))
                return;

            if (Game.Instance != null)
                Game.Instance.StartCoroutine(RetrySpawnPlant(data));
        }

        [ClientRpc(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private void RpcRemovePlant(int plantNetId, int receptacleNetId, int cell,
            string plantPrefabTag, float maturity, bool isWilting, bool isHarvestReady, bool isWild)
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsHost || Grid.WidthInCells == 0)
                return;

            var data = new PlantData
            {
                PlantNetId = plantNetId,
                ReceptacleNetId = receptacleNetId,
                Cell = cell,
                PlantPrefabTag = plantPrefabTag,
                Maturity = maturity,
                IsWilting = isWilting,
                IsHarvestReady = isHarvestReady,
                IsWild = isWild
            };

            if (HandleRemovePlant(data))
                return;

            if (Game.Instance != null)
                Game.Instance.StartCoroutine(RetryRemovePlant(data));
        }

        /// <summary>A branch the host's trunk grew in <paramref name="slot"/> (see PlantBranchSync).</summary>
        [ClientRpc(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private void RpcSpawnBranch(int branchNetId, int trunkNetId, int trunkCell, int branchCell, int slot, string branchPrefab, float maturity)
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsHost || Grid.WidthInCells == 0)
                return;

            var data = new PlantBranchSync.BranchData
            {
                BranchNetId = branchNetId,
                TrunkNetId = trunkNetId,
                TrunkCell = trunkCell,
                BranchCell = branchCell,
                Slot = slot,
                Prefab = branchPrefab,
                Maturity = maturity,
            };
            bool retry;
            try
            {
                IsApplyingState = true;
                if (PlantBranchSync.TrySpawn(data, 0, out retry))
                    return;
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogError($"[PlantBranch] Error growing {data}: {ex}");
                return;
            }
            finally
            {
                IsApplyingState = false;
            }
            if (retry && Game.Instance != null)
                Game.Instance.StartCoroutine(PlantBranchSync.RetrySpawn(data));
        }

        [ClientRpc(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private void RpcRemoveBranch(int branchNetId, int trunkNetId, int trunkCell, int branchCell, int slot, string branchPrefab)
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsHost || Grid.WidthInCells == 0)
                return;

            var data = new PlantBranchSync.BranchData
            {
                BranchNetId = branchNetId,
                TrunkNetId = trunkNetId,
                TrunkCell = trunkCell,
                BranchCell = branchCell,
                Slot = slot,
                Prefab = branchPrefab,
            };
            try
            {
                IsApplyingState = true;
                PlantBranchSync.Remove(data);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogError($"[PlantBranch] Error removing {data}: {ex}");
            }
            finally
            {
                IsApplyingState = false;
            }
        }

        private static IEnumerator RetrySpawnPlant(PlantData data)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                yield return null;

                if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
                    yield break;

                if (HandleSpawnPlant(data))
                    yield break;
            }

            DebugConsole.LogWarning($"[PlantLifecycle] Failed to spawn plant '{data.PlantPrefabTag}' at cell {data.Cell}");
        }

        private static IEnumerator RetryRemovePlant(PlantData data)
        {
            for (int attempt = 0; attempt < 10; attempt++)
            {
                yield return null;

                if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
                    yield break;

                if (HandleRemovePlant(data))
                    yield break;
            }

            DebugConsole.Log($"[PlantLifecycle] Plant '{data.PlantPrefabTag}' at cell {data.Cell} already absent on client");
        }

        private static bool HandleSpawnPlant(PlantData data)
        {
            using var _ = Profiler.Scope();

            bool prevApplyingConfig = ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket;
            try
            {
                IsApplyingState = true;
                ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket = true;
                return SpawnOrUpdatePlant(data);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogError($"[PlantLifecycle] Error spawning plant at cell {data.Cell}: {ex.Message}");
                return false;
            }
            finally
            {
                IsApplyingState = false;
                ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket = prevApplyingConfig;
            }
        }

        private static bool HandleRemovePlant(PlantData data)
        {
            using var _ = Profiler.Scope();

            bool prevApplyingConfig = ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket;
            try
            {
                IsApplyingState = true;
                ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket = true;
                return RemovePlant(data);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogError($"[PlantLifecycle] Error removing plant at cell {data.Cell}: {ex.Message}");
                return false;
            }
            finally
            {
                IsApplyingState = false;
                ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket = prevApplyingConfig;
            }
        }

        /// <summary>
        /// True for any live plant prefab, including ColdBreather (Wheezewort), which is the only ONI plant that
        /// skips EntityTemplates.ExtendEntityToBasicPlant and therefore has ReceptacleMonitor without Growing or GameTags.Plant.
        /// </summary>
        internal static bool IsPlantObject(GameObject go)
        {
            if (go == null)
                return false;
            if (go.GetComponent<Growing>() != null || go.GetComponent<ReceptacleMonitor>() != null)
                return true;
            return go.TryGetComponent<KPrefabID>(out var kpid) && kpid != null && kpid.HasTag(GameTags.Plant);
        }

        public static bool TryBuildPlantData(Growing growing, out PlantData data, SingleEntityReceptacle receptacleOverride = null)
        {
            return TryBuildPlantData(growing != null ? growing.gameObject : null, out data, receptacleOverride);
        }

        public static bool TryBuildPlantData(GameObject plantGo, out PlantData data, SingleEntityReceptacle receptacleOverride = null)
        {
            using var _ = Profiler.Scope();

            data = default;

            if (plantGo == null)
                return false;

            int cell = Grid.PosToCell(plantGo);
            if (!Grid.IsValidCell(cell))
                return false;

            if (!plantGo.TryGetComponent<KPrefabID>(out var kpid) || kpid == null)
                return false;

            int plantNetId = EnsureIdentity(plantGo, 0);
            int receptacleNetId = 0;
            Growing growing = plantGo.GetComponent<Growing>();
            bool isWild = growing != null ? growing.IsWildPlanted() : true;

            var receptacle = receptacleOverride;
            if (receptacle == null)
            {
                TryGetReceptacle(plantGo, out receptacle);
            }

            if (receptacle != null && receptacle.gameObject != null)
            {
                receptacleNetId = EnsureIdentity(receptacle.gameObject, 0);
                isWild = false;
            }

            bool isWilting = false;
            if (plantGo.TryGetComponent<WiltCondition>(out var wiltCondition) && wiltCondition != null)
            {
                isWilting = wiltCondition.IsWilting();
            }

            bool isHarvestReady = false;
            if (plantGo.TryGetComponent<HarvestDesignatable>(out var harvestDesignatable) && harvestDesignatable != null)
            {
                isHarvestReady = harvestDesignatable.CanBeHarvested();
            }

            data = new PlantData
            {
                PlantNetId = plantNetId,
                ReceptacleNetId = receptacleNetId,
                Cell = cell,
                PlantPrefabTag = kpid.PrefabTag.Name,
                Maturity = growing != null ? growing.PercentGrown() : 0f,
                IsWilting = isWilting,
                IsHarvestReady = isHarvestReady,
                IsWild = isWild
            };
            return true;
        }

        private static bool SpawnOrUpdatePlant(PlantData data)
        {
            using var _ = Profiler.Scope();

            if (!Grid.IsValidCell(data.Cell) || string.IsNullOrEmpty(data.PlantPrefabTag))
                return false;

            if (TryFindLocalPlant(data, out var existingPlant))
            {
                ApplyPlantState(existingPlant, data);
                return true;
            }

            var receptacle = ResolveReceptacle(data);
            if (receptacle != null && receptacle.Occupant != null)
            {
                if (MatchesPlant(receptacle.Occupant, data))
                {
                    ApplyPlantState(receptacle.Occupant, data);
                    return true;
                }

                Util.KDestroyGameObject(receptacle.Occupant);
            }

            var prefab = Assets.GetPrefab(new Tag(data.PlantPrefabTag));
            if (prefab == null)
            {
                DebugConsole.LogWarning($"[PlantLifecycle] Could not find prefab for plant '{data.PlantPrefabTag}'");
                return false;
            }

            Vector3 pos = Grid.CellToPosCBC(data.Cell, Grid.SceneLayer.BuildingFront);
            GameObject plantGo = Util.KInstantiate(prefab, pos);
            if (plantGo == null)
                return false;

            // Pre-assign host NetId BEFORE SetActive(true) so OnSpawn / Growing_OnSpawn_OxySync_Patch
            // immediately registers under the authoritative host NetId instead of a temporary deterministic hash.
            if (data.PlantNetId != 0)
                plantGo.AddOrGet<NetworkIdentity>().NetId = data.PlantNetId;

            plantGo.SetActive(true);
            EnsureIdentity(plantGo, data.PlantNetId);

            if (receptacle is PlantablePlot plot)
            {
                plot.ReplacePlant(plantGo, true);

                if (plantGo.TryGetComponent<ReceptacleMonitor>(out var rm) && rm != null)
                {
                    rm.SetReceptacle(plot);
                }
            }
            else if (receptacle != null)
            {
                receptacle.CancelActiveRequest();
                receptacle.ForceDeposit(plantGo);
            }

            ApplyPlantState(plantGo, data);

            DebugConsole.Log(receptacle != null
                ? $"[PlantLifecycle] Spawned planted plant '{data.PlantPrefabTag}' at cell {data.Cell} for receptacle {data.ReceptacleNetId}"
                : $"[PlantLifecycle] Spawned wild plant '{data.PlantPrefabTag}' at cell {data.Cell}");

            return true;
        }

        private static bool RemovePlant(PlantData data)
        {
            using var _ = Profiler.Scope();

            if (TryFindLocalPlant(data, out var plantGo) && plantGo != null)
            {
                Util.KDestroyGameObject(plantGo);
                DebugConsole.Log($"[PlantLifecycle] Removed plant '{data.PlantPrefabTag}' at cell {data.Cell}");
                return true;
            }

            var receptacle = ResolveReceptacle(data);
            if (receptacle?.Occupant != null && MatchesPlant(receptacle.Occupant, data))
            {
                Util.KDestroyGameObject(receptacle.Occupant);
                DebugConsole.Log($"[PlantLifecycle] Removed receptacle occupant for plant '{data.PlantPrefabTag}' at cell {data.Cell}");
                return true;
            }

            return false;
        }

        private static bool MatchesPlant(GameObject candidate, PlantData data)
        {
            if (candidate == null)
                return false;

            if (data.PlantNetId != 0 && GetExistingIdentityId(candidate) == data.PlantNetId)
                return true;

            return !string.IsNullOrEmpty(data.PlantPrefabTag) &&
                candidate.TryGetComponent<KPrefabID>(out var kpid) &&
                kpid != null &&
                string.Equals(kpid.PrefabTag.Name, data.PlantPrefabTag);
        }

        private static bool TryFindLocalPlant(PlantData data, out GameObject plantGo)
        {
            using var _ = Profiler.Scope();

            plantGo = null;

            if (data.PlantNetId != 0 && NetworkIdentityRegistry.TryGetGameObject(data.PlantNetId, out var byId) && byId != null)
            {
                plantGo = byId;
                return true;
            }

            if (data.ReceptacleNetId != 0 &&
                NetworkIdentityRegistry.TryGet(data.ReceptacleNetId, out var receptacleIdentity) &&
                receptacleIdentity != null &&
                receptacleIdentity.gameObject.TryGetComponent<SingleEntityReceptacle>(out var receptacle) &&
                receptacle.Occupant != null &&
                MatchesPlant(receptacle.Occupant, data))
            {
                plantGo = receptacle.Occupant;
                return true;
            }

            if (data.ReceptacleNetId == 0 && Grid.IsValidCell(data.Cell))
            {
                ObjectLayer[] plantLayers = { ObjectLayer.Plants, ObjectLayer.Building };
                foreach (var layer in plantLayers)
                {
                    var obj = Grid.Objects[data.Cell, (int)layer];
                    if (obj != null && MatchesPlant(obj, data) && IsPlantObject(obj))
                    {
                        plantGo = obj;
                        return true;
                    }
                }
            }

            return false;
        }

        private static SingleEntityReceptacle ResolveReceptacle(PlantData data)
        {
            using var _ = Profiler.Scope();

            if (data.ReceptacleNetId != 0 &&
                NetworkIdentityRegistry.TryGet(data.ReceptacleNetId, out var receptacleIdentity) &&
                receptacleIdentity != null &&
                receptacleIdentity.gameObject.TryGetComponent<SingleEntityReceptacle>(out var byId))
            {
                return byId;
            }

            if (!Grid.IsValidCell(data.Cell))
                return null;

            ObjectLayer[] layersToCheck =
            {
                ObjectLayer.Building,
                ObjectLayer.FoundationTile,
                ObjectLayer.Plants,
                ObjectLayer.AttachableBuilding,
            };

            foreach (var layer in layersToCheck)
            {
                var obj = Grid.Objects[data.Cell, (int)layer];
                if (obj != null && obj.TryGetComponent<SingleEntityReceptacle>(out var receptacle))
                    return receptacle;
            }

            return null;
        }

        private static bool TryGetReceptacle(GameObject plantGo, out SingleEntityReceptacle receptacle)
        {
            using var _ = Profiler.Scope();

            receptacle = null;
            if (plantGo == null)
                return false;

            if (plantGo.TryGetComponent<ReceptacleMonitor>(out var rm) && rm != null)
            {
                receptacle = rm.GetReceptacle();
                if (receptacle != null)
                    return true;
            }

            receptacle = plantGo.GetComponentInParent<SingleEntityReceptacle>();
            return receptacle != null;
        }

        private static int EnsureIdentity(GameObject go, int targetNetId)
        {
            using var _ = Profiler.Scope();

            if (go == null)
                return 0;

            if (targetNetId != 0)
                return NetIdentityHelper.OverrideNetId(go, targetNetId);

            return NetIdentityHelper.AddOrGetNetId(go, 0);
        }

        private static int GetExistingIdentityId(GameObject go)
        {
            using var _ = Profiler.Scope();

            if (go == null || !go.TryGetComponent<NetworkIdentity>(out var identity) || identity == null)
                return 0;

            return identity.NetId;
        }

        private static void ApplyPlantState(GameObject plantGo, PlantData data)
        {
            using var _ = Profiler.Scope();

            if (plantGo == null)
                return;

            try
            {
                EnsureIdentity(plantGo, data.PlantNetId);

                if (plantGo.TryGetComponent<Growing>(out var growing) && growing != null)
                {
                    float currentMaturity = growing.PercentGrown();
                    if (Mathf.Abs(currentMaturity - data.Maturity) > 0.001f)
                    {
                        growing.OverrideMaturityLevel(data.Maturity);
                    }
                }

                if (!data.IsWild && TryGetReceptacle(plantGo, out var receptacle) && receptacle is PlantablePlot plot)
                {
                    if (plantGo.TryGetComponent<ReceptacleMonitor>(out var rm) && rm != null)
                    {
                        rm.SetReceptacle(plot);
                    }
                }

                if (plantGo.TryGetComponent<WiltCondition>(out var wiltCondition) && wiltCondition != null)
                {
                    if (data.IsWilting && !wiltCondition.IsWilting())
                    {
                        wiltCondition.DoWilt();
                    }
                    else if (!data.IsWilting && wiltCondition.IsWilting())
                    {
                        wiltCondition.DoRecover();
                    }
                }

                if (plantGo.TryGetComponent<KBatchedAnimController>(out var kbac) && kbac != null)
                {
                    kbac.SetVisiblity(true);
                    kbac.forceRebuild = true;
                }
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogError($"[PlantLifecycle] Error applying plant state at cell {data.Cell}: {ex.Message}");
            }
        }
    }
}
