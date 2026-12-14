#nullable enable
using System;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using Shared.ServerMode;
using UnityEngine;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Dedicated-server structured log ring buffer (last 4,000 entries) capturing both
    /// <see cref="DebugConsole"/> and Unity <c>Application.logMessageReceivedThreaded</c>
    /// without duplicating console-originated lines.
    /// </summary>
    internal static class DedicatedLogBuffer
    {
        private static readonly DedicatedLogRingBuffer Ring = new DedicatedLogRingBuffer(DedicatedLogRingBuffer.DefaultCapacity);
        private static volatile bool _unityHookInstalled;

        [ThreadStatic]
        private static int _unityEchoSuppressDepth;

        public static bool IsActive =>
            _unityHookInstalled || DedicatedServerConfig.HasDedicatedLaunchFlag;

        public static void InstallIfDedicated()
        {
            if (_unityHookInstalled)
                return;
            if (!DedicatedServerConfig.HasDedicatedLaunchFlag && !DedicatedServerConfig.IsDedicatedProcess)
                return;

            _unityHookInstalled = true;
            try
            {
                Application.logMessageReceivedThreaded -= OnUnityLogThreaded;
                Application.logMessageReceivedThreaded += OnUnityLogThreaded;
            }
            catch
            {
                // Ignore if Unity application context is unavailable.
            }
        }

        public static void BeginUnityEchoSuppress()
        {
            _unityEchoSuppressDepth++;
        }

        public static void EndUnityEchoSuppress()
        {
            if (_unityEchoSuppressDepth > 0)
                _unityEchoSuppressDepth--;
        }

        public static void RecordFromConsole(string level, string? message)
        {
            if (!IsActive)
                return;
            if (string.IsNullOrEmpty(message))
                return;

            // Avoid duplicating MultiplayerMod's "[Unity] Error/Exception: ..." echo when our threaded Unity hook is active.
            if (_unityHookInstalled
                && (message!.StartsWith("[Unity] Error: ", StringComparison.Ordinal)
                    || message.StartsWith("[Unity] Exception: ", StringComparison.Ordinal)))
                return;

            Ring.Append(level, message, defaultTag: "ONI_Together");
        }

        private static void OnUnityLogThreaded(string condition, string stackTrace, LogType type)
        {
            if (!_unityHookInstalled || _unityEchoSuppressDepth > 0)
                return;
            if (string.IsNullOrEmpty(condition))
                return;

            // Skip lines already captured via DebugConsole.
            if (condition.StartsWith("[ONI_Together]", StringComparison.Ordinal)
                || condition.StartsWith("-[ERROR] [ONI_Together]", StringComparison.Ordinal)
                || condition.StartsWith("[ONI_Together/Assert]", StringComparison.Ordinal))
            {
                return;
            }

            string level;
            switch (type)
            {
                case LogType.Warning:
                    level = "warn";
                    break;
                case LogType.Error:
                case LogType.Assert:
                    level = "error";
                    break;
                case LogType.Exception:
                    level = "exception";
                    break;
                default:
                    level = "info";
                    break;
            }

            string text = (type == LogType.Exception || type == LogType.Error) && !string.IsNullOrWhiteSpace(stackTrace)
                ? condition + "\n" + stackTrace.TrimEnd()
                : condition;

            Ring.Append(level, text, defaultTag: "Unity");
        }

        public static List<DedicatedLogEntry> ReadSince(long sinceSeq, int limit, out long latestSeq)
        {
            return Ring.ReadSince(sinceSeq, limit, out latestSeq);
        }

        public static long LatestSeq => Ring.LatestSeq;
    }
}
