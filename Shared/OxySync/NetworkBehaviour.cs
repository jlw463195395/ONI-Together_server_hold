using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Linq.Expressions;
using LinqExpr = System.Linq.Expressions.Expression;
using Shared.Helpers;
using Shared.OxySync.Attributes;

namespace Shared.OxySync
{
    public abstract class NetworkBehaviour : KMonoBehaviour
    {
        private const BindingFlags FLAGS = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        public static event Action<NetworkBehaviour>? OnSpawned;
        public static event Action<NetworkBehaviour>? OnBehaviourCleanUp;

        public static Func<bool>? IsHostQuery;
        public static Func<bool>? IsClientQuery;
        public static Func<bool>? InSessionQuery;

        public static Func<int, int, int, byte[], int, bool>? SendCommandToHost;
        public static Func<int, int, int, byte[], int, bool>? SendClientRpcToAll;
        public static Func<int, int, int, int, byte[], int, bool>? SendClientRpcToGroup;
        public static Func<ulong, int, int, int, byte[], int, bool>? SendTargetRpcToPlayer;

        public static Func<NetworkBehaviour, int>? NetIdQuery;
        public static Action<NetworkBehaviour, int>? NetIdSetter;
        public static Action<string>? LogWarning;
        public static Func<ulong>? LocalUserIdQuery;

        private static readonly Dictionary<Type, BehaviourTypeMetadata> MetadataCache = new();
        private static readonly IReadOnlyDictionary<int, CachedMethod> EmptyMethods = new Dictionary<int, CachedMethod>();

        private BehaviourTypeMetadata? _meta;
        private SyncVarField[]? _syncVarFields;
        private Dictionary<int, CachedMethod>? _commandMethods;
        private Dictionary<int, CachedMethod>? _clientRpcMethods;
        private Dictionary<int, CachedMethod>? _targetRpcMethods;
        private ulong _syncVarDirtyBits;
        private Dictionary<int, int>? _syncVarHashToIndex;

        protected bool isServer => IsHostQuery?.Invoke() ?? false;
        protected bool isClient => IsClientQuery?.Invoke() ?? false;
        protected bool inSession => InSessionQuery?.Invoke() ?? false;

        public virtual int NetId
        {
            get => NetIdQuery?.Invoke(this) ?? 0;
            set => NetIdSetter?.Invoke(this, value);
        }

        public float SyncInterval = 0.5f;
        public double _lastSyncTime;
        public double _lastActiveSyncTime;
        public object? _cachedIdentityObj;
        public int InterestGroup { get; set; } = -1;
        public int BehaviourId { get; set; } = -1;

        public IReadOnlyList<SyncVarField> SyncVarFields =>
            _syncVarFields ?? (IReadOnlyList<SyncVarField>)Array.Empty<SyncVarField>();

        public IReadOnlyDictionary<int, CachedMethod> Commands =>
            _commandMethods ?? EmptyMethods;

        public IReadOnlyDictionary<int, CachedMethod> ClientRpcs =>
            _clientRpcMethods ?? EmptyMethods;

        public IReadOnlyDictionary<int, CachedMethod> TargetRpcs =>
            _targetRpcMethods ?? EmptyMethods;

        public struct SyncVarField
        {
            public FieldInfo Info;
            public int Hash;
            public object? LastSentValue;
            public MethodInfo? Hook;
            public float Epsilon;
            public int InterestGroup;
            public int SendMode;
            public Func<object, object?>? Getter;
            internal Action<object, object?>? Setter;
            internal Action<object, object?, object?>? HookInvoker;

            internal object? ReadValue(object instance) =>
                Getter != null ? Getter(instance) : Info.GetValue(instance);

            internal void WriteValue(object instance, object? value)
            {
                if (Setter != null)
                    Setter(instance, value);
                else
                    Info.SetValue(instance, value);
            }
        }

