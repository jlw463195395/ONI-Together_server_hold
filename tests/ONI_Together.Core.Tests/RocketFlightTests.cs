using System.Collections.Generic;
using System.IO;
using Shared.Rockets;

/// <summary>Host-driven rocket flight, fog of war and space POIs (Shared/Rockets, slice 2).</summary>
static class RocketFlightTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("flight state: list round-trip keeps every field", StateRoundTrip),
        ("flight state: malformed entries are rejected", StateRejectsMalformed),
        ("flight state: progress alone is not a change, destination and crew are", SameExceptProgress),
        ("flight planner: a grounded client plays the host's launch, a late one is finalized", PlannerLaunch),
        ("flight planner: a flying client plays the host's landing, a late one is finalized", PlannerLanding),
        ("flight planner: statuses the game cannot get back from are conflicts", PlannerConflicts),
        ("flight progress: interpolation never reaches the next hex", ProgressClamped),
        ("flight send: changes at once, progress every 2 s in flight, nothing when parked", SendPolicy),
        ("flight op: round-trip and validation", OpRoundTrip),
        ("fog: update round-trip, changed hexes and local-only hexes", FogDiffs),
        ("space state: round-trip, order-free fingerprint that sees mass changes", SpaceStateFingerprint),
        ("space POIs: by hex and kind, missing and extra reported", PoiPlanByHex),
        ("craft match: in-flight modules (one off-grid cell) pair by NetId", MatchInFlight),
    };

    private static CraftFlightState State(int netId = 12, byte status = CraftStatusCode.InFlight) => new CraftFlightState
    {
        NetId = netId,
        Status = status,
        LaunchRequested = true,
        Q = 3,
        R = -2,
        MovePotential = 250f,
        DestQ = 5,
        DestR = -4,
        Repeat = true,
        Harvesting = false,
        PrevDestQ = 0,
        PrevDestR = 0,
        PrevPadNetId = 77,
        PrevPadCell = 4100,
        PadNetId = 0,
        PadCell = -1,
        Speed = 12.5f,
        AutoPilot = 0.5f,
        PilotSkill = 1.2f,
        ControlBuff = 3f,
        CrewRequest = 1,
        Pads = new List<PadChoice> { new PadChoice { WorldId = 2, PadNetId = 88, PadCell = 9000 } },
        Crew = new List<int> { 501, 502 },
    };

    private static void StateRoundTrip()
    {
        var list = new List<CraftFlightState> { State(), State(13, CraftStatusCode.Grounded) };
        var copy = RoundTrip(w => CraftFlightStateList.Write(w, true, list), r => (CraftFlightStateList.Read(r, out bool roster), roster));
        True(copy.Item2);
        Equal(2, copy.Item1.Count);
        var a = copy.Item1[0];
        True(a.SameExceptProgress(list[0]));
        Equal(250f, a.MovePotential);
        Equal(12.5f, a.Speed);
        Equal(1.2f, a.PilotSkill);
        Equal(88, a.Pads[0].PadNetId);
        Equal(502, a.Crew[1]);
        Equal(CraftStatusCode.Grounded, copy.Item1[1].Status);
        True(a.Describe().StartsWith("c12 InFlight@3,-2>5,-4 p=0.42"));
    }

    private static void StateRejectsMalformed()
    {
        var bad = State();
        bad.Status = 9;
        Throws<InvalidDataException>(() => RoundTrip(w => CraftFlightStateList.Write(w, false, new List<CraftFlightState> { bad }), r => CraftFlightStateList.Read(r, out _)));
        var nan = State();
        nan.Speed = float.NaN;
        Throws<InvalidDataException>(() => RoundTrip(w => CraftFlightStateList.Write(w, false, new List<CraftFlightState> { nan }), r => CraftFlightStateList.Read(r, out _)));
        Throws<InvalidDataException>(() => RoundTrip(w => { w.Write((byte)9); w.Write(false); w.Write((ushort)0); }, r => CraftFlightStateList.Read(r, out _)));
    }

    private static void SameExceptProgress()
    {
        var a = State();
        var b = State();
        b.MovePotential = 590f;
        True(a.SameExceptProgress(b));
        b.DestQ = 6;
        False(a.SameExceptProgress(b));
        var c = State();
        c.Crew.Add(503);
        False(a.SameExceptProgress(c));
        var d = State();
        d.Speed = 20f;
        True(a.SameExceptProgress(d));
        True(a.SpeedDiffers(d));
    }

    private static void PlannerLaunch()
    {
        Equal(FlightAction.MirrorLaunch, FlightPlanner.Plan(CraftStatusCode.Launching, CraftStatusCode.Grounded, 0f));
        Equal(FlightAction.MirrorLaunch, FlightPlanner.Plan(CraftStatusCode.InFlight, CraftStatusCode.Grounded, 0f));
        Equal(FlightAction.Wait, FlightPlanner.Plan(CraftStatusCode.InFlight, CraftStatusCode.Launching, 5f));
        Equal(FlightAction.ForceInFlight, FlightPlanner.Plan(CraftStatusCode.InFlight, CraftStatusCode.Launching, FlightPlanner.StuckSeconds));
        Equal(FlightAction.None, FlightPlanner.Plan(CraftStatusCode.Launching, CraftStatusCode.InFlight, 1f));
        Equal(FlightAction.None, FlightPlanner.Plan(CraftStatusCode.InFlight, CraftStatusCode.InFlight, 100f));
    }

    private static void PlannerLanding()
    {
        Equal(FlightAction.MirrorLand, FlightPlanner.Plan(CraftStatusCode.Landing, CraftStatusCode.InFlight, 0f));
        Equal(FlightAction.MirrorLand, FlightPlanner.Plan(CraftStatusCode.Grounded, CraftStatusCode.InFlight, 0f));
        Equal(FlightAction.Wait, FlightPlanner.Plan(CraftStatusCode.Grounded, CraftStatusCode.Landing, 1f));
        Equal(FlightAction.ForceGrounded, FlightPlanner.Plan(CraftStatusCode.Grounded, CraftStatusCode.Landing, 31f));
        Equal(FlightAction.None, FlightPlanner.Plan(CraftStatusCode.Landing, CraftStatusCode.Grounded, 1f));
    }

    private static void PlannerConflicts()
    {
        Equal(FlightAction.Conflict, FlightPlanner.Plan(CraftStatusCode.Grounded, CraftStatusCode.Launching, 0f));
        Equal(FlightAction.Conflict, FlightPlanner.Plan(CraftStatusCode.InFlight, CraftStatusCode.Landing, 0f));
        Equal(FlightAction.Conflict, FlightPlanner.Plan(CraftStatusCode.Launching, CraftStatusCode.Landing, 0f));
        Equal(FlightAction.Conflict, FlightPlanner.Plan(7, CraftStatusCode.Grounded, 0f));
    }

    private static void ProgressClamped()
    {
        Equal(110f, FlightPlanner.Advance(100f, 50f, 0.2f));
        True(FlightPlanner.Advance(590f, 50f, 1f) < CraftFlightState.HexDistance);
        Equal(100f, FlightPlanner.Advance(100f, 0f, 1f));
        Equal(100f, FlightPlanner.Advance(100f, 50f, 0f));
        // Already past the clamp (the host's value): stays, never goes back.
        Equal(600f, FlightPlanner.Advance(600f, 50f, 1f));
    }

    private static void SendPolicy()
    {
        var sent = State();
        var now = State();
        True(FlightSendPolicy.SendNow(now, null, 0f));
        False(FlightSendPolicy.SendNow(now, sent, 0.5f));
        True(FlightSendPolicy.SendNow(now, sent, FlightSendPolicy.ProgressSeconds));
        now.Q = 4;
        True(FlightSendPolicy.SendNow(now, sent, 0f));
        var parked = State(status: CraftStatusCode.Grounded);
        parked.DestQ = parked.Q;
        parked.DestR = parked.R;
        False(FlightSendPolicy.SendNow(parked, State(status: CraftStatusCode.Grounded).With(s => { s.DestQ = s.Q; s.DestR = s.R; }), 60f));
        var faster = State();
        faster.Speed = 30f;
        False(FlightSendPolicy.SendNow(faster, sent, 0.1f));
        True(FlightSendPolicy.SendNow(faster, sent, 0.6f));
    }

    private static CraftFlightState With(this CraftFlightState state, System.Action<CraftFlightState> change)
    {
        change(state);
        return state;
    }

    private static void OpRoundTrip()
    {
        var op = new RocketFlightOp { Kind = FlightOpKind.SetDestinationPad, Outcome = RocketOpOutcome.Request, RequesterId = 42UL, RequestId = 7, CraftNetId = 12, Q = 5, R = -4, PadNetId = 88, PadCell = 9000, Flag = true, Value = 3 };
        var copy = RoundTrip(w => op.Write(w), RocketFlightOp.Read);
        Equal(op.Describe(), copy.Describe());
        Equal(42UL, copy.RequesterId);
        Equal(9000, copy.PadCell);
        Equal(null, op.Validate());
        var answer = copy.Answer(RocketOpOutcome.Refused, "no such pad");
        Equal(7, answer.RequestId);
        True(answer.Describe().Contains("reason=no such pad"));
        Equal("no craft", new RocketFlightOp { Kind = FlightOpKind.Launch }.Validate());
        Equal("no pad", new RocketFlightOp { Kind = FlightOpKind.SetDestinationPad, CraftNetId = 1 }.Validate());
        Equal("no duplicant", new RocketFlightOp { Kind = FlightOpKind.SetCrewMember, CraftNetId = 1 }.Validate());
        True(new RocketFlightOp { Kind = FlightOpKind.RequestCrew, CraftNetId = 1, Value = 2 }.Validate() != null);
        Throws<InvalidDataException>(() => RoundTrip(w => { w.Write(RocketFlightOp.FormatVersion); w.Write((byte)99); w.Write((byte)0); }, RocketFlightOp.Read));
    }

    private static void FogDiffs()
    {
        var update = new FogUpdate { Full = true, Cells = new List<FogCell> { new FogCell { Q = -3, R = 2, Points = 100f } }, DiscoveredWorlds = new List<int> { 0, 4 } };
        var copy = RoundTrip(w => update.Write(w), FogUpdate.Read);
        True(copy.Full);
        Equal(-3, copy.Cells[0].Q);
        Equal(2, copy.Cells[0].R);
        Equal(4, copy.DiscoveredWorlds[1]);
        Equal(-3, Hex.Q(Hex.Key(-3, 2)));
        Equal(2, Hex.R(Hex.Key(-3, 2)));
        Equal(-7, Hex.R(Hex.Key(5, -7)));
        var sent = new Dictionary<long, float> { [Hex.Key(0, 0)] = 100f, [Hex.Key(1, 0)] = 0.01f };
        var now = new Dictionary<long, float> { [Hex.Key(0, 0)] = 100f, [Hex.Key(1, 0)] = 40f, [Hex.Key(2, -1)] = 0.01f };
        var changed = FogDiff.Changed(sent, now);
        Equal(2, changed.Count);
        Equal(40f, changed.Find(c => c.Q == 1).Points);
        var local = new Dictionary<long, float> { [Hex.Key(0, 0)] = 100f, [Hex.Key(9, 9)] = 5f };
        var extra = FogDiff.LocalOnly(local, copy.Cells);
        Equal(2, extra.Count);
        True(FogDiff.NewlyRevealed(99f, 100f, 100f));
        False(FogDiff.NewlyRevealed(100f, 100f, 100f));
        var bad = new FogUpdate { Cells = new List<FogCell> { new FogCell { Points = -1f } } };
        Throws<InvalidDataException>(() => RoundTrip(w => bad.Write(w), FogUpdate.Read));
    }

    private static SpaceStateUpdate Space(float mass = 120f, bool reversed = false)
    {
        var update = new SpaceStateUpdate();
        var pois = new List<PoiState>
        {
            new PoiState { Q = 4, R = -1, Kind = PoiKind.Harvestable, Value = 54000f },
            new PoiState { Q = -2, R = 6, Kind = PoiKind.Artifact, Value = 0.5f, Harvests = 1, Artifact = "artifact_sandstone" },
        };
        if (reversed)
            pois.Reverse();
        update.Pois.AddRange(pois);
        update.Inventories.Add(new HexInventoryState { Q = 4, R = -1, Items = new List<HexItem> { new HexItem { Id = "Iron", Mass = mass, State = 2 } } });
        return update;
    }

    private static void SpaceStateFingerprint()
    {
        var update = Space();
        var copy = RoundTrip(w => update.Write(w), SpaceStateUpdate.Read);
        Equal(2, copy.Pois.Count);
        Equal("artifact_sandstone", copy.Pois[1].Artifact);
        Equal(120f, copy.Inventories[0].Items[0].Mass);
        Equal(update.Fingerprint(), copy.Fingerprint());
        Equal(update.Fingerprint(), Space(reversed: true).Fingerprint());
        True(update.Fingerprint() != Space(mass: 121f).Fingerprint());
    }

    private static void PoiPlanByHex()
    {
        var host = Space().Pois;
        var local = new List<PoiState>
        {
            new PoiState { Q = 4, R = -1, Kind = PoiKind.Harvestable, Value = 1f },
            new PoiState { Q = 8, R = 8, Kind = PoiKind.Artifact },
        };
        var plan = PoiPlanner.Plan(host, local);
        Equal(1, plan.Update.Count);
        Equal(0, plan.Update[0].Value);
        Equal(1, plan.Missing.Count);
        Equal(-2, plan.Missing[0].Q);
        Equal(1, plan.Extra.Count);
        Equal(1, plan.Extra[0]);
    }

    private static void MatchInFlight()
    {
        const int space = -1; // every module's cell in flight
        var host = new CraftState { NetId = 5, Name = "R" };
        host.Modules.Add(new CraftModuleState { NetId = 10, Cell = space, Prefab = "CargoBay", Complete = true });
        host.Modules.Add(new CraftModuleState { NetId = 11, Cell = space, Prefab = "CargoBay", Complete = true });
        var local = new CraftState { NetId = 5, Name = "R" };
        local.Modules.Add(new CraftModuleState { NetId = 11, Cell = space, Prefab = "CargoBay", Complete = true });
        local.Modules.Add(new CraftModuleState { NetId = 10, Cell = space, Prefab = "CargoBay", Complete = true });
        var match = CraftMatcher.Match(host, local);
        True(match.StructureMatches);
        Equal(0, match.NetIdChanges.Count);
    }

    private static byte[] Bytes(System.Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream))
            write(writer);
        return stream.ToArray();
    }

    private static T RoundTrip<T>(System.Action<BinaryWriter> write, System.Func<BinaryReader, T> read)
    {
        using var reader = new BinaryReader(new MemoryStream(Bytes(write)));
        return read(reader);
    }

    static void Throws<TException>(System.Action action) where TException : System.Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new System.Exception($"expected {typeof(TException).Name}");
    }

    static void True(bool value)
    {
        if (!value) throw new System.Exception("expected true");
    }

    static void False(bool value)
    {
        if (value) throw new System.Exception("expected false");
    }

    static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new System.Exception($"expected {expected}, got {actual}");
    }
}
