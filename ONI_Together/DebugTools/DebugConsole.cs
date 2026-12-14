using System;
using System.Collections.Generic;
using UnityEngine;
using ImGuiNET;
using System.Linq;
using Shared.Profiling;

namespace ONI_Together.DebugTools
{
    public class DebugConsole
    {
        private static DebugConsole _instance;
        private const int MaxLines = 300;
        private static readonly LogEntry[] logRing = new LogEntry[MaxLines];
        private static int _ringHead = 0;
        private static int _ringCount = 0;
        private static readonly object _lock = new object();

        /// <summary>
        /// High-frequency diagnostic logs (per-entity spawn/register/dig/build/save-chunk) are suppressed
        /// by default to avoid main-thread disk I/O stalls and Player.log flooding.
        /// Callers on hot paths should check <see cref="VerboseEnabled"/> before interpolating strings.
        /// </summary>
        public static bool VerboseEnabled = false;

        private Vector2 scrollPos;
        private bool autoScroll = true;
        private bool collapseDuplicates = false;
        private string filter = "";

        private bool showConsole = false;

        private class LogEntry
        {
            public string message;
            public string stack;
            public LogType type;
            public bool expanded;
            public int count = 1;
        }

        public enum LogType
        {
            Error,
            Assert,
            Warning,
            Log,
            Exception,
            Success,
            NonImportant
        }

        public static DebugConsole Init()
        {
            using var _ = Profiler.Scope();

            if (_instance != null)
                return _instance;

            _instance = new DebugConsole();
            return _instance;
        }

        public static void Log(string message)
        {
            using var _ = Profiler.Scope();

            ONI_Together.ServerMode.DedicatedLogBuffer.RecordFromConsole("info", message);
            ONI_Together.ServerMode.DedicatedLogBuffer.BeginUnityEchoSuppress();
            try { Debug.Log($"[ONI_Together] {message}"); }
            finally { ONI_Together.ServerMode.DedicatedLogBuffer.EndUnityEchoSuppress(); }
            EnsureInstance();
            _instance.AddLog(message, "", LogType.Log);
        }

        public static void LogWarning(string message)
        {
            using var _ = Profiler.Scope();

            ONI_Together.ServerMode.DedicatedLogBuffer.RecordFromConsole("warn", message);
            ONI_Together.ServerMode.DedicatedLogBuffer.BeginUnityEchoSuppress();
            try { Debug.LogWarning($"[ONI_Together] {message}"); }
            finally { ONI_Together.ServerMode.DedicatedLogBuffer.EndUnityEchoSuppress(); }
            EnsureInstance();
            _instance.AddLog(message, "", LogType.Warning);
        }

        public static void LogError(string message, bool trigger_error_screen = false)
        {
            using var _ = Profiler.Scope();

            ONI_Together.ServerMode.DedicatedLogBuffer.RecordFromConsole("error", message);
            ONI_Together.ServerMode.DedicatedLogBuffer.BeginUnityEchoSuppress();
            try
            {
                if (trigger_error_screen)
                    Debug.LogError($"[ONI_Together] {message}");
                else //put it in the log file but don't trigger the error screen
                    Debug.LogWarning($"-[ERROR] [ONI_Together] {message}");
            }
            finally { ONI_Together.ServerMode.DedicatedLogBuffer.EndUnityEchoSuppress(); }

            EnsureInstance();
            _instance.AddLog(message, "", LogType.Error);
        }

        public static void LogErrorTriggerInGameScreen(string message)
        {
            LogError(message, true);
        }

        public static void LogException(Exception ex)
        {
            using var _ = Profiler.Scope();

            ONI_Together.ServerMode.DedicatedLogBuffer.RecordFromConsole("exception", ex != null ? $"{ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}" : "Exception");
            ONI_Together.ServerMode.DedicatedLogBuffer.BeginUnityEchoSuppress();
            try
            {
                if (ex != null)
                    Debug.LogException(ex);
                else
                    Debug.LogError("[ONI_Together] Exception");
            }
            finally { ONI_Together.ServerMode.DedicatedLogBuffer.EndUnityEchoSuppress(); }
            EnsureInstance();
            _instance.AddLog(ex != null ? ex.Message : "Exception", ex != null ? ex.StackTrace : "", LogType.Exception);
        }

        public static void LogAssert(string message)
        {
            using var _ = Profiler.Scope();

            ONI_Together.ServerMode.DedicatedLogBuffer.RecordFromConsole("error", "[Assert] " + message);
            ONI_Together.ServerMode.DedicatedLogBuffer.BeginUnityEchoSuppress();
            try { Debug.Log($"[ONI_Together/Assert] {message}"); }
            finally { ONI_Together.ServerMode.DedicatedLogBuffer.EndUnityEchoSuppress(); }
            EnsureInstance();
            _instance.AddLog(message, "", LogType.Assert);
        }

        public static void LogSuccess(string message)
        {
            using var _ = Profiler.Scope();

            ONI_Together.ServerMode.DedicatedLogBuffer.RecordFromConsole("info", message);
            ONI_Together.ServerMode.DedicatedLogBuffer.BeginUnityEchoSuppress();
            try { Debug.Log($"[ONI_Together] {message}"); }
            finally { ONI_Together.ServerMode.DedicatedLogBuffer.EndUnityEchoSuppress(); }
            EnsureInstance();
            _instance.AddLog(message, "", LogType.Success);
        }