        public struct CachedMethod
        {
            public MethodInfo Info;
            public int Hash;
            public Type[] ArgTypes;
            public int InterestGroup;
            public int SendMode;
            public bool IncludeHost;
            internal bool RequireServer;
            internal bool RequireClient;
            internal bool RequireHost;
        }

        private sealed class BehaviourTypeMetadata
        {
            public int BehaviourId;
            public SyncVarField[] SyncVarTemplates = Array.Empty<SyncVarField>();
            public Dictionary<int, int>? SyncVarHashToIndex;
            public Dictionary<int, CachedMethod>? Commands;
            public Dictionary<int, CachedMethod>? ClientRpcs;
            public Dictionary<int, CachedMethod>? TargetRpcs;
        }

        public override void OnSpawn()
        {
            base.OnSpawn();
            var meta = GetOrBuildMetadata(GetType());
            _meta = meta;
            BehaviourId = meta.BehaviourId;
            InitializeFromMetadata(meta);
            OnSpawned?.Invoke(this);
        }

        private static BehaviourTypeMetadata GetOrBuildMetadata(Type type)
        {
            if (MetadataCache.TryGetValue(type, out var cached))
                return cached;

            var meta = new BehaviourTypeMetadata
            {
                BehaviourId = DeterministicHash.Hash32(type.FullName ?? type.Name),
            };

            int classDefaultGroup = type.GetCustomAttribute<InterestGroupAttribute>()?.Group ?? -1;

            var fields = GetFieldsIncludingBaseTypes(type);
            var syncList = new List<SyncVarField>();
            foreach (var field in fields)
            {
                var attr = field.GetCustomAttribute<SyncVarAttribute>();
                if (attr == null) continue;

                MethodInfo? hook = null;
                if (!string.IsNullOrEmpty(attr.Hook))
                    hook = type.GetMethod(attr.Hook, FLAGS);

                int group = attr.InterestGroup != -1 ? attr.InterestGroup : classDefaultGroup;

                syncList.Add(new SyncVarField
                {
                    Info = field,
                    Hash = DeterministicHash.Hash32(field.Name),
                    LastSentValue = null,
                    Hook = hook,
                    Epsilon = attr.Epsilon,
                    InterestGroup = group,
                    SendMode = attr.SendMode,
                    Getter = CompileGetter(field),
                    Setter = CompileSetter(field),
                    HookInvoker = hook != null ? CompileHook(hook) : null,
                });
            }

            if (syncList.Count > 64)
                throw new InvalidOperationException($"[OxySync] {type.Name} declares {syncList.Count} [SyncVar] fields; the limit is 64.");

            meta.SyncVarTemplates = syncList.Count > 0 ? syncList.ToArray() : Array.Empty<SyncVarField>();
            if (syncList.Count > 0)
            {
                var hashToIdx = new Dictionary<int, int>(syncList.Count);
                for (int i = 0; i < syncList.Count; i++)
                    hashToIdx[syncList[i].Hash] = i;
                meta.SyncVarHashToIndex = hashToIdx;
            }

            var methods = GetMethodsIncludingBaseTypes(type);
            foreach (var method in methods)
            {
                var cmdAttr = method.GetCustomAttribute<CommandAttribute>();
                if (cmdAttr != null)
                {
                    ValidateMethodPrefix(method, "Cmd", "Command");
                    (meta.Commands ??= new())[DeterministicHash.Hash32(method.Name)] = MakeCachedMethod(method, cmdAttr);
                }
                var rpcAttr = method.GetCustomAttribute<ClientRpcAttribute>();
                if (rpcAttr != null)
                {
                    ValidateMethodPrefix(method, "Rpc", "ClientRpc");
                    (meta.ClientRpcs ??= new())[DeterministicHash.Hash32(method.Name)] = MakeCachedMethod(method, rpcAttr, classDefaultGroup);
                }
                var tgtAttr = method.GetCustomAttribute<TargetRpcAttribute>();
                if (tgtAttr != null)
                {
                    ValidateMethodPrefix(method, "Target", "TargetRpc");
                    (meta.TargetRpcs ??= new())[DeterministicHash.Hash32(method.Name)] = MakeCachedMethod(method, tgtAttr);
                }
            }

            MetadataCache[type] = meta;
            return meta;
        }

