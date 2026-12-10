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

        [SyncVar(Hook = nameof(OnParticlesChanged))]
        private float _particles;

        public override void OnSpawn()
        {
            base.OnSpawn();
            _storage = GetComponent<HighEnergyParticleStorage>();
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
            gameObject.Trigger((int)GameHashes.OnParticleStorageChanged, gameObject);
        }
    }
}
