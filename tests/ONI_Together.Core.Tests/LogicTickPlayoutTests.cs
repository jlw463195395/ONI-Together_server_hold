using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.Sync;

/// <summary>
/// Slice 3c (protocol 39): logic tick bundles. A fake logic world runs the host side the way LogicCircuitManager does
/// (scan the senders of every running network at the start of a tick, then OR them per network and deliver the value to
/// the receivers, whose gate outputs count from the next tick on); its frames go through LogicTickCollector, the codec and
/// LogicTickReplayer into a client copy whose networks only OR the replayed sender values (its gates are frozen). The
/// host's and the client's per-tick edges must be identical.
/// </summary>
static class LogicTickPlayoutTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("logic tick codec: ticks, cell gaps, 0/1 and wide values and the keyframe flag round-trip", CodecRoundTrip),
        ("logic tick codec: tick numbers wrap past uint.MaxValue (bundle deltas and replay order)", CodecTickWrap),
        ("logic tick codec: a tick out of order or unsorted cells are refused", CodecRefusesBadInput),
        ("logic tick playout: 0.1 s pulses (rise and fall in consecutive ticks) survive, also three ticks per bundle", ShortPulsesSurvive),
        ("logic tick playout: buffer, filter and counter outputs replay in tick order", GateChainsInTickOrder),
        ("logic tick playout: a paused world sends nothing and resumes in one ordinary tick (no jump)", PausedWorldIsolation),
        ("logic tick replay: late ticks are dropped and counted; a keyframe restarts the order", LateTicksAndKeyframe),
        ("logic tick collector: a late joiner's keyframe plus the deltas match the host", LateJoinKeyframe),
        ("logic tick collector: sweep forgets unseen senders, a replaced sender on the same cell wins the snapshot", SweepAndSnapshot),
    };

    // ---- the fake logic world ----

    sealed class Sender
    {
        public int Cell;
        public int Value;
        public Sender(int cell) { Cell = cell; }
    }

    sealed class Network
    {
        public int Id;
        public int World;
        public int Output;
        public readonly List<Sender> Senders = new List<Sender>();
        public readonly List<Action<int>> Receivers = new List<Action<int>>();
    }

    /// <summary>LogicGateBuffer: stays on for DelayTicks after its input falls (U60 semantics, decompiled).</summary>
    sealed class Buffer
    {
        public readonly Sender Output;
        public int DelayTicks;
        bool _wasPositive;
        int _remaining;
        public Buffer(Sender output, int delayTicks) { Output = output; DelayTicks = delayTicks; }

        public void OnInput(int value)
        {
            if (value != 0) { _wasPositive = true; _remaining = 0; }
            else if (_remaining <= 0)
            {
                if (_wasPositive) _remaining = DelayTicks;
                _wasPositive = false;
            }
            Output.Value = value == 0 && _remaining <= 0 ? 0 : 1;
        }

        public void OnLogicTick()
        {
            if (_wasPositive || _remaining <= 0) return;
            if (--_remaining <= 0) Output.Value = 0;
        }
    }

    /// <summary>LogicGateFilter: turns on only after its input stayed on for DelayTicks.</summary>
    sealed class Filter
    {
        public readonly Sender Output;
        public int DelayTicks;
        bool _wasNegative;
        int _remaining;
        public Filter(Sender output, int delayTicks) { Output = output; DelayTicks = delayTicks; }

        public void OnInput(int value)
        {
            if (value == 0) { _wasNegative = true; _remaining = 0; }
            else if (_remaining <= 0)
            {
                if (_wasNegative) _remaining = DelayTicks;
                _wasNegative = false;
            }
            Output.Value = value != 0 && _remaining <= 0 ? 1 : 0;
        }

        public void OnLogicTick()
        {
            if (_wasNegative || _remaining <= 0) return;
            if (--_remaining <= 0) Output.Value = 1;
        }
    }

    /// <summary>LogicCounter: counts rising inputs, on while the count equals Max (wraps after Max).</summary>
    sealed class Counter
    {
        public readonly Sender Output;
        public int Max;
        int _count;
        bool _wasIncrementing;
        public Counter(Sender output, int max) { Output = output; Max = max; }

        public void OnInput(int value)
        {
            if ((value & 1) != 0)
            {
                if (_wasIncrementing) return;
                _wasIncrementing = true;
                if (_count == Max) _count = 0;
                _count++;
                Output.Value = _count == Max ? 1 : 0;
            }
            else _wasIncrementing = false;
        }
    }

    sealed class HostWorld
    {
        public readonly List<Network> Networks = new List<Network>();
        public readonly HashSet<int> PausedWorlds = new HashSet<int>();
        public readonly List<System.Action> OnLogicTick = new List<System.Action>();
        public readonly LogicTickCollector<Sender> Collector = new LogicTickCollector<Sender>();
        public readonly LogicEdgeLog Edges = new LogicEdgeLog();
        public uint Tick;
        static readonly Func<Sender, int> CellOf = s => s.Cell;

        public Network Add(int id, int world, params Sender[] senders)
        {
            var n = new Network { Id = id, World = world };
            n.Senders.AddRange(senders);
            Networks.Add(n);
            Edges.Watch(id, 0);
            return n;
        }

        /// <summary>One PropagateSignals: scan (the Slice 3c prefix), UpdateLogicValue + SendLogicEvents of running networks, onLogicTick.</summary>
        public void RunTick()
        {
            Tick++;
            Collector.BeginTick(Tick);
            foreach (var n in Networks)
            {
                if (PausedWorlds.Contains(n.World)) continue;
                foreach (var s in n.Senders) Collector.Observe(s, s.Value, CellOf);
            }
            Collector.EndTick();
            var changed = new List<Network>();
            foreach (var n in Networks)
            {
                if (PausedWorlds.Contains(n.World)) continue;
                int value = 0;
                foreach (var s in n.Senders) value |= s.Value;
                if (value != n.Output) changed.Add(n);
                n.Output = value;
            }
            foreach (var n in changed)
                foreach (var receiver in n.Receivers) receiver(n.Output);
            foreach (var n in Networks) Edges.Record(n.Id, Tick, n.Output);
            foreach (var tick in OnLogicTick) tick();
        }

        /// <summary>The frame's bundle through the codec, as the client receives it.</summary>
        public byte[] TakeBundle()
        {
            if (Collector.FrameTicks.Count == 0) { Collector.ClearFrame(); return null; }
            var bytes = Encode(false, Collector.FrameTicks, Collector.FrameEntries);
            Collector.ClearFrame();
            return bytes;
        }

        public byte[] Keyframe()
        {
            var entries = new List<LogicTickEntry>();
            Collector.Snapshot(entries);
            return Encode(true, new[] { new LogicTickSpan(Tick, 0, entries.Count) }, entries);
        }
    }

    sealed class ClientWorld
    {
        public readonly Dictionary<int, int> SenderValues = new Dictionary<int, int>();
        public readonly List<(int Id, int[] Cells)> Networks = new List<(int, int[])>();
        public readonly Dictionary<int, int> Outputs = new Dictionary<int, int>();
        public readonly LogicTickReplayer Replayer = new LogicTickReplayer();
        public readonly LogicEdgeLog Edges = new LogicEdgeLog();
        public int Propagations;

        public ClientWorld(HostWorld host)
        {
            foreach (var n in host.Networks)
            {
                Networks.Add((n.Id, n.Senders.Select(s => s.Cell).ToArray()));
                Outputs[n.Id] = 0;
                Edges.Watch(n.Id, 0);
                foreach (var s in n.Senders) SenderValues[s.Cell] = 0;
            }
        }

        public void Receive(byte[] bytes)
        {
            if (bytes == null) return;
            var ticks = new List<LogicTickSpan>();
            var entries = new List<LogicTickEntry>();
            bool keyframe;
            using (var r = new BinaryReader(new MemoryStream(bytes))) keyframe = LogicTickBundleCodec.Read(r, ticks, entries);
            Replayer.Replay(keyframe, ticks, entries, (cell, value) => SenderValues[cell] = value, Propagate);
        }

        void Propagate(uint tick)
        {
            Propagations++;
            foreach (var (id, cells) in Networks)
            {
                int value = 0;
                foreach (int c in cells) value |= SenderValues[c];
                Outputs[id] = value;
                Edges.Record(id, tick, value);
            }
        }
    }

    static byte[] Encode(bool keyframe, IReadOnlyList<LogicTickSpan> ticks, IReadOnlyList<LogicTickEntry> entries)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms)) LogicTickBundleCodec.Write(w, keyframe, ticks, entries);
        return ms.ToArray();
    }

    static void SameEdges(HostWorld host, ClientWorld client, int network)
    {
        var h = host.Edges.Get(network);
        var c = client.Edges.Get(network);
        Check.True(h != null && c != null);
        Check.Sequence(h.Rising, c.Rising);
        Check.Sequence(h.Falling, c.Falling);
    }

    // ---- tests ----

    static void CodecRoundTrip()
    {
        var entries = new List<LogicTickEntry>
        {
            new LogicTickEntry(0, 1), new LogicTickEntry(7, 0), new LogicTickEntry(900000, 15), // tick 41
            new LogicTickEntry(12, -16),                                                         // tick 42
            new LogicTickEntry(5, 1), new LogicTickEntry(6, 1), new LogicTickEntry(70000, 2),     // tick 1000
        };
        var ticks = new[] { new LogicTickSpan(41, 0, 3), new LogicTickSpan(42, 3, 1), new LogicTickSpan(1000, 4, 3) };
        foreach (bool keyframe in new[] { false, true })
        {
            byte[] bytes = Encode(keyframe, ticks, entries);
            var t2 = new List<LogicTickSpan>();
            var e2 = new List<LogicTickEntry>();
            bool k2 = LogicTickBundleCodec.Read(new BinaryReader(new MemoryStream(bytes)), t2, e2);
            Check.Equal(keyframe, k2);
            Check.Sequence(ticks.Select(t => t.Tick).ToList(), t2.Select(t => t.Tick).ToList());
            Check.Sequence(ticks.Select(t => t.Count).ToList(), t2.Select(t => t.Count).ToList());
            Check.Sequence(entries, e2);
        }
        // 0/1 senders cost one byte each when the cells are close: 3 entries of one tick, 1 flag + 1 count + 1 tick + 1 n + 3.
        byte[] small = Encode(false, new[] { new LogicTickSpan(5, 0, 3) }, new List<LogicTickEntry> { new LogicTickEntry(3, 1), new LogicTickEntry(4, 0), new LogicTickEntry(20, 1) });
        Check.Equal(7, small.Length);
    }

    static void CodecTickWrap()
    {
        uint[] numbers = { uint.MaxValue - 1, uint.MaxValue, 0u, 3u };
        var entries = new List<LogicTickEntry>();
        var ticks = new List<LogicTickSpan>();
        for (int i = 0; i < numbers.Length; i++)
        {
            ticks.Add(new LogicTickSpan(numbers[i], entries.Count, 1));
            entries.Add(new LogicTickEntry(100, i % 2));
        }
        var t2 = new List<LogicTickSpan>();
        var e2 = new List<LogicTickEntry>();
        LogicTickBundleCodec.Read(new BinaryReader(new MemoryStream(Encode(false, ticks, entries))), t2, e2);
        Check.Sequence(numbers.ToList(), t2.Select(t => t.Tick).ToList());
        Check.True(LogicTickOrder.IsNewer(0u, uint.MaxValue));
        Check.False(LogicTickOrder.IsNewer(uint.MaxValue, 0u));
        var replayer = new LogicTickReplayer();
        var seen = new List<uint>();
        replayer.Replay(false, t2, e2, (c, v) => { }, seen.Add);
        Check.Sequence(numbers.ToList(), seen);
        Check.Equal(0L, replayer.LateTicks);
        // after the wrap, a tick from before it is late
        replayer.Replay(false, new[] { new LogicTickSpan(uint.MaxValue, 0, 0) }, new List<LogicTickEntry>(), (c, v) => { }, seen.Add);
        Check.Equal(1L, replayer.LateTicks);
    }

    static void CodecRefusesBadInput()
    {
        var entries = new List<LogicTickEntry> { new LogicTickEntry(9, 1), new LogicTickEntry(4, 1) };
        Check.Throws<InvalidDataException>(() => Encode(false, new[] { new LogicTickSpan(1, 0, 2) }, entries));
        var two = new List<LogicTickEntry> { new LogicTickEntry(1, 1), new LogicTickEntry(2, 1) };
        Check.Throws<InvalidDataException>(() => Encode(false, new[] { new LogicTickSpan(8, 0, 1), new LogicTickSpan(8, 1, 1) }, two));
        // SortAndMergeTail sorts the tail and ORs a cell that appears twice
        var list = new List<LogicTickEntry> { new LogicTickEntry(1, 0), new LogicTickEntry(9, 1), new LogicTickEntry(4, 0), new LogicTickEntry(9, 2) };
        Check.Equal(2, LogicTickBundleCodec.SortAndMergeTail(list, 1));
        Check.Sequence(new[] { new LogicTickEntry(1, 0), new LogicTickEntry(4, 0), new LogicTickEntry(9, 3) }, list);
    }

    static void ShortPulsesSurvive()
    {
        foreach (int ticksPerFrame in new[] { 1, 3 })
        {
            var host = new HostWorld();
            var sensor = new Sender(500);
            host.Add(1, 0, sensor);
            var client = new ClientWorld(host);
            // a 0.1 s pulse every 4th tick (on for one tick), and a 0.2 s one every 7th
            for (int t = 1; t <= 120; t++)
            {
                sensor.Value = (t % 4 == 0 || t % 7 == 0 || t % 7 == 1) ? 1 : 0;
                host.RunTick();
                if (t % ticksPerFrame == 0) client.Receive(host.TakeBundle());
            }
            client.Receive(host.TakeBundle());
            SameEdges(host, client, 1);
            var rising = host.Edges.Get(1).Rising;
            Check.True(rising.Count > 20);
            // one-tick pulses: a falling edge one tick after a rising edge must exist
            Check.True(rising.Any(r => host.Edges.Get(1).Falling.Contains(r + 1)));
            Check.Equal(0L, client.Replayer.LateTicks);
        }
    }

    static void GateChainsInTickOrder()
    {
        foreach (int ticksPerFrame in new[] { 1, 2, 3 })
        {
            var host = new HostWorld();
            var sensor = new Sender(10);
            var bufferOut = new Sender(20);
            var filterOut = new Sender(30);
            var counterOut = new Sender(40);
            var buffer = new Buffer(bufferOut, 3);
            var filter = new Filter(filterOut, 2);
            var counter = new Counter(counterOut, 3);
            var a = host.Add(1, 0, sensor);     // sensor -> buffer, filter, counter inputs
            host.Add(2, 0, bufferOut);
            host.Add(3, 0, filterOut);
            host.Add(4, 0, counterOut);
            a.Receivers.Add(buffer.OnInput);
            a.Receivers.Add(filter.OnInput);
            a.Receivers.Add(counter.OnInput);
            host.OnLogicTick.Add(buffer.OnLogicTick);
            host.OnLogicTick.Add(filter.OnLogicTick);
            var client = new ClientWorld(host);
            var rnd = new Random(1234 + ticksPerFrame);
            for (int t = 1; t <= 400; t++)
            {
                if (rnd.Next(3) == 0) sensor.Value ^= 1; // pulses of 1-n ticks, between Sim33ms updates
                host.RunTick();
                if (t % ticksPerFrame == 0) client.Receive(host.TakeBundle());
            }
            client.Receive(host.TakeBundle());
            for (int net = 1; net <= 4; net++) SameEdges(host, client, net);
            Check.True(host.Edges.Get(2).Rising.Count > 5);
            Check.True(host.Edges.Get(3).Rising.Count > 2);
            Check.True(host.Edges.Get(4).Rising.Count > 3);
            // a gate's output reaches its network one tick after its input changed, on both sides
            var firstSensorRise = host.Edges.Get(1).Rising[0];
            Check.Equal(firstSensorRise + 1, host.Edges.Get(2).Rising[0]);
            Check.Equal(firstSensorRise + 1, client.Edges.Get(2).Rising[0]);
        }
    }

    static void PausedWorldIsolation()
    {
        var host = new HostWorld();
        var home = new Sender(100);    // world 0 keeps running
        var other = new Sender(9000);  // world 1 gets paused
        host.Add(1, 0, home);
        host.Add(2, 1, other);
        var client = new ClientWorld(host);
        uint pauseStart = 0, resumeTick = 0;
        int pausedEntries = 0;
        for (int t = 1; t <= 60; t++)
        {
            home.Value = (t / 3) % 2;
            if (t == 20) { host.PausedWorlds.Add(1); pauseStart = (uint)t; }
            if (t == 40) { host.PausedWorlds.Remove(1); resumeTick = (uint)t; }
            if (t >= 15) other.Value = t switch { 22 => 1, 25 => 0, 30 => 1, _ => other.Value }; // toggles while paused
            host.RunTick();
            if (host.PausedWorlds.Contains(1))
                pausedEntries += host.Collector.FrameEntries.Count(e => e.Cell == other.Cell);
            client.Receive(host.TakeBundle());
        }
        Check.Equal(0, pausedEntries);
        // the paused world's network shows only the net change, in the first tick after the resume, on both sides
        Check.Sequence(new[] { resumeTick }, host.Edges.Get(2).Rising);
        SameEdges(host, client, 2);
        SameEdges(host, client, 1);
        Check.True(host.Edges.Get(1).Rising.Count >= 8);
        Check.True(pauseStart > 0);
        Check.Equal(0L, client.Replayer.LateTicks);
    }

    static void LateTicksAndKeyframe()
    {
        var r = new LogicTickReplayer();
        var applied = new List<uint>();
        var none = new List<LogicTickEntry>();
        var one = new List<LogicTickEntry> { new LogicTickEntry(3, 1) };
        r.Replay(false, new[] { new LogicTickSpan(10, 0, 0), new LogicTickSpan(11, 0, 0) }, none, (c, v) => { }, applied.Add);
        r.Replay(false, new[] { new LogicTickSpan(11, 0, 1), new LogicTickSpan(12, 0, 0) }, one, (c, v) => { }, applied.Add);
        Check.Sequence(new uint[] { 10, 11, 12 }, applied);
        Check.Equal(1L, r.LateTicks);
        Check.Equal(1L, r.LateEntries);
        Check.False(r.TryGetHostValue(3, out _)); // the late tick's entry was not applied
        r.Replay(true, new[] { new LogicTickSpan(5, 0, 1) }, one, (c, v) => { }, applied.Add); // keyframe: restarts at 5
        r.Replay(false, new[] { new LogicTickSpan(6, 0, 0) }, none, (c, v) => { }, applied.Add);
        Check.Sequence(new uint[] { 10, 11, 12, 5, 6 }, applied);
        Check.True(r.TryGetHostValue(3, out int v3) && v3 == 1);
        Check.Equal(1L, r.Keyframes);
    }

    static void LateJoinKeyframe()
    {
        var host = new HostWorld();
        var s1 = new Sender(1);
        var s2 = new Sender(2);
        var s3 = new Sender(3);
        host.Add(1, 0, s1, s2);
        host.Add(2, 0, s3);
        var early = new ClientWorld(host);
        ClientWorld late = null;
        for (int t = 1; t <= 50; t++)
        {
            s1.Value = t % 5 == 0 ? 1 : 0;
            s2.Value = (t / 7) % 2;
            s3.Value = (t / 3) % 2;
            host.RunTick();
            byte[] bundle = host.TakeBundle();
            early.Receive(bundle);
            if (t == 23)
            {
                late = new ClientWorld(host);   // joins now: its save holds zeros, the keyframe brings the host's table
                late.Receive(host.Keyframe());
                Check.Equal(1L, late.Replayer.Keyframes);
            }
            else
            {
                late?.Receive(bundle);
            }
        }
        foreach (var cell in new[] { 1, 2, 3 })
        {
            Check.Equal(early.SenderValues[cell], late.SenderValues[cell]);
            Check.True(host.Collector.ShadowCount == 3);
        }
        Check.Equal(s1.Value, late.SenderValues[1]);
        Check.Equal(s3.Value, late.SenderValues[3]);
        Check.Equal(early.Outputs[1], late.Outputs[1]);
        Check.Equal(early.Outputs[2], late.Outputs[2]);
        Check.Equal(0L, late.Replayer.LateTicks);
    }

    static void SweepAndSnapshot()
    {
        var c = new LogicTickCollector<Sender>();
        Func<Sender, int> cellOf = s => s.Cell;
        var oldOne = new Sender(77) { Value = 1 };
        var other = new Sender(80) { Value = 0 };
        for (uint t = 1; t <= 3; t++)
        {
            c.BeginTick(t);
            c.Observe(oldOne, oldOne.Value, cellOf);
            c.Observe(other, other.Value, cellOf);
            c.EndTick();
        }
        Check.Equal(2, c.FrameTicks.Count == 1 ? c.FrameEntries.Count : -1); // only the first tick had entries
        c.ClearFrame();
        // the building on cell 77 is replaced: a new sender object, value 0, observed from tick 4 on
        var newOne = new Sender(77) { Value = 0 };
        c.BeginTick(4);
        Check.True(c.Observe(newOne, 0, cellOf)); // a new sender object is always sent once, with its own value
        c.Observe(other, other.Value, cellOf);
        c.EndTick();
        var snapshot = new List<LogicTickEntry>();
        c.Snapshot(snapshot);
        Check.Sequence(new[] { new LogicTickEntry(77, 0), new LogicTickEntry(80, 0) }, snapshot);
        // the old sender is never seen again: swept once older than the age limit, the others stay
        for (uint t = 5; t <= 80; t++)
        {
            c.BeginTick(t);
            c.Observe(newOne, 0, cellOf);
            c.Observe(other, 0, cellOf);
            c.EndTick();
        }
        Check.Equal(3, c.ShadowCount);
        Check.Equal(1, c.Sweep(80, 64));
        Check.Equal(2, c.ShadowCount);
        c.ClearFrame();
        // a swept sender that shows up again is sent again
        c.BeginTick(81);
        Check.True(c.Observe(oldOne, 1, cellOf));
        c.EndTick();
        Check.Equal(1, c.FrameEntries.Count);
    }
}
