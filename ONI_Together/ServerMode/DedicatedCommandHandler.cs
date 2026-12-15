#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Synchronization;
using ONI_Together.SharedUniverse;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Host-side OP chat command executor and local control channel poller
    /// (<c>&lt;run-home&gt;/control/cmd.txt</c> -&gt; <c>&lt;run-home&gt;/control/last_response.txt</c>).
    /// </summary>
    internal static class DedicatedCommandHandler
    {
        private const double ControlPollIntervalSeconds = 0.5;
        private static readonly Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private static double _nextControlPollAt;
        private static bool _controlChannelInitialized;
        private static System.DateTime _processStartUtc;
        private static readonly HashSet<ulong> PendingKickPeers = new HashSet<ulong>();
        private static double? _lastCheckpointCommandAt; // MonotonicClock seconds of the last /checkpoint save (global cooldown)
        private static readonly DiagnosticLogRateLimiter<(ulong PeerId, DedicatedCommandKind Kind, string Reason)> RejectLogLimiter = new DiagnosticLogRateLimiter<(ulong, DedicatedCommandKind, string)>(128);

        public static bool HasPendingKicks => PendingKickPeers.Count > 0;

        public static bool IsPeerPendingKick(ulong peerId) => peerId != 0 && PendingKickPeers.Contains(peerId);

        public static void ClearPendingKicks()
        {
            PendingKickPeers.Clear();
            RejectLogLimiter.Clear();
        }

        public static void ClearPendingKick(ulong peerId)
        {
            if (peerId != 0)
                PendingKickPeers.Remove(peerId);
        }

        /// <summary>
        /// Called from <see cref="OxySyncChat.CmdSendMessage"/> on the host.
        /// Returns true if the message started with '/' and was handled (suppressing public chat broadcast).
        /// </summary>
        public static bool TryHandleHostChatCommand(ulong senderPeerId, string? senderName, string? message)
        {
            if (!MultiplayerSession.IsHost || !DedicatedCommandParser.LooksLikeCommand(message))
                return false;

            bool isLocalListenHost = !MultiplayerSession.IsDedicatedServer && senderPeerId == MultiplayerSession.HostUserID;
            string? senderKey = null;
            if (isLocalListenHost)
                senderKey = LocalPlayerKey.Get();
            else
                PlayerIdentityService.TryGetPlayerKey(senderPeerId, out senderKey);

            string reply = Execute(message!, senderPeerId, senderKey, senderName, isConsole: false, out bool broadcastPublic, out string? publicNotice);

            // Private/direct feedback to the caller.
            if (!string.IsNullOrEmpty(reply))
                WorldTimelineService.SendToast(senderPeerId, reply);

            // Public system notice for world-affecting admin actions (never leaks sensitive /op keys).
            if (broadcastPublic && !string.IsNullOrEmpty(publicNotice))
                BroadcastSystemNotice(publicNotice!, excludePeerId: senderPeerId);

            return true;
        }

        public static void PollControlChannel()
        {
            if (!DedicatedServerConfig.IsDedicatedProcess)
                return;

            double now = MonotonicClock.Seconds;
            if (now < _nextControlPollAt)
                return;
            _nextControlPollAt = now + ControlPollIntervalSeconds;

            string runHome = DedicatedServerConfig.GetRunHomeDirectory();
            if (string.IsNullOrWhiteSpace(runHome))
                return;

            string controlDir = Path.Combine(runHome, "control");
            string cmdPath = Path.Combine(controlDir, "cmd.txt");
            string responsePath = Path.Combine(controlDir, "last_response.txt");

            if (!_controlChannelInitialized)
            {
                _controlChannelInitialized = true;
                try
                {
                    _processStartUtc = Process.GetCurrentProcess().StartTime.ToUniversalTime();
                }
                catch
                {
                    _processStartUtc = System.DateTime.UtcNow;
                }

                // Ignore stale cmd.txt left over from an earlier crashed run (e.g. an old /stop).
                try
                {
                    if (File.Exists(cmdPath))
                    {
                        var fi = new FileInfo(cmdPath);
                        if (fi.LastWriteTimeUtc < _processStartUtc)
                        {
                            File.Delete(cmdPath);
                            DebugConsole.Log("[DedicatedControl] Removed stale pre-startup control/cmd.txt.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    DebugConsole.LogWarning($"[DedicatedControl] Failed cleaning stale cmd.txt: {ex.Message}");
                }
                return;
            }

            if (!File.Exists(cmdPath))
                return;

            string rawText;
            string processingPath = Path.Combine(controlDir, $"cmd.{Guid.NewGuid():N}.processing");
            try
            {
                File.Move(cmdPath, processingPath);
                rawText = File.ReadAllText(processingPath, Utf8NoBom);
                try { File.Delete(processingPath); }
                catch { }
            }
            catch
            {
                // Writer may still hold the file handle; retry next 0.5s tick.
                return;
            }

            var lines = rawText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0)
                return;

            var output = new StringBuilder();
            string utcStamp = System.DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line.StartsWith("#"))
                    continue;

                string res;
                try
                {
                    res = Execute(line, MultiplayerSession.HostUserID, "console", "Console", isConsole: true, out bool broadcastPublic, out string? publicNotice);
                    if (broadcastPublic && !string.IsNullOrEmpty(publicNotice))
                        BroadcastSystemNotice(publicNotice!);
                }
                catch (Exception ex)
                {
                    res = $"ERROR: {ex.Message}";
                }

                DebugConsole.Log($"[DedicatedControl] '{line}' => {res}");
                output.Append('[').Append(utcStamp).Append("] ").Append(line).Append(" => ").AppendLine(res);
            }

            try
            {
                DedicatedServerConfig.WriteAllTextAtomic(responsePath, output.ToString());
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedControl] Failed writing last_response.txt: {ex.Message}");
            }
        }

        public static string Execute(
            string input,
            ulong senderPeerId,
            string? senderKey,
            string? senderName,
            bool isConsole,
            out bool broadcastPublic,
            out string? publicNotice)
        {
            broadcastPublic = false;
            publicNotice = null;

            var parsed = DedicatedCommandParser.Parse(input, allowMissingLeadingSlash: isConsole);
            if (parsed.Kind == DedicatedCommandKind.None)
                return string.Empty;

            bool isLocalListenHost = !isConsole && !MultiplayerSession.IsDedicatedServer && senderPeerId == MultiplayerSession.HostUserID;
            var authority = DedicatedCommandParser.EvaluateAuthority(
                senderKey,
                isConsole,
                isLocalListenHost,
                DedicatedServerConfig.Current.AdminPlayerKeys);

            string actor = isConsole ? "Console" : (string.IsNullOrWhiteSpace(senderName) ? $"Player#{senderPeerId}" : senderName!.Trim());
            string actorTag = isConsole ? actor : DedicatedDiagnostics.FormatActor(senderPeerId, actor, senderKey);

            if (parsed.Kind == DedicatedCommandKind.Unknown)
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Unknown, actorTag, input, "unknown_command", isWarning: false);
                return parsed.ParseError ?? "未知命令，输入 /help 查看可用命令。";
            }

            if (!DedicatedCommandParser.IsAuthorized(parsed, authority))
            {
                LogCommandRejection(senderPeerId, parsed.Kind, actorTag, "/" + parsed.CommandName, $"unauthorized(authority={authority})", isWarning: true);
                return $"权限不足：命令 '/{parsed.CommandName}' 仅限服务器管理员 (OP) 执行。";
            }

            if (!string.IsNullOrEmpty(parsed.ParseError))
            {
                LogCommandRejection(senderPeerId, parsed.Kind, actorTag, "/" + parsed.CommandName, "parse_error", isWarning: false, detail: parsed.ParseError);
                return parsed.ParseError!;
            }

            switch (parsed.Kind)
            {
                case DedicatedCommandKind.Help:
                    return DedicatedCommandParser.BuildHelpText(authority != CommandAuthority.Player);

                case DedicatedCommandKind.Status:
                    return DedicatedServerBootstrap.BuildStatusSummary();

                case DedicatedCommandKind.Save:
                {
                    bool ok = DedicatedBackupScheduler.SaveActiveColonyNow(out string msg);
                    if (ok)
                    {
                        broadcastPublic = true;
                        publicNotice = $"[Server] {actor} 手动保存了存档：{msg}";
                        if (!isConsole)
                            DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/save' result=ok");
                    }
                    else
                    {
                        LogCommandRejection(senderPeerId, DedicatedCommandKind.Save, actorTag, "/save", "save_failed", isWarning: true, detail: msg);
                    }
                    return msg;
                }

                case DedicatedCommandKind.Backup:
                {
                    bool ok = DedicatedBackupScheduler.CreateBackupNow(parsed.Tag, out string msg);
                    if (ok)
                    {
                        broadcastPublic = true;
                        publicNotice = $"[Server] {actor} 创建了服务器备份：{msg}";
                        if (!isConsole)
                            DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/backup' tag='{DedicatedHealthFormatter.SanitizeInline(parsed.Tag, 32, "")}' result=ok");
                    }
                    else
                    {
                        LogCommandRejection(senderPeerId, DedicatedCommandKind.Backup, actorTag, "/backup", "backup_failed", isWarning: true, detail: msg);
                    }
                    return msg;
                }

                case DedicatedCommandKind.Pause:
                    return HandlePause(parsed, senderPeerId, actor, actorTag, isConsole, out broadcastPublic, out publicNotice);

                case DedicatedCommandKind.Unpause:
                    return HandleUnpause(parsed, senderPeerId, actor, actorTag, isConsole, out broadcastPublic, out publicNotice);

                case DedicatedCommandKind.Speed:
                    return HandleSpeed(parsed, senderPeerId, actor, actorTag, isConsole, out broadcastPublic, out publicNotice);

                case DedicatedCommandKind.Kick:
                    return HandleKick(parsed, senderPeerId, actor, actorTag, isConsole, out broadcastPublic, out publicNotice);

                case DedicatedCommandKind.Resync:
                    return HandleResync(parsed, senderPeerId, actor, actorTag, isConsole, out broadcastPublic, out publicNotice);

                case DedicatedCommandKind.Op:
                    return HandleOp(parsed, senderPeerId, actorTag, isConsole);

                case DedicatedCommandKind.Broadcast:
                {
                    string notice = $"[Server] {parsed.Message}";
                    BroadcastSystemNotice(notice);
                    if (!isConsole)
                        DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/broadcast'");
                    return $"已广播全服公告: {parsed.Message}";
                }

                case DedicatedCommandKind.Snapshot:
                {
                    // Synchronized host/client dump + diff (diagnostic, read-only): see SyncSnapshotService.
                    string result = ONI_Together.DebugTools.SyncSnapshot.SyncSnapshotService.HandleCommand(parsed.Args);
                    if (!isConsole)
                        DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/snapshot {DedicatedHealthFormatter.SanitizeInline(string.Join(" ", parsed.Args), 64, "")}'");
                    return result;
                }

                case DedicatedCommandKind.Rollback:
                {
                    if (string.Equals(parsed.OpAction, "list", StringComparison.OrdinalIgnoreCase))
                    {
                        var cps = QuickCheckpointService.ListCheckpoints();
                        if (cps == null || cps.Count == 0)
                            return "当前没有可用的单星回档检查点。";
                        var sb = new StringBuilder();
                        sb.Append($"可用检查点 ({cps.Count}): ");
                        int show = Math.Min(cps.Count, 12);
                        for (int i = 0; i < show; i++)
                        {
                            if (i > 0) sb.Append(", ");
                            sb.Append(cps[i].FileName);
                        }
                        return sb.ToString();
                    }

                    int targetWorld = parsed.WorldId ?? -1;
                    string targetFile = parsed.TargetQuery ?? string.Empty;
                    if (string.Equals(targetFile, "latest", StringComparison.OrdinalIgnoreCase))
                    {
                        var cps = QuickCheckpointService.ListCheckpoints();
                        if (cps == null || cps.Count == 0)
                            return "单星回档失败：当前没有可用检查点。";
                        targetFile = cps[0].FileName;
                    }

                    string actorKey = isConsole ? ONI_Together.SharedUniverse.PerPlayerOwnership.LocalKey : (senderKey ?? string.Empty);
                    bool ok = ONI_Together.SharedUniverse.SingleWorldRollbackService.TryRollbackSingleWorld(
                        targetWorld,
                        targetFile,
                        actorKey,
                        actor,
                        isHost: true,
                        out string rbMsg);
                    DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/rollback w{targetWorld} {DedicatedHealthFormatter.SanitizeInline(targetFile, 64, "")}' ok={ok}");
                    if (ok)
                    {
                        broadcastPublic = true;
                        publicNotice = $"[Server] 管理员 {actor} 发起单星回档 w{targetWorld} -> {targetFile}";
                    }
                    return rbMsg;
                }

                case DedicatedCommandKind.Checkpoint:
                    try
                    {
                        return HandleCheckpoint(senderPeerId, senderKey, actor, actorTag, authority, isConsole, out broadcastPublic, out publicNotice);
                    }
                    catch (Exception ex)
                    {
                        broadcastPublic = false;
                        publicNotice = null;
                        DebugConsole.LogWarning($"[DedicatedCmd] /checkpoint by {actorTag} failed: {ex}");
                        return "保存检查点失败（详见服务器日志）。";
                    }

                case DedicatedCommandKind.Stop:
                {
                    broadcastPublic = true;
                    publicNotice = $"[Server] 管理员 {actor} 正在安全保存并关闭服务器...";
                    DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/stop'");
                    DedicatedServerBootstrap.RequestGracefulShutdown($"command-stop-by-{actor}");
                    return "已启动安全停服流程（保存 -> 等待后台写盘 -> 断开连接 -> 退出）。";
                }

                default:
                    LogCommandRejection(senderPeerId, parsed.Kind, actorTag, input, "unknown_command", isWarning: false);
                    return "未知命令。";
            }
        }

        private static void LogCommandRejection(ulong senderPeerId, DedicatedCommandKind kind, string actorTag, string rawCmd, string reason, bool isWarning, string? detail = null)
        {
            if (!RejectLogLimiter.ShouldEmit((senderPeerId, kind, reason), MonotonicClock.Seconds, 5.0, out int suppressed))
                return;

            string safeCmd = DedicatedHealthFormatter.SanitizeInline(rawCmd, maxLength: 80, fallback: "<empty>");
            string detailPart = string.IsNullOrWhiteSpace(detail)
                ? string.Empty
                : $" detail='{DedicatedHealthFormatter.SanitizeInline(detail, maxLength: 120)}'";
            string msg = $"[DedicatedCmd] Rejected actor={actorTag} cmd='{safeCmd}' reason={reason}{detailPart}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}";
            if (isWarning)
                DebugConsole.LogWarning(msg);
            else
                DebugConsole.Log(msg);
        }

        private static string HandlePause(ParsedDedicatedCommand parsed, ulong senderPeerId, string actor, string actorTag, bool isConsole, out bool broadcastPublic, out string? publicNotice)
        {
            broadcastPublic = false;
            publicNotice = null;

            if (!Utils.IsInGame() || !MultiplayerSession.IsHostInSession)
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Pause, actorTag, "/pause", "not_in_game", isWarning: false);
                return "当前未在运行中的联机存档内，无法执行暂停。";
            }

            if (parsed.WorldId.HasValue)
            {
                int wid = parsed.WorldId.Value;
                if (WorldTimelineState.Instance == null || !WorldTimelineState.Instance.IsEnabled)
                {
                    LogCommandRejection(senderPeerId, DedicatedCommandKind.Pause, actorTag, $"/pause world {wid}", "per_world_pause_disabled", isWarning: false);
                    return "当前未启用分星暂停模式，请使用 /pause 进行全服总暂停。";
                }
                if (ClusterManager.Instance?.GetWorld(wid) == null)
                {
                    LogCommandRejection(senderPeerId, DedicatedCommandKind.Pause, actorTag, $"/pause world {wid}", "world_not_found", isWarning: false);
                    return $"星球 w{wid} 不存在。";
                }

                string res = WorldTimelineService.ExecuteHostOp(
                    MultiplayerSession.HostUserID,
                    "op",
                    actor,
                    WorldPauseOpKind.PauseWorld,
                    wid,
                    isHost: true);
                broadcastPublic = true;
                publicNotice = $"[Server] {actor} 暂停了星球 w{wid} ({PodMailState.WorldName(wid)})。";
                if (!isConsole)
                    DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/pause world {wid}' result={res}");
                return $"已暂停星球 w{wid}: {res}";
            }

            WorldTimelineService.SetManualGlobalPauseByOp(true);
            broadcastPublic = true;
            publicNotice = $"[Server] 管理员 {actor} 开启了全服总暂停。";
            if (!isConsole)
                DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/pause'");
            return "已开启全服总暂停。";
        }

        private static string HandleUnpause(ParsedDedicatedCommand parsed, ulong senderPeerId, string actor, string actorTag, bool isConsole, out bool broadcastPublic, out string? publicNotice)
        {
            broadcastPublic = false;
            publicNotice = null;

            if (!Utils.IsInGame() || !MultiplayerSession.IsHostInSession)
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Unpause, actorTag, "/unpause", "not_in_game", isWarning: false);
                return "当前未在运行中的联机存档内，无法执行恢复。";
            }

            if (parsed.WorldId.HasValue)
            {
                int wid = parsed.WorldId.Value;
                if (WorldTimelineState.Instance == null || !WorldTimelineState.Instance.IsEnabled)
                {
                    LogCommandRejection(senderPeerId, DedicatedCommandKind.Unpause, actorTag, $"/unpause world {wid}", "per_world_pause_disabled", isWarning: false);
                    return "当前未启用分星暂停模式，请使用 /unpause 解除全服总暂停。";
                }
                if (ClusterManager.Instance?.GetWorld(wid) == null)
                {
                    LogCommandRejection(senderPeerId, DedicatedCommandKind.Unpause, actorTag, $"/unpause world {wid}", "world_not_found", isWarning: false);
                    return $"星球 w{wid} 不存在。";
                }

                string res = WorldTimelineService.ExecuteHostOp(
                    MultiplayerSession.HostUserID,
                    "op",
                    actor,
                    WorldPauseOpKind.ResumeWorld,
                    wid,
                    isHost: true);
                broadcastPublic = true;
                publicNotice = $"[Server] {actor} 恢复了星球 w{wid} ({PodMailState.WorldName(wid)})。";
                if (!isConsole)
                    DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/unpause world {wid}' result={res}");
                return $"已恢复星球 w{wid}: {res}";
            }

            bool explicitAll = parsed.Args.Length > 0 && parsed.Args[0].Equals("all", StringComparison.OrdinalIgnoreCase);
            if (explicitAll)
            {
                int resumed = WorldTimelineService.ResumeAllPausedWorldsForOp();
                WorldTimelineService.SetManualGlobalPauseByOp(false);
                broadcastPublic = true;
                publicNotice = $"[Server] 管理员 {actor} 恢复了全部星球与全服运行。";
                if (!isConsole)
                    DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/unpause all' resumed={resumed}");
                return $"已解除全服暂停并恢复 {resumed} 颗已暂停星球。";
            }

            WorldTimelineService.SetManualGlobalPauseByOp(false);
            if (WorldTimelineService.AutoGlobalPauseFromAllWorlds)
            {
                if (!isConsole)
                    DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/unpause' note=auto_global_pause_still_active");
                return "已解除管理员手动全服暂停（当前所有已认领星球仍处于暂停/离线冻结状态，按空格恢复单星或执行 /unpause all）。";
            }

            broadcastPublic = true;
            publicNotice = $"[Server] 管理员 {actor} 解除了全服总暂停。";
            if (!isConsole)
                DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/unpause'");
            return "已解除全服总暂停。";
        }

        private static string HandleCheckpoint(ulong senderPeerId, string? senderKey, string actor, string actorTag, CommandAuthority authority, bool isConsole, out bool broadcastPublic, out string? publicNotice)
        {
            broadcastPublic = false;
            publicNotice = null;

            if (!Utils.IsInGame() || !MultiplayerSession.IsHostInSession)
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Checkpoint, actorTag, "/checkpoint", "not_in_game", isWarning: false);
                return "当前未在运行中的联机存档内，无法保存检查点。";
            }

            // A player needs a planet of their own; OPs, the listen-server host and the console do not.
            if (authority == CommandAuthority.Player
                && (string.IsNullOrWhiteSpace(senderKey) || WorldTimelineService.GetOwnedWorldIds(senderKey!).Count == 0))
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Checkpoint, actorTag, "/checkpoint", "no_owned_worlds", isWarning: false);
                return "你尚未认领任何星球，无法保存检查点。";
            }

            if (QuickCheckpointService.IsReloading || GameServerHardSync.IsHardSyncInProgress)
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Checkpoint, actorTag, "/checkpoint", "busy", isWarning: false);
                return "当前正在执行读档或硬同步，请稍候再保存检查点。";
            }

            // One checkpoint per cooldown for the whole server, so several players cannot queue saves; the console is exempt.
            double now = MonotonicClock.Seconds;
            if (!isConsole && !CheckpointCommandRules.IsAllowed(_lastCheckpointCommandAt, now, out double remaining))
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Checkpoint, actorTag, "/checkpoint", "cooldown", isWarning: false);
                return $"检查点保存冷却中，请 {CheckpointCommandRules.DisplaySeconds(remaining)} 秒后再试（全服每 {CheckpointCommandRules.CooldownSeconds:0} 秒最多一次）。";
            }

            _lastCheckpointCommandAt = now;
            QuickCheckpointMeta? saved = QuickCheckpointService.SaveCheckpoint(QuickCheckpointKind.Manual, silent: true);
            if (saved == null)
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Checkpoint, actorTag, "/checkpoint", "save_failed", isWarning: true);
                return "保存检查点失败（详见服务器日志）。";
            }

            string label = QuickCheckpointService.FormatLabel(saved);
            broadcastPublic = true;
            publicNotice = $"[Server] {actor} 保存了手动检查点：{label}";
            DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/checkpoint' file={saved.FileName}");

            // Send the requester the new list now, so an open Ctrl+F9 dialog shows the new entry.
            if (!isConsole && senderPeerId != 0 && senderPeerId != MultiplayerSession.HostUserID)
            {
                try
                {
                    ONI_Together.SharedUniverse.SingleWorldRollbackService.HandleCheckpointListRequest(senderPeerId);
                }
                catch (Exception ex)
                {
                    DebugConsole.LogWarning($"[DedicatedCmd] Sending the checkpoint list to conn={senderPeerId} failed: {ex.Message}");
                }
            }

            return $"已保存手动检查点：{label}（{saved.FileName}）。";
        }

        private static string HandleSpeed(ParsedDedicatedCommand parsed, ulong senderPeerId, string actor, string actorTag, bool isConsole, out bool broadcastPublic, out string? publicNotice)
        {
            broadcastPublic = false;
            publicNotice = null;

            if (!parsed.SpeedAuto && !parsed.SpeedValue.HasValue)
            {
                var d = GameSpeedSyncer.LastDecision;
                string ov = GameSpeedSyncer.Governance.OpOverrideSpeed.HasValue
                    ? $"{GameSpeedSyncer.Governance.OpOverrideSpeed.Value + 1}x"
                    : "auto";
                string limiter = string.IsNullOrEmpty(d.LimitingPlayerName) ? "无" : d.LimitingPlayerName!;
                return $"速度策略={GameSpeedSyncer.Governance.Policy}, 当前={d.EffectiveSpeed + 1}x, OP覆盖={ov}, 限速者={limiter}";
            }

            if (!Utils.IsInGame() || !MultiplayerSession.IsHostInSession)
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Speed, actorTag, "/speed", "not_in_game", isWarning: false);
                return "当前未在运行中的联机存档内，无法调整速度。";
            }

            if (parsed.SpeedAuto)
            {
                GameSpeedSyncer.Governance.SetOpOverride(null);
                var decision = GameSpeedSyncer.ReevaluateDedicatedSpeed();
                broadcastPublic = true;
                publicNotice = $"[Server] {actor} 已将速度恢复为自动协商（当前 {decision.EffectiveSpeed + 1}x）。";
                if (!isConsole)
                    DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/speed auto' effective={decision.EffectiveSpeed + 1}x");
                return $"已恢复自动速度治理（当前 {decision.EffectiveSpeed + 1}x）。";
            }

            int spd = parsed.SpeedValue!.Value;
            GameSpeedSyncer.Governance.SetOpOverride(spd);
            var forced = GameSpeedSyncer.ReevaluateDedicatedSpeed();
            broadcastPublic = true;
            publicNotice = $"[Server] {actor} 将服务器速度设为 {forced.EffectiveSpeed + 1}x（OP 覆盖）。";
            if (!isConsole)
                DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/speed {spd + 1}' effective={forced.EffectiveSpeed + 1}x");
            return $"已将服务器速度设为 {forced.EffectiveSpeed + 1}x（输入 /speed auto 解除覆盖）。";
        }

        private static string HandleKick(ParsedDedicatedCommand parsed, ulong senderPeerId, string actor, string actorTag, bool isConsole, out bool broadcastPublic, out string? publicNotice)
        {
            broadcastPublic = false;
            publicNotice = null;

            if (!TryFindRemotePlayer(parsed.TargetQuery, out ulong targetId, out string targetName))
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Kick, actorTag, $"/kick {parsed.TargetQuery}", "player_not_found", isWarning: false);
                return $"未找到在线玩家 '{parsed.TargetQuery}'。";
            }

            if (PendingKickPeers.Contains(targetId))
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Kick, actorTag, $"/kick {parsed.TargetQuery}", "already_kicking", isWarning: false);
                return $"玩家 {targetName} (conn={targetId}) 正在移出中。";
            }

            PlayerIdentityService.TryGetPlayerKey(targetId, out string kickedKey);
            JoinReplayManager.CancelSession(targetId, kickedKey, targetName, "kicked");
            WorldTimelineService.SendToast(targetId, $"你已被管理员 {actor} 移出服务器。");

            // P2-3: Block further inputs/commands from this peer immediately while deferring the
            // actual transport Disconnect by ~150 ms so the kick toast flushes cleanly to the client.
            // Capture the exact connection object so a reused LiteNetLib peer ID can never be kicked by mistake.
            object? expectedConnection = MultiplayerSession.GetPlayer(targetId)?.Connection;
            PendingKickPeers.Add(targetId);
            WorldTimelineService.TryFreezeDisconnectedPlayer(kickedKey, targetName);

            try
            {
                CoroutineRunner.RunOne(DelayedKickCoroutine(targetId, expectedConnection));
            }
            catch
            {
                PendingKickPeers.Remove(targetId);
                NetworkConfig.TransportServer?.KickClient(targetId);
                ReadyManager.RefreshReadyState();
                MultiplayerSession.RefreshAllPlayerCursors();
            }

            broadcastPublic = true;
            publicNotice = $"[Server] 玩家 {targetName} 已被管理员 {actor} 移出服务器。";
            if (!isConsole)
                DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/kick' target={DedicatedDiagnostics.FormatActor(targetId, targetName, kickedKey)}");
            return $"已踢出玩家 {targetName} (conn={targetId})。";
        }

        private static IEnumerator DelayedKickCoroutine(ulong targetId, object? expectedConnection)
        {
            yield return new WaitForSecondsRealtime(0.15f);
            PendingKickPeers.Remove(targetId);

            if (!MultiplayerSession.ConnectedPlayers.TryGetValue(targetId, out var currentPlayer)
                || (expectedConnection != null && !ReferenceEquals(currentPlayer?.Connection, expectedConnection)))
            {
                // Peer already disconnected or ID was reused by a different connection — never kick an innocent peer!
                yield break;
            }

            try
            {
                NetworkConfig.TransportServer?.KickClient(targetId);
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedCmd] Delayed KickClient({targetId}) failed: {ex.Message}");
            }

            if (WorldTimelineState.Instance != null && WorldTimelineState.Instance.IsEnabled)
                WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(WorldTimelineState.Instance.Model);
            else
                WorldTimelineService.PollDedicatedIdleCheck();

            ReadyManager.RefreshReadyState();
            MultiplayerSession.RefreshAllPlayerCursors();
        }

        private static string HandleResync(ParsedDedicatedCommand parsed, ulong senderPeerId, string actor, string actorTag, bool isConsole, out bool broadcastPublic, out string? publicNotice)
        {
            broadcastPublic = false;
            publicNotice = null;

            if (!Utils.IsInGame() || !MultiplayerSession.IsHostInSession)
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Resync, actorTag, "/resync", "not_in_game", isWarning: false);
                return "当前未在运行中的联机存档内，无法执行重同步。";
            }

            if (parsed.TargetAll)
            {
                if (!MultiplayerSession.HasRemotePlayers)
                {
                    LogCommandRejection(senderPeerId, DedicatedCommandKind.Resync, actorTag, "/resync all", "no_remote_players", isWarning: false);
                    return "当前没有在线玩家需要同步。";
                }
                GameServerHardSync.PerformHardSync(consumeDailyUse: false);
                broadcastPublic = true;
                publicNotice = $"[Server] 管理员 {actor} 发起了全服强制重同步。";
                if (!isConsole)
                    DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/resync all'");
                return "已发起全服 HardSync 重同步。";
            }

            if (!TryFindRemotePlayer(parsed.TargetQuery, out ulong targetId, out string targetName))
            {
                LogCommandRejection(senderPeerId, DedicatedCommandKind.Resync, actorTag, $"/resync {parsed.TargetQuery}", "player_not_found", isWarning: false);
                return $"未找到在线玩家 '{parsed.TargetQuery}'。";
            }

            OxySyncManager.SendDirtyCatchUpToPlayer(targetId);
            WorldTimelineState.OnClientReady(targetId);
            ConduitFlowSyncer.ForceRefreshForPlayer(targetId);
            SolidConduitSyncer.ForceRefreshForPlayer(targetId);
            CellDeltaSyncer.ForceViewportCatchUpForPlayer(targetId);
            WorldTimelineService.SendToast(targetId, $"管理员 {actor} 已向你推送增量重同步数据。");
            if (!isConsole)
                DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/resync' target={DedicatedDiagnostics.FormatActor(targetId, targetName)}");
            return $"已向玩家 {targetName} (conn={targetId}) 推送即时重同步（实体/管道/视野区块/时间线）。";
        }

        private static string HandleOp(ParsedDedicatedCommand parsed, ulong senderPeerId, string actorTag, bool isConsole)
        {
            var cfg = DedicatedServerConfig.Current;
            switch (parsed.OpAction)
            {
                case "list":
                    if (cfg.AdminPlayerKeys == null || cfg.AdminPlayerKeys.Count == 0)
                        return "当前未配置 OP 管理员（可通过 /op add <key|玩家名> 或编辑 dedicated_server.json 添加）。";
                    return $"OP 列表 ({cfg.AdminPlayerKeys.Count}): {string.Join(", ", cfg.AdminPlayerKeys)}";

                case "add":
                {
                    string key = ResolvePlayerKeyOrLiteral(parsed.TargetQuery, out string? resolvedName);
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        LogCommandRejection(senderPeerId, DedicatedCommandKind.Op, actorTag, "/op add", "invalid_op_target", isWarning: false);
                        return "无效的玩家 Key 或名称。";
                    }
                    bool added = cfg.AddAdminKey(key);
                    DedicatedServerConfig.Save();
                    string who = string.IsNullOrEmpty(resolvedName) ? key : $"{resolvedName} ({key})";
                    if (!isConsole)
                        DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/op add' target={PlayerKey.Abbreviate(key)} added={added}");
                    return added ? $"已添加 OP: {who}" : $"该玩家已是 OP: {who}";
                }

                case "remove":
                {
                    string key = ResolvePlayerKeyOrLiteral(parsed.TargetQuery, out string? resolvedName);
                    if (string.IsNullOrWhiteSpace(key))
                    {
                        LogCommandRejection(senderPeerId, DedicatedCommandKind.Op, actorTag, "/op remove", "invalid_op_target", isWarning: false);
                        return "无效的玩家 Key 或名称。";
                    }
                    bool removed = cfg.RemoveAdminKey(key);
                    DedicatedServerConfig.Save();
                    string who = string.IsNullOrEmpty(resolvedName) ? key : $"{resolvedName} ({key})";
                    if (!isConsole)
                        DebugConsole.Log($"[DedicatedCmd] Executed actor={actorTag} cmd='/op remove' target={PlayerKey.Abbreviate(key)} removed={removed}");
                    return removed ? $"已移除 OP: {who}" : $"OP 列表中未找到: {who}";
                }

                default:
                    LogCommandRejection(senderPeerId, DedicatedCommandKind.Op, actorTag, "/op", "invalid_op_action", isWarning: false);
                    return "用法: /op <add|remove|list> [key|玩家名]";
            }
        }

        private static bool TryFindRemotePlayer(string? query, out ulong connId, out string playerName)
        {
            connId = 0;
            playerName = string.Empty;
            if (string.IsNullOrWhiteSpace(query))
                return false;

            string needle = query!.Trim();
            ulong hostId = MultiplayerSession.HostUserID;

            if (ulong.TryParse(needle, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong parsedId) && parsedId != hostId)
            {
                if (MultiplayerSession.ConnectedPlayers.TryGetValue(parsedId, out var byId) && byId != null)
                {
                    connId = parsedId;
                    playerName = string.IsNullOrWhiteSpace(byId.PlayerName) ? $"Player {parsedId}" : byId.PlayerName;
                    return true;
                }
            }

            foreach (var kv in MultiplayerSession.ConnectedPlayers)
            {
                if (kv.Key == hostId || kv.Value == null)
                    continue;
                if (string.Equals(kv.Value.PlayerName, needle, StringComparison.OrdinalIgnoreCase))
                {
                    connId = kv.Key;
                    playerName = kv.Value.PlayerName;
                    return true;
                }
                if (PlayerIdentityService.TryGetPlayerKey(kv.Key, out string key)
                    && string.Equals(key, needle, StringComparison.OrdinalIgnoreCase))
                {
                    connId = kv.Key;
                    playerName = string.IsNullOrWhiteSpace(kv.Value.PlayerName) ? key : kv.Value.PlayerName;
                    return true;
                }
            }
            return false;
        }

        private static string ResolvePlayerKeyOrLiteral(string? query, out string? resolvedName)
        {
            resolvedName = null;
            if (string.IsNullOrWhiteSpace(query))
                return string.Empty;

            string needle = query!.Trim();
            if (PlayerKey.TryNormalize(needle, out string? normalized) && PlayerKey.IsPersistent(normalized) && !string.IsNullOrEmpty(normalized))
                return normalized!;

            // Search online players first
            if (TryFindRemotePlayer(needle, out ulong connId, out string onlineName)
                && PlayerIdentityService.TryGetPlayerKey(connId, out string onlineKey)
                && !string.IsNullOrEmpty(onlineKey))
            {
                resolvedName = onlineName;
                return onlineKey;
            }

            // Search known players persisted in SharedUniverse PlayerRegistry
            foreach (var p in PlayerIdentityService.Registry.Snapshot())
            {
                if (string.Equals(p.DisplayName, needle, StringComparison.OrdinalIgnoreCase))
                {
                    resolvedName = p.DisplayName;
                    return p.Key;
                }
            }

            return needle;
        }

        public static void BroadcastSystemNotice(string text, ulong excludePeerId = 0)
        {
            if (string.IsNullOrEmpty(text))
                return;

            try { OxySyncChat.AddSystemMessage(text); }
            catch { }

            if (!MultiplayerSession.IsHostInSession)
                return;

            var packet = new WorldTimelineNoticePacket { Message = text };
            if (excludePeerId != 0)
            {
                var excluded = new HashSet<ulong> { MultiplayerSession.HostUserID, excludePeerId };
                PacketSender.SendToAllExcluding(packet, excluded, PacketSendMode.ReliableImmediate);
            }
            else
            {
                PacketSender.SendToAllClients(packet, PacketSendMode.ReliableImmediate);
            }
        }
    }
}
