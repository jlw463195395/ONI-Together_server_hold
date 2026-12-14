using System;
using System.Collections.Generic;
using KSerialization;
using ONI_Together.Misc;
using ONI_Together.Networking.OxySync.Packets;
using ONI_Together.SharedUniverse;
using Shared.Helpers;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    [SkipSaveFileSerialization]
    public class PlantSyncer : NetworkBehaviour
    {
        internal static bool IsApplyingWilt;

        private static readonly HashSet<PlantSyncer> ActiveSyncers = new HashSet<PlantSyncer>();
        private static readonly int WiltFlagHash = DeterministicHash.Hash32(nameof(_isWilting));
        private static readonly int WiltMaskHash = DeterministicHash.Hash32(nameof(_wiltConditionsMask));

        private Growing _growing;
        private WiltCondition _wilt;
        private HarvestDesignatable _harvest;
        private StandardCropPlant _cropPlant;
        private KBatchedAnimController _kbac;
        private float _visualCheckTimer;
        private bool _hasReceivedHostWilt;
        private bool _hasEverBeenWilted;
        private bool _hasBroadcastWilt;
        private bool _lastBroadcastWilting;
        private int _lastBroadcastWiltMask = WiltConditionMask.AllHealthyMask;
        private float _healthyWhileWiltingSec;
        private const float VISUAL_CHECK_INTERVAL = 1.0f;
        private readonly List<int> _wiltKeyScratch = new List<int>(8);

        [SyncVar(Hook = nameof(OnMaturityChanged))]
        private float _maturity;

        [SyncVar(Hook = nameof(OnOldAgeChanged))]
        private float _oldAge;

        [SyncVar(Hook = nameof(OnWiltingChanged), SendMode = (int) PacketSendMode.ReliableImmediate)]
        private bool _isWilting;

        [SyncVar(Hook = nameof(OnWiltConditionsMaskChanged), SendMode = (int) PacketSendMode.ReliableImmediate)]
        private int _wiltConditionsMask = WiltConditionMask.AllHealthyMask;

        [SyncVar(Hook = nameof(OnHarvestReadyChanged), SendMode = (int) PacketSendMode.ReliableImmediate)]
        private bool _isHarvestReady;

        [SyncVar(Hook = nameof(OnHarvestWhenReadyChanged), SendMode = (int)PacketSendMode.ReliableImmediate)]
        private bool _harvestWhenReady;

        [SyncVar(Hook = nameof(OnMarkedForHarvestChanged), SendMode = (int)PacketSendMode.ReliableImmediate)]
        private bool _markedForHarvest;

        public override void OnSpawn()
        {
            SyncInterval = 2f;
            _growing = GetComponent<Growing>();
            _wilt = GetComponent<WiltCondition>();
            _harvest = GetComponent<HarvestDesignatable>();
            _cropPlant = GetComponent<StandardCropPlant>();
            _kbac = GetComponent<KBatchedAnimController>();
            if (_wilt != null)
            {
                _isWilting = _wilt.IsWilting();
                _wiltConditionsMask = WiltConditionMask.Encode(_wilt.WiltConditions);
                if (_isWilting || _wiltConditionsMask != WiltConditionMask.AllHealthyMask)
                    _hasEverBeenWilted = true;
            }
            ActiveSyncers.Add(this);
            base.OnSpawn();
        }

        public override void OnCleanUp()
        {
            ActiveSyncers.Remove(this);
            base.OnCleanUp();
        }

        public static void ResetOnLevelLoad()
        {
            ActiveSyncers.Clear();
        }

        internal static int CountWiltingPlants(out int totalTracked)
        {
            totalTracked = 0;
            int wilting = 0;
            foreach (var syncer in ActiveSyncers)
            {
                if (syncer == null || syncer.IsNullOrDestroyed())
                    continue;
                totalTracked++;
                if (syncer._wilt != null && syncer._wilt.IsWilting())
                    wilting++;
            }
            return wilting;
        }

        public static void SendWiltingJoinSnapshot(ulong clientId)
        {
            if (!MultiplayerSession.IsHostInSession)
                return;

            foreach (var syncer in ActiveSyncers)
            {
                if (syncer == null || syncer.IsNullOrDestroyed() || syncer._wilt == null)
                    continue;
                bool nowWilt = syncer._wilt.IsWilting();
                int nowMask = WiltConditionMask.Encode(syncer._wilt.WiltConditions);
                if (nowWilt || nowMask != WiltConditionMask.AllHealthyMask)
                    syncer._hasEverBeenWilted = true;
                if (!WiltConditionMask.ShouldSendJoinSnapshot(nowWilt, nowMask, syncer._hasEverBeenWilted))
                    continue;
                // Do NOT mutate _hasBroadcastWilt / _lastBroadcastWilting / _lastBroadcastWiltMask here:
                // this snapshot only goes to the single joining clientId, so mutating host-global
                // change detection would suppress the transition for already-connected clients!
                syncer.SendWiltSyncVars(clientId, nowWilt, nowMask);
            }
        }

        private void SendWiltSyncVars(ulong targetPlayerId, bool isWilting, int wiltMask)
        {
            int netId = NetId;
            if (netId == 0)
                return;

            var packet = new SyncVarBatchPacket
            {
                NetId = netId,
                BehaviourId = BehaviourId,
                Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Count = 2,
                FieldHashes = new[] { WiltMaskHash, WiltFlagHash },
                Values = new[]
                {
                    new Variant { Type = Variant.TypeCode.Int, Int = wiltMask },
                    new Variant { Type = Variant.TypeCode.Boolean, Boolean = isWilting },
                },
            };

            if (targetPlayerId != 0)
                PacketSender.SendToPlayer(targetPlayerId, packet, PacketSendMode.Reliable);
            else
                PacketSender.SendToAllClients(packet, PacketSendMode.Reliable);
        }

        private void Update()
        {
            if (!inSession) return;
            _visualCheckTimer += Time.unscaledDeltaTime;
            if (_visualCheckTimer < VISUAL_CHECK_INTERVAL) return;
            _visualCheckTimer = 0f;

            if (isServer)
            {
                if (_wilt == null || !MultiplayerSession.SessionHasPlayers)
                    return;
                bool nowWilt = _wilt.IsWilting();
                int nowMask = WiltConditionMask.Encode(_wilt.WiltConditions);
                bool simPaused = (SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused)
                    || (WorldTimelineService.HasAnyPausedWorld && WorldTimelineService.IsGameObjectPaused(gameObject));
                if (nowWilt && !WiltConditionMask.HasAnyWiltCause(nowMask) && !_wilt.goingToWilt)
                {
                    if (!simPaused)
                    {
                        _healthyWhileWiltingSec += VISUAL_CHECK_INTERVAL;
                        if (WiltConditionMask.ShouldSelfHealStuckWilt(nowWilt, nowMask, _wilt.goingToWilt, _healthyWhileWiltingSec, _wilt.RecoveryDelay))
                        {
                            _healthyWhileWiltingSec = 0f;
                            _wilt.DoRecover();
                            nowWilt = _wilt.IsWilting();
                            DebugTools.DebugConsole.Log($"[PlantSyncer] Self-healed stuck wilting plant '{gameObject.name}' (all conditions healthy, orphaned recovery timer).");
                        }
                    }
                }
                else
                {
                    _healthyWhileWiltingSec = 0f;
                }
                if (nowWilt || nowMask != WiltConditionMask.AllHealthyMask)
                    _hasEverBeenWilted = true;
                bool wasWilting = _hasBroadcastWilt && (_lastBroadcastWilting || _lastBroadcastWiltMask != WiltConditionMask.AllHealthyMask);
                bool changed = !_hasBroadcastWilt || nowWilt != _lastBroadcastWilting || nowMask != _lastBroadcastWiltMask;
                if (!changed)
                    return;

                _isWilting = nowWilt;
                _wiltConditionsMask = nowMask;
                _hasBroadcastWilt = true;
                _lastBroadcastWilting = nowWilt;
                _lastBroadcastWiltMask = nowMask;

                // Keep steady-state _maturity viewport-scoped, while pushing rare wilt transitions globally
                // so off-screen wilting/recovery stays synchronized across all clients and colony diagnostics.
                if (nowWilt || nowMask != WiltConditionMask.AllHealthyMask || wasWilting)
                    SendWiltSyncVars(targetPlayerId: 0, nowWilt, nowMask);
                return;
            }

            if (isClient)
                ReconcileClientVisual();
        }

        public override void RefreshHostSyncVars()
        {
            if (!isServer || !inSession) return;
            if (_growing == null && _wilt == null && _harvest == null) return;

            if (_growing != null)
            {
                _maturity = _growing.PercentGrown();
                _oldAge = _growing.PercentOldAge();
            }
            if (_wilt != null)
            {
                _isWilting = _wilt.IsWilting();
                _wiltConditionsMask = WiltConditionMask.Encode(_wilt.WiltConditions);
            }
            if (_harvest != null)
            {
                _isHarvestReady = _harvest.CanBeHarvested();
                _harvestWhenReady = _harvest.HarvestWhenReady;
                _markedForHarvest = _harvest.MarkedForHarvest;
            }
        }

        private void OnMaturityChanged(float oldValue, float newValue)
        {
            if (_growing == null) return;

            _growing.OverrideMaturityLevel(newValue);
            ReconcileClientVisual();

            if (_kbac != null)
            {
                _kbac.SetVisiblity(true);
                _kbac.forceRebuild = true;
            }
        }

        private void OnWiltConditionsMaskChanged(int oldValue, int newValue)
        {
            _hasReceivedHostWilt = true;
            if (_wilt == null) return;

            bool prev = IsApplyingWilt;
            IsApplyingWilt = true;
            try
            {
                WiltConditionMask.ApplyToExisting(_wilt.WiltConditions, newValue, _wiltKeyScratch);
            }
            finally
            {
                IsApplyingWilt = prev;
            }
        }

        private void ApplyClientWiltState(bool wilting)
        {
            if (_wilt == null) return;

            bool prev = IsApplyingWilt;
            IsApplyingWilt = true;
            try
            {
                WiltConditionMask.ApplyToExisting(_wilt.WiltConditions, _wiltConditionsMask, _wiltKeyScratch);
                if (wilting)
                {
                    _wilt.DoWilt();
                }
                else
                {
                    // Cancel any pending local 1s wilt timer before recovering so it cannot re-wilt the sprite.
                    _wilt.goingToWilt = false;
                    _wilt.wiltSchedulerHandler.ClearScheduler();
                    _wilt.DoRecover();
                    if (isClient)
                    {
                        this.GetSMI<IrrigationMonitor.Instance>()?.UpdateIrrigation(0.2f);
                        this.GetSMI<FertilizationMonitor.Instance>()?.UpdateFertilization(0.2f);
                    }
                }
                if (isClient && TryGetComponent<StatusItemsSyncer>(out var statusSyncer) && statusSyncer.HasAppliedSync)
                    statusSyncer.PruneStaleLocalStatusItems();
            }
            finally
            {
                IsApplyingWilt = prev;
            }
        }

        private void OnWiltingChanged(bool oldValue, bool newValue)
        {
            _hasReceivedHostWilt = true;
            ApplyClientWiltState(newValue);
            if (!newValue && isClient)
                ReconcileClientVisual();
        }

        private void ReconcileClientVisual()
        {
            if (!isClient || _wilt == null) return;

            // Self-heal only after receiving authoritative host wilt state so save-loaded wilting plants
            // in off-screen chunks are never forcibly recovered by default false before host sync arrives.
            if (_hasReceivedHostWilt && _wilt.IsWilting() != _isWilting)
                ApplyClientWiltState(_isWilting);

            if (_cropPlant == null || _isWilting) return;

            var smi = _cropPlant.smi;
            if (smi == null || smi.sm == null) return;

            bool readyToHarvest = _isHarvestReady || (_growing != null && _growing.ReachedNextHarvest());

            // If SM is stuck in wilting while both host and local status are healthy, return to idle/fruiting.
            if (smi.IsInsideState(smi.sm.alive.wilting))
            {
                smi.GoTo(readyToHarvest ? smi.sm.alive.fruiting : smi.sm.alive.idle);
            }

            if (_kbac == null || _cropPlant.anims == null) return;

            if (smi.IsInsideState(smi.sm.alive.idle))
            {
                string growAnim = _cropPlant.anims.grow;
                if (!string.IsNullOrEmpty(growAnim) && _kbac.currentAnim != (HashedString)growAnim)
                {
                    _kbac.Play(growAnim, _cropPlant.anims.grow_playmode, 1f, 0f);
                    _kbac.SetVisiblity(true);
                    _kbac.forceRebuild = true;
                }
                _cropPlant.RefreshPositionPercent();
            }
            else if (smi.IsInsideState(smi.sm.alive.fruiting))
            {
                string fullAnim = _cropPlant.anims.idle_full;
                if (!string.IsNullOrEmpty(fullAnim) && _kbac.currentAnim != (HashedString)fullAnim)
                {
                    _kbac.Play(fullAnim, KAnim.PlayMode.Loop, 1f, 0f);
                    _kbac.SetVisiblity(true);
                    _kbac.forceRebuild = true;
                }
            }
        }

		private void OnOldAgeChanged(float oldValue, float newValue)
		{
			if (_growing?.oldAge == null) return;
			_growing.oldAge.SetValue(_growing.oldAge.GetMax() * Mathf.Clamp01(newValue));
		}

        private void OnHarvestReadyChanged(bool oldValue, bool newValue)
        {
			RefreshAnimation();
        }

		private void OnHarvestWhenReadyChanged(bool oldValue, bool newValue)
		{
			if (_harvest == null || _harvest.HarvestWhenReady == newValue) return;
			bool prevApplying = ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket;
			ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket = true;
			try
			{
				_harvest.SetHarvestWhenReady(newValue);
			}
			finally
			{
				ONI_Together.Networking.Packets.World.BuildingConfigPacket.IsApplyingPacket = prevApplying;
			}
		}

		private void OnMarkedForHarvestChanged(bool oldValue, bool newValue)
		{
			if (_harvest == null || _harvest.MarkedForHarvest == newValue) return;
			_harvest.MarkedForHarvest = newValue;
			RefreshAnimation();
		}

		private void RefreshAnimation()
		{
			if (TryGetComponent<KBatchedAnimController>(out var kbac))
			{
				kbac.SetVisiblity(true);
				kbac.forceRebuild = true;
			}
		}
    }
}