        private void InitializeFromMetadata(BehaviourTypeMetadata meta)
        {
            _commandMethods = meta.Commands;
            _clientRpcMethods = meta.ClientRpcs;
            _targetRpcMethods = meta.TargetRpcs;
            _syncVarHashToIndex = meta.SyncVarHashToIndex;
            _syncVarDirtyBits = 0;

            var templates = meta.SyncVarTemplates;
            if (templates.Length == 0)
            {
                _syncVarFields = Array.Empty<SyncVarField>();
                return;
            }

            var fields = new SyncVarField[templates.Length];
            for (int i = 0; i < templates.Length; i++)
            {
                var f = templates[i];
                f.LastSentValue = f.ReadValue(this);
                fields[i] = f;
            }
            _syncVarFields = fields;
        }

        private static Func<object, object?> CompileGetter(FieldInfo field)
        {
            try
            {
                var inst = LinqExpr.Parameter(typeof(object), "inst");
                var cast = LinqExpr.Convert(inst, field.DeclaringType!);
                var access = LinqExpr.Field(cast, field);
                var box = LinqExpr.Convert(access, typeof(object));
                return LinqExpr.Lambda<Func<object, object?>>(box, inst).Compile();
            }
            catch
            {
                return obj => field.GetValue(obj);
            }
        }

        private static Action<object, object?> CompileSetter(FieldInfo field)
        {
            try
            {
                var inst = LinqExpr.Parameter(typeof(object), "inst");
                var val = LinqExpr.Parameter(typeof(object), "val");
                var castInst = LinqExpr.Convert(inst, field.DeclaringType!);
                LinqExpr convertedVal = field.FieldType.IsValueType
                    ? LinqExpr.Condition(
                        LinqExpr.Equal(val, LinqExpr.Constant(null, typeof(object))),
                        LinqExpr.Default(field.FieldType),
                        LinqExpr.Convert(val, field.FieldType))
                    : (LinqExpr)LinqExpr.Convert(val, field.FieldType);
                var assign = LinqExpr.Assign(LinqExpr.Field(castInst, field), convertedVal);
                return LinqExpr.Lambda<Action<object, object?>>(assign, inst, val).Compile();
            }
            catch
            {
                return (obj, v) => field.SetValue(obj, v);
            }
        }

        private static Action<object, object?, object?>? CompileHook(MethodInfo hook)
        {
            try
            {
                var pars = hook.GetParameters();
                if (pars.Length != 2)
                    return null;
                var inst = LinqExpr.Parameter(typeof(object), "inst");
                var oldP = LinqExpr.Parameter(typeof(object), "oldVal");
                var newP = LinqExpr.Parameter(typeof(object), "newVal");
                var castInst = LinqExpr.Convert(inst, hook.DeclaringType!);
                LinqExpr ConvertArg(ParameterExpression p, Type targetType) =>
                    targetType.IsValueType
                        ? LinqExpr.Condition(
                            LinqExpr.Equal(p, LinqExpr.Constant(null, typeof(object))),
                            LinqExpr.Default(targetType),
                            LinqExpr.Convert(p, targetType))
                        : (LinqExpr)LinqExpr.Convert(p, targetType);
                var call = LinqExpr.Call(castInst, hook, ConvertArg(oldP, pars[0].ParameterType), ConvertArg(newP, pars[1].ParameterType));
                return LinqExpr.Lambda<Action<object, object?, object?>>(call, inst, oldP, newP).Compile();
            }
            catch
            {
                return null;
            }
        }

        public virtual void RefreshHostSyncVars() { }

        public override void OnCleanUp()
        {
            OnBehaviourCleanUp?.Invoke(this);
            base.OnCleanUp();
        }

