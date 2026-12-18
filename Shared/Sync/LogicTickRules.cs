#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

namespace Shared.Sync
{
    // ---- Slice 3c (2026-12-18, protocol 39): logic tick bundles ----
    // The host records, at the start of every logic tick (LogicCircuitManager.PropagateSignals), the output of every logic
    // sender (port senders and gates) of every network that is not paused and keeps what changed since the tick before.
    // One LogicTickBundlePacket per frame and client carries all ticks of that frame on the event lane (ch3). The client
    // writes each tick's values into its own senders and runs its networks once per tick, so wires, receivers and door
    // inputs see the host's signal tick by tick. The types here are the pure-managed part (no Unity or ONI types).

    /// <summary>One logic sender's output in one host logic tick: the cell of its port and the value it drives.</summary>
    public struct LogicTickEntry : IEquatable<LogicTickEntry>
    {
        public int Cell;
        public int Value;

        public LogicTickEntry(int cell, int value)
        {
            Cell = cell;
            Value = value;
        }

        public bool Equals(LogicTickEntry other) => Cell == other.Cell && Value == other.Value;
        public override bool Equals(object? obj) => obj is LogicTickEntry other && Equals(other);
        public override int GetHashCode() => unchecked(Cell * 397 ^ Value);
        public override string ToString() => Cell + "=" + Value;
    }

    /// <summary>One host logic tick of a bundle: its number and its slice of the bundle's entry list.</summary>
    public struct LogicTickSpan
    {
        public uint Tick;
        public int Start;
        public int Count;

        public LogicTickSpan(uint tick, int start, int count)
        {
            Tick = tick;
            Start = start;
            Count = count;
        }
    }

    public static class LogicTickOrder
    {
        /// <summary>Tick <paramref name="a"/> comes after tick <paramref name="b"/> (32-bit wrap: the nearer way round).</summary>
        public static bool IsNewer(uint a, uint b) => (int)(a - b) > 0;

        /// <summary>Bit 0 (the green signal) of a logic value.</summary>
        public static bool IsOn(int value) => (value & 1) != 0;
    }

    /// <summary>
    /// Body of LogicTickBundlePacket: a flags byte (bit 0 keyframe), varuint tick count, then per tick the tick number
    /// (varuint: the first absolute, the others as the forward distance from the previous tick, so a 32-bit wrap costs
    /// nothing), varuint entry count and the entries ascending by cell: varuint (cell gap &lt;&lt; 2 | code), code 0 = value 0,
    /// 1 = value 1, 2 = a zigzag varint value follows; cell gap = cell - previous cell - 1, the previous cell starting at
    /// -1. A typical entry (a 0/1 sender) costs 1-3 bytes. Each tick's cells must be ascending and unique
    /// (<see cref="SortAndMergeTail"/>).
    /// </summary>
    public static class LogicTickBundleCodec
    {
        public const int MaxTicks = 4096;
        public const int MaxEntries = 1 << 20;
        public const byte FlagKeyframe = 1;
        /// <summary>Largest cell the head varint can carry ((gap &lt;&lt; 2) inside 32 bits); ONI grids are below 2^21.</summary>
        public const int MaxCell = (1 << 29) - 1;

        public static void Write(BinaryWriter w, bool keyframe, IReadOnlyList<LogicTickSpan> ticks, IReadOnlyList<LogicTickEntry> entries)
        {
            if (ticks.Count > MaxTicks) throw new InvalidDataException("too many logic ticks in one bundle");
            w.Write(keyframe ? FlagKeyframe : (byte)0);
            Varint.Write(w, (uint)ticks.Count);
            uint previousTick = 0;
            for (int t = 0; t < ticks.Count; t++)
            {
                var span = ticks[t];
                if (t == 0)
                {
                    Varint.Write(w, span.Tick);
                }
                else
                {
                    uint step = span.Tick - previousTick;
                    if (step == 0 || step > int.MaxValue) throw new InvalidDataException("logic ticks out of order in a bundle");
                    Varint.Write(w, step);
                }
                previousTick = span.Tick;
                Varint.Write(w, (uint)span.Count);
                long previousCell = -1;
                for (int i = span.Start; i < span.Start + span.Count; i++)
                {
                    var e = entries[i];
                    if (e.Cell <= previousCell || e.Cell > MaxCell) throw new InvalidDataException("logic tick cells must be ascending, unique and in range");
                    uint gap = (uint)(e.Cell - previousCell - 1);
                    previousCell = e.Cell;
                    if (e.Value == 0 || e.Value == 1)
                    {
                        Varint.Write(w, (gap << 2) | (uint)e.Value);
                    }
                    else
                    {
                        Varint.Write(w, (gap << 2) | 2u);
                        Varint.Write(w, ZigZag(e.Value));
                    }
                }
            }
        }

