using Shared.SharedUniverse;

/// <summary>Claim flow: universe info, claim validation, crew rules, the client state machine, the host queue, auto values.</summary>
static class ClaimFlowTests
{
    const string KeyA = "guid:0123456789abcdef0123456789abcdef";
    const string KeyB = "guid:fedcba9876543210fedcba9876543210";
    const string KeyHost = "steam:76561198000000001";

    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("check claim predicts try claim without changing anything", CheckClaimIsPure),
        ("universe info lists every claimable home with owner and facts", InfoBuild),
        ("universe info marks offered homes and finds a player's home", InfoOffered),
        ("universe info round-trips through the wire format", InfoRoundTrip),
        ("universe info rejects malformed blocks and clips text", InfoRejectsAndClips),
        ("non-shared universe offers nothing", InfoNotShared),
        ("claim rules cover every refusal", RulesRefusals),
        ("claim rules accept random or 1-3 chosen duplicants", RulesAccept),
        ("claiming a lived-in home takes over the colony", RulesExistingColony),
        ("visitors on an unfounded home do not block its crew", RulesVisitorsAndFounding),
        ("founded homes survive save and reload", FoundedPersists),
        ("claim rules never change the claims", RulesArePure),
        ("claim outcomes map, describe and bound", OutcomeMapping),
        ("claim result round-trips and rejects unknown outcomes", ResultRoundTrip),
        ("crew rules re-roll unknown, repeated and living personalities", CrewRerolls),
        ("crew rules accept rolls and know who swims", CrewRolls),
        ("client waits for info, then chooses", ClientChooses),
        ("client refuses requests the host would refuse", ClientRefusesLocally),
        ("client request completes with its own result only", ClientRequestCompletes),
        ("client returns to choosing after a refusal", ClientRefused),
        ("client request times out and recovers from a late result", ClientTimeout),
        ("client sees non-shared and exhausted universes", ClientOtherPhases),
        ("forced request skips the local checks and recovers from the host's refusal", ClientForcedRequest),
        ("auto claim values parse and choose a fresh home", AutoClaim),
        ("held claims queue in order, newest per player", QueueOrder),
        ("held claims expire, drop by connection and stay bounded", QueueExpiry),
        ("new universe auto value parses with defaults", NewUniverseParse),
        ("new universe auto value rejects bad fields", NewUniverseRejects),
        ("new universe retries the next seed and wraps at the top", NewUniverseNextSeed),
        ("home bases open in the start world's reveal circle around their pending pod", HomeBaseCircle),
        ("claim snapshots count the crew printed this frame", SnapshotCountsArrivals),
        ("claim, broadcast, save and reload keep the home", EndToEnd),
    };

    // ---- fixtures -----------------------------------------------------------------------------

    static HomeWorldClaims Claims() => new HomeWorldClaims(new[] { 0, 2, 3, 5 });

    static List<HomeWorldFacts> Facts() => new List<HomeWorldFacts>
    {
        new HomeWorldFacts(0, "expansion1::worlds/TerraMoonlet", "Terra", true, true, 3, true),
        new HomeWorldFacts(2, "expansion1::worlds/ForestMoonlet", "Forest", false, true, 0, false),
        new HomeWorldFacts(3, "dlc5::worlds/AquaticSpacedOutAsteroid", "Aquatic", false, true, 0, false),
        new HomeWorldFacts(5, "dlc2::worlds/CeresSpacedOutAsteroid", "Ceres", false, false, 0, false),
    };

    static HomeWorldFacts? FactsOf(int id)
    {
        foreach (var f in Facts())
            if (f.WorldId == id) return f;
        return null;
    }

    static UniverseInfo Info(HomeWorldClaims claims, PlayerRegistry? players = null) => UniverseInfo.Build(true, claims, players, Facts());

    static T RoundTrip<T>(System.Action<BinaryWriter> write, System.Func<BinaryReader, T> read)
    {
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true))
            write(writer);
        ms.Position = 0;
        using var reader = new BinaryReader(ms);
        T value = read(reader);
        Equal(ms.Length, ms.Position);
        return value;
    }

    // ---- claims / info ------------------------------------------------------------------------

    static void CheckClaimIsPure()
    {
        var claims = Claims();
        Equal(ClaimResult.Claimed, claims.CheckClaim(KeyA, 2));
        Equal(0, claims.ClaimedCount);
        Equal(ClaimResult.Claimed, claims.TryClaim(KeyA, 2));
        Equal(ClaimResult.AlreadyYours, claims.CheckClaim(KeyA, 2));
        Equal(ClaimResult.AlreadyHasHome, claims.CheckClaim(KeyA, 3));
        Equal(ClaimResult.TakenByOther, claims.CheckClaim(KeyB, 2));
        Equal(ClaimResult.NotClaimable, claims.CheckClaim(KeyB, 4));
        Equal(ClaimResult.InvalidPlayer, claims.CheckClaim("conn:7", 3));
        Equal(1, claims.ClaimedCount);
    }

    static void InfoBuild()
    {
        var claims = Claims();
        var players = new PlayerRegistry();
        players.Bind(KeyA, 2, "Alice");
        claims.TryClaim(KeyA, 2);
        claims.TryClaim(KeyB, 3); // owner not in the registry
        var info = UniverseInfo.Build(true, claims, players, Facts().Where(f => f.WorldId != 5));

        Sequence(new[] { 0, 2, 3, 5 }, info.Homes.Select(h => h.WorldId).ToList());
        var forest = info.Find(2)!;
        Equal(KeyA, forest.OwnerKey);
        Equal("Alice", forest.OwnerName);
        Equal("expansion1::worlds/ForestMoonlet", forest.WorldName);
        Equal("Forest", forest.DisplayName);
        Equal(PlayerRegistry.DefaultDisplayName, info.Find(3)!.OwnerName);
        var terra = info.Find(0)!;
        True(terra.IsStartWorld && terra.HasPrintingPod && terra.Discovered && terra.LiveDuplicants == 3, "terra facts");
        var ceres = info.Find(5)!;
        True(!ceres.HasPrintingPod && ceres.WorldName.Length == 0, "missing facts mean no pod");
        Equal(2, info.ClaimedCount);
        Equal(SharedUniverseLayout.LayoutVersion, info.LayoutVersion);
    }

    static void InfoOffered()
    {
        var claims = Claims();
        claims.TryClaim(KeyA, 2);
        var info = Info(claims);
        // 0: free, has a colony (still offered); 2: owned; 3: free; 5: no pod.
        Sequence(new[] { 0, 3 }, info.GetOffered().Select(h => h.WorldId).ToList());
        True(info.Find(0)!.HasColony && !info.Find(3)!.HasColony, "colony flags");
        Equal(2, info.FindHomeOf(KeyA)!.WorldId);
        Equal(2, info.FindHomeOf("  GUID:0123456789ABCDEF0123456789ABCDEF ")!.WorldId);
        True(info.FindHomeOf(KeyB) == null && info.FindHomeOf(null) == null && info.FindHomeOf("bogus") == null, "no home");
        True(info.Find(4) == null, "unknown world");
        string line = info.Describe();
        True(line.Contains("w2 ForestMoonlet pod dupes=0 unseen owner=guid:01234567...(Player)"), line);
        True(line.Contains("w0 TerraMoonlet start pod dupes=3 colony seen owner=-"), line);
        True(line.Contains("w5 CeresSpacedOutAsteroid nopod"), line);
        True(line.StartsWith("shared=True homes=4 claimed=1 offered=2 ["), line);
    }

    static void InfoRoundTrip()
    {
        var claims = Claims();
        var players = new PlayerRegistry();
        players.Bind(KeyA, 2, "Zoë 漢字 🙂");
        claims.TryClaim(KeyA, 3);
        var info = UniverseInfo.Build(true, claims, players, Facts());
        var back = RoundTrip(info.Write, UniverseInfo.Read);

        Equal(info.IsSharedUniverse, back.IsSharedUniverse);
        Equal(info.LayoutVersion, back.LayoutVersion);
        Equal(info.Homes.Count, back.Homes.Count);
        for (int i = 0; i < info.Homes.Count; i++)
        {
            var a = info.Homes[i];
            var b = back.Homes[i];
            True(a.WorldId == b.WorldId && a.WorldName == b.WorldName && a.DisplayName == b.DisplayName
                && a.OwnerKey == b.OwnerKey && a.OwnerName == b.OwnerName && a.IsStartWorld == b.IsStartWorld
                && a.HasPrintingPod == b.HasPrintingPod && a.LiveDuplicants == b.LiveDuplicants && a.Discovered == b.Discovered
                && a.Founded == b.Founded && a.HasColony == b.HasColony,
                $"home {a.WorldId} survives the round trip");
        }
        Equal("Zoë 漢字 🙂", back.Find(3)!.OwnerName);
        Equal(0, RoundTrip(new UniverseInfo().Write, UniverseInfo.Read).Homes.Count);
    }

    static void InfoRejectsAndClips()
    {
        ThrowsData(() => RoundTrip(w => { w.Write((byte)9); w.Write(true); w.Write(1); w.Write(0); }, UniverseInfo.Read));
        ThrowsData(() => RoundTrip(w => { w.Write(UniverseInfo.FormatVersion); w.Write(true); w.Write(1); w.Write(UniverseInfo.MaxHomes + 1); }, UniverseInfo.Read));
        ThrowsData(() => RoundTrip(w => { w.Write(UniverseInfo.FormatVersion); w.Write(true); w.Write(1); w.Write(-1); }, UniverseInfo.Read));

        // A garbled owner key reads as unclaimed; negative counts are floored.
        var back = RoundTrip(w =>
        {
            w.Write(UniverseInfo.FormatVersion); w.Write(true); w.Write(1); w.Write(1);
            w.Write(7); w.Write("n"); w.Write("d"); w.Write("not-a-key"); w.Write("o"); w.Write((byte)7); w.Write(-5);
        }, UniverseInfo.Read);
        var home = back.Homes[0];
        True(!home.IsClaimed && home.LiveDuplicants == 0 && home.IsStartWorld && home.HasPrintingPod && home.Discovered, "garbled entry sanitized");

        Equal(UniverseInfo.MaxTextLength, UniverseInfo.Clip(new string('x', 500)).Length);
        Equal("ab", UniverseInfo.Clip("a\u0000\nb"));
        Equal(string.Empty, UniverseInfo.Clip(null));
        string surrogates = new string('x', UniverseInfo.MaxTextLength - 1) + "🙂";
        string clipped = UniverseInfo.Clip(surrogates);
        True(clipped.Length == UniverseInfo.MaxTextLength - 1 && !char.IsSurrogate(clipped[clipped.Length - 1]), "no half surrogate pair");
        Equal("ForestMoonlet", UniverseInfo.ShortWorldName("expansion1::worlds/ForestMoonlet"));
        Equal("?", UniverseInfo.ShortWorldName(""));
    }

    static void InfoNotShared()
    {
        var info = UniverseInfo.Build(false, Claims(), null, Facts());
        True(!info.IsSharedUniverse && info.Homes.Count == 0 && info.GetOffered().Count == 0, "nothing");
        var withHomes = Info(Claims());
        withHomes.IsSharedUniverse = false;
        Equal(0, withHomes.GetOffered().Count);
        Equal(0, UniverseInfo.Build(true, null, null, null).Homes.Count);
    }

    // ---- rules --------------------------------------------------------------------------------

    static ClaimOutcome Rule(HomeWorldClaims claims, string? key, int world, bool random = true, int chosen = 0, bool shared = true)
    {
        return HomeClaimRules.Evaluate(shared, claims, key, world, FactsOf(world), random, chosen).Outcome;
    }

    static void RulesRefusals()
    {
        var claims = Claims();
        claims.TryClaim(KeyB, 3);
        Equal(ClaimOutcome.NotSharedUniverse, Rule(claims, KeyA, 2, shared: false));
        Equal(ClaimOutcome.NotSharedUniverse, HomeClaimRules.Evaluate(true, null, KeyA, 2, FactsOf(2), true, 0).Outcome);
        Equal(ClaimOutcome.UnknownPlayer, Rule(claims, null, 2));
        Equal(ClaimOutcome.UnknownPlayer, Rule(claims, "  ", 2));
        Equal(ClaimOutcome.InvalidPlayer, Rule(claims, "conn:4", 2));
        Equal(ClaimOutcome.InvalidPlayer, Rule(claims, "guid:xyz", 2));
        Equal(ClaimOutcome.NotClaimable, Rule(claims, KeyA, 1));
        Equal(ClaimOutcome.TakenByOther, Rule(claims, KeyA, 3));
        Equal(ClaimOutcome.AlreadyYours, Rule(claims, KeyB, 3));
        Equal(ClaimOutcome.AlreadyHasHome, Rule(claims, KeyB, 2));
        Equal(ClaimOutcome.NoPrintingPod, Rule(claims, KeyA, 5));
        Equal(ClaimOutcome.NoPrintingPod, HomeClaimRules.Evaluate(true, claims, KeyA, 2, null, true, 0).Outcome);
        Equal(ClaimOutcome.InvalidCrew, Rule(claims, KeyA, 2, random: false, chosen: 0));
        Equal(ClaimOutcome.InvalidCrew, Rule(claims, KeyA, 2, random: false, chosen: HomeClaimRules.MaxStartingCrew + 1));
        Equal(ClaimOutcome.InvalidCrew, Rule(claims, KeyA, 2, random: false, chosen: -1));
    }

    static void RulesAccept()
    {
        var claims = Claims();
        var random = HomeClaimRules.Evaluate(true, claims, KeyA, 2, FactsOf(2), true, 0);
        True(random.Outcome == ClaimOutcome.Claimed && random.Commit && random.SpawnCrew && random.Key == KeyA, "random crew");
        for (int n = 1; n <= HomeClaimRules.MaxStartingCrew; n++)
            Equal(ClaimOutcome.Claimed, Rule(claims, KeyA, 2, random: false, chosen: n));
        Equal("guid:0123456789abcdef0123456789abcdef", HomeClaimRules.Evaluate(true, claims, " GUID:0123456789ABCDEF0123456789ABCDEF", 2, FactsOf(2), true, 0).Key);
        var refused = HomeClaimRules.Evaluate(true, claims, KeyA, 5, FactsOf(5), true, 0);
        True(!refused.Commit && !refused.SpawnCrew && refused.Key == KeyA, "refusal keeps the key for the answer");
    }

    static void RulesExistingColony()
    {
        var claims = Claims();
        var decision = HomeClaimRules.Evaluate(true, claims, KeyA, 0, FactsOf(0), false, 0);
        True(decision.Outcome == ClaimOutcome.ClaimedExistingColony && decision.Commit && !decision.SpawnCrew, "existing colony, crew ignored");
    }

    static void RulesVisitorsAndFounding()
    {
        var claims = Claims();
        var visited = new HomeWorldFacts(2, "expansion1::worlds/ForestMoonlet", "Forest", false, true, 2, true, founded: false);
        var decision = HomeClaimRules.Evaluate(true, claims, KeyA, 2, visited, true, 0);
        True(decision.Outcome == ClaimOutcome.Claimed && decision.SpawnCrew, "visitors only: print the crew");
        var colony = new HomeWorldFacts(2, "expansion1::worlds/ForestMoonlet", "Forest", false, true, 2, true, founded: true);
        Equal(ClaimOutcome.ClaimedExistingColony, HomeClaimRules.Evaluate(true, claims, KeyA, 2, colony, false, 0).Outcome);
        var wiped = new HomeWorldFacts(2, "expansion1::worlds/ForestMoonlet", "Forest", false, true, 0, true, founded: true);
        Equal(ClaimOutcome.Claimed, HomeClaimRules.Evaluate(true, claims, KeyA, 2, wiped, true, 0).Outcome);
        True(new HomeWorldFacts(0, "w", "d", true, true, 1, true).HasColony, "start world counts as founded");
        True(!visited.HasColony && colony.HasColony && !wiped.HasColony, "colony flags");

        var info = UniverseInfo.Build(true, claims, null, new[] { visited, new HomeWorldFacts(3, "x", "y", false, true, 0, false) });
        Equal(2, AutoClaimSpec.ChooseFirstFresh(info));
    }

    static void FoundedPersists()
    {
        var state = new UniverseState();
        state.SetClaimableWorlds(new[] { 0, 2, 3 });
        True(state.MarkFounded(2), "first mark");
        False(state.MarkFounded(2));
        False(state.MarkFounded(-1));
        var data = state.Capture();
        Sequence(new[] { 2 }, data.FoundedWorldIds);
        Equal(UniverseSaveData.CurrentVersion, data.Version);

        var loaded = new UniverseState();
        Equal(0, loaded.Restore(data).Count);
        True(loaded.IsFounded(2) && !loaded.IsFounded(3), "founded restored");

        var ragged = new UniverseState();
        var warnings = ragged.Restore(new UniverseSaveData { FoundedWorldIds = new List<int> { 3, 3, -1 }, ClaimableWorldIds = new List<int> { 3 } });
        Equal(2, warnings.Count);
        Sequence(new[] { 3 }, ragged.GetFoundedWorlds());
        // A version 1 save has no founded list.
        var v1 = new UniverseState();
        Equal(0, v1.Restore(new UniverseSaveData { Version = 1, FoundedWorldIds = null! }).Count);
        Equal(0, v1.GetFoundedWorlds().Count);
    }

    static void RulesArePure()
    {
        var claims = Claims();
        foreach (int world in new[] { 0, 1, 2, 3, 5 })
            HomeClaimRules.Evaluate(true, claims, KeyA, world, FactsOf(world), true, 0);
        Equal(0, claims.ClaimedCount);
    }

    static void OutcomeMapping()
    {
        foreach (ClaimResult r in System.Enum.GetValues(typeof(ClaimResult)))
            True(ClaimOutcomes.FromClaimResult(r).ToString() == r.ToString(), $"{r} maps by name");
        foreach (ClaimOutcome o in System.Enum.GetValues(typeof(ClaimOutcome)))
        {
            True(ClaimOutcomes.IsDefined((byte)o), $"{o} defined");
            True(ClaimOutcomes.Describe(o).Length > 0 && ClaimOutcomes.Describe(o) != o.ToString(), $"{o} described");
        }
        False(ClaimOutcomes.IsDefined((byte)(ClaimOutcome.Expired + 1)));
        True(ClaimOutcomes.IsAccepted(ClaimOutcome.Claimed) && ClaimOutcomes.IsAccepted(ClaimOutcome.ClaimedExistingColony) && ClaimOutcomes.IsAccepted(ClaimOutcome.AlreadyYours), "accepted");
        False(ClaimOutcomes.IsAccepted(ClaimOutcome.SpawnFailed));
        // Wire values must never move.
        Equal((byte)0, (byte)ClaimOutcome.Claimed);
        Equal((byte)9, (byte)ClaimOutcome.NoPrintingPod);
        Equal((byte)12, (byte)ClaimOutcome.Expired);
    }

    static void ResultRoundTrip()
    {
        var claims = Claims();
        claims.TryClaim(KeyA, 2);
        var result = new ClaimResultData
        {
            RequestId = 7,
            PlayerKey = KeyA,
            PlayerName = "Alice",
            WorldId = 2,
            Outcome = ClaimOutcome.Claimed,
            CrewSpawned = 3,
            CrewReplaced = 1,
            Message = "crew: Ada, Bob, Cy",
            Snapshot = Info(claims),
        };
        var back = RoundTrip(result.Write, ClaimResultData.Read);
        True(back.RequestId == 7 && back.PlayerKey == KeyA && back.PlayerName == "Alice" && back.WorldId == 2
            && back.Outcome == ClaimOutcome.Claimed && back.CrewSpawned == 3 && back.CrewReplaced == 1
            && back.Message == "crew: Ada, Bob, Cy", "fields survive");
        Equal(KeyA, back.Snapshot.Find(2)!.OwnerKey);
        True(back.Describe().Contains("#7") && back.Describe().Contains("Claimed"), back.Describe());

        ThrowsData(() => RoundTrip(w =>
        {
            w.Write(1); w.Write(KeyA); w.Write("A"); w.Write(2); w.Write((byte)200); w.Write(0); w.Write(0); w.Write(""); new UniverseInfo().Write(w);
        }, ClaimResultData.Read));
        var unaddressed = RoundTrip(w =>
        {
            w.Write(1); w.Write("garbage"); w.Write("A"); w.Write(2); w.Write((byte)ClaimOutcome.UnknownPlayer); w.Write(-3); w.Write(0); w.Write(""); new UniverseInfo().Write(w);
        }, ClaimResultData.Read);
        True(unaddressed.PlayerKey.Length == 0 && unaddressed.CrewSpawned == 0, "bad key and counts sanitized");
    }

    // ---- crew rules ---------------------------------------------------------------------------

    static void CrewRerolls()
    {
        var crew = new List<CrewCandidate>
        {
            new CrewCandidate("HASSAN", true, false),   // alive -> re-roll
            new CrewCandidate("Unknown", false, false), // unknown -> re-roll
            new CrewCandidate("ADA", true, false),
            new CrewCandidate("ada", true, false),      // repeated within the crew -> re-roll
            new CrewCandidate("B1", true, true),        // bionic, alive: allowed
            new CrewCandidate("", true, false),         // empty -> re-roll
        };
        Sequence(new[] { 0, 1, 3, 5 }, StartingCrewRules.FindRerolls(crew, new[] { "Hassan", "B1" }));
        Sequence(new[] { 1, 3, 5 }, StartingCrewRules.FindRerolls(crew, null));
        Equal(0, StartingCrewRules.FindRerolls(new List<CrewCandidate>(), new[] { "X" }).Count);
    }

    static void CrewRolls()
    {
        var taken = new List<string> { "ADA" };
        var live = new[] { "HASSAN", "B1" };
        True(StartingCrewRules.AcceptsRoll(new CrewCandidate("MEEP", true, false), taken, live), "fresh");
        False(StartingCrewRules.AcceptsRoll(new CrewCandidate("ada", true, false), taken, live));
        False(StartingCrewRules.AcceptsRoll(new CrewCandidate("hassan", true, false), taken, live));
        True(StartingCrewRules.AcceptsRoll(new CrewCandidate("B1", true, true), taken, live), "bionic twin allowed");
        False(StartingCrewRules.AcceptsRoll(new CrewCandidate("B1", true, true), new List<string> { "B1" }, live));
        False(StartingCrewRules.AcceptsRoll(new CrewCandidate("MEEP", false, false), taken, live));

        True(StartingCrewRules.NeedsSwimming(new[] { "Aquatic", "StartWorld" }, false), "aquatic");
        False(StartingCrewRules.NeedsSwimming(new[] { "Aquatic" }, true));
        False(StartingCrewRules.NeedsSwimming(new[] { "aquatic" }, false));
        False(StartingCrewRules.NeedsSwimming(null, false));
    }

    // ---- client state machine -----------------------------------------------------------------

    static ClaimResultData ResultFor(string key, int requestId, int world, ClaimOutcome outcome, UniverseInfo snapshot)
    {
        return new ClaimResultData { RequestId = requestId, PlayerKey = key, WorldId = world, Outcome = outcome, Snapshot = snapshot, Message = outcome.ToString() };
    }

    static void ClientChooses()
    {
        var client = new ClaimClientState(KeyA);
        Equal(ClaimClientPhase.WaitingForInfo, client.Phase);
        True(!client.TryBeginRequest(2, 0, out _, out string error) && error.Contains("no universe info"), error);
        client.OnInfo(Info(Claims()));
        Equal(ClaimClientPhase.Choosing, client.Phase);
        Equal(-1, client.HomeWorldId);
        Throws<System.ArgumentNullException>(() => client.OnInfo(null!));
    }

    static void ClientRefusesLocally()
    {
        var claims = Claims();
        claims.TryClaim(KeyB, 3);
        var client = new ClaimClientState(KeyA);
        client.OnInfo(Info(claims));
        True(!client.TryBeginRequest(1, 0, out _, out string e1) && e1.Contains("not a home world"), e1);
        True(!client.TryBeginRequest(3, 0, out _, out string e2) && e2.Contains("belongs to"), e2);
        True(!client.TryBeginRequest(5, 0, out _, out string e3) && e3.Contains("no printing pod"), e3);
        Equal(ClaimClientPhase.Choosing, client.Phase);

        var session = new ClaimClientState("conn:9");
        session.OnInfo(Info(Claims()));
        True(!session.TryBeginRequest(2, 0, out _, out string e4) && e4.Contains("persistent"), e4);
        var none = new ClaimClientState(null);
        none.OnInfo(Info(Claims()));
        False(none.TryBeginRequest(2, 0, out _, out _));
    }

    static void ClientRequestCompletes()
    {
        var claims = Claims();
        var client = new ClaimClientState(KeyA);
        client.OnInfo(Info(claims));
        True(client.TryBeginRequest(2, 10, out int id, out _), "request");
        True(id == 1 && client.Phase == ClaimClientPhase.Requested && client.PendingWorldId == 2, "pending");
        True(!client.TryBeginRequest(3, 11, out _, out string busy) && busy.Contains("pending"), busy);

        // Someone else's claim refreshes the snapshot but leaves our request pending.
        claims.TryClaim(KeyB, 3);
        False(client.OnResult(ResultFor(KeyB, 1, 3, ClaimOutcome.Claimed, Info(claims))));
        Equal(ClaimClientPhase.Requested, client.Phase);
        True(client.Info!.Find(3)!.IsClaimed, "snapshot applied");
        // A stale number from an earlier session is not our answer.
        False(client.OnResult(ResultFor(KeyA, 99, 2, ClaimOutcome.TakenByOther, Info(claims))));
        Equal(ClaimClientPhase.Requested, client.Phase);

        claims.TryClaim(KeyA, 2);
        True(client.OnResult(ResultFor(KeyA, 1, 2, ClaimOutcome.Claimed, Info(claims))), "answer");
        True(client.Phase == ClaimClientPhase.HasHome && client.HomeWorldId == 2 && client.LastOutcome == ClaimOutcome.Claimed, client.Describe());
        True(!client.TryBeginRequest(0, 12, out _, out string again) && again.Contains("already own"), again);
        True(client.Describe().StartsWith("phase=HasHome home=2"), client.Describe());
    }

    static void ClientRefused()
    {
        var claims = Claims();
        var client = new ClaimClientState(KeyA);
        client.OnInfo(Info(claims));
        True(client.TryBeginRequest(2, 0, out int first, out _), "first");
        claims.TryClaim(KeyB, 2); // lost the race
        True(client.OnResult(ResultFor(KeyA, first, 2, ClaimOutcome.TakenByOther, Info(claims))), "answer");
        True(client.Phase == ClaimClientPhase.Choosing && client.LastOutcome == ClaimOutcome.TakenByOther && client.LastMessage == "TakenByOther", client.Describe());
        True(client.TryBeginRequest(3, 1, out int second, out _) && second == first + 1, "next request gets a new number");
    }

    static void ClientTimeout()
    {
        var claims = Claims();
        var client = new ClaimClientState(KeyA) { TimeoutSeconds = 30 };
        client.OnInfo(Info(claims));
        client.TryBeginRequest(2, 100, out int id, out _);
        False(client.Tick(129));
        True(client.Tick(131), "times out");
        True(client.Phase == ClaimClientPhase.Choosing && client.LastMessage.Contains("timed out") && client.LastOutcome == null, client.Describe());
        False(client.Tick(500));
        // The host answered after all: the snapshot shows the home.
        claims.TryClaim(KeyA, 2);
        False(client.OnResult(ResultFor(KeyA, id, 2, ClaimOutcome.Claimed, Info(claims))));
        True(client.Phase == ClaimClientPhase.HasHome && client.HomeWorldId == 2, client.Describe());
        // Info that shows the home again keeps it; info after a release offers again.
        claims.Release(KeyA, out _);
        client.OnInfo(Info(claims));
        Equal(ClaimClientPhase.Choosing, client.Phase);
    }

    static void ClientOtherPhases()
    {
        var client = new ClaimClientState(KeyA);
        client.OnInfo(UniverseInfo.Build(false, Claims(), null, Facts()));
        Equal(ClaimClientPhase.NotSharedUniverse, client.Phase);
        True(!client.TryBeginRequest(2, 0, out _, out string e) && e.Contains("not a shared"), e);

        var full = Claims();
        full.TryClaim(KeyB, 0);
        full.TryClaim("guid:11111111111111111111111111111111", 2);
        full.TryClaim("guid:22222222222222222222222222222222", 3);
        client.OnInfo(Info(full)); // 5 has no pod
        Equal(ClaimClientPhase.NothingOffered, client.Phase);
        False(client.TryBeginRequest(5, 0, out _, out _));
    }

    static void ClientForcedRequest()
    {
        var claims = Claims();
        claims.TryClaim(KeyB, 3);
        var client = new ClaimClientState(KeyA);
        // Forcing still needs the host's info.
        True(!client.TryBeginRequest(3, 0, out _, out string waiting, skipLocalChecks: true) && waiting.Contains("no universe info"), waiting);
        client.OnInfo(Info(claims));

        // Someone else's home: refused locally, sent when forced; the host's refusal answers it and the client chooses again.
        True(!client.TryBeginRequest(3, 0, out _, out string taken) && taken.Contains("belongs to"), taken);
        True(client.TryBeginRequest(3, 1, out int forced, out _, skipLocalChecks: true), "forced taken world");
        True(!client.TryBeginRequest(2, 2, out _, out string busy, skipLocalChecks: true) && busy.Contains("pending"), busy);
        Equal(ClaimOutcome.TakenByOther, HomeClaimRules.Evaluate(true, claims, KeyA, 3, FactsOf(3), true, 0).Outcome);
        True(client.OnResult(ResultFor(KeyA, forced, 3, ClaimOutcome.TakenByOther, Info(claims))), "answer");
        True(client.Phase == ClaimClientPhase.Choosing && client.LastOutcome == ClaimOutcome.TakenByOther, client.Describe());

        // A second home: refused locally once the client has one, sent when forced, and the client keeps its home.
        claims.TryClaim(KeyA, 2);
        client.OnInfo(Info(claims));
        Equal(ClaimClientPhase.HasHome, client.Phase);
        True(!client.TryBeginRequest(5, 3, out _, out string own) && own.Contains("already own"), own);
        True(client.TryBeginRequest(5, 4, out int second, out _, skipLocalChecks: true) && second == forced + 1, "forced second home");
        Equal(ClaimClientPhase.Requested, client.Phase);
        Equal(ClaimOutcome.AlreadyHasHome, HomeClaimRules.Evaluate(true, claims, KeyA, 0, FactsOf(0), true, 0).Outcome);
        True(client.OnResult(ResultFor(KeyA, second, 5, ClaimOutcome.AlreadyHasHome, Info(claims))), "answer");
        True(client.Phase == ClaimClientPhase.HasHome && client.HomeWorldId == 2 && client.LastOutcome == ClaimOutcome.AlreadyHasHome, client.Describe());

        // Unknown worlds go to the host too (it answers NotClaimable); a persistent key is still required.
        True(client.TryBeginRequest(9, 5, out _, out _, skipLocalChecks: true), "forced unknown world");
        var session = new ClaimClientState("conn:9");
        session.OnInfo(Info(Claims()));
        True(!session.TryBeginRequest(2, 0, out _, out string key, skipLocalChecks: true) && key.Contains("persistent"), key);
    }

    static void AutoClaim()
    {
        True(AutoClaimSpec.TryParse("first", out var first) && first.WorldId == AutoClaimSpec.First && !first.RandomCrew, "first");
        True(AutoClaimSpec.TryParse(" FIRST,random ", out var firstRandom) && firstRandom.RandomCrew, "first,random");
        True(AutoClaimSpec.TryParse("3|random", out var three) && three.WorldId == 3 && three.RandomCrew, "3|random");
        True(AutoClaimSpec.TryParse("12", out var twelve) && twelve.WorldId == 12, "12");
        foreach (string? bad in new[] { null, "", " ", "-1", "first,chosen", "1,random,x", "abc", "+2" })
            False(AutoClaimSpec.TryParse(bad, out _));
        Equal("first,random", firstRandom.ToString());
        Equal("3,random", three.ToString());

        var claims = Claims();
        var info = Info(claims);
        // 0 has the host's colony, so "first" is the lowest fresh home.
        Equal(2, first.ChooseTarget(info));
        claims.TryClaim(KeyB, 2);
        Equal(3, first.ChooseTarget(Info(claims)));
        Equal(3, three.ChooseTarget(Info(claims)));
        Equal(-1, new AutoClaimSpec(2, false).ChooseTarget(Info(claims)));
        Equal(-1, new AutoClaimSpec(5, false).ChooseTarget(Info(claims)));
        Equal(-1, first.ChooseTarget(null));
        claims.TryClaim("guid:11111111111111111111111111111111", 3);
        Equal(-1, AutoClaimSpec.ChooseFirstFresh(Info(claims)));
    }

    // ---- host queue ---------------------------------------------------------------------------

    sealed class Req
    {
        public Req(string name, ulong connection) { Name = name; Connection = connection; }
        public string Name { get; }
        public ulong Connection { get; }
    }

    static void QueueOrder()
    {
        var queue = new PendingClaimQueue<Req>(4);
        True(queue.Enqueue(KeyA, new Req("a1", 2), 0, out var r1) && r1 == null, "a1");
        True(queue.Enqueue(KeyB, new Req("b1", 3), 1, out _), "b1");
        True(queue.Enqueue(KeyA, new Req("a2", 2), 2, out var r2) && r2!.Name == "a1", "a2 replaces a1");
        Equal(2, queue.Count);
        True(queue.Contains(KeyA) && !queue.Contains(KeyHost), "contains");
        True(queue.TryDequeue(out string? k1, out var q1) && k1 == KeyB && q1!.Name == "b1", "b1 first");
        True(queue.TryDequeue(out string? k2, out var q2) && k2 == KeyA && q2!.Name == "a2", "then a2");
        True(!queue.TryDequeue(out string? k3, out var q3) && k3 == null && q3 == null, "empty");
        False(queue.Enqueue("", new Req("x", 1), 0, out _));
        Throws<System.ArgumentOutOfRangeException>(() => new PendingClaimQueue<Req>(0));
    }

    static void QueueExpiry()
    {
        var queue = new PendingClaimQueue<Req>(3);
        queue.Enqueue(KeyA, new Req("a", 2), 0, out _);
        queue.Enqueue(KeyB, new Req("b", 3), 50, out _);
        queue.Enqueue(KeyHost, new Req("h", 1), 100, out _);
        False(queue.Enqueue("guid:11111111111111111111111111111111", new Req("full", 4), 101, out _));
        True(queue.Enqueue(KeyA, new Req("a2", 2), 101, out var replaced) && replaced!.Name == "a", "replacing works when full");

        Sequence(new[] { "b" }, queue.TakeExpired(160, 100).Select(r => r.Name).ToList());
        Equal(2, queue.Count);
        Equal(1, queue.RemoveAll(r => r.Connection == 1));
        Sequence(new[] { "a2" }, queue.TakeExpired(1000, 100).Select(r => r.Name).ToList());
        Equal(0, queue.Count);
        queue.Enqueue(KeyA, new Req("again", 2), 0, out _);
        queue.Clear();
        Equal(0, queue.Count);
    }

    // ---- new universe auto value --------------------------------------------------------------

    static void NewUniverseParse()
    {
        True(NewUniverseRequest.TryParse("new|42|192.168.0.188|9000|OT Universe_1|clusters/Other", out var full, out string e1), e1);
        True(full.Seed == 42 && full.Ip == "192.168.0.188" && full.Port == 9000 && full.ColonyName == "OT Universe_1" && full.ClusterId == "clusters/Other", full.ToString());

        True(NewUniverseRequest.TryParse("new|7", out var minimal, out string e2), e2);
        True(minimal.Seed == 7 && minimal.Ip == "127.0.0.1" && minimal.Port == 8090 && minimal.ColonyName == null
            && minimal.ClusterId == SharedUniverseLayout.ClusterId, minimal.ToString());

        True(NewUniverseRequest.TryParse("NEW|0|||", out var blanks, out string e3), e3);
        True(blanks.Ip == "127.0.0.1" && blanks.Port == 8090 && blanks.ColonyName == null, blanks.ToString());
        True(minimal.ToString().Contains("colony=(random)"), minimal.ToString());
    }

    static void NewUniverseRejects()
    {
        foreach (string? bad in new[]
        {
            null, "", "host|x.sav", "new", "new|-1", "new|abc", "new|1|ip|0", "new|1|ip|70000", "new|1|ip|x",
            "new|1|ip|1|../evil", "new|1|ip|1|a:b", "new|1|ip|1|" + new string('a', NewUniverseRequest.MaxColonyNameLength + 1),
            "new|1|ip|1|ok|clusters/has space", "new|1|2|3|4|5|6",
        })
            True(!NewUniverseRequest.TryParse(bad, out _, out string error) && error.Length > 0, $"'{bad}' rejected");

        True(NewUniverseRequest.IsValidColonyName("Shared Universe-1_b"), "valid");
        True(NewUniverseRequest.IsValidColonyName("共享宇宙"), "letters of any script");
        foreach (string? bad in new[] { null, "", " lead", "trail ", "a/b", "a\\b", "a.b", "a\tb" })
            False(NewUniverseRequest.IsValidColonyName(bad));
    }

    static void NewUniverseNextSeed()
    {
        // 188: seed 424242 fails worldgen (dlc4 PrehistoricSpacedOutAsteroid, guaranteed saltwater geyser); the flow goes on with 424243.
        Equal(424243, NewUniverseRequest.NextSeed(424242));
        Equal(1, NewUniverseRequest.NextSeed(0));
        Equal(0, NewUniverseRequest.NextSeed(int.MaxValue));
        Equal(0, NewUniverseRequest.NextSeed(-5));
    }

    static void HomeBaseCircle()
    {
        // 188, first new universe: worldgen kept every base except the start world's pending, so only w0 had a printing pod.
        True(HomeBaseRules.InBaseCircle(0, 0) && HomeBaseRules.InBaseCircle(17, 0) && HomeBaseRules.InBaseCircle(12, 12), "inside");
        False(HomeBaseRules.InBaseCircle(18, 0));
        False(HomeBaseRules.InBaseCircle(13, 13)); // 338 > 324
        var pending = new List<PendingSpawn>
        {
            new PendingSpawn("Tile", 100, 49, 3, false),                     // 0: base floor
            new PendingSpawn(HomeBaseRules.PrintingPodId, 100, 50, 3, false), // 1: the pod
            new PendingSpawn("RationBox", 103, 50, 3, false),                // 2
            new PendingSpawn("Hatch", 117, 50, 3, false),                    // 3: 17 cells away
            new PendingSpawn("Hatch", 118, 50, 3, false),                    // 4: 18 cells away
            new PendingSpawn("SandStone", 101, 45, 3, true),                 // 5: buried, waits for digging
            new PendingSpawn("Tile", 100, 49, 4, false),                     // 6: another world
            new PendingSpawn(HomeBaseRules.PrintingPodId, 300, 50, 5, false), // 7: w5's pod
        };
        Sequence(new[] { 0, 1, 2, 3 }, HomeBaseRules.SelectBase(pending, 3));
        Sequence(new[] { 7 }, HomeBaseRules.SelectBase(pending, 5));
        Equal(0, HomeBaseRules.SelectBase(pending, 4).Count); // no pending pod there: nothing (the start world, or opened before)
        Equal(0, HomeBaseRules.SelectBase(new List<PendingSpawn>(), 3).Count);
        Equal("", new PendingSpawn(null!, 0, 0, 0, false).Id);
    }

    static void SnapshotCountsArrivals()
    {
        // 188: the result snapshot of a fresh claim said dupes=0 / no colony; the host's next info said 3 / colony.
        var claims = Claims();
        claims.TryClaim(KeyA, 2);
        var facts = Facts();
        facts[1] = new HomeWorldFacts(2, "expansion1::worlds/ForestMoonlet", "Forest", false, true, 0, true, true);
        var info = UniverseInfo.Build(true, claims, null, facts);
        False(info.Find(2)!.HasColony);
        info.NoteArrivals(2, 3);
        True(info.Find(2)!.LiveDuplicants == 3 && info.Find(2)!.HasColony, "arrivals counted");
        info.NoteArrivals(2, 1); // never lowers
        Equal(3, info.Find(2)!.LiveDuplicants);
        info.NoteArrivals(9, 3); // not a home: nothing
        Equal(4, info.Homes.Count);
        // The wire copy carries the corrected count.
        var back = RoundTrip(w => info.Write(w), UniverseInfo.Read);
        True(back.Find(2)!.HasColony, "round trip");
    }

    // ---- end to end (pure parts) --------------------------------------------------------------

    static void EndToEnd()
    {
        // Host: a universe with two players online.
        var state = new UniverseState();
        state.SetClaimableWorlds(new[] { 0, 2, 3, 5 });
        state.Players.Bind(KeyHost, 1, "Host");
        state.Players.Bind(KeyA, 2, "Alice");

        // Client A gets the info after Ready and picks the first fresh home.
        var client = new ClaimClientState(KeyA);
        var sent = RoundTrip(UniverseInfo.Build(true, state.Claims, state.Players, Facts()).Write, UniverseInfo.Read);
        client.OnInfo(sent);
        int target = new AutoClaimSpec(AutoClaimSpec.First, false).ChooseTarget(client.Info);
        Equal(2, target);
        True(client.TryBeginRequest(target, 0, out int requestId, out _), "request");

        // Host validates, commits, broadcasts.
        var decision = HomeClaimRules.Evaluate(true, state.Claims, KeyA, target, FactsOf(target), false, 3);
        True(decision.Commit && decision.SpawnCrew, "accepted");
        Equal(ClaimResult.Claimed, state.Claims.TryClaim(decision.Key, target));
        True(state.MarkFounded(target), "crew printed");
        var after = Facts().Select(f => f.WorldId == target ? new HomeWorldFacts(f.WorldId, f.WorldName, f.DisplayName, false, true, 3, true, state.IsFounded(target)) : f).ToList();
        var result = new ClaimResultData
        {
            RequestId = requestId, PlayerKey = decision.Key!, PlayerName = "Alice", WorldId = target,
            Outcome = decision.Outcome, CrewSpawned = 3, Snapshot = UniverseInfo.Build(true, state.Claims, state.Players, after),
        };
        True(client.OnResult(RoundTrip(result.Write, ClaimResultData.Read)), "client answered");
        Equal(ClaimClientPhase.HasHome, client.Phase);
        var home = client.Info!.Find(target)!;
        True(home.Discovered && home.LiveDuplicants == 3 && home.HasColony && home.OwnerName == "Alice", "home as broadcast");

        // Save and reload on the host: the claim and the name survive, the next info shows them.
        var reloaded = new UniverseState();
        Equal(0, reloaded.Restore(state.Capture()).Count);
        True(reloaded.IsFounded(target), "founded after reload");
        var info = UniverseInfo.Build(true, reloaded.Claims, reloaded.Players, after);
        Equal(KeyA, info.Find(target)!.OwnerKey);
        Equal("Alice", info.Find(target)!.OwnerName);
        var rejoined = new ClaimClientState(KeyA);
        rejoined.OnInfo(info);
        True(rejoined.Phase == ClaimClientPhase.HasHome && rejoined.HomeWorldId == target, rejoined.Describe());
        // A second claim by the same player is refused by the rules after the reload.
        Equal(ClaimOutcome.AlreadyHasHome, HomeClaimRules.Evaluate(true, reloaded.Claims, KeyA, 3, FactsOf(3), true, 0).Outcome);
    }

    // ---- asserts ------------------------------------------------------------------------------

    static void True(bool value, string what)
    {
        if (!value) throw new InvalidOperationException($"expected true: {what}");
    }

    static void False(bool value)
    {
        if (value) throw new InvalidOperationException("expected false");
    }

    static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    static void Sequence<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual)
    {
        if (!expected.SequenceEqual(actual))
            throw new InvalidOperationException($"expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
    }

    static void Throws<TException>(System.Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"expected {typeof(TException).Name}");
    }

    static void ThrowsData(System.Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("expected InvalidDataException");
    }
}