        /// <summary>
        /// KMonoBehaviour.OnDestroy calls OnForcedCleanUp on every path but skips OnCleanUp
        /// while a scene is loading, which is what a client does on every hard sync. Without
        /// this the old world's behaviours stay registered (native and API alike). Both fire
        /// on a normal destroy; unregistering twice is a no-op.
        /// </summary>
        public override void OnForcedCleanUp()
        {
            OnBehaviourCleanUp?.Invoke(this);
            base.OnForcedCleanUp();
        }

        private static IEnumerable<FieldInfo> GetFieldsIncludingBaseTypes(Type type)
        {
            var type_ = type;
            while (type_ != null)
            {
                foreach (var field in type_.GetFields(FLAGS | BindingFlags.DeclaredOnly))
                    yield return field;

                type_ = type_.BaseType;
            }
        }

        private static IEnumerable<MethodInfo> GetMethodsIncludingBaseTypes(Type type)
        {
            var type_ = type;
            while (type_ != null)
            {
                foreach (var method in type_.GetMethods(FLAGS | BindingFlags.DeclaredOnly))
                    yield return method;

                type_ = type_.BaseType;
            }
        }

        private static void ValidateMethodPrefix(MethodInfo method, string expectedPrefix, string attributeName)
        {
            if (!method.Name.StartsWith(expectedPrefix, StringComparison.Ordinal))
            {
                LogWarning?.Invoke(
                    $"[OxySync] Method '{method.Name}' has [{attributeName}] but name doesn't start with '{expectedPrefix}'. " +
                    $"Rename to '{expectedPrefix}{method.Name}' to follow convention."
                );
            }
        }

        private static CachedMethod MakeCachedMethod(MethodInfo method, CommandAttribute attr)
        {
            return new CachedMethod
            {
                Info = method,
                Hash = DeterministicHash.Hash32(method.Name),
                ArgTypes = method.GetParameters().Select(p => p.ParameterType).ToArray(),
                InterestGroup = -1,
                SendMode = attr.SendMode,
                RequireServer = method.GetCustomAttribute<ServerAttribute>() != null,
                RequireClient = method.GetCustomAttribute<ClientAttribute>() != null,
                RequireHost = attr.RequiresHost,
            };
        }

        private static CachedMethod MakeCachedMethod(MethodInfo method, ClientRpcAttribute attr, int classDefaultGroup)
        {
            return new CachedMethod
            {
                Info = method,
                Hash = DeterministicHash.Hash32(method.Name),
                ArgTypes = method.GetParameters().Select(p => p.ParameterType).ToArray(),
                InterestGroup = attr.InterestGroup != -1 ? attr.InterestGroup : classDefaultGroup,
                SendMode = attr.SendMode,
                IncludeHost = attr.IncludeHost,
                RequireServer = method.GetCustomAttribute<ServerAttribute>() != null,
                RequireClient = method.GetCustomAttribute<ClientAttribute>() != null,
            };
        }

        private static CachedMethod MakeCachedMethod(MethodInfo method, TargetRpcAttribute attr)
        {
            return new CachedMethod
            {
                Info = method,
                Hash = DeterministicHash.Hash32(method.Name),
                ArgTypes = method.GetParameters().Select(p => p.ParameterType).ToArray(),
                InterestGroup = -1,
                SendMode = attr.SendMode,
                RequireServer = method.GetCustomAttribute<ServerAttribute>() != null,
                RequireClient = method.GetCustomAttribute<ClientAttribute>() != null,
            };
        }

        protected void CallCommand(string methodName, params object[] args)
        {
            if (!inSession) return;

            var hash = DeterministicHash.Hash32(methodName);

            if (_commandMethods == null || !_commandMethods.ContainsKey(hash))
            {
                LogWarning?.Invoke($"[OxySync] '{methodName}' is not a registered Command on {GetType().Name}.");
                return;
            }

            var argTypes = GetCommandArgTypes(hash);
            var serialized = RpcSerializer.Serialize(args, argTypes);

            if (isServer)
            {
                InvokeCommand(hash, serialized);
                return;
            }

            var sendMode = GetCommandSendMode(hash);
            SendCommandToHost?.Invoke(NetId, BehaviourId, hash, serialized, sendMode);
        }