        /// <summary>Appends the bundle's ticks and entries to the lists; returns whether it is a keyframe.</summary>
        public static bool Read(BinaryReader r, List<LogicTickSpan> ticks, List<LogicTickEntry> entries)
        {
            byte flags = r.ReadByte();
            uint tickCount = Varint.Read(r);
            if (tickCount > MaxTicks) throw new InvalidDataException("too many logic ticks in one bundle");
            uint tick = 0;
            for (uint t = 0; t < tickCount; t++)
            {
                uint number = Varint.Read(r);
                if (t == 0)
                {
                    tick = number;
                }
                else
                {
                    if (number == 0 || number > int.MaxValue) throw new InvalidDataException("logic ticks out of order in a bundle");
                    tick += number;
                }
                uint count = Varint.Read(r);
                if (count > MaxEntries || entries.Count + (long)count > MaxEntries) throw new InvalidDataException("too many logic tick entries");
                int start = entries.Count;
                long previousCell = -1;
                for (uint i = 0; i < count; i++)
                {
                    uint head = Varint.Read(r);
                    long cell = previousCell + 1 + (head >> 2);
                    if (cell > MaxCell) throw new InvalidDataException("logic tick cell out of range");
                    int value;
                    switch (head & 3u)
                    {
                        case 0u: value = 0; break;
                        case 1u: value = 1; break;
                        case 2u: value = UnZigZag(Varint.Read(r)); break;
                        default: throw new InvalidDataException("bad logic tick entry code");
                    }
                    entries.Add(new LogicTickEntry((int)cell, value));
                    previousCell = cell;
                }
                ticks.Add(new LogicTickSpan(tick, start, (int)count));
            }
            return (flags & FlagKeyframe) != 0;
        }

        /// <summary>
        /// Sorts the last <paramref name="count"/> entries of <paramref name="list"/> by cell and merges equal cells (OR: a
        /// network ORs its senders; two senders on one cell exist only while a building is replaced); returns the new count
        /// and trims the list.
        /// </summary>
        public static int SortAndMergeTail(List<LogicTickEntry> list, int start)
        {
            int count = list.Count - start;
            if (count <= 1) return count;
            list.Sort(start, count, CellOrder.Instance);
            int write = start;
            for (int read = start + 1; read < list.Count; read++)
            {
                var current = list[read];
                var kept = list[write];
                if (current.Cell == kept.Cell)
                {
                    list[write] = new LogicTickEntry(kept.Cell, kept.Value | current.Value);
                    continue;
                }
                write++;
                list[write] = current;
            }
            int merged = write - start + 1;
            list.RemoveRange(write + 1, list.Count - write - 1);
            return merged;
        }

        private static uint ZigZag(int value) => (uint)((value << 1) ^ (value >> 31));

        private static int UnZigZag(uint value) => (int)(value >> 1) ^ -(int)(value & 1u);

        private sealed class CellOrder : IComparer<LogicTickEntry>
        {
            public static readonly CellOrder Instance = new CellOrder();
            public int Compare(LogicTickEntry a, LogicTickEntry b) => a.Cell != b.Cell ? a.Cell.CompareTo(b.Cell) : a.Value.CompareTo(b.Value);
        }
    }

    /// <summary>
    /// Host side: what every logic sender last published, keyed by the sender object (a replaced building is a new sender
    /// and is sent once even when its value equals the old one). Per tick the caller walks the senders of every network
    /// that is not paused: <see cref="BeginTick"/>, <see cref="Observe"/> for each, <see cref="EndTick"/>. A sender seen
    /// for the first time, or with another value than at its last observation, is an entry of that tick. A paused world's
    /// senders are not observed, so what changed there waits in the table and goes out in the first tick after the resume
    /// as one ordinary tick (no traffic while paused, no replay of the paused time).
    /// </summary>
    public sealed class LogicTickCollector<TSender> where TSender : class
    {
        private sealed class Shadow
        {
            public int Cell;
            public int Value;
            public uint Seen;
        }