        public static void LogVerbose(string message)
        {
            if (!VerboseEnabled)
                return;
            Log(message);
        }

        public static void LogNonImportant(string message)
        {
            using var _ = Profiler.Scope();

            ONI_Together.ServerMode.DedicatedLogBuffer.RecordFromConsole("debug", message);
            ONI_Together.ServerMode.DedicatedLogBuffer.BeginUnityEchoSuppress();
            try { Debug.Log($"[ONI_Together] {message}"); }
            finally { ONI_Together.ServerMode.DedicatedLogBuffer.EndUnityEchoSuppress(); }
            EnsureInstance();
            _instance.AddLog(message, "", LogType.NonImportant);
        }

        private static void EnsureInstance()
        {
            _instance ??= new DebugConsole();
        }

        private void AddLog(string message, string stack, LogType type)
        {
            using var _ = Profiler.Scope();

            lock (_lock)
            {
                if (collapseDuplicates && _ringCount > 0)
                {
                    int lastIdx = (_ringHead + _ringCount - 1) % MaxLines;
                    var last = logRing[lastIdx];
                    if (last != null && last.message == message && last.type == type)
                    {
                        last.count++;
                        return;
                    }
                }

                var entry = new LogEntry
                {
                    message = message,
                    stack = stack,
                    type = type,
                    expanded = false
                };

                if (_ringCount < MaxLines)
                {
                    logRing[(_ringHead + _ringCount) % MaxLines] = entry;
                    _ringCount++;
                }
                else
                {
                    logRing[_ringHead] = entry;
                    _ringHead = (_ringHead + 1) % MaxLines;
                }
            }
        }

        private static void ClearLogsLocked()
        {
            Array.Clear(logRing, 0, MaxLines);
            _ringHead = 0;
            _ringCount = 0;
        }

        /// <summary>
        /// Toggles visibility of the ImGui console window.
        /// </summary>
        public void Toggle()
        {
            using var _ = Profiler.Scope();

            showConsole = !showConsole;
        }

        /// <summary>
        /// Draws the ImGui window for the debug console.
        /// Call this from your DevTool.RenderTo() or ImGui render loop.
        /// </summary>
        public void ShowWindow()
        {
            using var _ = Profiler.Scope();

            if (!showConsole)
                return;

            if (ImGui.Begin("Multiplayer Console", ref showConsole, ImGuiWindowFlags.MenuBar))
            {
                ShowConsoleContent(true);
            }

            ImGui.End();
        }

        public void ShowInTab()
        {
            using var _ = Profiler.Scope();

            ShowConsoleContent(false);
        }

        private void ShowConsoleContent(bool usesMenuBar)
        {
            using var _ = Profiler.Scope();

            // Toolbar
            if (usesMenuBar)
            {
                if (ImGui.BeginMenuBar())
                {
                    if (ImGui.Button("Clear"))
                    {
                        lock (_lock) { ClearLogsLocked(); }
                    }
                    ImGui.SameLine();
                    ImGui.InputText("Filter", ref filter, 128);

                    ImGui.EndMenuBar();
                }
            }
            else
            {
                if (ImGui.Button("Clear"))
                {
                    lock (_lock) { ClearLogsLocked(); }
                }
                ImGui.SameLine();
                ImGui.SetNextItemWidth(200);
                ImGui.InputText("Filter", ref filter, 128);
            }

                ImGui.Separator();

                // Scroll region
                ImGui.BeginChild("ConsoleScroll", new Vector2(0, 0), false, ImGuiWindowFlags.HorizontalScrollbar);

                lock (_lock)
                {
                    for (int i = 0; i < _ringCount; i++)
                    {
                        var entry = logRing[(_ringHead + i) % MaxLines];
                        if (entry == null)
                            continue;
                        if (!string.IsNullOrEmpty(filter) && entry.message.IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;

                        Vector4 color = new Vector4(1f, 1f, 1f, 1f);
                        switch (entry.type)
                        {
                            case LogType.Warning:
                                color = new Vector4(1f, 1f, 0.3f, 1f);
                                break;
                            case LogType.Error:
                                color = new Vector4(1f, 0.4f, 0.4f, 1f);
                                break;
                            case LogType.Assert:
                                color = new Vector4(0.8f, 0.5f, 1f, 1f);
                                break;
                            case LogType.Exception:
                                color = new Vector4(1f, 0.4f, 0.4f, 1f);
                                break;
                            case LogType.Success:
                                color = new Vector4(0f, 1f, 0f, 1f);
                                break;
                            case LogType.NonImportant:
                                color = new Vector4(0.5f, 0.5f, 0.5f, 1.0f);
                                break;
                            default:
                                break;
                        }

                        string displayMsg = entry.count > 1 ? $"{entry.message} (x{entry.count})" : entry.message;

                        ImGui.TextColored(color, displayMsg);
                    }
                }

                if (autoScroll && ImGui.GetScrollY() >= ImGui.GetScrollMaxY())
                    ImGui.SetScrollHereY(1.0f);

                ImGui.EndChild();
        }
    }
}