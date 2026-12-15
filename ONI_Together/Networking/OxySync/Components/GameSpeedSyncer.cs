using System.Collections.Generic;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Patches;
using ONI_Together.ServerMode;
using ONI_Together.SharedUniverse;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    [SkipSaveFileSerialization]
    [FixedInterestGroup]
    public class GameSpeedSyncer : NetworkBehaviour
    {
        public enum SpeedState
        {
            Paused = -1,
            Normal = 0,
            Double = 1,
            Triple = 2
        }

        public static GameSpeedSyncer? Instance { get; private set; }

        public static SpeedGovernanceModel Governance { get; } = new SpeedGovernanceModel();

        public static SpeedGovernanceDecision LastDecision { get; private set; }

        private static readonly Dictionary<ulong, double> LastClampNoticeByPeer = new Dictionary<ulong, double>();
        private const double ClampNoticeCooldownSeconds = 5.0;

        private SpeedState _currentState;
        private double _lastForceSyncTime;
        private int _lastPlayerCount;
        private const double FORCE_SYNC_INTERVAL = 2.0;

        public static void ResetGovernance()
        {
            Governance.Reset();
            LastClampNoticeByPeer.Clear();
            var cfg = DedicatedServerConfig.Current;
            Governance.Policy = cfg.ResolvedSpeedPolicy;
            Governance.LockedSpeed = cfg.LockedSpeed;
            LastDecision = default;
        }

        public static void OnPlayerDisconnected(string playerKey)
        {
            if (string.IsNullOrEmpty(playerKey))
                return;
            Governance.RemovePlayer(playerKey);
            if (MultiplayerSession.IsDedicatedServer && MultiplayerSession.IsHostInSession)
                ReevaluateDedicatedSpeed();
        }

        /// <summary>
        /// Seeds an unvoted newcomer's desired speed to the current live effective speed when other teammates
        /// are already running at 2x/3x, so joining or unpausing never drags teammates down to 1x unexpectedly.
        /// </summary>
        public static void SeedNewPlayerSpeedIfUnset(ulong clientId)
        {
            if (!MultiplayerSession.IsDedicatedServer || !MultiplayerSession.IsHostInSession)
                return;
            if (!PlayerIdentityService.TryGetPlayerKey(clientId, out string key) || string.IsNullOrEmpty(key))
                return;
            if (!JoinReplayManager.HasOtherActiveRunningPlayers(clientId))
                return;
            var screen = SpeedControlScreen.Instance;
            int currentSpeed = screen != null ? screen.GetSpeed() : LastDecision.EffectiveSpeed;
            if (currentSpeed > SpeedGovernanceModel.MinSpeed)
                Governance.SeedDesiredSpeedIfUnset(key, currentSpeed);
        }

        public static SpeedGovernanceDecision ReevaluateDedicatedSpeed(
            ulong notifyRequesterPeerId = 0,
            int? requestedSpeed = null,
            bool forceBroadcast = false,
            bool allowUnpauseGlobal = false)
        {
            var cfg = DedicatedServerConfig.Current;
            Governance.Policy = cfg.ResolvedSpeedPolicy;
            Governance.LockedSpeed = cfg.LockedSpeed;

            int previousEffectiveSpeed = LastDecision.EffectiveSpeed;
            bool hadPreviousDecision = LastDecision.ActiveVoterCount > 0 || LastDecision.IsOpOverride;

            var voters = BuildOnlineVoters();
            var decision = Governance.Evaluate(voters);
            LastDecision = decision;

            if (!MultiplayerSession.IsDedicatedServer || !MultiplayerSession.IsHostInSession)
                return decision;

            var screen = SpeedControlScreen.Instance;
            var inst = Instance;
            bool speedChanged = false;
            if (screen != null && screen.IsPaused && allowUnpauseGlobal)
            {
                SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
                try
                {
                    int guard = 0;
                    while (screen.IsPaused && guard++ < DedicatedTimelinePolicy.MaxDrainUnpauseSteps)
                        screen.Unpause(false);
                }
                finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
                forceBroadcast = true;
            }

            if (screen != null && !screen.IsPaused)
            {
                int currentSpeed = screen.GetSpeed();
                speedChanged = currentSpeed != decision.EffectiveSpeed;
                bool stateWasPaused = inst != null && inst._currentState == SpeedState.Paused;
                if (speedChanged || notifyRequesterPeerId != 0 || forceBroadcast || stateWasPaused)
                {
                    if (inst != null)
                        inst.ApplyAndBroadcast((SpeedState)decision.EffectiveSpeed);
                    else
                    {
                        SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
                        try { screen.SetSpeed(decision.EffectiveSpeed); }
                        finally { SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false; }
                    }
                }
            }

            if (notifyRequesterPeerId != 0 && requestedSpeed.HasValue && requestedSpeed.Value > decision.EffectiveSpeed)
            {
                SendThrottledClampNotice(notifyRequesterPeerId, requestedSpeed.Value, decision);
            }
            else if (notifyRequesterPeerId == 0 && decision.WasClamped && (speedChanged || (hadPreviousDecision && decision.EffectiveSpeed < previousEffectiveSpeed)))
            {
                NotifyClampedOnlineVoters(decision);
            }

            return decision;
        }

        private static void NotifyClampedOnlineVoters(SpeedGovernanceDecision decision)
        {
            ulong hostId = MultiplayerSession.HostUserID;
            foreach (var kv in MultiplayerSession.ConnectedPlayers)
            {
                ulong id = kv.Key;
                var player = kv.Value;
                if (id == hostId || player == null || player.Connection == null || player.readyState != States.ClientReadyState.Ready)
                    continue;
                if (!PlayerIdentityService.TryGetPlayerKey(id, out string key) || string.IsNullOrEmpty(key))
                    continue;
                if (!string.IsNullOrEmpty(decision.LimitingPlayerKey) && string.Equals(key, decision.LimitingPlayerKey, System.StringComparison.Ordinal))
                    continue;
                if (Governance.TryGetPlayerDesiredSpeed(key, out int desired) && desired > decision.EffectiveSpeed)
                    SendThrottledClampNotice(id, desired, decision);
            }
        }

        private static List<SpeedVoter> BuildOnlineVoters()
        {
            var voters = new List<SpeedVoter>();
            ulong hostId = MultiplayerSession.HostUserID;
            var timeline = WorldTimelineState.Instance;
            bool perWorld = WorldTimelineService.IsPerWorldPauseActive && timeline != null;

            foreach (var kv in MultiplayerSession.ConnectedPlayers)
            {
                ulong id = kv.Key;
                var player = kv.Value;
                if (id == hostId || player == null || player.Connection == null)
                    continue;
                if (player.readyState != States.ClientReadyState.Ready)
                    continue;
                if (!PlayerIdentityService.TryGetPlayerKey(id, out string key) || string.IsNullOrEmpty(key))
                    continue;

                string name = !string.IsNullOrWhiteSpace(player.PlayerName) ? player.PlayerName : PerPlayerOwnership.NameOf(key);
                var owned = WorldTimelineService.GetOwnedWorldIds(key);
                bool hasAnyOwned = owned.Count > 0;
                bool hasRunningOwned = false;
                if (hasAnyOwned)
                {
                    if (!perWorld)
                    {
                        hasRunningOwned = true;
                    }
                    else
                    {
                        for (int i = 0; i < owned.Count; i++)
                        {
                            if (!timeline!.Model.IsWorldPaused(owned[i]))
                            {
                                hasRunningOwned = true;
                                break;
                            }
                        }
                    }
                }

                voters.Add(new SpeedVoter(key, name, hasRunningOwned, hasAnyOwned));
            }

            voters.Sort((a, b) => string.CompareOrdinal(a.PlayerKey, b.PlayerKey));
            return voters;
        }

        private static void SendThrottledClampNotice(ulong peerId, int requestedSpeed, SpeedGovernanceDecision decision)
        {
            double now = MonotonicClock.Seconds;
            if (LastClampNoticeByPeer.TryGetValue(peerId, out double lastAt) && now - lastAt < ClampNoticeCooldownSeconds)
                return;
            if (LastClampNoticeByPeer.Count > 64)
                LastClampNoticeByPeer.Clear();
            LastClampNoticeByPeer[peerId] = now;

            string msg;
            if (decision.IsOpOverride)
            {
                msg = $"当前服务器速度已由管理员锁定在 {decision.EffectiveSpeed + 1}x（你的期望速度 {requestedSpeed + 1}x 已记录）。";
            }
            else if (decision.Policy == DedicatedSpeedPolicy.Locked)
            {
                msg = $"当前服务器配置为固定 {decision.EffectiveSpeed + 1}x 速度。";
            }
            else if (!string.IsNullOrEmpty(decision.LimitingPlayerName))
            {
                msg = $"当前由 {decision.LimitingPlayerName} 限制在 {decision.EffectiveSpeed + 1}x 速度（你的期望速度 {requestedSpeed + 1}x 已记录，对方提速或暂停后将自动恢复）。";
            }
            else
            {
                msg = $"当前服务器有效速度为 {decision.EffectiveSpeed + 1}x。";
            }

            WorldTimelineService.SendToast(peerId, msg);
        }

        public override void OnSpawn()
        {
            // Set NetId and InterestGroup BEFORE base.OnSpawn() so OxySyncManager registers
            // this behaviour under the deterministic SpeedControlScreen NetId instead of 0.
            NetId = Shared.Helpers.DeterministicHash.Hash32(nameof(SpeedControlScreen));
            InterestGroup = -1;
            base.OnSpawn();
            Instance = this;

            if (SpeedControlScreen.Instance != null)
            {
                _currentState = SpeedControlScreen.Instance.IsPaused
                    ? SpeedState.Paused
                    : (SpeedState)SpeedControlScreen.Instance.GetSpeed();
            }
        }

        public override void OnCleanUp()
        {
            if (Instance == this)
                Instance = null;
            base.OnCleanUp();
        }

        public void RequestSetSpeed(int speed)
        {
            CallCommand(nameof(CmdSetSpeed), speed);
        }

        /// <summary>
        /// Host-authoritative pause/speed broadcast that bypasses the remote-client <see cref="CmdSetSpeed"/>
        /// governance &amp; toast filter. MUST be used by host-internal callers (e.g. <see cref="WorldTimelineService"/>,
        /// <see cref="MultiplayerPauseHold"/>) because they may execute synchronously inside a remote packet's
        /// <c>HandleIncoming</c> call while <c>NetStats.CurrentRxPeer</c> still points to that remote client.
        /// </summary>
        public void ApplyHostSpeed(SpeedState state)
        {
            if (!isServer || !MultiplayerSession.IsHost)
                return;
            ApplyAndBroadcast(state);
        }

        [Command(SendMode = (int)PacketSendMode.ReliableImmediatePriority)]
        private void CmdSetSpeed(int speed)
        {
            var reqState = (SpeedState)speed;
            ulong rxPeer = ONI_Together.DebugTools.NetStats.CurrentRxPeer;
            bool isRemoteClient = Shared.Networking.ReceiveContext.IsRemoteClientDispatch(MultiplayerSession.HostUserID);

            if (isRemoteClient && MultiplayerSession.IsDedicatedServer)
            {
                bool perWorldWithClaims = WorldTimelineService.IsPerWorldPauseActive && WorldTimelineService.ClaimedHomeCount > 0;
                if (reqState == SpeedState.Paused)
                {
                    if (perWorldWithClaims)
                    {
                        WorldTimelineService.SendToast(rxPeer, "专服分星暂停模式下，请按空格暂停你自己的星球。");
                        int cur = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused
                            ? (int)SpeedState.Paused
                            : (SpeedControlScreen.Instance != null ? SpeedControlScreen.Instance.GetSpeed() : 0);
                        CallClientRpc(nameof(RpcApplySpeed), cur);
                        return;
                    }

                    // Classic or 0-claimed-home dedicated server: connected clients may pause globally.
                    WorldTimelineService.SetManualGlobalPauseByClient(true);
                    ApplyAndBroadcast(SpeedState.Paused);
                    WorldTimelineService.PollDedicatedIdleCheck();
                    return;
                }

                // Remote client requesting unpause or speed change on dedicated server.
                if (SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused)
                {
                    if (WorldTimelineService.IsManualGlobalPauseByOp)
                    {
                        WorldTimelineService.SendToast(rxPeer, "当前为管理员全服暂停状态，仅管理员可恢复全服运行。");
                        CallClientRpc(nameof(RpcApplySpeed), (int)SpeedState.Paused);
                        return;
                    }

                    if (perWorldWithClaims && !WorldTimelineService.AutoGlobalPauseFromAllWorlds)
                    {
                        WorldTimelineService.SendToast(rxPeer, "当前为全服暂停状态，仅房主可恢复全服运行。");
                        CallClientRpc(nameof(RpcApplySpeed), (int)SpeedState.Paused);
                        return;
                    }

                    if (MultiplayerPauseHold.HasTransientOperationalHold)
                    {
                        CallClientRpc(nameof(RpcApplySpeed), (int)SpeedState.Paused);
                        return;
                    }
                }

                bool canUnpauseGlobal = DedicatedTimelinePolicy.CanRemoteClientUnpauseGlobal(
                    isDedicatedServer: true,
                    isPerWorldPauseActive: WorldTimelineService.IsPerWorldPauseActive,
                    claimedHomeCount: WorldTimelineService.ClaimedHomeCount,
                    isManualGlobalPauseByOp: WorldTimelineService.IsManualGlobalPauseByOp,
                    hasTransientOperationalHold: MultiplayerPauseHold.HasTransientOperationalHold);

                if (canUnpauseGlobal)
                    WorldTimelineService.SetManualGlobalPauseByClient(false);

                int clamped = SpeedGovernanceModel.ClampSpeed((int)reqState);
                if (PlayerIdentityService.TryGetPlayerKey(rxPeer, out string playerKey) && !string.IsNullOrEmpty(playerKey))
                {
                    Governance.SetPlayerDesiredSpeed(playerKey, clamped);
                    ReevaluateDedicatedSpeed(
                        notifyRequesterPeerId: rxPeer,
                        requestedSpeed: clamped,
                        forceBroadcast: canUnpauseGlobal,
                        allowUnpauseGlobal: canUnpauseGlobal);
                    WorldTimelineService.PollDedicatedIdleCheck();
                }
                else if (canUnpauseGlobal && SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused)
                {
                    ReevaluateDedicatedSpeed(
                        notifyRequesterPeerId: rxPeer,
                        requestedSpeed: clamped,
                        forceBroadcast: true,
                        allowUnpauseGlobal: true);
                    WorldTimelineService.PollDedicatedIdleCheck();
                }
                else
                {
                    int cur = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused
                        ? (int)SpeedState.Paused
                        : (SpeedControlScreen.Instance != null ? SpeedControlScreen.Instance.GetSpeed() : 0);
                    CallClientRpc(nameof(RpcApplySpeed), cur);
                }
                return;
            }

            if (ONI_Together.SharedUniverse.WorldTimelineService.IsPerWorldPauseActive
                && SpeedControlScreen.Instance != null
                && SpeedControlScreen.Instance.IsPaused
                && !ONI_Together.SharedUniverse.WorldTimelineService.AutoGlobalPauseFromAllWorlds
                && reqState != SpeedState.Paused
                && isRemoteClient)
            {
                ONI_Together.SharedUniverse.WorldTimelineService.SendToast(rxPeer, "当前为全服暂停状态，仅房主可恢复全服运行。");
                CallClientRpc(nameof(RpcApplySpeed), (int)SpeedState.Paused);
                return;
            }

            ApplyAndBroadcast(reqState);
        }

        private void ApplyAndBroadcast(SpeedState state)
        {
            SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
            try
            {
                if (SpeedControlScreen.Instance == null) return;

                if (state == SpeedState.Paused)
                {
                    if (!SpeedControlScreen.Instance.IsPaused)
                    {
                        using (DedicatedPauseGuard.AuthorizedScope())
                            SpeedControlScreen.Instance.TogglePause();
                    }
                }
                else
                {
                    if (SpeedControlScreen.Instance.IsPaused)
                        SpeedControlScreen.Instance.TogglePause();
                    SpeedControlScreen.Instance.SetSpeed((int)state);
                }

                _currentState = state;
                CallClientRpc(nameof(RpcApplySpeed), (int)state);
            }
            finally
            {
                SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false;
            }
        }

        // Priority lane: a pause or speed change that queues behind the world stream reaches
        // the client minutes late, and the client keeps simulating while the host stands still.
        [ClientRpc(SendMode = (int)PacketSendMode.ReliableImmediatePriority)]
        private void RpcApplySpeed(int state)
        {
            SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = true;
            try
            {
                var speedState = (SpeedState)state;
                if (SpeedControlScreen.Instance == null) return;

                if (speedState == SpeedState.Paused)
                {
                    if (!SpeedControlScreen.Instance.IsPaused)
                        SpeedControlScreen.Instance.TogglePause();
                }
                else
                {
                    bool wasPaused = SpeedControlScreen.Instance.IsPaused;
                    if (wasPaused)
                        SpeedControlScreen.Instance.TogglePause();
                    // The host re-sends the speed every FORCE_SYNC_INTERVAL even when it did not change. SetSpeed
                    // calls KToggle.Select() on the speed button, which steals the keyboard from any text field the
                    // player is typing in, so only call it when the speed really changes (or right after unpausing).
                    if (wasPaused || SpeedControlScreen.Instance.GetSpeed() != (int)speedState)
                        SpeedControlScreen.Instance.SetSpeed((int)speedState);
                }

                _currentState = speedState;
            }
            finally
            {
                SpeedControlScreen_SendSpeedPacketPatch.IsSyncing = false;
            }
        }

        private void Update()
        {
            if (!isServer) return;

            int playerCount = MultiplayerSession.RemotePlayerCount;
            bool playerJoined = playerCount > _lastPlayerCount;
            _lastPlayerCount = playerCount;
            if (playerCount == 0)
                return;

            double now = MonotonicClock.Seconds;
            if (playerJoined || now - _lastForceSyncTime >= FORCE_SYNC_INTERVAL)
            {
                _lastForceSyncTime = now;
                if (SpeedControlScreen.Instance != null)
                {
                    _currentState = SpeedControlScreen.Instance.IsPaused
                        ? SpeedState.Paused
                        : (SpeedState)SpeedControlScreen.Instance.GetSpeed();
                }
                CallClientRpc(nameof(RpcApplySpeed), (int)_currentState);
            }
        }
    }
}