        private readonly Dictionary<TSender, Shadow> _shadow = new Dictionary<TSender, Shadow>(ReferenceKeyComparer<TSender>.Instance);
        private readonly List<LogicTickEntry> _entries = new List<LogicTickEntry>();
        private readonly List<LogicTickSpan> _ticks = new List<LogicTickSpan>();
        private readonly List<TSender> _expired = new List<TSender>();
        private readonly Dictionary<int, (uint Seen, int Value)> _byCell = new Dictionary<int, (uint Seen, int Value)>();
        private uint _tick;
        private int _tickStart;
        private bool _inTick;

        public uint LastScanTick { get; private set; }
        public bool HasScanned { get; private set; }
        public int ShadowCount => _shadow.Count;
        /// <summary>The ticks with entries collected since <see cref="ClearFrame"/> (this frame's bundle).</summary>
        public IReadOnlyList<LogicTickSpan> FrameTicks => _ticks;
        public IReadOnlyList<LogicTickEntry> FrameEntries => _entries;
        public long TicksScanned, SendersObserved, EntriesCollected, SendersSwept;

        public void BeginTick(uint tick)
        {
            _tick = tick;
            _tickStart = _entries.Count;
            _inTick = true;
        }

        /// <summary>One sender of a network that runs this tick. <paramref name="cellOf"/> is asked once per sender object.</summary>
        public bool Observe(TSender sender, int value, Func<TSender, int> cellOf)
        {
            if (!_inTick || sender == null) return false;
            SendersObserved++;
            if (!_shadow.TryGetValue(sender, out var shadow))
            {
                shadow = new Shadow { Cell = cellOf(sender), Value = value, Seen = _tick };
                _shadow[sender] = shadow;
                _entries.Add(new LogicTickEntry(shadow.Cell, value));
                return true;
            }
            shadow.Seen = _tick;
            if (shadow.Value == value) return false;
            shadow.Value = value;
            _entries.Add(new LogicTickEntry(shadow.Cell, value));
            return true;
        }

        public void EndTick()
        {
            if (!_inTick) return;
            _inTick = false;
            TicksScanned++;
            LastScanTick = _tick;
            HasScanned = true;
            if (_entries.Count == _tickStart) return;
            int count = LogicTickBundleCodec.SortAndMergeTail(_entries, _tickStart);
            EntriesCollected += count;
            _ticks.Add(new LogicTickSpan(_tick, _tickStart, count));
        }

        /// <summary>After the frame's bundle went out.</summary>
        public void ClearFrame()
        {
            _ticks.Clear();
            _entries.Clear();
            _tickStart = 0;
        }

        /// <summary>
        /// Forgets senders not observed for more than <paramref name="maxAge"/> ticks (destroyed buildings, paused
        /// worlds); one that shows up again is sent again.
        /// </summary>
        public int Sweep(uint now, uint maxAge)
        {
            _expired.Clear();
            foreach (var kv in _shadow)
                if (now - kv.Value.Seen > maxAge) _expired.Add(kv.Key);
            for (int i = 0; i < _expired.Count; i++)
                _shadow.Remove(_expired[i]);
            int removed = _expired.Count;
            _expired.Clear();
            SendersSwept += removed;
            return removed;
        }

        /// <summary>
        /// The whole table, one entry per cell ascending (the keyframe of a client that becomes ready): where two senders
        /// share a cell (a building being replaced) the one observed last wins, two observed in the same tick are ORed.
        /// </summary>
        public void Snapshot(List<LogicTickEntry> into)
        {
            into.Clear();
            _byCell.Clear();
            foreach (var shadow in _shadow.Values)
            {
                if (_byCell.TryGetValue(shadow.Cell, out var current))
                {
                    if (LogicTickOrder.IsNewer(current.Seen, shadow.Seen)) continue;
                    if (current.Seen == shadow.Seen)
                    {
                        _byCell[shadow.Cell] = (current.Seen, current.Value | shadow.Value);
                        continue;
                    }
                }
                _byCell[shadow.Cell] = (shadow.Seen, shadow.Value);
            }
            foreach (var kv in _byCell)
                into.Add(new LogicTickEntry(kv.Key, kv.Value.Value));
            _byCell.Clear();
            LogicTickBundleCodec.SortAndMergeTail(into, 0);
        }

        public void Reset()
        {
            _shadow.Clear();
            ClearFrame();
            _inTick = false;
            HasScanned = false;
            LastScanTick = 0;
        }
    }

