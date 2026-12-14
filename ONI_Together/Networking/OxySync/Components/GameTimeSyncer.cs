using KSerialization;
using ONI_Together.Networking.Synchronization;
using ONI_Together.Patches.GamePatches;
using Shared.OxySync;
using Shared.OxySync.Attributes;

namespace ONI_Together.Networking.OxySync.Components
{
    [SkipSaveFileSerialization]
    [FixedInterestGroup]
    public class GameTimeSyncer : NetworkBehaviour
    {
        public static GameTimeSyncer? Instance { get; private set; }

        [SyncVar(Hook = nameof(OnCycleChanged), SendMode = (int)PacketSendMode.Reliable)]
        private int _cycle;

        [SyncVar(Hook = nameof(OnCycleTimeChanged))]
        private float _cycleTime;

        private bool _pendingTimeUpdate;

        public override void OnSpawn()
        {
            // Set NetId and InterestGroup BEFORE base.OnSpawn() so OxySyncManager registers
            // this behaviour under the deterministic GameClock NetId instead of 0.
            NetId = Shared.Helpers.DeterministicHash.Hash32(nameof(GameClock));
            InterestGroup = -1;
            base.OnSpawn();
            Instance = this;
            SyncInterval = HighTickSettings.ClockSyncIntervalSeconds;
        }

        public override void OnCleanUp()
        {
            if (Instance == this)
                Instance = null;
            base.OnCleanUp();
        }

        public void BroadcastTime(int cycle, float cycleTime)
        {
            SyncInterval = HighTickSettings.ClockSyncIntervalSeconds;
            _cycle = cycle;
            _cycleTime = cycleTime;
        }

        private void OnCycleChanged(int oldValue, int newValue)
        {
            _pendingTimeUpdate = true;
        }

        private void OnCycleTimeChanged(float oldValue, float newValue)
        {
            _pendingTimeUpdate = true;
        }

        private void LateUpdate()
        {
            if (!_pendingTimeUpdate)
                return;

            _pendingTimeUpdate = false;

            if (GameClock.Instance == null || isServer)
                return;

            // Both directions: ONI's SetTime only moves forward, so a client that got ahead used to stay ahead.
            ClientClockSync.ApplyHostTime(_cycle, _cycleTime);
        }
    }
}
