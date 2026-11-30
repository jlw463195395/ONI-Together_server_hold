using System;
using System.Collections.Generic;

namespace Shared.Commands
{
    public enum SequenceVerdict : byte
    {
        /// <summary>Apply now: the command (and any buffered successors) were appended to the ready list in order.</summary>
        Ready = 0,
        /// <summary>Arrived ahead of a missing sequence; held until the gap fills or times out.</summary>
        Buffered = 1,
        /// <summary>Already applied (or already buffered): answer with the cached result, never apply twice.</summary>
        Duplicate = 2,
        /// <summary>From a session this player has already left.</summary>
        Stale = 3,
        /// <summary>Too many commands buffered behind a gap: refuse this one.</summary>
        Overflow = 4,
        /// <summary>Already buffered behind a gap (a resend): it is applied, and answered, when the gap closes.</summary>
        Waiting = 5,
    }

    /// <summary>
    /// Host side of the command pipeline (pure): applies each player's commands once and in sequence order.
    /// The first command seen of a (player, session) sets the baseline, so a host that restarted mid-session or a client
    /// whose first sequence is not 1 still proceeds. A new session of the same player resets the state and retires the
    /// old session. Results are cached for a while so a resent command is answered without being applied again.
    /// Gaps (a sequence that never arrives) are skipped after <c>gapTimeoutSeconds</c>; the skipped sequences are
    /// reported as lost and refused if they show up later.
    /// </summary>
    public sealed class CommandSequencer<TCommand, TResult> where TResult : class
    {
        public sealed class Stats
        {
            public long Applied;
            public long Duplicates;
            public long Buffered;
            public long Lost;
            public long Stale;
            public long Overflows;
            public long Sessions;
        }

        private sealed class PlayerState
        {
            public uint Session;
            public uint Next;
            public double GapSince = -1;
            public readonly SortedDictionary<uint, TCommand> Buffer = new SortedDictionary<uint, TCommand>();
            public readonly Dictionary<uint, TResult> Results = new Dictionary<uint, TResult>();
            public readonly Queue<uint> ResultOrder = new Queue<uint>();
            public readonly List<uint> RetiredSessions = new List<uint>();
            public readonly Stats Stats = new Stats();
        }

        private const int MaxRetiredSessions = 8;
        private readonly Dictionary<ulong, PlayerState> _players = new Dictionary<ulong, PlayerState>();
        private readonly int _maxBuffered;
        private readonly int _maxCachedResults;
        private readonly double _gapTimeout;

        public CommandSequencer(int maxBuffered = 64, int maxCachedResults = 128, double gapTimeoutSeconds = 3.0)
        {
            if (maxBuffered < 1) throw new ArgumentOutOfRangeException(nameof(maxBuffered));
            if (maxCachedResults < 1) throw new ArgumentOutOfRangeException(nameof(maxCachedResults));
            if (!(gapTimeoutSeconds > 0)) throw new ArgumentOutOfRangeException(nameof(gapTimeoutSeconds));
            _maxBuffered = maxBuffered;
            _maxCachedResults = maxCachedResults;
            _gapTimeout = gapTimeoutSeconds;
        }

        public int PlayerCount => _players.Count;
        public IEnumerable<ulong> Players => _players.Keys;

        public SequenceVerdict Offer(ulong player, uint session, uint sequence, TCommand command, double now, List<TCommand> ready)
        {
            if (!_players.TryGetValue(player, out var state))
            {
                state = new PlayerState { Session = session, Next = sequence };
                state.Stats.Sessions = 1;
                _players[player] = state;
            }
            else if (state.Session != session)
            {
                if (state.RetiredSessions.Contains(session))
                {
                    state.Stats.Stale++;
                    return SequenceVerdict.Stale;
                }
                StartSession(state, session, sequence);
            }

            if (sequence < state.Next)
            {
                state.Stats.Duplicates++;
                return SequenceVerdict.Duplicate;
            }

            if (sequence == state.Next)
            {
                ready.Add(command);
                state.Next++;
                state.Stats.Applied++;
                Drain(state, ready, now, advanced: true);
                return SequenceVerdict.Ready;
            }

            if (state.Buffer.ContainsKey(sequence))
            {
                state.Stats.Duplicates++;
                return SequenceVerdict.Waiting;
            }
            if (state.Buffer.Count >= _maxBuffered)
            {
                state.Stats.Overflows++;
                return SequenceVerdict.Overflow;
            }
            state.Buffer[sequence] = command;
            state.Stats.Buffered++;
            if (state.GapSince < 0)
                state.GapSince = now;
            return SequenceVerdict.Buffered;
        }

