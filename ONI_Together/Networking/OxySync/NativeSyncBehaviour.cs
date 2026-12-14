using System;
using System.Collections.Generic;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using Shared.Helpers;
using Shared.OxySync;
using UnityEngine;

namespace ONI_Together.Networking.OxySync
{
    /// <summary>
    /// Adapts a native (ONI Together) <see cref="NetworkBehaviour"/> to <see cref="ISyncBehaviour"/>.
    /// Uses per-type compiled zero-boxing Variant getters and cached last-sent Variants so the host's
    /// steady-state SyncVar polling loop allocates zero bytes when values are unchanged.
    /// </summary>
    public sealed class NativeSyncBehaviour : ISyncBehaviour
    {
        private sealed class NativeTypeCache
        {
            public bool IsCustomNetId;
            public bool HasCustomFieldGroups;
            public Func<object, Variant>[] VariantGetters;
        }

        private static readonly Dictionary<Type, NativeTypeCache> _typeCaches = new();

        private readonly NetworkBehaviour _behaviour;
        private readonly NativeTypeCache _typeCache;
        private NetworkIdentity _cachedIdentity;
        private bool _identityResolved;
        private Variant[] _lastSentVariants;

        public NativeSyncBehaviour(NetworkBehaviour behaviour)
        {
            _behaviour = behaviour;
            _typeCache = GetOrBuildTypeCache(behaviour);
            InitializeLastSentVariants();
        }

        private static NativeTypeCache GetOrBuildTypeCache(NetworkBehaviour behaviour)
        {
            var type = behaviour.GetType();
            if (_typeCaches.TryGetValue(type, out var cached))
                return cached;

            var prop = type.GetProperty(nameof(NetworkBehaviour.NetId));
            bool customNetId = prop != null && prop.GetGetMethod()?.DeclaringType != typeof(NetworkBehaviour);

            var fields = behaviour.SyncVarFields;
            var getters = fields.Count > 0 ? new Func<object, Variant>[fields.Count] : Array.Empty<Func<object, Variant>>();
            bool hasCustomGroups = false;
            for (int i = 0; i < fields.Count; i++)
            {
                if (fields[i].InterestGroup != -1)
                    hasCustomGroups = true;
                getters[i] = VariantHelper.GetOrCompileVariantGetter(fields[i].Info);
            }

            cached = new NativeTypeCache
            {
                IsCustomNetId = customNetId,
                HasCustomFieldGroups = hasCustomGroups,
                VariantGetters = getters,
            };
            _typeCaches[type] = cached;
            return cached;
        }

        private void InitializeLastSentVariants()
        {
            var fields = _behaviour.SyncVarFields;
            int count = fields.Count;
            if (count == 0)
            {
                _lastSentVariants = Array.Empty<Variant>();
                return;
            }
            _lastSentVariants = new Variant[count];
            for (int i = 0; i < count; i++)
                _lastSentVariants[i] = VariantHelper.ObjectToVariant(fields[i].LastSentValue);
        }

        private void EnsureVariantCacheReady()
        {
            var fields = _behaviour.SyncVarFields;
            if (_lastSentVariants == null || _lastSentVariants.Length != fields.Count)
            {
                if (_typeCache.VariantGetters.Length != fields.Count && fields.Count > 0)
                {
                    var getters = new Func<object, Variant>[fields.Count];
                    bool hasCustom = false;
                    for (int i = 0; i < fields.Count; i++)
                    {
                        if (fields[i].InterestGroup != -1)
                            hasCustom = true;
                        getters[i] = VariantHelper.GetOrCompileVariantGetter(fields[i].Info);
                    }
                    _typeCache.VariantGetters = getters;
                    _typeCache.HasCustomFieldGroups = hasCustom;
                }
                InitializeLastSentVariants();
            }
        }

        public NetworkBehaviour Native => _behaviour;

