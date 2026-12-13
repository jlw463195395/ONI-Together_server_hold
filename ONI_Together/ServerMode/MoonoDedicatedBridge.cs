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

        private static PropertyInfo _isDedicatedProp;
        private static FieldInfo _isDedicatedField;
        private static MethodInfo _isDedicatedMethod;
        private static MethodInfo _wakeFrameSleep;
        private static MethodInfo _setSkipCanvasBuild;
        private static PropertyInfo _skipCanvasBuildProp;
        private static MethodInfo _setSkipCanvasUpdate;
        private static PropertyInfo _skipCanvasUpdateProp;
        private static MethodInfo _registerShutdownCallback;
        private static MethodInfo _completeShutdown;
        private static PropertyInfo _supportsMemorySnapshotProp;
        private static FieldInfo _supportsMemorySnapshotField;
        private static MethodInfo _beginMemorySnapshot;
        private static MethodInfo _tryTakeMemorySnapshot;
        private static MethodInfo _endMemorySnapshot;
        private static MethodInfo _compressMemorySnapshot;
        private static MethodInfo _waitAllBackgroundSaves;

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
                    Type runtimeType = FindRuntimeType();
                    if (runtimeType != null)
                    {
                        _isDedicatedProp = runtimeType.GetProperty("IsDedicatedEngine", StaticFlags)
                            ?? runtimeType.GetProperty("IsDedicated", StaticFlags);
                        _isDedicatedField = runtimeType.GetField("IsDedicatedEngine", StaticFlags)
                            ?? runtimeType.GetField("IsDedicated", StaticFlags);
                        _isDedicatedMethod = runtimeType.GetMethod("GetIsDedicatedEngine", StaticFlags, null, Type.EmptyTypes, null);

                        _wakeFrameSleep = runtimeType.GetMethod("WakeFrameSleep", StaticFlags, null, Type.EmptyTypes, null);

                        _setSkipCanvasBuild = runtimeType.GetMethod("SetSkipCanvasBuild", StaticFlags, null, new[] { typeof(bool) }, null);
                        _skipCanvasBuildProp = runtimeType.GetProperty("SkipCanvasBuild", StaticFlags);

                        _setSkipCanvasUpdate = runtimeType.GetMethod("SetSkipCanvasUpdate", StaticFlags, null, new[] { typeof(bool) }, null);
                        _skipCanvasUpdateProp = runtimeType.GetProperty("SkipCanvasUpdate", StaticFlags);

                        _registerShutdownCallback = runtimeType.GetMethod("RegisterShutdownCallback", StaticFlags, null, new[] { typeof(System.Action) }, null);
                        _completeShutdown = runtimeType.GetMethod("CompleteShutdown", StaticFlags, null, Type.EmptyTypes, null);

                        _supportsMemorySnapshotProp = runtimeType.GetProperty("SupportsMemorySnapshot", StaticFlags);
                        _supportsMemorySnapshotField = runtimeType.GetField("SupportsMemorySnapshot", StaticFlags);

                        _beginMemorySnapshot = runtimeType.GetMethod("BeginMemorySnapshot", StaticFlags, null, Type.EmptyTypes, null);
                        _tryTakeMemorySnapshot = runtimeType.GetMethod(
                            "TryTakeMemorySnapshot",
                            StaticFlags,
                            null,
                            new[] { typeof(byte[]).MakeByRefType(), typeof(byte[]).MakeByRefType(), typeof(int).MakeByRefType() },
                            null);
                        _endMemorySnapshot = runtimeType.GetMethod("EndMemorySnapshot", StaticFlags, null, Type.EmptyTypes, null);
                        _compressMemorySnapshot = runtimeType.GetMethod(
                            "CompressMemorySnapshot",
                            StaticFlags,
                            null,
                            new[] { typeof(byte[]), typeof(byte[]), typeof(int) },
                            null);
                        _waitAllBackgroundSaves = runtimeType.GetMethod("WaitAllBackgroundSaves", StaticFlags, null, Type.EmptyTypes, null);
                    }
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

        private static Type FindRuntimeType()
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

        public static void WakeFrameSleep()
        {
            EnsureInitialized();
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
                if (_setSkipCanvasBuild != null)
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
                if (_setSkipCanvasUpdate != null)
                    _setSkipCanvasUpdate.Invoke(null, new object[] { skip });
                else if (_skipCanvasUpdateProp != null && _skipCanvasUpdateProp.CanWrite)
                    _skipCanvasUpdateProp.SetValue(null, skip);
            }
            catch { }
        }

        public static void RegisterShutdownCallback(System.Action callback)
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
            if (_completeShutdown == null)
                return;
            try { _completeShutdown.Invoke(null, null); }
            catch { }
        }

        public static bool SupportsMemorySnapshot
        {
            get
            {
                EnsureInitialized();
                try
                {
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
            if (_beginMemorySnapshot == null)
                return;
            try { _beginMemorySnapshot.Invoke(null, null); }
            catch { }
        }

        public static bool TryTakeMemorySnapshot(out byte[] header, out byte[] uncompressedBody, out int bodyLength)
        {
            header = null;
            uncompressedBody = null;
            bodyLength = 0;

            EnsureInitialized();
            if (_tryTakeMemorySnapshot == null)
                return false;

            try
            {
                var args = new object[] { null, null, 0 };
                object result = _tryTakeMemorySnapshot.Invoke(null, args);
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
            if (_endMemorySnapshot == null)
                return;
            try { _endMemorySnapshot.Invoke(null, null); }
            catch { }
        }

        public static byte[] CompressMemorySnapshot(byte[] header, byte[] uncompressedBody, int bodyLength)
        {
            EnsureInitialized();
            if (_compressMemorySnapshot == null)
                return null;
            try
            {
                return _compressMemorySnapshot.Invoke(null, new object[] { header, uncompressedBody, bodyLength }) as byte[];
            }
            catch
            {
                return null;
            }
        }

        public static void WaitAllBackgroundSaves()
        {
            EnsureInitialized();
            if (_waitAllBackgroundSaves == null)
                return;
            try { _waitAllBackgroundSaves.Invoke(null, null); }
            catch { }
        }
    }
}