        /// <summary>
        /// Gives up on gaps older than the timeout: the missing sequences are appended to <paramref name="lost"/> as
        /// (player, first, last) and the buffered commands behind them to <paramref name="ready"/>, in order.
        /// </summary>
        public int ExpireGaps(double now, List<TCommand> ready, List<(ulong Player, uint First, uint Last)> lost)
        {
            int released = 0;
            foreach (var pair in _players)
            {
                var state = pair.Value;
                if (state.Buffer.Count == 0 || state.GapSince < 0 || now - state.GapSince < _gapTimeout)
                    continue;
                uint first = FirstKey(state.Buffer);
                if (first > state.Next)
                {
                    lost.Add((pair.Key, state.Next, first - 1));
                    state.Stats.Lost += first - state.Next;
                    state.Next = first;
                }
                int before = ready.Count;
                Drain(state, ready, now, advanced: true);
                released += ready.Count - before;
            }
            return released;
        }

        public void StoreResult(ulong player, uint session, uint sequence, TResult result)
        {
            if (!_players.TryGetValue(player, out var state) || state.Session != session)
                return;
            if (!state.Results.ContainsKey(sequence))
                state.ResultOrder.Enqueue(sequence);
            state.Results[sequence] = result;
            while (state.ResultOrder.Count > _maxCachedResults)
                state.Results.Remove(state.ResultOrder.Dequeue());
        }

        public bool TryGetResult(ulong player, uint session, uint sequence, out TResult result)
        {
            result = null!;
            if (!_players.TryGetValue(player, out var state) || state.Session != session)
                return false;
            if (!state.Results.TryGetValue(sequence, out var found))
                return false;
            result = found;
            return true;
        }

        /// <summary>The next sequence this player's current session is expected to send (0 when unknown).</summary>
        public uint NextExpected(ulong player)
        {
            return _players.TryGetValue(player, out var state) ? state.Next : 0;
        }

        public int BufferedCount(ulong player)
        {
            return _players.TryGetValue(player, out var state) ? state.Buffer.Count : 0;
        }

        public Stats StatsOf(ulong player)
        {
            return _players.TryGetValue(player, out var state) ? state.Stats : new Stats();
        }

        public Stats Totals()
        {
            var total = new Stats();
            foreach (var state in _players.Values)
            {
                total.Applied += state.Stats.Applied;
                total.Duplicates += state.Stats.Duplicates;
                total.Buffered += state.Stats.Buffered;
                total.Lost += state.Stats.Lost;
                total.Stale += state.Stats.Stale;
                total.Overflows += state.Stats.Overflows;
                total.Sessions += state.Stats.Sessions;
            }
            return total;
        }

        public void Forget(ulong player)
        {
            _players.Remove(player);
        }

        public void Clear()
        {
            _players.Clear();
        }

        private void StartSession(PlayerState state, uint session, uint firstSequence)
        {
            state.RetiredSessions.Add(state.Session);
            if (state.RetiredSessions.Count > MaxRetiredSessions)
                state.RetiredSessions.RemoveAt(0);
            state.Session = session;
            state.Next = firstSequence;
            state.GapSince = -1;
            state.Buffer.Clear();
            state.Results.Clear();
            state.ResultOrder.Clear();
            state.Stats.Sessions++;
        }

        /// <summary>Applies buffered successors of <c>Next</c>; a gap left behind an advance starts its timeout now.</summary>
        private static void Drain(PlayerState state, List<TCommand> ready, double now, bool advanced)
        {
            while (state.Buffer.Count > 0)
            {
                uint first = FirstKey(state.Buffer);
                if (first != state.Next)
                    break;
                ready.Add(state.Buffer[first]);
                state.Buffer.Remove(first);
                state.Next++;
                state.Stats.Applied++;
            }
            if (state.Buffer.Count == 0)
                state.GapSince = -1;
            else if (advanced || state.GapSince < 0)
                state.GapSince = now;
        }

        private static uint FirstKey(SortedDictionary<uint, TCommand> buffer)
        {
            using var e = buffer.Keys.GetEnumerator();
            e.MoveNext();
            return e.Current;
        }
    }
}
