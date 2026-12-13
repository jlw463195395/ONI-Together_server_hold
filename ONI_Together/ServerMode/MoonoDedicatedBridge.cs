#nullable enable
using System;
using System.Reflection;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Cached, null-safe, zero-throw reflection bridge to <c>OniMoono.Engine.DedicatedServerRuntime</c>.
    /// Compiles cleanly against vanilla Unity assemblies and degrades to safe no-ops on Mono or stock Moono.
    /// </summary>
    public static class MoonoDedicatedBridge
    {
        private const string RuntimeTypeName = "OniMoono.Engine.DedicatedServerRuntime";
        private const BindingFlags StaticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

        private static readonly object InitLock = new object();
        private static volatile bool _initialized;

        private static Func<bool>? _isDedicatedGetter;
        private static PropertyInfo? _isDedicatedProp;
        private static FieldInfo? _isDedicatedField;
        private static MethodInfo? _isDedicatedMethod;
        private static Func<string?>? _runHomeGetter;
        private static PropertyInfo? _runHomeProp;
        private static FieldInfo? _runHomeField;
        private static System.Action? _wakeFrameSleepDelegate;
        private static MethodInfo? _wakeFrameSleep;
        private static Action<bool>? _setSkipCanvasBuildDelegate;
        private static MethodInfo? _setSkipCanvasBuild;
        private static PropertyInfo? _skipCanvasBuildProp;
        private static Action<bool>? _setSkipCanvasUpdateDelegate;
        private static MethodInfo? _setSkipCanvasUpdate;
        private static PropertyInfo? _skipCanvasUpdateProp;
        private static MethodInfo? _registerShutdownCallback;
        private static System.Action? _completeShutdownDelegate;
        private static MethodInfo? _completeShutdown;
        private static Func<bool>? _supportsMemorySnapshotGetter;
        private static PropertyInfo? _supportsMemorySnapshotProp;
        private static FieldInfo? _supportsMemorySnapshotField;
        private static System.Action? _beginMemorySnapshotDelegate;
        private static MethodInfo? _beginMemorySnapshot;
        private static MethodInfo? _tryTakeMemorySnapshot;
        private static System.Action? _endMemorySnapshotDelegate;
        private static MethodInfo? _endMemorySnapshot;
        private static Func<byte[]?, byte[]?, int, byte[]?>? _compressMemorySnapshotDelegate;
        private static MethodInfo? _compressMemorySnapshot;
        private static System.Action? _waitAllBackgroundSavesDelegate;
        private static MethodInfo? _waitAllBackgroundSaves;

        private static void EnsureInitialized()
        {
            if (_initialized)
                return;

            lock (InitLock)
            {
                if (_initialized)
                    return;

                try
                {
                    BindTypeLocked(FindRuntimeType());
                }
                catch
                {
                    // Never throw during reflection discovery on any runtime.
                }
                finally
                {
                    _initialized = true;
                }
            }
        }

        internal static void BindForTest(Type? runtimeType)
        {
            lock (InitLock)
            {
                ClearBindingsLocked();
                try
                {
                    BindTypeLocked(runtimeType);
                }
                catch
                {
                    ClearBindingsLocked();
                }
                _initialized = true;
            }
        }

        internal static void ResetForTest()
        {
            lock (InitLock)
            {
                ClearBindingsLocked();
                _initialized = false;
            }
        }

        private static void ClearBindingsLocked()
        {
            _isDedicatedGetter = null;
            _isDedicatedProp = null;
            _isDedicatedField = null;
            _isDedicatedMethod = null;
            _runHomeGetter = null;
            _runHomeProp = null;
            _runHomeField = null;
            _wakeFrameSleepDelegate = null;
            _wakeFrameSleep = null;
            _setSkipCanvasBuildDelegate = null;
            _setSkipCanvasBuild = null;
            _skipCanvasBuildProp = null;
            _setSkipCanvasUpdateDelegate = null;
            _setSkipCanvasUpdate = null;
            _skipCanvasUpdateProp = null;
            _registerShutdownCallback = null;
            _completeShutdownDelegate = null;
            _completeShutdown = null;
            _supportsMemorySnapshotGetter = null;
            _supportsMemorySnapshotProp = null;
            _supportsMemorySnapshotField = null;
            _beginMemorySnapshotDelegate = null;
            _beginMemorySnapshot = null;
            _tryTakeMemorySnapshot = null;
            _endMemorySnapshotDelegate = null;
            _endMemorySnapshot = null;
            _compressMemorySnapshotDelegate = null;
            _compressMemorySnapshot = null;
            _waitAllBackgroundSavesDelegate = null;
            _waitAllBackgroundSaves = null;
        }

        private static T? TryCreateDelegate<T>(MethodInfo? method) where T : Delegate
        {
            if (method == null)
                return null;
            try
            {
                return Delegate.CreateDelegate(typeof(T), method, throwOnBindFailure: false) as T;
            }
            catch
            {
                return null;
            }
        }

        private static void BindTypeLocked(Type? runtimeType)
        {
            if (runtimeType == null)
                return;

            // Real OniMoono.Engine.DedicatedServerRuntime exposes `public static bool IsDedicatedServer`.
            // Check it first, then keep legacy/fallback aliases.
            _isDedicatedProp = runtimeType.GetProperty("IsDedicatedServer", StaticFlags)
                ?? runtimeType.GetProperty("IsDedicatedEngine", StaticFlags)
                ?? runtimeType.GetProperty("IsDedicated", StaticFlags);
            _isDedicatedField = runtimeType.GetField("IsDedicatedServer", StaticFlags)
                ?? runtimeType.GetField("IsDedicatedEngine", StaticFlags)
                ?? runtimeType.GetField("IsDedicated", StaticFlags);
            _isDedicatedMethod = runtimeType.GetMethod("GetIsDedicatedEngine", StaticFlags, null, Type.EmptyTypes, null);
            _isDedicatedGetter = TryCreateDelegate<Func<bool>>(_isDedicatedProp?.GetGetMethod(nonPublic: true))
                ?? TryCreateDelegate<Func<bool>>(_isDedicatedMethod);

            _runHomeProp = runtimeType.GetProperty("RunHome", StaticFlags);
            _runHomeField = runtimeType.GetField("RunHome", StaticFlags);
            _runHomeGetter = TryCreateDelegate<Func<string?>>(_runHomeProp?.GetGetMethod(nonPublic: true));

            _wakeFrameSleep = runtimeType.GetMethod("WakeFrameSleep", StaticFlags, null, Type.EmptyTypes, null);
            _wakeFrameSleepDelegate = TryCreateDelegate<System.Action>(_wakeFrameSleep);

            _setSkipCanvasBuild = runtimeType.GetMethod("SetSkipCanvasBuild", StaticFlags, null, new[] { typeof(bool) }, null);
            _skipCanvasBuildProp = runtimeType.GetProperty("SkipCanvasBuild", StaticFlags);
            _setSkipCanvasBuildDelegate = TryCreateDelegate<Action<bool>>(_setSkipCanvasBuild)
                ?? TryCreateDelegate<Action<bool>>(_skipCanvasBuildProp?.GetSetMethod(nonPublic: true));

            _setSkipCanvasUpdate = runtimeType.GetMethod("SetSkipCanvasUpdate", StaticFlags, null, new[] { typeof(bool) }, null);
            _skipCanvasUpdateProp = runtimeType.GetProperty("SkipCanvasUpdate", StaticFlags);
            _setSkipCanvasUpdateDelegate = TryCreateDelegate<Action<bool>>(_setSkipCanvasUpdate)
                ?? TryCreateDelegate<Action<bool>>(_skipCanvasUpdateProp?.GetSetMethod(nonPublic: true));

            _registerShutdownCallback = runtimeType.GetMethod("RegisterShutdownCallback", StaticFlags, null, new[] { typeof(System.Action) }, null);
            _completeShutdown = runtimeType.GetMethod("CompleteShutdown", StaticFlags, null, Type.EmptyTypes, null);
            _completeShutdownDelegate = TryCreateDelegate<System.Action>(_completeShutdown);

            _supportsMemorySnapshotProp = runtimeType.GetProperty("SupportsMemorySnapshot", StaticFlags);
            _supportsMemorySnapshotField = runtimeType.GetField("SupportsMemorySnapshot", StaticFlags);
            _supportsMemorySnapshotGetter = TryCreateDelegate<Func<bool>>(_supportsMemorySnapshotProp?.GetGetMethod(nonPublic: true));

            _beginMemorySnapshot = runtimeType.GetMethod("BeginMemorySnapshot", StaticFlags, null, Type.EmptyTypes, null);
            _beginMemorySnapshotDelegate = TryCreateDelegate<System.Action>(_beginMemorySnapshot);
            _tryTakeMemorySnapshot = runtimeType.GetMethod(
                "TryTakeMemorySnapshot",
                StaticFlags,
                null,
                new[] { typeof(byte[]).MakeByRefType(), typeof(byte[]).MakeByRefType(), typeof(int).MakeByRefType() },
                null);
            _endMemorySnapshot = runtimeType.GetMethod("EndMemorySnapshot", StaticFlags, null, Type.EmptyTypes, null);
            _endMemorySnapshotDelegate = TryCreateDelegate<System.Action>(_endMemorySnapshot);
            _compressMemorySnapshot = runtimeType.GetMethod(
                "CompressMemorySnapshot",
                StaticFlags,
                null,
                new[] { typeof(byte[]), typeof(byte[]), typeof(int) },
                null);
            _compressMemorySnapshotDelegate = TryCreateDelegate<Func<byte[]?, byte[]?, int, byte[]?>>(_compressMemorySnapshot);
            _waitAllBackgroundSaves = runtimeType.GetMethod("WaitAllBackgroundSaves", StaticFlags, null, Type.EmptyTypes, null);
            _waitAllBackgroundSavesDelegate = TryCreateDelegate<System.Action>(_waitAllBackgroundSaves);
        }

        private static Type? FindRuntimeType()
        {
            try
            {
                var direct = Type.GetType(RuntimeTypeName, throwOnError: false);
                if (direct != null)
                    return direct;
            }
            catch { }

            try
            {
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    try
                    {
                        var found = assemblies[i]?.GetType(RuntimeTypeName, throwOnError: false);
                        if (found != null)
                            return found;
                    }
                    catch { }
                }
            }
            catch { }

            return null;
        }

        public static bool IsDedicatedEngine
        {
            get
            {
                EnsureInitialized();
                try
                {
                    var getter = _isDedicatedGetter;
                    if (getter != null)
                        return getter();
                    if (_isDedicatedProp != null)
                        return Convert.ToBoolean(_isDedicatedProp.GetValue(null));
                    if (_isDedicatedField != null)
                        return Convert.ToBoolean(_isDedicatedField.GetValue(null));
                    if (_isDedicatedMethod != null)
                        return Convert.ToBoolean(_isDedicatedMethod.Invoke(null, null));
                }
                catch { }
                return false;
            }
        }

        public static string? RunHomeDirectory
        {
            get
            {
                EnsureInitialized();
                try
                {
                    var getter = _runHomeGetter;
                    if (getter != null)
                        return getter();
                    if (_runHomeProp != null)
                        return _runHomeProp.GetValue(null) as string;
                    if (_runHomeField != null)
                        return _runHomeField.GetValue(null) as string;
                }
                catch { }
                return null;
            }
        }

        public static void WakeFrameSleep()
        {
            EnsureInitialized();
            var del = _wakeFrameSleepDelegate;
            if (del != null)
            {
                try { del(); }
                catch { }
                return;
            }
            if (_wakeFrameSleep == null)
                return;
            try { _wakeFrameSleep.Invoke(null, null); }
            catch { }
        }

        public static void SetSkipCanvasBuild(bool skip)
        {
            EnsureInitialized();
            try
            {
                var del = _setSkipCanvasBuildDelegate;
                if (del != null)
                    del(skip);
                else if (_setSkipCanvasBuild != null)
                    _setSkipCanvasBuild.Invoke(null, new object[] { skip });
                else if (_skipCanvasBuildProp != null && _skipCanvasBuildProp.CanWrite)
                    _skipCanvasBuildProp.SetValue(null, skip);
            }
            catch { }
        }

        public static void SetSkipCanvasUpdate(bool skip)
        {
            EnsureInitialized();
            try
            {
                var del = _setSkipCanvasUpdateDelegate;
                if (del != null)
                    del(skip);
                else if (_setSkipCanvasUpdate != null)
                    _setSkipCanvasUpdate.Invoke(null, new object[] { skip });
                else if (_skipCanvasUpdateProp != null && _skipCanvasUpdateProp.CanWrite)
                    _skipCanvasUpdateProp.SetValue(null, skip);
            }
            catch { }
        }

        public static void RegisterShutdownCallback(System.Action? callback)
        {
            EnsureInitialized();
            if (callback == null || _registerShutdownCallback == null)
                return;
            try { _registerShutdownCallback.Invoke(null, new object[] { callback }); }
            catch { }
        }

        public static void CompleteShutdown()
        {
            EnsureInitialized();
            try
            {
                var del = _completeShutdownDelegate;
                if (del != null)
                    del();
                else if (_completeShutdown != null)
                    _completeShutdown.Invoke(null, null);
            }
            catch { }
        }

        public static bool SupportsMemorySnapshot
        {
            get
            {
                EnsureInitialized();
                try
                {
                    var getter = _supportsMemorySnapshotGetter;
                    if (getter != null)
                        return getter();
                    if (_supportsMemorySnapshotProp != null)
                        return Convert.ToBoolean(_supportsMemorySnapshotProp.GetValue(null));
                    if (_supportsMemorySnapshotField != null)
                        return Convert.ToBoolean(_supportsMemorySnapshotField.GetValue(null));
                }
                catch { }
                return false;
            }
        }

        public static void BeginMemorySnapshot()
        {
            EnsureInitialized();
            try
            {
                var del = _beginMemorySnapshotDelegate;
                if (del != null)
                    del();
                else if (_beginMemorySnapshot != null)
                    _beginMemorySnapshot.Invoke(null, null);
            }
            catch { }
        }

        public static bool TryTakeMemorySnapshot(out byte[]? header, out byte[]? uncompressedBody, out int bodyLength)
        {
            header = null;
            uncompressedBody = null;
            bodyLength = 0;

            EnsureInitialized();
            if (_tryTakeMemorySnapshot == null)
                return false;

            try
            {
                var args = new object?[] { null, null, 0 };
                object? result = _tryTakeMemorySnapshot.Invoke(null, args);
                if (result is bool ok && ok)
                {
                    header = args[0] as byte[];
                    uncompressedBody = args[1] as byte[];
                    bodyLength = args[2] is int len ? len : 0;
                    return true;
                }
            }
            catch { }

            return false;
        }

        public static void EndMemorySnapshot()
        {
            EnsureInitialized();
            try
            {
                var del = _endMemorySnapshotDelegate;
                if (del != null)
                    del();
                else if (_endMemorySnapshot != null)
                    _endMemorySnapshot.Invoke(null, null);
            }
            catch { }
        }

        public static byte[]? CompressMemorySnapshot(byte[]? header, byte[]? uncompressedBody, int bodyLength)
        {
            EnsureInitialized();
            try
            {
                var del = _compressMemorySnapshotDelegate;
                if (del != null)
                    return del(header, uncompressedBody, bodyLength);
                if (_compressMemorySnapshot != null)
                    return _compressMemorySnapshot.Invoke(null, new object?[] { header, uncompressedBody, bodyLength }) as byte[];
            }
            catch { }
            return null;
        }

        public static void WaitAllBackgroundSaves()
        {
            EnsureInitialized();
            try
            {
                var del = _waitAllBackgroundSavesDelegate;
                if (del != null)
                    del();
                else if (_waitAllBackgroundSaves != null)
                    _waitAllBackgroundSaves.Invoke(null, null);
            }
            catch { }
        }
    }
}
