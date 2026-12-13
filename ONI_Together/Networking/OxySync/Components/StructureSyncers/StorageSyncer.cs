using KSerialization;
using ONI_Together.Misc;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    [SkipSaveFileSerialization]
    public class StorageSyncer : NetworkBehaviour
    {
        private Storage _storage;
        private bool _storageDirty;
        private float _syncTimer;
        private const float STORAGE_SYNC_DELAY = 0.2f;
        private const float MASS_CHECK_INTERVAL = 0.5f;
        private float _massCheckTimer;
        private float _lastMass = -1f;

        [SyncVar(Hook = nameof(OnStorageChanged), SendMode = (int) PacketSendMode.Reliable)]
        private byte[] _storageBlob;

        public override void OnSpawn()
        {
            if (GetComponent<RocketModuleCluster>() != null)
                InterestGroup = -1;
            base.OnSpawn();
            _storage = GetComponent<Storage>();

            if (_storage != null)
			{
                _storage.OnStorageChange += OnLocalStorageChanged;
				// Populate the first authoritative snapshot even when the storage was
				// already filled before the multiplayer session became active.
				_storageDirty = true;
			}
        }

        public override void OnCleanUp()
        {
            if (_storage != null)
                _storage.OnStorageChange -= OnLocalStorageChanged;

            base.OnCleanUp();
        }

        private void OnLocalStorageChanged(GameObject _)
        {
            _storageDirty = true;
        }

        private void Update()
        {
            if (isClient)
                return;

            if (!isServer || !inSession || _storage == null)
                return;

            // Taking part of a stack changes only its mass, which raises no storage event: the
            // client kept showing the old amount (188: 24.3 kg of food in the client's fridge, 18.7 on the host).
            _massCheckTimer += Time.unscaledDeltaTime;
            if (_massCheckTimer >= MASS_CHECK_INTERVAL)
            {
                _massCheckTimer = 0f;
                float mass = _storage.MassStored();
                if (Mathf.Abs(mass - _lastMass) > 0.001f)
                {
                    _lastMass = mass;
                    _storageDirty = true;
                }
            }

            if (!_storageDirty)
                return;

            _syncTimer += Time.unscaledDeltaTime;
            if (_syncTimer < STORAGE_SYNC_DELAY)
                return;

            _syncTimer = 0f;
            _storageDirty = false;
            _storageBlob = BuildingUtils.EncodeStorageToBytes(_storage);
        }

        private void OnStorageChanged(byte[] oldValue, byte[] newValue)
        {
            if (_storage == null || newValue == null)
                return;

            BuildingUtils.RebuildStorageFromBytes(_storage, newValue);
        }
    }
}
