using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.Commands
{
    /// <summary>
    /// The host's answer to one command, sent to the player who issued it: accepted, partial or rejected with a reason,
    /// the server tick it was applied at, and the entries the client has to act on (rejected cells to revert, diverged
    /// cells to converge, matched cells whose host object the client links to by NetId). Matched entries without a NetId
    /// are not listed: <see cref="EntryCount"/> and the counters cover them.
    /// </summary>
    public sealed class CommandResult
    {
        public const byte FormatVersion = 1;
        public const int MaxCells = CellCommandPayload.MaxEntries;
        public const int MaxStateBytes = 16 * 1024;
        public const int MaxReasonTextLength = 120;

        public uint Session;
        public uint Sequence;
        public PlayerCommandKind Kind;
        public CommandStatus Status;
        public CommandReason Reason;
        public string ReasonText = string.Empty;

        /// <summary>The host's simulation tick when it applied the command (200 ms game-time steps since the colony began).</summary>
        public long ServerTick;

        public int EntryCount;
        public int MatchedCount;
        public int RejectedCount;
        public int DivergedCount;
        public readonly List<CellOutcome> Cells = new List<CellOutcome>();

        public static CommandStatus Summarize(int matched, int rejected, int diverged)
        {
            if (rejected <= 0) return CommandStatus.Accepted;
            return matched + diverged <= 0 ? CommandStatus.Rejected : CommandStatus.Partial;
        }

        public void Write(BinaryWriter writer)
        {
            if (Cells.Count > MaxCells)
                throw new InvalidDataException($"result lists {Cells.Count} cells (max {MaxCells})");
            writer.Write(FormatVersion);
            writer.Write(Session);
            writer.Write(Sequence);
            writer.Write((ushort)Kind);
            writer.Write((byte)Status);
            writer.Write((byte)Reason);
            writer.Write(Clip(ReasonText));
            writer.Write(ServerTick);
            writer.Write(EntryCount);
            writer.Write(MatchedCount);
            writer.Write(RejectedCount);
            writer.Write(DivergedCount);
            writer.Write(Cells.Count);
            foreach (var cell in Cells)
            {
                writer.Write(cell.Index);
                writer.Write(cell.Cell);
                writer.Write((byte)cell.Result);
                writer.Write((byte)cell.Reason);
                writer.Write(cell.NetId);
                Blob.Write(writer, cell.State, MaxStateBytes);
                Blob.Write(writer, cell.Extra, MaxStateBytes);
            }
        }

        public static CommandResult Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"command result format {version}, expected {FormatVersion}");
            var result = new CommandResult
            {
                Session = reader.ReadUInt32(),
                Sequence = reader.ReadUInt32(),
                Kind = (PlayerCommandKind)reader.ReadUInt16(),
            };
            byte status = reader.ReadByte();
            if (status > (byte)CommandStatus.Rejected)
                throw new InvalidDataException($"unknown command status {status}");
            result.Status = (CommandStatus)status;
            result.Reason = (CommandReason)reader.ReadByte();
            result.ReasonText = Clip(reader.ReadString());
            result.ServerTick = reader.ReadInt64();
            result.EntryCount = Math.Max(0, reader.ReadInt32());
            result.MatchedCount = Math.Max(0, reader.ReadInt32());
            result.RejectedCount = Math.Max(0, reader.ReadInt32());
            result.DivergedCount = Math.Max(0, reader.ReadInt32());
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxCells)
                throw new InvalidDataException($"result lists {count} cells (max {MaxCells})");
            for (int i = 0; i < count; i++)
            {
                var outcome = new CellOutcome
                {
                    Index = reader.ReadInt32(),
                    Cell = reader.ReadInt32(),
                };
                byte kind = reader.ReadByte();
                if (kind > (byte)CellResult.Diverged)
                    throw new InvalidDataException($"unknown cell result {kind}");
                outcome.Result = (CellResult)kind;
                outcome.Reason = (CommandReason)reader.ReadByte();
                outcome.NetId = reader.ReadInt32();
                outcome.State = Blob.Read(reader, MaxStateBytes);
                outcome.Extra = Blob.Read(reader, MaxStateBytes);
                result.Cells.Add(outcome);
            }
            return result;
        }

        public static string Clip(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            var sb = new StringBuilder(Math.Min(text!.Length, MaxReasonTextLength));
            foreach (char c in text)
            {
                if (sb.Length >= MaxReasonTextLength)
                    break;
                sb.Append(char.IsControl(c) ? ' ' : c);
            }
            return sb.ToString();
        }

        /// <summary>"accepted", "partial 3/10 rejected: invalid location", "rejected: obstacle".</summary>
        public string Describe()
        {
            string reason = Reason == CommandReason.None ? string.Empty : CommandText.Describe(Reason) + (ReasonText.Length > 0 ? " (" + ReasonText + ")" : string.Empty);
            switch (Status)
            {
                case CommandStatus.Accepted:
                    return DivergedCount > 0 ? $"accepted, {DivergedCount}/{EntryCount} corrected" : "accepted";
                case CommandStatus.Partial:
                    return $"partial {RejectedCount}/{EntryCount} rejected: {reason}";
                default:
                    return $"rejected: {reason}";
            }
        }
    }

    public sealed class CellOutcome
    {
        /// <summary>The entry's index in the command payload.</summary>
        public int Index;
        public int Cell;
        public CellResult Result;
        public CommandReason Reason;

        /// <summary>The host object the client's object at this entry must carry (0: none or unknown).</summary>
        public int NetId;

        /// <summary>The host's core state of the cell after the entry (same encoding as the prediction).</summary>
        public byte[] State = Array.Empty<byte>();

        /// <summary>Kind-specific detail the client needs to recreate what the host has (e.g. construction sites).</summary>
        public byte[] Extra = Array.Empty<byte>();
    }

    /// <summary>Collects the host's per-entry comparisons into a <see cref="CommandResult"/>.</summary>
    public sealed class CommandResultBuilder
    {
        private readonly CommandResult _result;
        private bool _failed;

        public CommandResultBuilder(uint session, uint sequence, PlayerCommandKind kind)
        {
            _result = new CommandResult { Session = session, Sequence = sequence, Kind = kind };
        }

        public int Entries => _result.EntryCount;

        /// <summary>The whole command was refused (<see cref="Fail"/>).</summary>
        public bool Failed => _failed;

        public CommandReason Reason => _result.Reason;

        /// <summary>
        /// The host state equals the prediction. Listed (and returned, so the host can fill in the NetId of an object
        /// that spawns later) when it carries a NetId or <paramref name="list"/> is set; otherwise only counted.
        /// </summary>
        public CellOutcome? Matched(int index, int cell, int netId = 0, bool list = false)
        {
            _result.EntryCount++;
            _result.MatchedCount++;
            return netId != 0 || list ? Add(index, cell, CellResult.Matched, CommandReason.None, netId, null, null) : null;
        }

        public CellOutcome? Rejected(int index, int cell, CommandReason reason, string? text, byte[]? state, byte[]? extra = null, int netId = 0)
        {
            _result.EntryCount++;
            _result.RejectedCount++;
            if (_result.Reason == CommandReason.None)
            {
                _result.Reason = reason == CommandReason.None ? CommandReason.Failed : reason;
                _result.ReasonText = CommandResult.Clip(text);
            }
            return Add(index, cell, CellResult.Rejected, reason == CommandReason.None ? CommandReason.Failed : reason, netId, state, extra);
        }

        public CellOutcome? Diverged(int index, int cell, byte[]? state, byte[]? extra = null, int netId = 0)
        {
            _result.EntryCount++;
            _result.DivergedCount++;
            return Add(index, cell, CellResult.Diverged, CommandReason.None, netId, state, extra);
        }

        /// <summary>The whole command was refused before any entry could be judged.</summary>
        public void Fail(CommandReason reason, string? text)
        {
            _failed = true;
            _result.Reason = reason == CommandReason.None ? CommandReason.Failed : reason;
            _result.ReasonText = CommandResult.Clip(text);
        }

        /// <summary>Records one entry by comparing the host's core state with the client's prediction.</summary>
        public CellResult Compare(int index, int cell, byte[]? predicted, byte[] hostState, CellResult mismatch, CommandReason reason, string? text, byte[]? extra = null, int netId = 0)
        {
            if (Blob.Equal(predicted, hostState))
            {
                Matched(index, cell, netId);
                return CellResult.Matched;
            }
            if (mismatch == CellResult.Rejected)
                Rejected(index, cell, reason, text, hostState, extra, netId);
            else
                Diverged(index, cell, hostState, extra, netId);
            return mismatch;
        }

        public CommandResult Build(long serverTick)
        {
            _result.ServerTick = serverTick;
            _result.Status = _failed
                ? CommandStatus.Rejected
                : CommandResult.Summarize(_result.MatchedCount, _result.RejectedCount, _result.DivergedCount);
            return _result;
        }

        private CellOutcome? Add(int index, int cell, CellResult kind, CommandReason reason, int netId, byte[]? state, byte[]? extra)
        {
            if (_result.Cells.Count >= CommandResult.MaxCells)
                return null;
            var outcome = new CellOutcome
            {
                Index = index,
                Cell = cell,
                Result = kind,
                Reason = reason,
                NetId = netId,
                State = state ?? Array.Empty<byte>(),
                Extra = extra ?? Array.Empty<byte>(),
            };
            _result.Cells.Add(outcome);
            return outcome;
        }
    }

    /// <summary>How a mismatch between a client's prediction and the host's state is classified.</summary>
    public static class CellStates
    {
        /// <summary>
        /// For bit-mask states (one bit per object layer or marker). A tool that sets bits (dig, deconstruct, build) was
        /// refused when the host lacks a bit the client set; a tool that clears bits (cancel) was refused when the host
        /// still has a bit the client cleared. Any other difference is the host knowing more: diverged.
        /// </summary>
        public static CellResult ClassifyMask(ulong predicted, ulong host, bool intentSetsBits)
        {
            if (predicted == host)
                return CellResult.Matched;
            ulong refused = intentSetsBits ? predicted & ~host : host & ~predicted;
            return refused != 0 ? CellResult.Rejected : CellResult.Diverged;
        }

        /// <summary>
        /// A menu / single-click action on one object (state: exists, marked for deconstruction). Gone on the host is
        /// diverged (finished or removed, nothing to revert); the host keeping an object the client removed is rejected; a
        /// differing mark is judged like a mask bit by the action's intent (<paramref name="intentMarks"/>: deconstruct
        /// sets it, cancel clears it). The prediction is read a frame after the action, so a later action of the same
        /// frame (deconstruct, then cancel) shows in it: the host doing what the earlier one asked is no refusal.
        /// </summary>
        public static CellResult ClassifyObjectAction(bool predictedExists, bool predictedMarked, bool hostExists, bool hostMarked, bool intentMarks)
        {
            if (predictedExists == hostExists && predictedMarked == hostMarked)
                return CellResult.Matched;
            if (predictedExists && !hostExists)
                return CellResult.Diverged;
            if (!predictedExists && hostExists)
                return CellResult.Rejected;
            return ClassifyMask(predictedMarked ? 1UL : 0UL, hostMarked ? 1UL : 0UL, intentMarks);
        }

        public static byte[] Mask(ulong mask)
        {
            return BitConverter.GetBytes(mask);
        }

        public static ulong Mask(byte[]? blob, int offset = 0)
        {
            if (blob == null || blob.Length < offset + 8)
                return 0;
            return BitConverter.ToUInt64(blob, offset);
        }
    }

    /// <summary>
    /// A cell's state as sorted (key, value) pairs, e.g. the priority of every prioritizable object in the cell or the
    /// harvest flag of every plant. Canonical (sorted, distinct keys) so equal states have equal bytes.
    /// </summary>
    public sealed class KeyedState
    {
        public const int MaxPairs = 1024;
        private readonly SortedDictionary<long, int> _pairs = new SortedDictionary<long, int>();

        public int Count => _pairs.Count;
        public IEnumerable<KeyValuePair<long, int>> Pairs => _pairs;

        public void Set(long key, int value)
        {
            if (_pairs.Count < MaxPairs || _pairs.ContainsKey(key))
                _pairs[key] = value;
        }

        public bool TryGet(long key, out int value) => _pairs.TryGetValue(key, out value);

        public byte[] ToBytes()
        {
            return Blob.Of(writer =>
            {
                writer.Write(_pairs.Count);
                foreach (var pair in _pairs)
                {
                    writer.Write(pair.Key);
                    writer.Write(pair.Value);
                }
            });
        }

        public static KeyedState FromBytes(byte[]? bytes)
        {
            var state = new KeyedState();
            if (bytes == null || bytes.Length == 0)
                return state;
            using var ms = new MemoryStream(bytes);
            using var reader = new BinaryReader(ms);
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxPairs)
                throw new InvalidDataException($"keyed state lists {count} pairs (max {MaxPairs})");
            for (int i = 0; i < count; i++)
            {
                long key = reader.ReadInt64();
                state._pairs[key] = reader.ReadInt32();
            }
            return state;
        }

        /// <summary>
        /// Refused when a key the client set has another value (or is missing) on the host; diverged when the host only
        /// has more keys than the client knows.
        /// </summary>
        public static CellResult Classify(KeyedState predicted, KeyedState host)
        {
            bool extra = false;
            foreach (var pair in predicted._pairs)
            {
                if (!host._pairs.TryGetValue(pair.Key, out int value) || value != pair.Value)
                    return CellResult.Rejected;
            }
            foreach (var key in host._pairs.Keys)
            {
                if (!predicted._pairs.ContainsKey(key))
                {
                    extra = true;
                    break;
                }
            }
            return extra ? CellResult.Diverged : CellResult.Matched;
        }
    }
}