        protected void CallCommand(Expression<Action> expr)
        {
            if (expr.Body is MethodCallExpression mce)
                CallCommand(mce.Method.Name, ExtractArgs(expr));
        }

        protected void CallCommand(Delegate method, params object[] args)
        {
            CallCommand(method.Method.Name, args);
        }

        private static object?[] ExtractArgs(Expression<Action> expr)
        {
            if (expr.Body is not MethodCallExpression mce)
                throw new ArgumentException("Expression must be a method call.");
            return mce.Arguments.Select(a => EvaluateExpression(a)).ToArray();
        }

        private static object? EvaluateExpression(System.Linq.Expressions.Expression expression)
        {
            if (expression is ConstantExpression constant)
                return constant.Value;
            return System.Linq.Expressions.Expression.Lambda<Func<object?>>(
                System.Linq.Expressions.Expression.Convert(expression, typeof(object))
            ).Compile()();
        }

        protected void CallClientRpc(string methodName, params object[] args)
        {
            if (!inSession || !isServer) return;

            var hash = DeterministicHash.Hash32(methodName);

            if (_clientRpcMethods == null || !_clientRpcMethods.ContainsKey(hash))
            {
                LogWarning?.Invoke($"[OxySync] '{methodName}' is not a registered ClientRpc on {GetType().Name}.");
                return;
            }

            var argTypes = GetClientRpcArgTypes(hash);
            var serialized = RpcSerializer.Serialize(args, argTypes);

            int group = GetClientRpcGroup(hash);
            if (group == -1) group = InterestGroup;
            var sendMode = GetClientRpcSendMode(hash);
            if (group == -1)
                SendClientRpcToAll?.Invoke(NetId, BehaviourId, hash, serialized, sendMode);
            else
                SendClientRpcToGroup?.Invoke(group, NetId, BehaviourId, hash, serialized, sendMode);

            if (GetClientRpcIncludeHost(hash))
                InvokeClientRpc(hash, serialized);
        }

        protected void CallClientRpc(Expression<Action> expr)
        {
            if (expr.Body is MethodCallExpression mce)
                CallClientRpc(mce.Method.Name, ExtractArgs(expr));
        }

        protected void CallClientRpc(Delegate method, params object[] args)
        {
            CallClientRpc(method.Method.Name, args);
        }

        protected void CallClientRpc(int interestGroup, string methodName, params object[] args)
        {
            if (!inSession || !isServer) return;

            var hash = DeterministicHash.Hash32(methodName);

            if (_clientRpcMethods == null || !_clientRpcMethods.ContainsKey(hash))
            {
                LogWarning?.Invoke($"[OxySync] '{methodName}' is not a registered ClientRpc on {GetType().Name}.");
                return;
            }

            var argTypes = GetClientRpcArgTypes(hash);
            var serialized = RpcSerializer.Serialize(args, argTypes);

            var sendMode = GetClientRpcSendMode(hash);
            if (interestGroup == -1)
                SendClientRpcToAll?.Invoke(NetId, BehaviourId, hash, serialized, sendMode);
            else
                SendClientRpcToGroup?.Invoke(interestGroup, NetId, BehaviourId, hash, serialized, sendMode);

            if (GetClientRpcIncludeHost(hash))
                InvokeClientRpc(hash, serialized);
        }

        protected void CallClientRpc(int interestGroup, Expression<Action> expr)
        {
            if (expr.Body is MethodCallExpression mce)
                CallClientRpc(interestGroup, mce.Method.Name, ExtractArgs(expr));
        }

        protected void CallClientRpc(int interestGroup, Delegate method, params object[] args)
        {
            CallClientRpc(interestGroup, method.Method.Name, args);
        }

