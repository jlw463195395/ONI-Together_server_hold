using KSerialization;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    [SkipSaveFileSerialization]
    public class EnergyGeneratorSyncer : NetworkBehaviour
    {
        private Generator _generator;
        private EnergyGenerator _energyGen;
        private Storage _storage;
        private float _meterTimer;

        [SyncVar(Hook = nameof(OnJoulesChanged))]
        private float _joulesAvailable;

        [SyncVar(Hook = nameof(OnInputMassPercentChanged))]
        private float _inputMassPercent;

        public override void OnSpawn()
        {
            base.OnSpawn();
            _generator = GetComponent<Generator>();
            _energyGen = GetComponent<EnergyGenerator>();
            _storage = _energyGen?.storage;
        }

        public override void RefreshHostSyncVars()
        {
            if (!isServer || !inSession || _generator == null) return;

            _joulesAvailable = _generator.JoulesAvailable;

            if (_energyGen != null && _energyGen.hasMeter && _storage != null && _energyGen.formula.inputs != null && _energyGen.formula.inputs.Length > 0)
            {
                var inputItem = _energyGen.formula.inputs[0];
                float availableMass = _storage.GetMassAvailable(inputItem.tag);
                _inputMassPercent = Mathf.Clamp01(availableMass / inputItem.maxStoredMass);
            }
        }

        private void Update()
        {
            if (!isClient || _energyGen == null) return;
            _meterTimer += Time.unscaledDeltaTime;
            if (_meterTimer < 0.25f) return;
            _meterTimer = 0f;
            _energyGen.meter?.SetPositionPercent(_inputMassPercent);
        }

        private void OnJoulesChanged(float oldValue, float newValue)
        {
            if (_generator == null) return;
            _generator.AssignJoulesAvailable(newValue);
        }

        private void OnInputMassPercentChanged(float oldValue, float newValue)
        {
            if (_energyGen == null || !_energyGen.hasMeter) return;
            _energyGen.meter?.SetPositionPercent(newValue);
        }
    }
}
