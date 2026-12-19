using System;
using System.Collections.Generic;
using System.IO;
using Shared.Sync;

/// <summary>
/// Slice 3b (2026-12-18): frozen client gas/liquid pipes re-phased by the host's conduit ticks (ConduitFreezeRules,
/// ConduitTickHeader, ConduitFreezeSwitch, ConduitPhaseTracker): phase alignment, tick-edge pulses, the 0.1 K fine
/// threshold, freeze transitions, dry runs and the phase-fight test.
/// </summary>
static class ConduitClientInterpolationTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("conduit freeze: a host tick edge re-phases once per tick (newer wrapping seq only), elapsedTime takes the host remainder", RephaseOnTickEdge),
        ("conduit freeze: client steps vs host ticks (offsets, latency, jitter): one updater run per tick, phase error from latency jitter only", SimulatedPhaseAlignment),
        ("conduit freeze: homogeneous moving loop pulse only when nothing else went out this tick; none paused, idle, off-tick or freeze off", HomogeneousLoopPulse),
        ("conduit freeze: 0.1 K on cells next to pipe thermo sensors, 0.5 K elsewhere; the 0.05 K codec carries it", FineTemperatureThreshold),
        ("conduit freeze: fine neighbourhood is the cell and its 4 neighbours inside the grid, no row wrap", FineNeighbourhood),
        ("conduit freeze: on/off transitions (local switch, host flag, session) report once, a new epoch per freeze", FreezeTransitions),
        ("conduit freeze: tick header round-trips in 3 B (1 B off-tick); a pulse is a few bytes", TickHeaderRoundTrip),
        ("conduit freeze: dry runs give vanilla's AddElement / RemoveElement masses", DryRuns),
        ("conduit freeze: local change test (phase fights) and phase error stats", LocalChangeAndStats),
        ("conduit freeze: ShouldSyncInitialContents clears emptied/drained/off-tick stationary blobs while preserving neighbour arrival and outflow lerps", InitialContentsSyncRules),
    };

    static void RephaseOnTickEdge()
    {
        var t = new ConduitPhaseTracker();
        Check.True(t.IsNewTick(7));
        Check.True(float.IsNaN(t.Accept(7, 10f, out int d0)));
        Check.Equal(0, d0);
        Check.False(t.IsNewTick(7));   // later packets of the same tick: no second re-phase
        Check.False(t.IsNewTick(6));   // a late packet of an older tick
        Check.True(t.IsNewTick(8));
        float interval = t.Accept(8, 11.02f, out int d1);
        Check.Equal(1, d1);
        Check.True(Math.Abs(ConduitFreezeRules.PhaseError(interval, d1) - 0.02f) < 1e-4f);
        // wrap: 255 -> 0 is one tick newer, 0 -> 254 is older
        var w = new ConduitPhaseTracker();
        w.Accept(255, 0f, out _);
        Check.True(w.IsNewTick(0));
        w.Accept(0, 1f, out int dw);
        Check.Equal(1, dw);
        Check.False(w.IsNewTick(254));
        Check.Equal(3, ConduitFreezeRules.TickDelta(254, 1));
        // a lost tick: two ticks in 2 s is no phase error
        Check.True(Math.Abs(ConduitFreezeRules.PhaseError(2.0f, 2)) < 1e-6f);
        // elapsedTime after a re-phase: the host's remainder (1/256 s on the wire), always inside [0, 1)
        float r = ConduitFreezeRules.RephaseElapsed(ConduitFreezeRules.DequantizeRemainder(ConduitFreezeRules.QuantizeRemainder(0.05f)));
        Check.True(Math.Abs(r - 0.05f) <= 1f / 512f + 1e-6f);
        Check.Equal(0f, ConduitFreezeRules.RephaseElapsed(float.NaN));
        Check.Equal(0f, ConduitFreezeRules.RephaseElapsed(-0.3f));
        Check.True(ConduitFreezeRules.RephaseElapsed(1.7f) < 1f);
        // the frozen clock is vanilla's: 0.2 s steps from 0.25 tick on the 4th step, then every 5th
        float e = 0.25f;
        var ticks = new List<int>();
        for (int i = 1; i <= 14; i++)
            if (ConduitFreezeRules.AdvanceFrozen(ref e, 0.2f)) ticks.Add(i);
        Check.Sequence(new[] { 4, 9, 14 }, ticks);
        Check.False(ConduitFreezeRules.AdvanceFrozen(ref e, 0f));
        // the updaters run at a re-phase only when the client's own tick was still ahead
        Check.True(ConduitFreezeRules.RunUpdatersAtRephase(0.85f));
        Check.False(ConduitFreezeRules.RunUpdatersAtRephase(0.05f));
    }

    /// <summary>
    /// One host flow (0.2 s steps, elapsedTime from 0.25 as Game creates the gas flow) against a client stepping at an offset
    /// and packets arriving after a latency (game seconds; 3x speed triples a real latency). The client side mirrors
    /// ConduitClientFreeze: AdvanceFrozen at its steps, the re-phase at the first packet of each tick.
    /// </summary>
    static void SimulatedPhaseAlignment()
    {
        foreach (double offset in new[] { 0.01, 0.07, 0.13, 0.19 })
        foreach (double latency in new[] { 0.016, 0.05, 0.11, 0.17, 0.33 })
        foreach (double jitter in new[] { 0.0, 0.04 })
            RunAlignment(offset, latency, jitter);
    }

    static void RunAlignment(double offset, double latency, double jitter)
    {
        const int HostSteps = 300; // 60 s of game time
        var arrivals = new List<(double At, byte Seq, byte RemainderQ)>();
        float he = 0.25f;
        byte seq = 0;
        var rng = new Random(1234 + (int)(offset * 1000) + (int)(latency * 1000));
        for (int k = 1; k <= HostSteps; k++)
        {
            if (!ConduitFreezeRules.AdvanceFrozen(ref he, 0.2f)) continue;
            seq = unchecked((byte)(seq + 1));
            double j = jitter > 0 ? (rng.NextDouble() * 2 - 1) * jitter : 0.0;
            arrivals.Add((k * 0.2 + latency + j, seq, ConduitFreezeRules.QuantizeRemainder(he)));
        }
        arrivals.Sort((a, b) => a.At.CompareTo(b.At));

        float ce = 0.75f;
        var tracker = new ConduitPhaseTracker();
        var errors = new ConduitPhaseErrorStats();
        var runs = new List<double>();
        int rephases = 0, next = 0;
        double lastUpdateTime = double.NaN;
        double end = arrivals[arrivals.Count - 1].At + 0.25; // one client step past the last packet, no later
        for (int s = 0; offset + s * 0.2 <= end; s++)
        {
            double stepAt = offset + s * 0.2;
            while (next < arrivals.Count && arrivals[next].At < stepAt)
            {
                var p = arrivals[next++];
                if (!tracker.IsNewTick(p.Seq)) continue;
                float interval = tracker.Accept(p.Seq, (float)p.At, out int delta);
                if (!float.IsNaN(interval)) errors.Add(ConduitFreezeRules.PhaseError(interval, delta));
                float before = ce;
                ce = ConduitFreezeRules.RephaseElapsed(ConduitFreezeRules.DequantizeRemainder(p.RemainderQ));
                lastUpdateTime = p.At;
                rephases++;
                if (ConduitFreezeRules.RunUpdatersAtRephase(before)) runs.Add(p.At);
            }
            if (ConduitFreezeRules.AdvanceFrozen(ref ce, 0.2f)) runs.Add(stepAt);
        }

        Check.Equal(arrivals.Count, rephases);
        Check.True(Math.Abs(lastUpdateTime - arrivals[arrivals.Count - 1].At) < 1e-9);
        // one updater run per host tick: never two within 0.4 s, never a tick skipped (gap under 1.6 s)
        int expected = arrivals.Count;
        Check.True(runs.Count >= expected - 1 && runs.Count <= expected + 2);
        for (int i = 1; i < runs.Count; i++)
        {
            double gap = runs[i] - runs[i - 1];
            Check.True(gap >= 0.4 - 1e-6 && gap <= 1.6 + 1e-6);
        }
        // the visual phase error is the latency jitter (two arrivals), not the client's step offset
        double bound = 2 * jitter + 1e-3;
        Check.True(errors.MaxAbs <= bound + 0.2 + 1e-3); // + one 0.2 s step if float drift moved a host tick
        Check.True(errors.MeanAbs <= jitter + 0.01);
    }

    static void HomogeneousLoopPulse()
    {
        // moving loop, nothing else sent: pulse
        Check.True(ConduitFreezeRules.ShouldSendPulse(isTickEdge: true, hostFreezeOn: true, anyVisibleMoving: true, anyPacketSentThisTick: false));
        // contents already went out this tick: they carry the tick themselves
        Check.False(ConduitFreezeRules.ShouldSendPulse(true, true, true, true));
        // paused world / idle pipes: nothing moving in view
        Check.False(ConduitFreezeRules.ShouldSendPulse(true, true, false, false));
        // a timer scan (pause fallback) is no tick
        Check.False(ConduitFreezeRules.ShouldSendPulse(false, true, true, false));
        // conduitfreeze=0 (or conduitedge=0): clients simulate themselves
        Check.False(ConduitFreezeRules.ShouldSendPulse(true, false, true, false));
        // moving = something left the cell in the last tick
        Check.True(ConduitFreezeRules.IsMoving(4, 0.5f));
        Check.False(ConduitFreezeRules.IsMoving(0, 0.5f));
        Check.False(ConduitFreezeRules.IsMoving(8, 0f));
        // a steady homogeneous loop compares equal tick after tick (0 deltas): only the pulse goes out
        var cell = new ConduitSlotState { Element = 1836671383, Mass = 10f, Temperature = 300f, Direction = 4, FlowMass = 10f };
        Check.Equal(ConduitSlotChange.None, ConduitFreezeRules.Compare(cell, cell, fine: false));
        Check.Equal(ConduitSlotChange.None, ConduitFreezeRules.Compare(cell, cell, fine: true));
    }

    static void FineTemperatureThreshold()
    {
        Check.Equal(0.1f, ConduitFreezeRules.TemperatureThreshold(true));
        Check.Equal(0.5f, ConduitFreezeRules.TemperatureThreshold(false));
        var shown = new ConduitSlotState { Element = 1836671383, Mass = 4f, Temperature = 293.15f, Direction = 2, FlowMass = 4f };
        ConduitSlotState With(float dT) { var s = shown; s.Temperature += dT; return s; }
        Check.Equal(ConduitSlotChange.FineOnly, ConduitFreezeRules.Compare(shown, With(0.3f), fine: true));
        Check.Equal(ConduitSlotChange.None, ConduitFreezeRules.Compare(shown, With(0.3f), fine: false));
        Check.Equal(ConduitSlotChange.FineOnly, ConduitFreezeRules.Compare(shown, With(-0.15f), fine: true));
        Check.Equal(ConduitSlotChange.None, ConduitFreezeRules.Compare(shown, With(0.05f), fine: true));
        Check.Equal(ConduitSlotChange.Coarse, ConduitFreezeRules.Compare(shown, With(0.6f), fine: true));
        Check.Equal(ConduitSlotChange.Coarse, ConduitFreezeRules.Compare(shown, With(0.6f), fine: false));
        var other = shown; other.Element = -1528777920;
        Check.Equal(ConduitSlotChange.Coarse, ConduitFreezeRules.Compare(shown, other, fine: false));
        var dir = shown; dir.Direction = 8;
        Check.Equal(ConduitSlotChange.Coarse, ConduitFreezeRules.Compare(shown, dir, fine: false));
        var moved = shown; moved.FlowMass = 3.5f; // only the moved mass: frozen clients keep the host's flow info
        Check.Equal(ConduitSlotChange.Coarse, ConduitFreezeRules.Compare(shown, moved, fine: false));
        var tiny = shown; tiny.Mass += 0.005f; tiny.FlowMass += 0.005f;
        Check.Equal(ConduitSlotChange.None, ConduitFreezeRules.Compare(shown, tiny, fine: true));

        // the Slice 2 compact codec keeps temperatures to 0.05 K (error at most 0.025 K): well inside the 0.1 K threshold
        var entries = new List<ConduitCodecEntry>();
        int n = 0;
        for (float k = 200f; k < 400f; k += 0.37f, n++)
            entries.Add(new ConduitCodecEntry { Cell = 1000 + n, ConduitType = 1, Element = 1836671383, Mass = 5f, Temperature = k, DiseaseIdx = byte.MaxValue });
        var input = new List<ConduitCodecEntry>(entries);
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
            ConduitEntryCodec.Write(w, 5u, entries);
        ms.Position = 0;
        var output = new List<ConduitCodecEntry>();
        using (var r = new BinaryReader(ms))
            ConduitEntryCodec.Read(r, output);
        Check.Equal(input.Count, output.Count);
        double worst = 0;
        for (int i = 0; i < input.Count; i++)
            worst = Math.Max(worst, Math.Abs(input[i].Temperature - output[i].Temperature));
        Check.True(worst <= 0.025 + 1e-3);
        Check.True(worst * 2 < ConduitFreezeRules.FineTemperatureThresholdK);
    }

    static void FineNeighbourhood()
    {
        var into = new int[5];
        const int W = 10, H = 8;
        int n = ConduitFreezeRules.FineNeighborhood(3 * W + 4, W, H, into);
        Check.Equal(5, n);
        var set = new HashSet<int>(into);
        foreach (int c in new[] { 34, 33, 35, 24, 44 }) Check.True(set.Contains(c));
        // left edge: no cell from the row below's right end
        n = ConduitFreezeRules.FineNeighborhood(2 * W, W, H, into);
        Check.Equal(4, n);
        Check.False(new List<int>(into).GetRange(0, n).Contains(2 * W - 1));
        // right edge of the top row: 3
        n = ConduitFreezeRules.FineNeighborhood(H * W - 1, W, H, into);
        Check.Equal(3, n);
        // bottom-left corner: itself, right, above
        n = ConduitFreezeRules.FineNeighborhood(0, W, H, into);
        Check.Sequence(new[] { 0, 1, W }, new List<int>(into).GetRange(0, n));
        // outside the grid or a short buffer: nothing
        Check.Equal(0, ConduitFreezeRules.FineNeighborhood(-1, W, H, into));
        Check.Equal(0, ConduitFreezeRules.FineNeighborhood(W * H, W, H, into));
        Check.Equal(0, ConduitFreezeRules.FineNeighborhood(5, W, H, new int[4]));
    }

    static void FreezeTransitions()
    {
        var s = new ConduitFreezeSwitch();
        Check.True(s.HostFlag);
        Check.Equal(0, s.Update(inClientSession: false, localSwitch: true)); // host / single player: never
        Check.False(s.Active);
        Check.Equal(1, s.Update(true, true));
        Check.True(s.Active);
        Check.Equal(1, s.Epoch);
        Check.Equal(0, s.Update(true, true)); // reported once
        s.HostFlag = false;                     // host: synccfg conduitfreeze=0 (or conduitedge=0)
        Check.Equal(-1, s.Update(true, true));
        Check.False(s.Active);
        Check.Equal(1, s.Epoch);                // unfreezing keeps the epoch: the unfrozen overwrites are counted apart
        s.HostFlag = true;
        Check.Equal(1, s.Update(true, true));
        Check.Equal(2, s.Epoch);                // freezing again: a new baseline (unfrozen local changes are not phase fights)
        Check.Equal(-1, s.Update(true, false)); // the client's own synccfg conduitfreeze=0
        Check.Equal(1, s.Update(true, true));
        Check.Equal(3, s.Epoch);
        Check.Equal(-1, s.Update(false, true)); // session over
        Check.Equal(3L, s.TurnedOn);
        Check.Equal(3L, s.TurnedOff);
        s.HostFlag = false;
        s.ResetHostFlag();                      // a new game: the host's flag back to on until a packet says otherwise
        Check.True(s.HostFlag);
    }

    static void TickHeaderRoundTrip()
    {
        var h = new ConduitTickHeader { TickEdge = true, Liquid = true, HostFreeze = true, Seq = 201, RemainderQ = ConduitFreezeRules.QuantizeRemainder(0.15f) };
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
            h.Write(w);
        Check.Equal(3L, ms.Length);
        Check.Equal(3, h.Size);
        ms.Position = 0;
        ConduitTickHeader back;
        using (var r = new BinaryReader(ms, System.Text.Encoding.UTF8, true))
            back = ConduitTickHeader.Read(r);
        Check.True(back.TickEdge && back.Liquid && back.HostFreeze);
        Check.Equal((byte)201, back.Seq);
        Check.True(Math.Abs(ConduitFreezeRules.DequantizeRemainder(back.RemainderQ) - 0.15f) <= 1f / 512f + 1e-6f);

        var plain = new ConduitTickHeader { TickEdge = false, Liquid = true, HostFreeze = false };
        var ms2 = new MemoryStream();
        using (var w = new BinaryWriter(ms2, System.Text.Encoding.UTF8, true))
            plain.Write(w);
        Check.Equal(1L, ms2.Length);
        ms2.Position = 0;
        using (var r = new BinaryReader(ms2))
            back = ConduitTickHeader.Read(r);
        Check.False(back.TickEdge);
        Check.False(back.Liquid); // only meaningful on a tick edge
        Check.False(back.HostFreeze);

        Check.Equal((byte)0, ConduitFreezeRules.QuantizeRemainder(float.NaN));
        Check.Equal((byte)0, ConduitFreezeRules.QuantizeRemainder(-1f));
        Check.Equal((byte)255, ConduitFreezeRules.QuantizeRemainder(0.9999f));

        // a pulse: the header plus an empty compact body (host frame, empty palette, no entries)
        var pulse = new MemoryStream();
        using (var w = new BinaryWriter(pulse, System.Text.Encoding.UTF8, true))
        {
            h.Write(w);
            ConduitEntryCodec.Write(w, 1234567u, new List<ConduitCodecEntry>());
        }
        Check.True(pulse.Length <= 8);
        pulse.Position = 0;
        using (var r = new BinaryReader(pulse))
        {
            var ph = ConduitTickHeader.Read(r);
            var none = new List<ConduitCodecEntry>();
            Check.Equal(1234567u, ConduitEntryCodec.Read(r, none));
            Check.True(ph.TickEdge);
            Check.Equal(0, none.Count);
        }
    }

    static void DryRuns()
    {
        const int Vacuum = 758759285, Water = 1836671383, Oil = -1528777920;
        // into an empty liquid pipe (10 kg): all of it
        Check.Equal(3f, ConduitFreezeRules.DryAddMass(Vacuum, 0f, Vacuum, Water, 3f, 10f));
        // topping up the same element: up to the capacity
        Check.Equal(2f, ConduitFreezeRules.DryAddMass(Water, 8f, Vacuum, Water, 3f, 10f));
        // another element in the pipe: nothing
        Check.Equal(0f, ConduitFreezeRules.DryAddMass(Oil, 1f, Vacuum, Water, 3f, 10f));
        // full, or nothing offered: nothing
        Check.Equal(0f, ConduitFreezeRules.DryAddMass(Water, 10f, Vacuum, Water, 3f, 10f));
        Check.Equal(0f, ConduitFreezeRules.DryAddMass(Vacuum, 0f, Vacuum, Water, 0f, 10f));
        // RemoveElement hands out at most what is there
        Check.Equal(2f, ConduitFreezeRules.DryRemoveMass(5f, 2f));
        Check.Equal(1f, ConduitFreezeRules.DryRemoveMass(1f, 2f));
    }

    static void LocalChangeAndStats()
    {
        const int Water = 1836671383, Oil = -1528777920, Vacuum = 758759285;
        Check.False(ConduitFreezeRules.IsLocalChange(Water, 4f, Water, 4f));          // still the host's value
        Check.True(ConduitFreezeRules.IsLocalChange(Water, 4f, Water, 3.99f));        // a local move took 10 g
        Check.True(ConduitFreezeRules.IsLocalChange(Water, 4f, Oil, 4f));
        Check.True(ConduitFreezeRules.IsLocalChange(Water, 4f, Vacuum, 0f));          // moved out locally
        Check.True(ConduitFreezeRules.IsLocalChange(Vacuum, 0f, Water, 1f));          // moved in locally
        Check.False(ConduitFreezeRules.IsLocalChange(Water, 0f, Vacuum, 0f));         // empty either way
        Check.False(ConduitFreezeRules.IsLocalChange(Water, 4f, Water, 4f + 5e-5f));  // float noise

        var st = new ConduitPhaseErrorStats();
        foreach (float e in new[] { 0.01f, -0.02f, 0.15f, -0.3f, 0.4f, float.NaN })
            st.Add(e);
        Check.Equal(5L, st.Count);
        Check.Equal(2L, st.Late);
        Check.Equal(1L, st.Early);
        Check.Equal(2L, st.OverLarge);
        Check.True(Math.Abs(st.MaxAbs - 0.4) < 1e-6);
        Check.True(Math.Abs(st.StalledSeconds - 0.56) < 1e-5);
        Check.True(Math.Abs(st.MeanAbs - 0.176) < 1e-5);
        st.Reset();
        Check.Equal(0L, st.Count);
        Check.Equal(0.0, st.MeanAbs);
    }

    static void InitialContentsSyncRules()
    {
        const int Vacuum = 758759285, Water = 1836671383, Oil = -1528777920;

        // 1. Untracked (first sight) or unfrozen: always sync immediately.
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(frozen: false, tracked: true, isTickEdge: true, flowDirection: 1, Water, 0f, Water, 10f));
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: false, isTickEdge: true, flowDirection: 0, Water, 10f, Vacuum, 0f));

        // 2. Out-of-tick updates (paused empty, immediate emit, periodic force refresh): always sync immediately.
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: false, flowDirection: 0, Vacuum, 0f, Oil, 10f));
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: false, flowDirection: 0, Water, 10f, Vacuum, 0f));

        // 3. Tick-edge plumber EmptyConduit (10 kg Oil -> 0 kg Empty, FlowDirection = None): MUST clear ghost oil ball!
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: true, flowDirection: 0, Vacuum, 0f, Oil, 10f));

        // 4. Tick-edge in-place consumption (10 kg -> 4 kg, FlowDirection = None) and in-place element swap: sync immediately.
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: true, flowDirection: 0, Oil, 4f, Oil, 10f));
        Check.True(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: true, flowDirection: 0, Water, 10f, Oil, 10f));

        // 5. Tick-edge arrival from neighbour (0 -> 10 kg or partial 4 -> 10 kg same element, FlowDirection = None):
        //    keep pre-tick initialContents so the neighbour's sliding ball does not double-render!
        Check.False(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: true, flowDirection: 0, Oil, 10f, Vacuum, 0f));
        Check.False(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: true, flowDirection: 0, Oil, 10f, Oil, 4f));
        Check.False(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: true, flowDirection: 0, Oil, 10f, Oil, 10f));

        // 6. Tick-edge normal outflow (10 -> 0 kg, FlowDirection != None): keep pre-tick initialContents so moving ball lerps out smoothly!
        Check.False(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: true, flowDirection: 1, Vacuum, 0f, Oil, 10f));
        Check.False(ConduitFreezeRules.ShouldSyncInitialContents(frozen: true, tracked: true, isTickEdge: true, flowDirection: 2, Oil, 2f, Oil, 10f));
    }
}
