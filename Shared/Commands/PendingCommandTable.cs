using System;
using System.Collections.Generic;
using System.Text;

namespace Shared.Commands
{
    /// <summary>
    /// Client side of the command pipeline (pure): the commands this session sent that the host has not answered yet,
    /// the counters a test compares ("zero commands silently lost": sent = accepted + partial + rejected + pending +
    /// timed out + abandoned), the last rejections, and the question the client asks before correcting a cell:
    /// "does a newer command of mine still wait for this cell?" (then the newer result decides).
    /// </summary>
    public sealed class PendingCommandTable
    {
        public sealed class Entry
        {
            public uint Sequence;
            public PlayerCommandKind Kind;
            public double SentAt;
            public double LastSentAt;
            public int Attempts = 1;

            /// <summary>Distinct cells the command touches, sorted.</summary>
            public int[] Cells = Array.Empty<int>();

            /// <summary>Whatever the caller needs to correct or resend it (payload, envelope).</summary>
            public object? Tag;

            /// <summary>Which part of its aspect the command changes (a Setting command: which setting); 0 = all of it.</summary>
            public int Part;

            public bool Touches(int cell) => Array.BinarySearch(Cells, cell) >= 0;
        }

        public sealed class Rejection
        {
            public uint Sequence;
            public PlayerCommandKind Kind;
            public CommandStatus Status;
            public CommandReason Reason;
            public string Text = string.Empty;
            public int RejectedCells;
            public int Entries;
            public int FirstCell = -1;
            public double At;
            public double Age;
        }

        private readonly SortedDictionary<uint, Entry> _pending = new SortedDictionary<uint, Entry>();
        private readonly List<Rejection> _rejections = new List<Rejection>();
        private readonly int _maxPending;
        private readonly int _keepRejections;
        private uint _next = 1;

        public PendingCommandTable(int maxPending = 4096, int keepRejections = 16)
        {
            if (maxPending < 1) throw new ArgumentOutOfRangeException(nameof(maxPending));
            if (keepRejections < 1) throw new ArgumentOutOfRangeException(nameof(keepRejections));
            _maxPending = maxPending;
            _keepRejections = keepRejections;
        }

        public uint Session { get; private set; }
        public int Count => _pending.Count;
        public IEnumerable<Entry> Entries => _pending.Values;
        public IReadOnlyList<Rejection> Rejections => _rejections;

        public long Sent { get; private set; }
        public long Accepted { get; private set; }
        public long Partial { get; private set; }
        public long Rejected { get; private set; }
        public long TimedOut { get; private set; }
        public long Resent { get; private set; }
        public long Abandoned { get; private set; }
        public long Dropped { get; private set; }
        public long UnknownResults { get; private set; }
        public long RejectedCells { get; private set; }
        public long CorrectedCells { get; private set; }
        public double MaxRoundTrip { get; private set; }
        public double LastRoundTrip { get; private set; }

        /// <summary>
        /// Starts a session (a join or a reconnect after a reload): sequences restart at 1. Commands still waiting
        /// belong to the old world state and are counted as abandoned, not lost.
        /// </summary>
        public void Reset(uint session)
        {
            Abandoned += _pending.Count;
            _pending.Clear();
            Session = session;
            _next = 1;
        }

        /// <summary>Takes the next sequence number for a command about to be sent.</summary>
        public uint Allocate()
        {
            return _next++;
        }

        /// <summary>Registers a sent command; false (and counted as dropped) when the table is full.</summary>
        public bool Add(uint sequence, PlayerCommandKind kind, int[]? cells, double now, object? tag, int part = 0)
        {
            Sent++;
            if (_pending.Count >= _maxPending)
            {
                Dropped++;
                return false;
            }
            var sorted = cells == null ? Array.Empty<int>() : (int[])cells.Clone();
            Array.Sort(sorted);
            _pending[sequence] = new Entry
            {
                Sequence = sequence,
                Kind = kind,
                SentAt = now,
                LastSentAt = now,
                Cells = sorted,
                Tag = tag,
                Part = part,
            };
            return true;
        }

        public bool TryGet(uint sequence, out Entry entry)
        {
            return _pending.TryGetValue(sequence, out entry!);
        }

        /// <summary>
        /// Settles a pending command with the host's result. False for a result of this session that is not pending
        /// (answered twice, or after it timed out): counted, otherwise ignored.
        /// </summary>
        public bool TryComplete(CommandResult result, double now, out Entry entry)
        {
            entry = null!;
            if (result == null || result.Session != Session)
                return false;
            if (!_pending.TryGetValue(result.Sequence, out var found))
            {
                UnknownResults++;
                return false;
            }
            _pending.Remove(result.Sequence);
            entry = found;
            LastRoundTrip = Math.Max(0, now - found.LastSentAt);
            if (LastRoundTrip > MaxRoundTrip)
                MaxRoundTrip = LastRoundTrip;
            RejectedCells += result.RejectedCount;
            CorrectedCells += result.DivergedCount;
            switch (result.Status)
            {
                case CommandStatus.Accepted:
                    Accepted++;
                    break;
                case CommandStatus.Partial:
                    Partial++;
                    Remember(result, found, now);
                    break;
                default:
                    Rejected++;
                    Remember(result, found, now);
                    break;
            }
            return true;
        }