        public int NetId
        {
            get
            {
                if (_typeCache.IsCustomNetId)
                    return _behaviour.NetId;
                if (_cachedIdentity == null && !_identityResolved && !_behaviour.IsNullOrDestroyed())
                {
                    _behaviour.TryGetComponent(out _cachedIdentity);
                    if (_cachedIdentity != null)
                        _identityResolved = true;
                }
                if (_cachedIdentity != null)
                    return _cachedIdentity.NetId;
                return _behaviour.NetId;
            }
            set => _behaviour.NetId = value;
        }

        public int BehaviourId
        {
            get => _behaviour.BehaviourId;
            set => _behaviour.BehaviourId = value;
        }

        public int InterestGroup
        {
            get => _behaviour.InterestGroup;
            set => _behaviour.InterestGroup = value;
        }

        public float SyncInterval => _behaviour.SyncInterval;
        public double LastSyncTime
        {
            get => _behaviour._lastSyncTime;
            set => _behaviour._lastSyncTime = value;
        }
        public double LastActiveSyncTime
        {
            get => _behaviour._lastActiveSyncTime;
            set => _behaviour._lastActiveSyncTime = value;
        }

        public GameObject GameObject => _behaviour.gameObject;
        public bool IsDestroyed => _behaviour.IsNullOrDestroyed();
        public int GetMyWorldId() => _behaviour.GetMyWorldId();
        public Type UnderlyingType => _behaviour.GetType();
        public System.Reflection.Assembly SourceAssembly => _behaviour.GetType().Assembly;

        public int SyncVarCount => _behaviour.SyncVarFields.Count;
        public bool HasCustomFieldGroups => _typeCache.HasCustomFieldGroups;

        /// <summary>perf/net M7: 0 unknown, 1 a finished building that cannot change chunk, 2 anything else.</summary>
        internal sbyte StationaryState;
        internal byte StationaryVisits;

        internal Variant ReadVariantAt(int index)
        {
            EnsureVariantCacheReady();
            return _typeCache.VariantGetters[index](_behaviour);
        }

        internal void CollectChangesFast(
            ulong manualDirty,
            Dictionary<(int Group, PacketSendMode Mode), List<(int Hash, Variant Value)>> changes,
            Stack<List<(int Hash, Variant Value)>> listPool)
        {
            EnsureVariantCacheReady();
            var fields = _behaviour.SyncVarFields;
            int fieldCount = fields.Count;
            var getters = _typeCache.VariantGetters;
            var lastVariants = _lastSentVariants;
            int behaviourGroup = _behaviour.InterestGroup;

            ulong remaining = manualDirty;
            while (remaining != 0)
            {
                int index = BitUtils.TrailingZeroCount(remaining);
                remaining &= remaining - 1;
                if (index >= fieldCount) continue;

                var field = fields[index];
                var currentVariant = getters[index](_behaviour);
                AddFastChange(changes, behaviourGroup, field.InterestGroup, field.SendMode, field.Hash, currentVariant, listPool);
            }

            for (int j = 0; j < fieldCount; j++)
            {
                if ((manualDirty & (1UL << j)) != 0) continue;

                var field = fields[j];
                var currentVariant = getters[j](_behaviour);
                if (!VariantHelper.ValuesDiffer(in currentVariant, in lastVariants[j], field.Epsilon))
                    continue;

                AddFastChange(changes, behaviourGroup, field.InterestGroup, field.SendMode, field.Hash, currentVariant, listPool);
            }
        }

        private static void AddFastChange(
            Dictionary<(int Group, PacketSendMode Mode), List<(int Hash, Variant Value)>> changes,
            int behaviourGroup,
            int fieldGroup,
            int sendMode,
            int fieldHash,
            Variant value,
            Stack<List<(int Hash, Variant Value)>> listPool)
        {
            int group = fieldGroup == -1 ? behaviourGroup : fieldGroup;
            var key = (group, (PacketSendMode)sendMode);
            if (!changes.TryGetValue(key, out var list))
            {
                list = (listPool != null && listPool.Count > 0) ? listPool.Pop() : new List<(int Hash, Variant Value)>();
                changes[key] = list;
            }
            list.Add((fieldHash, value));
        }

