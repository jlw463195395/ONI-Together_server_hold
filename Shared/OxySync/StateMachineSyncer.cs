using KSerialization;
using ONI_Together.Networking;
using Shared.OxySync;
using Shared.OxySync.Attributes;

namespace Shared.OxySync
{
    [SkipSaveFileSerialization]
    public abstract class StateMachineSyncer : NetworkBehaviour
    {
        [SyncVar(SendMode = (int) PacketSendMode.ReliableImmediate)]
        private int _currentStateId;

        protected int _lastAppliedStateId = -1;

        protected bool RunLocallyOnClients = false;

        private float _driftCheckTimer;
        private const float DRIFT_CHECK_INTERVAL = 0.75f;

        protected abstract int SampleCurrentStateId();

        protected abstract void ApplyState(int stateId);

        protected abstract StateMachine.Instance GetStateMachineInstance();

        /// <summary>
        /// Subclasses can override this to protect intentional local sub-state transitions (such as
        /// <c>NuclearReactorSyncer</c>'s <c>meltdown.pre -> meltdown.loop</c>) during periodic drift recovery.
        /// </summary>
        protected virtual bool ShouldReapplyDriftedState(int localStateId, int targetHostStateId) => true;

        protected virtual void OnServerSampleExtra() { }

        protected virtual void OnClientApplyExtra() { }

        protected void RegisterFrozenInstance()
        {
            if (isClient && !RunLocallyOnClients)
            {
                var smi = GetStateMachineInstance();
                if (smi != null)
                    FrozenStateMachineTracker.Freeze(smi);
            }
        }

        protected void UnregisterFrozenInstance()
        {
            if (isClient && !RunLocallyOnClients)
            {
                var smi = GetStateMachineInstance();
                if (smi != null)
                    FrozenStateMachineTracker.Unfreeze(smi);
            }
        }

        protected void Start()
        {
            base.Start();
            StartCoroutine(FreezeWhenReady());
        }

        public override void OnCleanUp()
        {
            UnregisterFrozenInstance();
            base.OnCleanUp();
        }

        private System.Collections.IEnumerator FreezeWhenReady()
        {
            while (isClient && !RunLocallyOnClients && GetStateMachineInstance() == null)
                yield return null;

            RegisterFrozenInstance();
        }

        private void Update()
        {
            if (isClient)
            {
                if (_lastAppliedStateId != _currentStateId)
                {
                    _lastAppliedStateId = _currentStateId;
                    _driftCheckTimer = 0f;
                    ApplyState(_currentStateId);
                }
                else if (!RunLocallyOnClients && _lastAppliedStateId != -1)
                {
                    // Periodic self-heal: GenericInstance.GoTo(BaseState) is not frozen by FrozenStateMachineTracker,
                    // so local transitions can drift away from host state; pull back cleanly every 0.75s.
                    _driftCheckTimer += UnityEngine.Time.unscaledDeltaTime;
                    if (_driftCheckTimer >= DRIFT_CHECK_INTERVAL)
                    {
                        _driftCheckTimer = 0f;
                        int localStateId = SampleCurrentStateId();
                        if (localStateId != -1 && localStateId != _currentStateId && ShouldReapplyDriftedState(localStateId, _currentStateId))
                            ApplyState(_currentStateId);
                    }
                }
                OnClientApplyExtra();
                return;
            }

            if (!isServer || !inSession)
                return;

            int id = SampleCurrentStateId();
            if (id != _currentStateId)
                _currentStateId = id;
            OnServerSampleExtra();
        }
    }
}
