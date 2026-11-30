using System.Collections.Generic;
using System.IO;
using Shared.Rockets;

/// <summary>Host-driven rocket assembly and interior worlds (Shared/Rockets).</summary>
static class RocketTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("rocket interior: spec round-trips and rejects impossible areas", SpecRoundTrip),
        ("rocket interior: overlap shares a cell, crowding adds the game's margin", OverlapAndCrowding),
        ("rocket interior: a clear area with the door present is created", PlannerCreates),
        ("rocket interior: no door yet waits, then gives up", PlannerWaitsForDoor),
        ("rocket interior: the door's own matching world is already present", PlannerAlreadyPresent),
        ("rocket interior: another world's id or area is a conflict", PlannerConflicts),
        ("rocket interior: an area freed this frame waits a few retries", PlannerWaitsForSpace),
        ("rocket interior: clients only create host-announced worlds", OnlyHostDirectedOnClients),
        ("rocket op: round-trip keeps every field", OpRoundTrip),
        ("rocket op: validation needs a target and a prefab for builds", OpValidation),
        ("rocket op: malformed blocks are rejected", OpRejectsMalformed),
        ("craft state: list round-trip with interior", CraftStateRoundTrip),
        ("craft match: same modules, other NetIds become renames", MatchRenames),
        ("craft match: modules only one side has are reported", MatchMissingAndExtra),
        ("craft match: the local craft is found by NetId, else by modules", FindLocalCraft),
    };

    private static InteriorWorldSpec Spec(int id = 16, int x = 1660, int y = 260) =>
        new InteriorWorldSpec { WorldId = id, OffsetX = x, OffsetY = y, Width = 32, Height = 32, Template = "expansion1::interiors/habitat_small" };

    private static InteriorFacts Clear() => new InteriorFacts { SpecValid = true, FitsGrid = true, DoorFound = true };

    private static void SpecRoundTrip()
    {
        var spec = Spec();
        var copy = RoundTrip(w => spec.Write(w), InteriorWorldSpec.Read);
        True(copy.SameArea(16, 1660, 260, 32, 32));
        Equal(spec.Template, copy.Template);
        True(spec.FitsGrid(1708, 304));
        False(spec.FitsGrid(1691, 304));
        False(Spec(y: 280).FitsGrid(1708, 304));
        False(Spec(id: 255).IsValid);
        False(Spec(x: -1).IsValid);
        Throws<InvalidDataException>(() => RoundTrip(w => Spec(id: 300).Write(w), InteriorWorldSpec.Read));
    }

    private static void OverlapAndCrowding()
    {
        True(InteriorWorldSpec.Overlaps(0, 0, 32, 32, 31, 31, 32, 32));
        False(InteriorWorldSpec.Overlaps(0, 0, 32, 32, 32, 0, 32, 32));
        // Side by side is free cell-wise but too close for the game's search, which keeps two cells between worlds.
        True(InteriorWorldSpec.Crowds(0, 0, 32, 32, 32, 0, 32, 32));
        True(InteriorWorldSpec.Crowds(0, 0, 32, 32, 33, 0, 32, 32));
        False(InteriorWorldSpec.Crowds(0, 0, 32, 32, 34, 0, 32, 32));
        False(InteriorWorldSpec.Crowds(0, 0, 32, 32, 0, 34, 32, 32));
    }

    private static void PlannerCreates()
    {
        Equal(InteriorAction.Create, InteriorPlanner.Decide(Clear()));
        False(InteriorPlanner.ShouldRetry(InteriorAction.Create, 0));
    }

    private static void PlannerWaitsForDoor()
    {
        var facts = Clear();
        facts.DoorFound = false;
        facts.IdTakenByOther = true; // no door: nothing else is judged yet
        Equal(InteriorAction.WaitForDoor, InteriorPlanner.Decide(facts));
        True(InteriorPlanner.ShouldRetry(InteriorAction.WaitForDoor, 0));
        True(InteriorPlanner.ShouldRetry(InteriorAction.WaitForDoor, InteriorPlanner.MaxDoorWaits - 1));
        False(InteriorPlanner.ShouldRetry(InteriorAction.WaitForDoor, InteriorPlanner.MaxDoorWaits));
        True(InteriorPlanner.MaxDoorWaits * InteriorPlanner.RetrySeconds >= 10f);
    }

    private static void PlannerAlreadyPresent()
    {
        var facts = Clear();
        facts.DoorHasWorld = true;
        facts.DoorWorldMatches = true;
        facts.IdTakenByOther = true; // the door's own world holds the id: not another world
        Equal(InteriorAction.AlreadyPresent, InteriorPlanner.Decide(facts));
        facts.DoorWorldMatches = false;
        Equal(InteriorAction.Conflict, InteriorPlanner.Decide(facts));
    }

    private static void PlannerConflicts()
    {
        var taken = Clear();
        taken.IdTakenByOther = true;
        Equal(InteriorAction.Conflict, InteriorPlanner.Decide(taken));
        var overlap = Clear();
        overlap.OverlapsLiveWorld = true;
        overlap.OverlapsPendingRemoval = true;
        Equal(InteriorAction.Conflict, InteriorPlanner.Decide(overlap));
        foreach (var bad in new[] { new InteriorFacts { FitsGrid = true, DoorFound = true }, new InteriorFacts { SpecValid = true, DoorFound = true } })
            Equal(InteriorAction.Reject, InteriorPlanner.Decide(bad));
        foreach (var final in new[] { InteriorAction.Conflict, InteriorAction.Reject, InteriorAction.AlreadyPresent })
            False(InteriorPlanner.ShouldRetry(final, 0));
    }

    private static void PlannerWaitsForSpace()
    {
        var facts = Clear();
        facts.OverlapsPendingRemoval = true;
        Equal(InteriorAction.WaitForSpace, InteriorPlanner.Decide(facts));
        True(InteriorPlanner.ShouldRetry(InteriorAction.WaitForSpace, InteriorPlanner.MaxSpaceWaits - 1));
        False(InteriorPlanner.ShouldRetry(InteriorAction.WaitForSpace, InteriorPlanner.MaxSpaceWaits));
    }

    private static void OnlyHostDirectedOnClients()
    {
        True(InteriorPlanner.MayCreateLocally(isClient: false, hostDirected: false));
        True(InteriorPlanner.MayCreateLocally(isClient: true, hostDirected: true));
        False(InteriorPlanner.MayCreateLocally(isClient: true, hostDirected: false));
    }

    private static RocketModuleOp SampleOp() => new RocketModuleOp
    {
        Kind = RocketOpKind.Add,
        Outcome = RocketOpOutcome.Applied,
        RequesterId = 76561198000000001UL,
        RequestId = 7,
        TargetNetId = 1000123,
        TargetCell = 54321,
        Prefab = "HabitatModuleSmall",
        Materials = new List<string> { "Copper" },
        Instant = true,
        CraftNetId = -42,
        CraftName = "Brave Comet",
        ResultNetId = 99,
        ResultCell = 60000,
        Reason = "ok",
    };

    private static void OpRoundTrip()
    {
        var op = SampleOp();
        var copy = RoundTrip(op.Write, RocketModuleOp.Read);
        Equal(op.Describe(), copy.Describe());
        Equal(op.RequesterId, copy.RequesterId);
        Equal("Copper", copy.Materials[0]);
        Equal(-42, copy.CraftNetId);
        True(copy.Instant);
    }

    private static void OpValidation()
    {
        Equal(null, SampleOp().Validate());
        var noTarget = SampleOp();
        noTarget.TargetNetId = 0;
        noTarget.TargetCell = -1;
        Equal("no target", noTarget.Validate());
        var cellOnly = SampleOp();
        cellOnly.TargetNetId = 0;
        Equal(null, cellOnly.Validate());
        var noPrefab = SampleOp();
        noPrefab.Prefab = string.Empty;
        Equal("no module prefab", noPrefab.Validate());
        noPrefab.Kind = RocketOpKind.SwapUp;
        Equal(null, noPrefab.Validate());
        var many = SampleOp();
        for (int i = 0; i < RocketModuleOp.MaxMaterials; i++) many.Materials.Add("Steel");
        True(many.Validate() != null);
        // The writer never sends more than the reader takes.
        Equal(RocketModuleOp.MaxMaterials, RoundTrip(many.Write, RocketModuleOp.Read).Materials.Count);
    }

    private static void OpRejectsMalformed()
    {
        var bytes = Bytes(SampleOp().Write);
        var badVersion = (byte[])bytes.Clone();
        badVersion[0] = 9;
        Throws<InvalidDataException>(() => RocketModuleOp.Read(new BinaryReader(new MemoryStream(badVersion))));
        var badKind = (byte[])bytes.Clone();
        badKind[1] = 0;
        Throws<InvalidDataException>(() => RocketModuleOp.Read(new BinaryReader(new MemoryStream(badKind))));
        Throws<EndOfStreamException>(() => RocketModuleOp.Read(new BinaryReader(new MemoryStream(bytes, 0, 20))));
    }

    private static CraftState Craft(int netId, params (int Cell, string Prefab, int NetId)[] modules)
    {
        var craft = new CraftState { NetId = netId, Name = "Brave Comet", Status = 0, Q = 1, R = -2, PadNetId = 555 };
        foreach (var m in modules)
            craft.Modules.Add(new CraftModuleState { Cell = m.Cell, Prefab = m.Prefab, NetId = m.NetId, Complete = true });
        return craft;
    }

    private static void CraftStateRoundTrip()
    {
        var craft = Craft(11, (100, "KeroseneEngineClusterSmall", 1), (1808, "HabitatModuleSmall", 2));
        craft.Modules[1].Complete = false;
        craft.HasInterior = true;
        craft.Interior = Spec();
        var other = Craft(12);
        var list = RoundTrip(w => CraftState.WriteList(w, new List<CraftState> { craft, other }), CraftState.ReadList);
        Equal(2, list.Count);
        Equal(craft.Describe("Grounded"), list[0].Describe("Grounded"));
        False(list[0].Modules[1].Complete);
        False(list[1].HasInterior);
        Equal("c11:Brave Comet@1,-2/Grounded m[KeroseneEngineClusterSmall@100#1,HabitatModuleSmall~@1808#2] w16@1660,260 32x32", list[0].Describe("Grounded"));
    }

    private static void MatchRenames()
    {
        var host = Craft(11, (100, "Engine", 1), (1808, "Habitat", 2));
        host.HasInterior = true;
        host.Interior = Spec();
        var local = Craft(77, (100, "Engine", 1), (1808, "Habitat", 9));
        local.HasInterior = true;
        local.Interior = Spec();
        var match = CraftMatcher.Match(host, local);
        True(match.StructureMatches);
        True(match.CraftNetIdDiffers);
        Equal(1, match.NetIdChanges.Count);
        Equal(1, match.NetIdChanges[0].Key);
        Equal(2, match.NetIdChanges[0].Value);
        local.Interior = Spec(id: 17);
        True(CraftMatcher.Match(host, local).InteriorDiffers);
    }

    private static void MatchMissingAndExtra()
    {
        var host = Craft(11, (100, "Engine", 1), (1808, "Habitat", 2));
        var local = Craft(11, (100, "Engine", 1), (1808, "CargoBay", 3), (3516, "Nosecone", 4));
        var match = CraftMatcher.Match(host, local);
        False(match.StructureMatches);
        Equal(1, match.MissingHostModules.Count);
        Equal(1, match.MissingHostModules[0]);
        Equal(2, match.ExtraLocalModules.Count);
        Equal("netIds=0 missing=1 extra=2", match.Describe());
    }

    private static void FindLocalCraft()
    {
        var host = Craft(11, (100, "Engine", 1), (1808, "Habitat", 2));
        var locals = new List<CraftState> { Craft(5, (900, "Engine", 3)), Craft(6, (100, "Engine", 1)), Craft(11) };
        Equal(2, CraftMatcher.FindLocal(host, locals));
        locals[2].NetId = 12;
        Equal(1, CraftMatcher.FindLocal(host, locals));
        Equal(-1, CraftMatcher.FindLocal(host, new List<CraftState> { Craft(5, (900, "Engine", 3)) }));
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