        public void RefreshSyncVars()
        {
            _behaviour.RefreshHostSyncVars();
        }

        public SyncVarDescriptor GetSyncVar(int index)
        {
            var field = _behaviour.SyncVarFields[index];
            return SyncVarDescriptor.FromField(
                _behaviour,
                field.Info,
                field.Hash,
                field.LastSentValue,
                field.Epsilon,
                field.InterestGroup,
                field.SendMode,
                field.Getter);
        }

        public ulong GetAndClearDirtyBits() => _behaviour.GetAndClearDirtyBits();
        public void MarkAllDirty() => _behaviour.MarkAllDirty();

        public void MarkSyncVarDirty(int fieldHash)
            => _behaviour.SetSyncVarValue(fieldHash, _behaviour.GetSyncVarValue(fieldHash));

        public void SyncLastSentValues()
        {
            EnsureVariantCacheReady();
            var getters = _typeCache.VariantGetters;
            for (int i = 0; i < _lastSentVariants.Length; i++)
                _lastSentVariants[i] = getters[i](_behaviour);
            // Protocol 22 perf fix: CollectChangesFast reads _lastSentVariants only; calling
            // _behaviour.SyncLastSentValues() boxed every value-type SyncVar at 30 Hz (~10,800 boxes/s).
        }
        /// <summary>perf/net M6: last-sent values of the fields that were just sent (the values that went out).</summary>
        internal void SyncLastSentValuesFor(Dictionary<(int Group, PacketSendMode Mode), List<(int Hash, Variant Value)>> sent)
        {
            EnsureVariantCacheReady();
            var fields = _behaviour.SyncVarFields;
            foreach (var list in sent.Values)
            {
                for (int k = 0; k < list.Count; k++)
                {
                    int hash = list[k].Hash;
                    for (int i = 0; i < fields.Count && i < _lastSentVariants.Length; i++)
                    {
                        if (fields[i].Hash != hash) continue;
                        _lastSentVariants[i] = list[k].Value;
                        break;
                    }
                }
            }
        }

        public ulong SyncVarDirtyBits => _behaviour.SyncVarDirtyBits;

        public void ApplySyncVar(int fieldHash, object value, long timestamp)
            => _behaviour.ApplySyncVar(fieldHash, value, timestamp);

        public void InvokeCommand(int methodHash, byte[] args) => _behaviour.InvokeCommand(methodHash, args);
        public void InvokeClientRpc(int methodHash, byte[] args) => _behaviour.InvokeClientRpc(methodHash, args);
        public void InvokeTargetRpc(int methodHash, byte[] args) => _behaviour.InvokeTargetRpc(methodHash, args);

        public System.Collections.Generic.IReadOnlyList<RpcDescriptor> Commands
            => Convert(_behaviour.Commands);

        public System.Collections.Generic.IReadOnlyList<RpcDescriptor> ClientRpcs
            => Convert(_behaviour.ClientRpcs);

        public System.Collections.Generic.IReadOnlyList<RpcDescriptor> TargetRpcs
            => Convert(_behaviour.TargetRpcs);

        private static System.Collections.Generic.IReadOnlyList<RpcDescriptor> Convert(
            System.Collections.Generic.IReadOnlyDictionary<int, NetworkBehaviour.CachedMethod> methods)
        {
            var list = new System.Collections.Generic.List<RpcDescriptor>(methods.Count);
            foreach (var kvp in methods)
            {
                var m = kvp.Value;
                list.Add(new RpcDescriptor
                {
                    Name = m.Info?.Name ?? kvp.Key.ToString(),
                    Hash = m.Hash,
                    ArgTypes = m.ArgTypes,
                    InterestGroup = m.InterestGroup,
                });
            }
            return list;
        }
    }
}