        protected void CallTargetRpc(ulong targetPlayer, string methodName, params object[] args)
        {
            if (!inSession || !isServer) return;

            var hash = DeterministicHash.Hash32(methodName);

            if (_targetRpcMethods == null || !_targetRpcMethods.ContainsKey(hash))
            {
                LogWarning?.Invoke($"[OxySync] '{methodName}' is not a registered TargetRpc on {GetType().Name}.");
                return;
            }

            var argTypes = GetTargetRpcArgTypes(hash);
            var serialized = RpcSerializer.Serialize(args, argTypes);

            var sendMode = GetTargetRpcSendMode(hash);
            SendTargetRpcToPlayer?.Invoke(targetPlayer, NetId, BehaviourId, hash, serialized, sendMode);
        }

        protected void CallTargetRpc(ulong targetPlayer, Expression<Action> expr)
        {
            if (expr.Body is MethodCallExpression mce)
                CallTargetRpc(targetPlayer, mce.Method.Name, ExtractArgs(expr));
        }

        protected void CallTargetRpc(ulong targetPlayer, Delegate method, params object[] args)
        {
            CallTargetRpc(targetPlayer, method.Method.Name, args);
        }

        public virtual void ApplySyncVar(int fieldHash, object value, long timestamp = 0)
        {
            if (_syncVarFields == null || _syncVarHashToIndex == null) return;
            if (!_syncVarHashToIndex.TryGetValue(fieldHash, out int i)) return;

            ref var field = ref _syncVarFields[i];
            if (field.Hook == null)
            {
                field.WriteValue(this, value);
                field.LastSentValue = value;
                return;
            }

            var oldValue = field.ReadValue(this);
            field.WriteValue(this, value);
            field.LastSentValue = value;

            if (!Equals(oldValue, value))
            {
                if (field.HookInvoker != null)
                    field.HookInvoker(this, oldValue, value);
                else
                    field.Hook.Invoke(this, new[] { oldValue, value });
            }
        }

        public void InvokeCommand(int methodHash, byte[] args)
        {
            if (_commandMethods == null) return;
            if (!_commandMethods.TryGetValue(methodHash, out var method)) return;
            InvokeMethod(method, args);
        }

        public void InvokeClientRpc(int methodHash, byte[] args)
        {
            if (_clientRpcMethods == null) return;
            if (!_clientRpcMethods.TryGetValue(methodHash, out var method)) return;
            InvokeMethod(method, args);
        }

        public void InvokeTargetRpc(int methodHash, byte[] args)
        {
            if (_targetRpcMethods == null) return;
            if (!_targetRpcMethods.TryGetValue(methodHash, out var method)) return;
            InvokeMethod(method, args);
        }

        private void InvokeMethod(CachedMethod method, byte[] args)
        {
            if (method.RequireServer && !isServer)
            {
                LogWarning?.Invoke($"[OxySync] '{method.Info.Name}' is [Server] but called on client — skipped.");
                return;
            }
            if (method.RequireClient && !isClient)
            {
                LogWarning?.Invoke($"[OxySync] '{method.Info.Name}' is [Client] but called on server — skipped.");
                return;
            }
            if (method.RequireHost && !isServer)
            {
                LogWarning?.Invoke($"[OxySync] Command '{method.Info.Name}' requires host — skipped.");
                return;
            }

            if (method.ArgTypes.Length == 0)
            {
                method.Info.Invoke(this, null);
                return;
            }

            var deserialized = RpcSerializer.Deserialize(args, method.ArgTypes);
            method.Info.Invoke(this, deserialized);
        }

        private Type[] GetCommandArgTypes(int hash)
        {
            if (_commandMethods != null && _commandMethods.TryGetValue(hash, out var m))
                return m.ArgTypes;
            return Array.Empty<Type>();
        }

