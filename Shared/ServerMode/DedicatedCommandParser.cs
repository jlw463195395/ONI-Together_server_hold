#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.ServerMode
{
    public enum DedicatedCommandKind
    {
        None = 0,
        Unknown = 1,
        Help = 2,
        Status = 3,
        Save = 4,
        Backup = 5,
        Pause = 6,
        Unpause = 7,
        Speed = 8,
        Kick = 9,
        Resync = 10,
        Op = 11,
        Stop = 12,
        Broadcast = 13,
        Snapshot = 14,
        Rollback = 15,
        Checkpoint = 16,
    }

    public enum CommandAuthority
    {
        Player = 0,
        Admin = 1,
        Console = 2,
    }

    public sealed class ParsedDedicatedCommand
    {
        public DedicatedCommandKind Kind { get; set; }
        public string RawInput { get; set; } = string.Empty;
        public string CommandName { get; set; } = string.Empty;
        public string[] Args { get; set; } = Array.Empty<string>();
        public bool RequiresAdmin { get; set; }
        public bool IsSensitive { get; set; }
        public string? ParseError { get; set; }

        // Parsed typed helpers for specific commands
        public string? Tag { get; set; }
        public int? WorldId { get; set; }
        public bool TargetAll { get; set; }
        public int? SpeedValue { get; set; } // 0=1x, 1=2x, 2=3x
        public bool SpeedAuto { get; set; }
        public string? TargetQuery { get; set; }
        public string? OpAction { get; set; } // add | remove | list
        public string? Message { get; set; }
    }

    /// <summary>
    /// Pure, framework-free command parser and OP permission evaluator for Dedicated Server chat &amp; local control channel.
    /// </summary>
    public static class DedicatedCommandParser
    {
        public static bool LooksLikeCommand(string? text)
        {
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string trimmed = text!.TrimStart();
            return trimmed.Length >= 2 && trimmed[0] == '/' && !char.IsWhiteSpace(trimmed[1]);
        }

        public static ParsedDedicatedCommand Parse(string? input, bool allowMissingLeadingSlash = false)
        {
            var empty = new ParsedDedicatedCommand
            {
                Kind = DedicatedCommandKind.None,
                RawInput = input ?? string.Empty,
            };

            if (string.IsNullOrWhiteSpace(input))
                return empty;

            string trimmed = input!.Trim();
            if (trimmed[0] == '/')
            {
                trimmed = trimmed.Substring(1).Trim();
            }
            else if (!allowMissingLeadingSlash)
            {
                return empty;
            }

            if (trimmed.Length == 0)
                return empty;

            string[] tokens = SplitTokens(trimmed);
            if (tokens.Length == 0)
                return empty;

            string name = tokens[0].ToLowerInvariant();
            string[] args = tokens.Length > 1 ? SubArray(tokens, 1) : Array.Empty<string>();

            var parsed = new ParsedDedicatedCommand
            {
                RawInput = input!,
                CommandName = name,
                Args = args,
            };

            switch (name)
            {
                case "help":
                case "?":
                    parsed.Kind = DedicatedCommandKind.Help;
                    parsed.RequiresAdmin = false;
                    parsed.IsSensitive = false;
                    return parsed;

                case "status":
                    parsed.Kind = DedicatedCommandKind.Status;
                    parsed.RequiresAdmin = false;
                    parsed.IsSensitive = false;
                    return parsed;

                case "save":
                    parsed.Kind = DedicatedCommandKind.Save;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = false;
                    return parsed;

                case "backup":
                    parsed.Kind = DedicatedCommandKind.Backup;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = false;
                    if (args.Length > 0)
                        parsed.Tag = SanitizeBackupTag(string.Join("_", args));
                    return parsed;

                case "pause":
                    parsed.Kind = DedicatedCommandKind.Pause;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = false;
                    ParseWorldOrAllArg(parsed, args);
                    return parsed;

                case "unpause":
                case "resume":
                    parsed.Kind = DedicatedCommandKind.Unpause;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = false;
                    ParseWorldOrAllArg(parsed, args);
                    return parsed;

                case "speed":
                    parsed.Kind = DedicatedCommandKind.Speed;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = false;
                    if (args.Length == 0)
                        return parsed;
                    string sp = args[0].ToLowerInvariant();
                    if (sp == "auto" || sp == "reset")
                    {
                        parsed.SpeedAuto = true;
                    }
                    else if (sp == "1" || sp == "1x")
                    {
                        parsed.SpeedValue = 0;
                    }
                    else if (sp == "2" || sp == "2x")
                    {
                        parsed.SpeedValue = 1;
                    }
                    else if (sp == "3" || sp == "3x")
                    {
                        parsed.SpeedValue = 2;
                    }
                    else
                    {
                        parsed.ParseError = "用法: /speed [1|2|3|auto]";
                    }
                    return parsed;

                case "kick":
                    parsed.Kind = DedicatedCommandKind.Kick;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = true;
                    if (args.Length == 0)
                        parsed.ParseError = "用法: /kick <玩家名|连接ID>";
                    else
                        parsed.TargetQuery = string.Join(" ", args);
                    return parsed;

                case "resync":
                    parsed.Kind = DedicatedCommandKind.Resync;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = false;
                    if (args.Length == 0 || args[0].Equals("all", StringComparison.OrdinalIgnoreCase))
                        parsed.TargetAll = true;
                    else
                        parsed.TargetQuery = string.Join(" ", args);
                    return parsed;

                case "op":
                    parsed.Kind = DedicatedCommandKind.Op;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = true;
                    if (args.Length == 0)
                    {
                        parsed.ParseError = "用法: /op <add|remove|list> [key|玩家名] 或 /op <key|玩家名>";
                        return parsed;
                    }
                    string sub = args[0].ToLowerInvariant();
                    if (sub == "list")
                    {
                        parsed.OpAction = "list";
                    }
                    else if (sub == "add" || sub == "remove" || sub == "rm" || sub == "del")
                    {
                        parsed.OpAction = sub == "add" ? "add" : "remove";
                        if (args.Length < 2)
                            parsed.ParseError = $"用法: /op {parsed.OpAction} <key|玩家名>";
                        else
                            parsed.TargetQuery = string.Join(" ", SubArray(args, 1));
                    }
                    else
                    {
                        // Shorthand: /op <key|name> -> add
                        parsed.OpAction = "add";
                        parsed.TargetQuery = string.Join(" ", args);
                    }
                    return parsed;

                case "deop":
                    parsed.Kind = DedicatedCommandKind.Op;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = true;
                    parsed.OpAction = "remove";
                    if (args.Length == 0)
                        parsed.ParseError = "用法: /deop <key|玩家名>";
                    else
                        parsed.TargetQuery = string.Join(" ", args);
                    return parsed;

                case "broadcast":
                case "say":
                {
                    parsed.Kind = DedicatedCommandKind.Broadcast;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = false;
                    string remainder = ExtractRemainderAfterFirstToken(trimmed);
                    if (string.IsNullOrWhiteSpace(remainder))
                        parsed.ParseError = "用法: /broadcast <公告消息>";
                    else
                        parsed.Message = remainder;
                    return parsed;
                }

                case "snapshot":
                    // /snapshot [start [TAG] [rate=KB] [hold]|cancel|status|list|report TAG]: synchronized sync snapshot (SyncSnapshotService)
                    parsed.Kind = DedicatedCommandKind.Snapshot;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = false;
                    return parsed;

                case "rollback":
                    // /rollback list | /rollback <w<id>|<id>> <checkpointFile|latest>
                    parsed.Kind = DedicatedCommandKind.Rollback;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = true;
                    if (args.Length == 1 && args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
                    {
                        parsed.OpAction = "list";
                    }
                    else if (args.Length == 2 && TryParseWorldIdToken(args[0], out int rbWorldId))
                    {
                        string cpArg = args[1].Trim();
                        if (string.IsNullOrEmpty(cpArg)
                            || cpArg.IndexOf('/') >= 0
                            || cpArg.IndexOf('\\') >= 0
                            || cpArg.Contains(".."))
                        {
                            parsed.ParseError = "非法检查点文件名（仅允许文件名或 latest）。";
                        }
                        else
                        {
                            parsed.OpAction = "world";
                            parsed.WorldId = rbWorldId;
                            parsed.TargetQuery = cpArg;
                        }
                    }
                    else
                    {
                        parsed.ParseError = "用法: /rollback list 或 /rollback <w<id>|<id>> <检查点文件名|latest>";
                    }
                    return parsed;

                case "checkpoint":
                case "cp":
                    // /checkpoint: manual Quick SL checkpoint. Players who own a planet may use it too
                    // (checked by the host handler), with a global cooldown (CheckpointCommandRules). Extra args are ignored.
                    parsed.Kind = DedicatedCommandKind.Checkpoint;
                    parsed.RequiresAdmin = false;
                    parsed.IsSensitive = false;
                    return parsed;

                case "stop":
                case "shutdown":
                    parsed.Kind = DedicatedCommandKind.Stop;
                    parsed.RequiresAdmin = true;
                    parsed.IsSensitive = true;
                    return parsed;

                default:
                    parsed.Kind = DedicatedCommandKind.Unknown;
                    parsed.RequiresAdmin = false;
                    parsed.IsSensitive = true;
                    parsed.ParseError = $"未知命令 '/{name}'，输入 /help 查看可用命令。";
                    return parsed;
            }
        }

        public static CommandAuthority EvaluateAuthority(
            string? playerKey,
            bool isConsole,
            bool isLocalListenHost,
            IReadOnlyCollection<string>? adminKeys)
        {
            if (isConsole)
                return CommandAuthority.Console;
            if (isLocalListenHost)
                return CommandAuthority.Admin;
            if (!string.IsNullOrWhiteSpace(playerKey) && adminKeys != null)
            {
                string key = playerKey!.Trim();
                foreach (string admin in adminKeys)
                {
                    if (!string.IsNullOrWhiteSpace(admin) && string.Equals(admin.Trim(), key, StringComparison.OrdinalIgnoreCase))
                        return CommandAuthority.Admin;
                }
            }
            return CommandAuthority.Player;
        }

        public static bool IsAuthorized(ParsedDedicatedCommand cmd, CommandAuthority authority)
        {
            if (cmd == null)
                return false;
            if (authority == CommandAuthority.Console || authority == CommandAuthority.Admin)
                return true;
            return !cmd.RequiresAdmin;
        }

        public static string SanitizeBackupTag(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return string.Empty;

            var sb = new StringBuilder(Math.Min(raw!.Length, 32));
            for (int i = 0; i < raw.Length && sb.Length < 32; i++)
            {
                char ch = raw[i];
                if ((ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || (ch >= '0' && ch <= '9') || ch == '-' || ch == '_')
                    sb.Append(ch);
                else if (ch == ' ')
                    sb.Append('_');
            }
            return sb.ToString().Trim('_', '-');
        }

        public static string BuildHelpText(bool includeAdmin)
        {
            if (!includeAdmin)
                return "可用命令: /help, /status, /checkpoint (/cp)";
            return "可用命令: /help, /status, /checkpoint (/cp), /save, /backup [tag], /pause [all|world <id>|w<id>], /unpause [all|world <id>|w<id>], /speed [1|2|3|auto], /broadcast <消息>, /kick <名|ID>, /resync [名|all], /snapshot [start [标签]|cancel|status|list|report <标签>], /rollback [list|w<id> <文件|latest>], /op <add|remove|list|key>, /deop <key|名>, /stop";
        }

        private static void ParseWorldOrAllArg(ParsedDedicatedCommand parsed, string[] args)
        {
            if (args.Length == 0)
            {
                parsed.TargetAll = true;
                return;
            }
            string arg = args[0].Trim();
            if (arg.Equals("all", StringComparison.OrdinalIgnoreCase))
            {
                parsed.TargetAll = true;
                return;
            }
            if (arg.Equals("world", StringComparison.OrdinalIgnoreCase))
            {
                if (args.Length >= 2 && TryParseWorldIdToken(args[1], out int explicitWorldId))
                {
                    parsed.WorldId = explicitWorldId;
                    return;
                }
                parsed.ParseError = $"用法: /{parsed.CommandName} [all|world <id>|w<id>]";
                return;
            }
            if (TryParseWorldIdToken(arg, out int directWorldId))
            {
                parsed.WorldId = directWorldId;
                return;
            }
            parsed.ParseError = $"用法: /{parsed.CommandName} [all|world <id>|w<id>]";
        }

        private static bool TryParseWorldIdToken(string? raw, out int worldId)
        {
            worldId = -1;
            if (string.IsNullOrWhiteSpace(raw))
                return false;
            string arg = raw!.Trim();
            if (arg.StartsWith("w", StringComparison.OrdinalIgnoreCase)
                && int.TryParse(arg.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int wPrefixed)
                && wPrefixed >= 0)
            {
                worldId = wPrefixed;
                return true;
            }
            if (int.TryParse(arg, NumberStyles.Integer, CultureInfo.InvariantCulture, out int direct) && direct >= 0)
            {
                worldId = direct;
                return true;
            }
            return false;
        }

        private static string ExtractRemainderAfterFirstToken(string trimmed)
        {
            int idx = 0;
            while (idx < trimmed.Length && !char.IsWhiteSpace(trimmed[idx]))
                idx++;
            return idx < trimmed.Length ? trimmed.Substring(idx).Trim() : string.Empty;
        }

        private static string[] SplitTokens(string text)
        {
            var list = new List<string>();
            var current = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }
                if (!inQuotes && char.IsWhiteSpace(c))
                {
                    if (current.Length > 0)
                    {
                        list.Add(current.ToString());
                        current.Clear();
                    }
                    continue;
                }
                current.Append(c);
            }
            if (current.Length > 0)
                list.Add(current.ToString());
            return list.ToArray();
        }

        private static string[] SubArray(string[] source, int startIndex)
        {
            int len = source.Length - startIndex;
            if (len <= 0)
                return Array.Empty<string>();
            var copy = new string[len];
            Array.Copy(source, startIndex, copy, 0, len);
            return copy;
        }
    }
}
