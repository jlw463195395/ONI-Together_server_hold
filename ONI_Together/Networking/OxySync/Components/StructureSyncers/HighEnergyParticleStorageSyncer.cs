using HarmonyLib;
using KSerialization;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    [SkipSaveFileSerialization]
    public class HighEnergyParticleStorageSyncer : NetworkBehaviour
    {
        private static readonly FieldInfo ParticlesField =
            AccessTools.Field(typeof(HighEnergyParticleStorage), "particles");

        private HighEnergyParticleStorage _storage;
        private HighEnergyParticleSpawner _spawner;

        [SyncVar(Hook = nameof(OnParticlesChanged))]
        private float _particles;

        public override void OnSpawn()
        {
            if (GetComponent<RocketModuleCluster>() != null)
                InterestGroup = -1;
            base.OnSpawn();
            _storage = GetComponent<HighEnergyParticleStorage>();
            _spawner = GetComponent<HighEnergyParticleSpawner>();
        }

        public override void RefreshHostSyncVars()
        {
            if (!isServer || !inSession || _storage == null)
                return;

            float current = _storage.Particles;
            if ((current == 0f && _particles != 0f) || Mathf.Abs(current - _particles) >= 0.25f)
                _particles = current;
        }

        private void OnParticlesChanged(float oldValue, float newValue)
        {
            if (_storage == null)
                return;

            ParticlesField?.SetValue(_storage, newValue);
            _storage.UpdateLogicPorts();
            gameObject.GetSMI<HEPBattery.Instance>()?.UpdateMeter();
            RefreshSpawnerVisuals(oldValue, newValue);
            gameObject.Trigger((int)GameHashes.OnParticleStorageChanged, gameObject);
        }

        private void RefreshSpawnerVisuals(float oldValue, float newValue)
        {
            var spawner = _spawner != null ? _spawner : (_spawner = GetComponent<HighEnergyParticleSpawner>());
            if (spawner == null)
                return;

            spawner.progressMeterController?.SetPositionPercent(spawner.GetProgressBarFillPercentage());

            var orbCtrl = spawner.particleController?.meterController;
            if (newValue < oldValue - 0.5f)
            {
                spawner.directionController?.PlayAnim("redirect_send", KAnim.PlayMode.Once);
                spawner.directionController?.controller?.Queue((HashedString)"redirect", KAnim.PlayMode.Once, 1f, 0f);
                if (orbCtrl != null)
                {
                    orbCtrl.Play((HashedString)"orb_send", KAnim.PlayMode.Once, 1f, 0f);
                    orbCtrl.Queue((HashedString)"orb_off", KAnim.PlayMode.Once, 1f, 0f);
                }
                spawner.particleVisualPlaying = false;
            }
            else if (!spawner.particleVisualPlaying && newValue > spawner.particleThreshold * 0.5f)
            {
                if (orbCtrl != null)
                {
                    orbCtrl.Play((HashedString)"orb_pre", KAnim.PlayMode.Once, 1f, 0f);
                    orbCtrl.Queue((HashedString)"orb_idle", KAnim.PlayMode.Loop, 1f, 0f);
                }
                spawner.particleVisualPlaying = true;
            }
            else if (spawner.particleVisualPlaying && newValue <= 0.01f)
            {
                orbCtrl?.Play((HashedString)"orb_off", KAnim.PlayMode.Once, 1f, 0f);
                spawner.particleVisualPlaying = false;
            }
        }
    }
}
