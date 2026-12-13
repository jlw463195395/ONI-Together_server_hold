using System.Collections.Generic;
using KSerialization;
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

        private Growing _growing;
        private WiltCondition _wilt;
        private HarvestDesignatable _harvest;
        private StandardCropPlant _cropPlant;
        private KBatchedAnimController _kbac;
        private float _visualCheckTimer;
        private bool _hasReceivedHostWilt;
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
            }
            base.OnSpawn();
        }

        private void Update()
        {
            if (!isClient || !inSession) return;
            _visualCheckTimer += Time.unscaledDeltaTime;
            if (_visualCheckTimer < VISUAL_CHECK_INTERVAL) return;
            _visualCheckTimer = 0f;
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