        /// <summary>
        /// True when a command newer than <paramref name="sequence"/> still waits for an answer about this cell and changes
        /// a part of it that <paramref name="kind"/> also changes (<see cref="CommandAspectMap"/>); its result settles it.
        /// </summary>
        /// Two commands that each name a different <paramref name="part"/> (two different settings of one building) do not
        /// settle each other: 188 sent a storage filter, a capacity and a sweep-only change in one burst, and only the last
        /// one's host value reached the client.
        public bool HasNewerTouching(int cell, uint sequence, PlayerCommandKind kind, int part = 0)
        {
            var aspects = CommandAspectMap.Of(kind);
            foreach (var entry in _pending.Values)
            {
                if (entry.Sequence <= sequence || (CommandAspectMap.Of(entry.Kind) & aspects) == 0 || !entry.Touches(cell))
                    continue;
                if (part != 0 && entry.Part != 0 && part != entry.Part)
                    continue;
                return true;
            }
            return false;
        }

        /// <summary>Commands unanswered for <paramref name="after"/> seconds since their last send, at most
        /// <paramref name="maxAttempts"/> sends each; their send time and attempt count are updated.</summary>
        public List<Entry> DueForResend(double now, double after, int maxAttempts)
        {
            var due = new List<Entry>();
            foreach (var entry in _pending.Values)
            {
                if (entry.Attempts >= maxAttempts || now - entry.LastSentAt < after)
                    continue;
                entry.Attempts++;
                entry.LastSentAt = now;
                Resent++;
                due.Add(entry);
            }
            return due;
        }

        /// <summary>Gives up on commands unanswered for <paramref name="timeout"/> seconds since they were first sent.</summary>
        public List<Entry> Expire(double now, double timeout)
        {
            var expired = new List<Entry>();
            foreach (var entry in _pending.Values)
            {
                if (now - entry.SentAt >= timeout)
                    expired.Add(entry);
            }
            foreach (var entry in expired)
                _pending.Remove(entry.Sequence);
            TimedOut += expired.Count;
            return expired;
        }

        public double OldestAge(double now)
        {
            double oldest = 0;
            foreach (var entry in _pending.Values)
                oldest = Math.Max(oldest, now - entry.SentAt);
            return oldest;
        }

        /// <summary>Settled + pending + given up; equals <see cref="Sent"/> unless something was silently lost.</summary>
        public long Accounted => Accepted + Partial + Rejected + TimedOut + Abandoned + Dropped + _pending.Count;

        public string Describe(double now)
        {
            var sb = new StringBuilder();
            sb.Append($"session={Session:x8} next={_next} sent={Sent} pending={_pending.Count} accepted={Accepted} partial={Partial} rejected={Rejected}");
            sb.Append($" timedOut={TimedOut} resent={Resent} abandoned={Abandoned} dropped={Dropped} unknownResults={UnknownResults}");
            sb.Append($" rejectedCells={RejectedCells} correctedCells={CorrectedCells} oldestPending={OldestAge(now):F1}s");
            sb.Append($" rtt={LastRoundTrip * 1000:F0}ms maxRtt={MaxRoundTrip * 1000:F0}ms lost={Sent - Accounted}");
            return sb.ToString();
        }

        private void Remember(CommandResult result, Entry entry, double now)
        {
            int firstCell = -1;
            foreach (var cell in result.Cells)
            {
                if (cell.Result == CellResult.Rejected)
                {
                    firstCell = cell.Cell;
                    break;
                }
            }
            _rejections.Add(new Rejection
            {
                Sequence = result.Sequence,
                Kind = entry.Kind,
                Status = result.Status,
                Reason = result.Reason,
                Text = result.ReasonText ?? string.Empty,
                RejectedCells = result.RejectedCount,
                Entries = result.EntryCount,
                FirstCell = firstCell,
                At = now,
                Age = Math.Max(0, now - entry.SentAt),
            });
            if (_rejections.Count > _keepRejections)
                _rejections.RemoveAt(0);
        }
    }

    /// <summary>
    /// The client's open batch: entries of one command kind with one header (filters, priority, options), sent
    /// together after <c>maxAge</c> seconds or <c>maxEntries</c> cells. Only one batch is open at a time, so the
    /// host applies the player's actions in the order they were made locally.
    /// </summary>
    public sealed class CommandBatch
    {
        public CommandBatch(PlayerCommandKind kind, byte[] header, double openedAt)
        {
            Kind = kind;
            Payload.Header = header ?? Array.Empty<byte>();
            OpenedAt = openedAt;
        }

        public PlayerCommandKind Kind { get; }
        public double OpenedAt { get; }
        public CellCommandPayload Payload { get; } = new CellCommandPayload();
        public int Count => Payload.Entries.Count;

        public bool Accepts(PlayerCommandKind kind, byte[] header)
        {
            return kind == Kind && Blob.Equal(header, Payload.Header) && Payload.Entries.Count < CellCommandPayload.MaxEntries;
        }

        public void Add(int cell, byte[] predicted, byte[] data)
        {
            Payload.Entries.Add(new CellCommandEntry { Cell = cell, Predicted = predicted ?? Array.Empty<byte>(), Data = data ?? Array.Empty<byte>() });
        }

        public bool IsDue(double now, double maxAge, int maxEntries)
        {
            return Payload.Entries.Count >= maxEntries || now - OpenedAt >= maxAge;
        }
    }
}