        private Type[] GetClientRpcArgTypes(int hash)
        {
            if (_clientRpcMethods != null && _clientRpcMethods.TryGetValue(hash, out var m))
                return m.ArgTypes;
            return Array.Empty<Type>();
        }

        private int GetClientRpcGroup(int hash)
        {
            if (_clientRpcMethods != null && _clientRpcMethods.TryGetValue(hash, out var m))
                return m.InterestGroup;
            return -1;
        }

        private bool GetClientRpcIncludeHost(int hash)
        {
            if (_clientRpcMethods != null && _clientRpcMethods.TryGetValue(hash, out var m))
                return m.IncludeHost;
            return false;
        }

        private int GetCommandSendMode(int hash)
        {
            if (_commandMethods != null && _commandMethods.TryGetValue(hash, out var m))
                return m.SendMode;
            return 9; // PacketSendMode.ReliableImmediate
        }

        private int GetClientRpcSendMode(int hash)
        {
            if (_clientRpcMethods != null && _clientRpcMethods.TryGetValue(hash, out var m))
                return m.SendMode;
            return 8; // PacketSendMode.Reliable
        }

        private int GetTargetRpcSendMode(int hash)
        {
            if (_targetRpcMethods != null && _targetRpcMethods.TryGetValue(hash, out var m))
                return m.SendMode;
            return 9; // PacketSendMode.ReliableImmediate
        }

        private Type[] GetTargetRpcArgTypes(int hash)
        {
            if (_targetRpcMethods != null && _targetRpcMethods.TryGetValue(hash, out var m))
                return m.ArgTypes;
            return Array.Empty<Type>();
        }

        public object? GetSyncVarValue(int fieldHash)
        {
            if (_syncVarFields == null || _syncVarHashToIndex == null) return null;
            return _syncVarHashToIndex.TryGetValue(fieldHash, out int i)
                ? _syncVarFields[i].ReadValue(this)
                : null;
        }

        public void SetSyncVarValue(int fieldHash, object value)
        {
            if (_syncVarFields == null || _syncVarHashToIndex == null) return;
            if (!_syncVarHashToIndex.TryGetValue(fieldHash, out int i)) return;

            ref var field = ref _syncVarFields[i];
            field.WriteValue(this, value);
            field.LastSentValue = value;
            _syncVarDirtyBits |= 1UL << i;
        }

        public void SyncLastSentValues()
        {
            if (_syncVarFields == null) return;
            for (int i = 0; i < _syncVarFields.Length; i++)
            {
                ref var field = ref _syncVarFields[i];
                field.LastSentValue = field.ReadValue(this);
            }
        }

        internal object? ReadSyncVarAt(int index)
        {
            return _syncVarFields != null && (uint)index < (uint)_syncVarFields.Length
                ? _syncVarFields[index].ReadValue(this)
                : null;
        }

        /// <summary>
        ///  Flags a specific field hash as dirty
        /// </summary>
        /// <param name="fieldHash"></param>
        protected void MarkSyncVarAsDirty(int fieldHash)
        {
            if (_syncVarHashToIndex != null && _syncVarHashToIndex.TryGetValue(fieldHash, out int idx))
                _syncVarDirtyBits |= 1UL << idx;
        }

        public ulong GetAndClearDirtyBits()
        {
            ulong bits = _syncVarDirtyBits;
            _syncVarDirtyBits = 0;
            return bits;
        }

        /// <summary>
        /// Current 64-bit SyncVar dirty mask; bit i = SyncVar index i (0-63).
        /// Read-only — the mask is consumed and cleared by the sync manager each tick
        /// via <see cref="GetAndClearDirtyBits"/>, so this is the state pending since
        /// the last sync.
        /// </summary>
        public ulong SyncVarDirtyBits => _syncVarDirtyBits;

        public void MarkAllDirty()
        {
            if (_syncVarFields != null)
                _syncVarDirtyBits = _syncVarFields.Length < 64 ? (1UL << _syncVarFields.Length) - 1 : ulong.MaxValue;
        }
    }
}