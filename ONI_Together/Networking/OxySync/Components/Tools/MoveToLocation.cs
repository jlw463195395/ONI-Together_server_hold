using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components.Tools
{
    [SkipSaveFileSerialization]
    [FixedInterestGroup]
    public class MoveToLocationToolSyncer : NetworkBehaviour
    {
        public static bool GetTargetNetIdFromMoveToLocationTool(MoveToLocationTool tool, out int netId)
            => GetTargetInfoFromMoveToLocationTool(tool, out netId, out _, out _);

        public static bool GetTargetInfoFromMoveToLocationTool(MoveToLocationTool tool, out int netId, out int sourceCell, out int prefabHash)
        {
            netId = 0;
            sourceCell = Grid.InvalidCell;
            prefabHash = 0;
            if (tool == null || tool.gameObject == null || tool.gameObject.IsNullOrDestroyed())
            {
                DebugConsole.LogWarning("[MoveToLocationToolSyncer] MoveToLocationTool instance is null or destroyed.");
                return false;
            }

            var go = tool.targetNavigator?.gameObject ?? tool.targetMovable?.gameObject;
            if (go != null)
            {
                var identity = go.GetNetIdentity();
                if (identity != null && identity.NetId != 0)
                {
                    netId = identity.NetId;
                    sourceCell = Grid.PosToCell(go);
                    if (go.TryGetComponent<KPrefabID>(out var kpid) && kpid != null)
                        prefabHash = kpid.PrefabTag.GetHashCode();
                    return true;
                }
            }

            return false;
        }

        private static int FindFallbackMovableAtCell(int sourceCell, int prefabHash)
        {
            if (prefabHash == 0 || !Grid.IsValidCell(sourceCell))
                return 0;
            var pickupableGo = Grid.Objects[sourceCell, (int)ObjectLayer.Pickupables];
            if (pickupableGo == null || !pickupableGo.TryGetComponent<Pickupable>(out var pickupable))
                return 0;
            var item = pickupable.objectLayerListItem;
            int guard = 0;
            while (item != null && guard++ < 4096)
            {
                var itemGo = item.gameObject;
                item = item.nextItem;
                if (itemGo == null || itemGo.GetComponent<MinionIdentity>() != null || itemGo.GetComponent<CreatureBrain>() != null)
                    continue;
                if (itemGo.GetComponent<Movable>() == null)
                    continue;
                if (!itemGo.TryGetComponent<KPrefabID>(out var kpid) || kpid == null || kpid.PrefabTag.GetHashCode() != prefabHash)
                    continue;
                var id = itemGo.GetNetIdentity();
                if (id != null && id.NetId != 0)
                    return id.NetId;
            }
            return 0;
        }

        internal enum MoveTargetKind
        {
            None,
            Navigator,
            Movable,
        }

        /// <summary>
        /// Mirrors MoveToLocationTool.SetMoveToLocation: a Navigator only takes the move when it owns
        /// a MoveToLocationMonitor (duplicants, fetch drones). Capturable critters have both Navigator
        /// and Movable without a MoveToLocationMonitor, so they must fall through to Movable.
        /// </summary>
        internal static MoveTargetKind ResolveMoveTargetKind(Navigator navigator, Movable movable, out MoveToLocationMonitor.Instance moveMonitor)
        {
            moveMonitor = null;
            if (navigator != null)
            {
                moveMonitor = navigator.GetSMI<MoveToLocationMonitor.Instance>();
                if (moveMonitor != null)
                    return MoveTargetKind.Navigator;
            }

            if (movable != null)
                return MoveTargetKind.Movable;

            return MoveTargetKind.None;
        }

        private bool MoveToLocation(int targetNetId, int targetCell)
        {
            DebugConsole.Log($"[MoveToLocationToolSyncer] RpcMoveToLocation sync to move targetNetId {targetNetId} to cell {targetCell}");
            if (NetworkIdentityRegistry.TryGet(targetNetId, out var go) && go != null)
			{
                go.TryGetComponent(out Navigator nav);
                go.TryGetComponent(out Movable movable);

                switch (ResolveMoveTargetKind(nav, movable, out var moveMonitor))
                {
                    case MoveTargetKind.Navigator:
                        moveMonitor?.MoveToLocation(targetCell);
                        DebugConsole.Log($"[MoveToLocationToolSyncer] Navigator with NetId {targetNetId} moved to {targetCell}");
                        return true;

                    case MoveTargetKind.Movable:
                        if (!Grid.IsValidCell(targetCell))
                        {
                            DebugConsole.LogWarning($"[MoveToLocationToolSyncer] Ignoring MoveToLocation for NetId {targetNetId}: invalid targetCell {targetCell}");
                            return false;
                        }
                        try
                        {
                            // Guard against stale/destroyed StorageProxy causing Movable.ClearStorageProxy() NRE during MoveToLocation.
                            if (movable.StorageProxy != null && movable.StorageProxy.gameObject == null)
                                movable.ClearMove();
                            movable.MoveToLocation(targetCell);
                        }
                        catch (System.NullReferenceException ex)
                        {
                            DebugConsole.LogWarning($"[MoveToLocationToolSyncer] Movable.MoveToLocation({targetCell}) NRE on NetId {targetNetId} (stale storage proxy): {ex.Message}");
                            return false;
                        }
                        // Eagerly register deterministic NetId on the spawned MovePickupablePlacer so side-panel
                        // priority changes (including Yellow Alert !!) resolve immediately on both host and clients.
                        var placer = Grid.Objects[targetCell, (int)ObjectLayer.MovePlacer];
                        placer?.GetNetIdentity();
                        DebugConsole.Log($"[MoveToLocationToolSyncer] Movable with NetId {targetNetId} moved to {targetCell}");
                        return true;
                }
            }

            DebugConsole.LogWarning($"[MoveToLocationToolSyncer] No MoveToLocationMonitor/Movable found on entity with NetId {targetNetId}");
            return false;
        }

        public static MoveToLocationToolSyncer Instance { get; private set; }

        private readonly HashSet<(int TargetNetId, int TargetCell)> moveToAuthorization = [];

        public override void OnSpawn()
        {
            // Set NetId and InterestGroup BEFORE base.OnSpawn() so OxySyncManager registers
            // this behaviour under the deterministic NetId instead of 0.
            NetId = Shared.Helpers.DeterministicHash.Hash32(nameof(MoveToLocationToolSyncer));
            InterestGroup = -1;
            base.OnSpawn();
            Instance = this;
        }

        public override void OnCleanUp()
        {
            if (Instance == this)
                Instance = null;
            base.OnCleanUp();
        }

        public static void RegisterNetId(GameObject parent = null) {
            var root = parent == null ? Game.Instance.gameObject : parent;
            if (Instance == null)
            {
                DebugConsole.Log("[MoveToLocationToolSyncer] Initializing MoveToLocationToolSyncer instance.");
                var syncerRoot = new GameObject("MoveToLocationToolSyncer");
                syncerRoot.transform.SetParent(root.transform);
                Instance = syncerRoot.AddComponent<MoveToLocationToolSyncer>();
            }

            Instance.moveToAuthorization.Clear();
            Instance.NetId = Shared.Helpers.DeterministicHash.Hash32(nameof(MoveToLocationToolSyncer));
        }

        public static bool IsAuthorized(int targetNetId, int targetCell)
        {
            var syncer = Instance;
            if (syncer == null)
            {
                return false;
            }

            return syncer.moveToAuthorization.Contains((targetNetId, targetCell));
        }

        public static void UnAuthorize(int targetNetId, int targetCell)
        {
            Instance?.moveToAuthorization.Remove((targetNetId, targetCell));
        }

        public static void RequestCallMoveToLocation(int targetNetId, int targetCell, int sourceCell = -1, int prefabHash = 0)
        {
            var syncer = Instance;
            if (syncer == null)
            {
                DebugConsole.LogWarning($"[MoveToLocationToolSyncer] Skip sync for MoveTo Tool syncer missing. IsHostInSession={MultiplayerSession.IsHostInSession}, SyncerNull={syncer == null}");
                return;
            }

            try
            {
                DebugConsole.Log($"[MoveToLocationToolSyncer] Sync MoveTo Tool with targetNetId {targetNetId} to cell {targetCell}");
                if (MultiplayerSession.IsHostInSession)
                    syncer.CallCommand(nameof(CmdClientMoveToLocation), targetNetId, targetCell);
                else
                    syncer.CallCommand(nameof(CmdHostMoveToLocation), targetNetId, targetCell, sourceCell, prefabHash);
            }
            catch (System.Exception ex)
            {
                DebugConsole.LogWarning($"[MoveToLocationToolSyncer] Failed to request moving targetNetId {targetNetId} to cell {targetCell}. Error: {ex}");
            }
        }

        [Command]
        private void CmdClientMoveToLocation(int targetNetId, int targetCell)
        {
            CallClientRpc(nameof(RpcMoveToLocation), targetNetId, targetCell);
        }

        [Command]
        private void CmdHostMoveToLocation(int targetNetId, int targetCell, int sourceCell, int prefabHash)
        {
            if (MoveToLocation(targetNetId, targetCell))
            {
                // MoveToLocation would not trigger the MoveToLocationTool.SetMoveToLocation Prefix. Directly call to sync
                CallClientRpc(nameof(RpcMoveToLocation), targetNetId, targetCell);
                return;
            }

            // Protocol 24: if the client clicked a pickupable whose NetId was merged/replaced on the host,
            // fall back to a matching prefab stack at sourceCell so the move still succeeds and stale phantoms clear.
            int fallbackNetId = FindFallbackMovableAtCell(sourceCell, prefabHash);
            if (fallbackNetId != 0 && MoveToLocation(fallbackNetId, targetCell))
            {
                DebugConsole.Log($"[MoveToLocationToolSyncer] Resolved stale NetId {targetNetId} at cell {sourceCell} -> host NetId {fallbackNetId}");
                CallClientRpc(nameof(RpcMoveToLocation), fallbackNetId, targetCell);
                if (fallbackNetId != targetNetId)
                    CallClientRpc(nameof(RpcRemoveStaleMovable), targetNetId);
                return;
            }

            // Target is genuinely absent on host: remove any stale client-only ground pickupable phantom.
            if (prefabHash != 0)
                CallClientRpc(nameof(RpcRemoveStaleMovable), targetNetId);
        }

        [ClientRpc]
        private void RpcMoveToLocation(int targetNetId, int targetCell)
        {
            MoveToLocation(targetNetId, targetCell);
        }

        [ClientRpc]
        private void RpcRemoveStaleMovable(int staleNetId)
        {
            if (!MultiplayerSession.IsClient || staleNetId == 0)
                return;
            if (!NetworkIdentityRegistry.TryGet(staleNetId, out var go) || go == null)
                return;
            if (go.GetComponent<Movable>() == null || go.GetComponent<MinionIdentity>() != null || go.GetComponent<CreatureBrain>() != null)
                return;
            DebugConsole.Log($"[MoveToLocationToolSyncer] Removing stale client-only movable phantom NetId={staleNetId} ({go.name})");
            bool prevApplying = GroundItemPickedUpPacket.IsApplying;
            GroundItemPickedUpPacket.IsApplying = true;
            try
            {
                Util.KDestroyGameObject(go);
            }
            finally
            {
                GroundItemPickedUpPacket.IsApplying = prevApplying;
            }
        }
    }
}