    /// <summary>
    /// Client side: replays the host's bundles in tick order. Per tick every entry goes through <c>write(cell, value)</c>
    /// and into <see cref="HostValues"/> (the host's latest value per sender cell, for senders that appear later), then
    /// <c>propagate(tick)</c> runs the networks once: a sender that rises and falls in consecutive ticks is on the wire for
    /// exactly one tick even when both ticks came in one bundle. A tick at or before the last replayed one is late and is
    /// dropped. A keyframe (the host's whole table, sent when the client becomes ready) is applied as one tick and
    /// restarts the order.
    /// </summary>
    public sealed class LogicTickReplayer
    {
        public readonly Dictionary<int, int> HostValues = new Dictionary<int, int>();
        public uint LastTick { get; private set; }
        public bool HasTick { get; private set; }
        public long Bundles, Keyframes, TicksReplayed, EntriesApplied, LateTicks, LateEntries, MaxTicksPerBundle;

        /// <summary>Replays one decoded bundle; returns the number of ticks replayed.</summary>
        public int Replay(bool keyframe, IReadOnlyList<LogicTickSpan> ticks, IReadOnlyList<LogicTickEntry> entries, Action<int, int> write, Action<uint> propagate)
        {
            Bundles++;
            if (keyframe) Keyframes++;
            if (ticks.Count > MaxTicksPerBundle) MaxTicksPerBundle = ticks.Count;
            int replayed = 0;
            for (int t = 0; t < ticks.Count; t++)
            {
                var span = ticks[t];
                if (!keyframe && HasTick && !LogicTickOrder.IsNewer(span.Tick, LastTick))
                {
                    LateTicks++;
                    LateEntries += span.Count;
                    continue;
                }
                for (int i = span.Start; i < span.Start + span.Count; i++)
                {
                    var e = entries[i];
                    HostValues[e.Cell] = e.Value;
                    write(e.Cell, e.Value);
                    EntriesApplied++;
                }
                LastTick = span.Tick;
                HasTick = true;
                TicksReplayed++;
                replayed++;
                propagate(span.Tick);
            }
            return replayed;
        }

        public bool TryGetHostValue(int cell, out int value) => HostValues.TryGetValue(cell, out value);

        /// <summary>Host values forgotten by <see cref="ForgetCells"/> (live world swaps).</summary>
        public long Forgotten;
        private readonly List<int> _forget = new List<int>();

        /// <summary>
        /// Slice 4 (Slice 3 review): a live world swap restored one world on this client; the host values of its cells are
        /// from before the swap, and a logic network rebuild would write them over the restored senders. They are dropped
        /// until the host's keyframe (sent once this client ACKs the swap) brings the current ones.
        /// </summary>
        public int ForgetCells(Predicate<int> cellMatches)
        {
            _forget.Clear();
            foreach (var kv in HostValues)
                if (cellMatches(kv.Key)) _forget.Add(kv.Key);
            for (int i = 0; i < _forget.Count; i++)
                HostValues.Remove(_forget[i]);
            Forgotten += _forget.Count;
            return _forget.Count;
        }

        public void Reset()
        {
            HostValues.Clear();
            LastTick = 0;
            HasTick = false;
        }

        public void ResetCounters()
        {
            Bundles = Keyframes = TicksReplayed = EntriesApplied = LateTicks = LateEntries = MaxTicksPerBundle = 0;
        }
    }

    /// <summary>
    /// Slice 3c, client: the host frame of the last door control event (logic latch, chore completion) applied to each door,
    /// by NetId; an older one is stale. Each entry keeps the door's cell, so a live world swap drops its world's doors.
    /// </summary>
    public sealed class DoorControlOrder
    {
        private struct Stamp
        {
            public uint Frame;
            public int Cell;
        }

        private readonly Dictionary<int, Stamp> _last = new Dictionary<int, Stamp>();
        private readonly List<int> _forget = new List<int>();

        public int Count => _last.Count;
        public long Stale, Forgotten;

        /// <summary>True when an event at <paramref name="hostFrame"/> is older than the last one applied to the door; otherwise it is recorded.</summary>
        public bool IsStale(int netId, int cell, uint hostFrame)
        {
            if (netId == 0 || hostFrame == 0) return false;
            if (_last.TryGetValue(netId, out var last) && hostFrame < last.Frame)
            {
                Stale++;
                return true;
            }
            _last[netId] = new Stamp { Frame = hostFrame, Cell = cell };
            return false;
        }

        public bool TryGetFrame(int netId, out uint frame)
        {
            bool found = _last.TryGetValue(netId, out var stamp);
            frame = stamp.Frame;
            return found;
        }

