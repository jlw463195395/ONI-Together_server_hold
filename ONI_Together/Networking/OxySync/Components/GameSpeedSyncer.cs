using KSerialization;
using ONI_Together.Patches;
using Shared.OxySync;
using Shared.OxySync.Attributes;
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

        private SpeedState _currentState;
        private double _lastForceSyncTime;
        private int _lastPlayerCount;
        private const double FORCE_SYNC_INTERVAL = 2.0;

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

        [Command(SendMode = (int)PacketSendMode.ReliableImmediatePriority)]
        private void CmdSetSpeed(int speed)
        {
            var reqState = (SpeedState)speed;
            if (ONI_Together.SharedUniverse.WorldTimelineService.IsPerWorldPauseActive
                && SpeedControlScreen.Instance != null
                && SpeedControlScreen.Instance.IsPaused
                && !ONI_Together.SharedUniverse.WorldTimelineService.AutoGlobalPauseFromAllWorlds
                && reqState != SpeedState.Paused
                && ONI_Together.DebugTools.NetStats.CurrentRxPeer != 0
                && ONI_Together.DebugTools.NetStats.CurrentRxPeer != MultiplayerSession.HostUserID)
            {
                ONI_Together.SharedUniverse.WorldTimelineService.SendToast(ONI_Together.DebugTools.NetStats.CurrentRxPeer, "当前为全服暂停状态，仅房主可恢复全服运行。");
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
                        SpeedControlScreen.Instance.TogglePause();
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
                    if (SpeedControlScreen.Instance.IsPaused)
                        SpeedControlScreen.Instance.TogglePause();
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