        /// <summary>Drops the doors whose cell matches (a live world swap respawned them); returns how many.</summary>
        public int ForgetCells(Predicate<int> cellMatches)
        {
            _forget.Clear();
            foreach (var kv in _last)
                if (cellMatches(kv.Value.Cell)) _forget.Add(kv.Key);
            for (int i = 0; i < _forget.Count; i++)
                _last.Remove(_forget[i]);
            Forgotten += _forget.Count;
            return _forget.Count;
        }

        public void Clear() => _last.Clear();
    }

    /// <summary>What the host sends one client after a logic frame.</summary>
    public enum LogicTickTarget : byte { Skip = 0, Keyframe = 1, Delta = 2 }

    /// <summary>
    /// Slice 3c, host: the clients that have the host's sender table (a keyframe went out and every bundle since). A client
    /// that is not ready, missed a bundle, or finished a live world swap (its restored world's senders came from the swap
    /// payload, and the bundles sent while it swapped found no senders there) gets a keyframe next frame.
    /// </summary>
    public sealed class LogicTickPeerSet
    {
        private readonly HashSet<ulong> _synced = new HashSet<ulong>();
        private readonly List<ulong> _gone = new List<ulong>();

        public int Count => _synced.Count;
        public long SwapResyncs;

        public bool IsSynced(ulong peer) => _synced.Contains(peer);

        public LogicTickTarget Classify(ulong peer, bool ready)
        {
            if (!ready)
            {
                _synced.Remove(peer); // loading, reconnecting or hot-joining: a keyframe once it is ready
                return LogicTickTarget.Skip;
            }
            return _synced.Contains(peer) ? LogicTickTarget.Delta : LogicTickTarget.Keyframe;
        }

        public void OnKeyframeSent(ulong peer) => _synced.Add(peer);

        /// <summary>A delta could not be sent: the client missed ticks.</summary>
        public void OnSendFailed(ulong peer) => _synced.Remove(peer);

        /// <summary>The client ACKed a live world swap: a fresh keyframe.</summary>
        public void OnLiveSwapAck(ulong peer)
        {
            if (_synced.Remove(peer)) SwapResyncs++;
        }

        /// <summary>Drops the peers <paramref name="isConnected"/> no longer knows.</summary>
        public void RemoveGone(Func<ulong, bool> isConnected)
        {
            _gone.Clear();
            foreach (ulong id in _synced)
                if (!isConnected(id)) _gone.Add(id);
            for (int i = 0; i < _gone.Count; i++)
                _synced.Remove(_gone[i]);
        }

        public void Clear() => _synced.Clear();
    }

    /// <summary>The rising and falling edges of bit 0 per watched cell, by host logic tick (the TestHarness compares sides).</summary>
    public sealed class LogicEdgeLog
    {
        public const int MaxEdges = 8192;

        public sealed class Track
        {
            public int Last;
            public long Records;
            public long Dropped;
            public readonly List<uint> Rising = new List<uint>();
            public readonly List<uint> Falling = new List<uint>();
        }

        private readonly Dictionary<int, Track> _tracks = new Dictionary<int, Track>();

        public bool IsWatching => _tracks.Count > 0;
        public IEnumerable<KeyValuePair<int, Track>> Tracks => _tracks;

        /// <summary>Starts (or restarts) a cell from its current value, so the first record is no edge.</summary>
        public void Watch(int cell, int currentValue) => _tracks[cell] = new Track { Last = currentValue };

        public void Clear() => _tracks.Clear();

        public Track? Get(int cell) => _tracks.TryGetValue(cell, out var track) ? track : null;

        public void Record(int cell, uint tick, int value)
        {
            if (!_tracks.TryGetValue(cell, out var track)) return;
            track.Records++;
            bool was = LogicTickOrder.IsOn(track.Last);
            bool now = LogicTickOrder.IsOn(value);
            track.Last = value;
            if (was == now) return;
            var list = now ? track.Rising : track.Falling;
            if (list.Count >= MaxEdges)
            {
                track.Dropped++;
                return;
            }
            list.Add(tick);
        }
    }

    /// <summary>Reference identity for dictionary keys (Unity objects override Equals and GetHashCode).</summary>
    public sealed class ReferenceKeyComparer<T> : IEqualityComparer<T> where T : class
    {
        public static readonly ReferenceKeyComparer<T> Instance = new ReferenceKeyComparer<T>();
        public bool Equals(T? x, T? y) => ReferenceEquals(x, y);
        public int GetHashCode(T obj) => RuntimeHelpers.GetHashCode(obj);
    }
}
