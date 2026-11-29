using Shared.SharedUniverse;

/// <summary>Home picker: rows, selection and buttons; start-world rules (listen vs dedicated server); the story-trait setting.</summary>
static class HomePickerTests
{
    const string KeyA = "guid:0123456789abcdef0123456789abcdef";
    const string KeyB = "guid:fedcba9876543210fedcba9876543210";
    const string KeyHost = "steam:76561198000000001";

    static readonly string[] Stories = { "MegaBrainTank", "CreatureManipulator", "LonelyMinion", "FossilHunt", "MorbRoverMaker", "HijackHeadquarters" };

    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("home profiles follow the plan in home order", Profiles),
        ("picker rows show owner, biome, start world and arrival", Rows),
        ("picker selects the lowest free home and keeps a valid choice", Selection),
        ("dedicated server offers the start world with its worldgen crew", DedicatedStartWorld),
        ("picker blocks claims while waiting, pending, owning or empty", Blocks),
        ("picker arrival agrees with the host's claim rules", ArrivalMatchesRules),
        ("listen-server host claims the start world, a dedicated server does not", HostClaimTarget),
        ("first claimer of the start world takes over its crew", StartWorldTakeOver),
        ("listen server: host home, client picks a fresh home end to end", ListenEndToEnd),
        ("picker opens by itself once and returns after its own refusal", AutoOpen),
        ("story trait setting parses none, random, all and ids", StoryParse),
        ("story trait choice is deterministic and keeps the game's ids", StoryChoose),
        ("picker copes with an empty universe and missing names", EmptyAndNames),
    };

    // ---- fixtures -----------------------------------------------------------------------------

    static HomeWorldClaims Claims() => new HomeWorldClaims(new[] { 0, 1, 2, 3, 4, 5 });

    static List<HomeWorldFacts> Facts(int startDupes = 3, bool ceresPod = true, int forestDupes = 0, bool forestFounded = false)
    {
        var homes = SharedUniverseLayout.HomeWorlds;
        return new List<HomeWorldFacts>
        {
            new HomeWorldFacts(0, homes[0], "Terra Moonlet", true, true, startDupes, true),
            new HomeWorldFacts(1, homes[1], "Forest Moonlet", false, true, forestDupes, false, forestFounded),
            new HomeWorldFacts(2, homes[2], "Swamp Moonlet", false, true, 0, false),
            new HomeWorldFacts(3, homes[3], "Prehistoric", false, true, 0, false),
            new HomeWorldFacts(4, homes[4], "Aquatic", false, true, 0, false),
            new HomeWorldFacts(5, homes[5], "Ceres", false, ceresPod, 0, false),
        };
    }

    static HomeWorldFacts? FactsOf(List<HomeWorldFacts> facts, int id)
    {
        foreach (var f in facts)
            if (f.WorldId == id) return f;
        return null;
    }

    static PlayerRegistry Players()
    {
        var players = new PlayerRegistry();
        players.Bind(KeyHost, 1, "Hosty");
        players.Bind(KeyA, 2, "Alice");
        players.Bind(KeyB, 3, "Bea");
        return players;
    }

    static UniverseInfo Info(HomeWorldClaims claims, List<HomeWorldFacts>? facts = null) => UniverseInfo.Build(true, claims, Players(), facts ?? Facts());

    static ClaimClientState Client(string key, UniverseInfo info)
    {
        var state = new ClaimClientState(key);
        state.OnInfo(info);
        return state;
    }

    static HomePickerRow RowOf(HomePickerView view, int id) => view.Rows.Single(r => r.WorldId == id);

    // ---- layout -------------------------------------------------------------------------------

    static void Profiles()
    {
        Equal(SharedUniverseLayout.HomeWorlds.Count, SharedUniverseLayout.HomeProfiles.Count);
        Sequence(SharedUniverseLayout.HomeWorlds.ToList(), SharedUniverseLayout.HomeProfiles.Select(p => p.WorldName).ToList());
        Sequence(new[] { HomeBiome.Terra, HomeBiome.Forest, HomeBiome.Swamp, HomeBiome.Prehistoric, HomeBiome.Aquatic, HomeBiome.Frozen },
            SharedUniverseLayout.HomeProfiles.Select(p => p.Biome).ToList());
        Sequence(new[] { HomeDifficulty.Easy, HomeDifficulty.Easy, HomeDifficulty.Medium, HomeDifficulty.Medium, HomeDifficulty.Medium, HomeDifficulty.Hard },
            SharedUniverseLayout.HomeProfiles.Select(p => p.Difficulty).ToList());
        Equal(HomeBiome.Aquatic, SharedUniverseLayout.FindHomeProfile(" DLC5::worlds\\AquaticSpacedOutAsteroid ").Biome);
        var other = SharedUniverseLayout.FindHomeProfile("expansion1::worlds/OilyMoonlet");
        True(other.Biome == HomeBiome.Unknown && other.Difficulty == HomeDifficulty.Unknown && other.WorldName == "expansion1::worlds/OilyMoonlet", "shared world has no profile");
        Equal(HomeBiome.Unknown, SharedUniverseLayout.FindHomeProfile(null).Biome);
    }

    // ---- rows and selection -------------------------------------------------------------------

    static void Rows()
    {
        var claims = Claims();
        claims.TryClaim(KeyHost, 0);
        claims.TryClaim(KeyB, 2);
        var info = Info(claims, Facts(ceresPod: false));
        var view = HomePicker.Build(Client(KeyA, info), -1);

        Sequence(new[] { 0, 1, 2, 3, 4, 5 }, view.Rows.Select(r => r.WorldId).ToList());
        var terra = RowOf(view, 0);
        True(terra.State == HomeRowState.Taken && terra.OwnerName == "Hosty" && terra.IsStartWorld && terra.LiveDuplicants == 3, "start world owned by the host");
        True(terra.Biome == HomeBiome.Terra && terra.Difficulty == HomeDifficulty.Easy && terra.Name == "Terra Moonlet" && terra.Arrival == HomeArrival.None, "terra row");
        var forest = RowOf(view, 1);
        True(forest.State == HomeRowState.Free && forest.Arrival == HomeArrival.PrintCrew && forest.Selectable && !forest.IsStartWorld, "forest is free and prints a crew");
        True(RowOf(view, 2).State == HomeRowState.Taken && RowOf(view, 2).OwnerName == "Bea", "swamp owned by Bea");
        var ceres = RowOf(view, 5);
        True(ceres.State == HomeRowState.NoPod && !ceres.Selectable && ceres.Biome == HomeBiome.Frozen && ceres.Difficulty == HomeDifficulty.Hard, "ceres without a pod");
        Equal(3, view.FreeCount);

        var mine = HomePicker.Build(Client(KeyB, info), -1);
        Equal(HomeRowState.Yours, RowOf(mine, 2).State);
        Equal(HomePickerBlock.HasHome, mine.Block);
        Equal(2, mine.HomeWorldId);
        True(mine.SelectedWorldId == 2 && mine.SelectedArrival == HomeArrival.None && !mine.CanClaim && !mine.CanChooseCrew, "own home highlighted, nothing claimable");
    }

    static void Selection()
    {
        var claims = Claims();
        claims.TryClaim(KeyHost, 0);
        var state = Client(KeyA, Info(claims));

        var view = HomePicker.Build(state, -1);
        True(view.SelectedWorldId == 1 && view.Selected!.Selected && view.Rows.Count(r => r.Selected) == 1, "lowest free home");
        True(view.CanClaim && view.CanChooseCrew && view.SelectedArrival == HomeArrival.PrintCrew && view.Block == HomePickerBlock.None, "fresh home buttons");
        Equal(4, HomePicker.Build(state, 4).SelectedWorldId);
        Equal(1, HomePicker.Build(state, 0).SelectedWorldId); // taken: back to the default
        Equal(1, HomePicker.Build(state, 99).SelectedWorldId);

        claims.TryClaim(KeyB, 4);
        state.OnInfo(Info(claims));
        Equal(1, HomePicker.Build(state, 4).SelectedWorldId); // someone took the selection meanwhile
        Equal(-1, HomePicker.DefaultSelection(new List<HomePickerRow>()));
    }

    static void DedicatedStartWorld()
    {
        var state = Client(KeyA, Info(Claims()));
        var view = HomePicker.Build(state, -1);
        var terra = RowOf(view, 0);
        True(terra.State == HomeRowState.Free && terra.Arrival == HomeArrival.TakeOverColony && terra.LiveDuplicants == 3, "start world free with its crew");
        True(view.SelectedWorldId == 0 && view.SelectedArrival == HomeArrival.TakeOverColony, "start world selected first");
        True(view.CanClaim && !view.CanChooseCrew, "take over: claim, no crew cards");

        var forest = HomePicker.Build(state, 1);
        True(forest.CanClaim && forest.CanChooseCrew && forest.SelectedArrival == HomeArrival.PrintCrew, "fresh home: claim or crew cards");
    }

    static void Blocks()
    {
        var waiting = HomePicker.Build(new ClaimClientState(KeyA), -1);
        True(waiting.Block == HomePickerBlock.WaitingForInfo && waiting.Rows.Count == 0 && !waiting.CanClaim, "waiting for info");

        var notShared = HomePicker.Build(Client(KeyA, UniverseInfo.Build(false, Claims(), null, Facts())), -1);
        True(notShared.Block == HomePickerBlock.NotSharedUniverse && notShared.Rows.Count == 0 && !notShared.CanClaim, "not shared");

        var claims = Claims();
        var state = Client(KeyA, Info(claims));
        True(state.TryBeginRequest(3, 10, out _, out _), "request");
        var pending = HomePicker.Build(state, 1);
        True(pending.Block == HomePickerBlock.RequestPending && pending.SelectedWorldId == 3 && RowOf(pending, 3).Pending && !pending.CanClaim && !pending.CanChooseCrew, "pending");
        Equal(3, pending.PendingWorldId);

        var full = Claims();
        full.TryClaim(KeyHost, 0);
        full.TryClaim(KeyB, 1);
        foreach (int id in new[] { 2, 3, 4, 5 })
            full.TryClaim("guid:" + id.ToString("x32"), id);
        var nothing = HomePicker.Build(Client(KeyA, Info(full)), -1);
        True(nothing.Block == HomePickerBlock.NothingOffered && nothing.SelectedWorldId == -1 && !nothing.CanClaim && nothing.FreeCount == 0, "nothing offered");

        var session = HomePicker.Build(Client("conn:7", Info(Claims())), -1);
        True(session.Block == HomePickerBlock.NoPersistentKey && !session.CanClaim, "session key cannot own a home");
    }

    static void ArrivalMatchesRules()
    {
        var claims = Claims();
        claims.TryClaim(KeyB, 2);
        // 0: start with its crew; 1: founded, crew died; 3: visitors on an unfounded home; 5: no pod.
        var facts = Facts(ceresPod: false, forestDupes: 0, forestFounded: true);
        facts[3] = new HomeWorldFacts(3, SharedUniverseLayout.HomeWorlds[3], "Prehistoric", false, true, 2, false, false);
        var info = UniverseInfo.Build(true, claims, Players(), facts);
        foreach (var home in info.Homes)
        {
            var arrival = StartWorldRules.ArrivalFor(home);
            var decision = HomeClaimRules.Evaluate(true, claims, KeyA, home.WorldId, FactsOf(facts, home.WorldId), randomCrew: true, chosenCrewCount: 0);
            var expected = decision.Outcome == ClaimOutcome.Claimed ? HomeArrival.PrintCrew
                : decision.Outcome == ClaimOutcome.ClaimedExistingColony ? HomeArrival.TakeOverColony
                : HomeArrival.None;
            True(arrival == expected, $"w{home.WorldId}: picker {arrival}, rules {decision.Outcome}");
        }
        Equal(HomeArrival.TakeOverColony, StartWorldRules.ArrivalFor(info.Find(0)!));
        Equal(HomeArrival.PrintCrew, StartWorldRules.ArrivalFor(info.Find(1)!));
        Equal(HomeArrival.PrintCrew, StartWorldRules.ArrivalFor(info.Find(3)!));
        Equal(HomeArrival.None, StartWorldRules.ArrivalFor(info.Find(2)!));
        Equal(HomeArrival.None, StartWorldRules.ArrivalFor(info.Find(5)!));
    }

    static void HostClaimTarget()
    {
        var claims = Claims();
        Equal(0, StartWorldRules.HostClaimTarget(false, Info(claims), KeyHost));
        Equal(-1, StartWorldRules.HostClaimTarget(true, Info(claims), KeyHost)); // dedicated server
        Equal(-1, StartWorldRules.HostClaimTarget(false, Info(claims), "conn:1"));
        Equal(-1, StartWorldRules.HostClaimTarget(false, Info(claims), null));
        Equal(-1, StartWorldRules.HostClaimTarget(false, null, KeyHost));
        Equal(-1, StartWorldRules.HostClaimTarget(false, UniverseInfo.Build(false, claims, null, Facts()), KeyHost));

        var noPod = Facts();
        noPod[0] = new HomeWorldFacts(0, SharedUniverseLayout.HomeWorlds[0], "Terra Moonlet", true, false, 3, true);
        Equal(-1, StartWorldRules.HostClaimTarget(false, UniverseInfo.Build(true, claims, null, noPod), KeyHost));

        var other = Claims();
        other.TryClaim(KeyB, 0);
        Equal(-1, StartWorldRules.HostClaimTarget(false, Info(other), KeyHost)); // start world taken: the host uses the picker

        var hasHome = Claims();
        hasHome.TryClaim(KeyHost, 3);
        Equal(-1, StartWorldRules.HostClaimTarget(false, Info(hasHome), KeyHost));

        claims.TryClaim(KeyHost, 0);
        Equal(-1, StartWorldRules.HostClaimTarget(false, Info(claims), KeyHost)); // idempotent
        Equal(0, StartWorldRules.FindStartWorld(Info(claims))!.WorldId);
        Equal(null, StartWorldRules.FindStartWorld(null));
    }

    static void StartWorldTakeOver()
    {
        var claims = Claims();
        var facts = Facts();
        var first = HomeClaimRules.Evaluate(true, claims, KeyA, 0, FactsOf(facts, 0), randomCrew: false, chosenCrewCount: 3);
        True(first.Outcome == ClaimOutcome.ClaimedExistingColony && first.Commit && !first.SpawnCrew, "first claimer takes the worldgen crew, nothing printed");
        Equal(ClaimResult.Claimed, claims.TryClaim(KeyA, 0));
        Equal(ClaimOutcome.TakenByOther, HomeClaimRules.Evaluate(true, claims, KeyB, 0, FactsOf(facts, 0), true, 0).Outcome);

        var view = HomePicker.Build(Client(KeyB, Info(claims, facts)), 0);
        True(RowOf(view, 0).State == HomeRowState.Taken && RowOf(view, 0).OwnerName == "Alice" && view.SelectedWorldId == 1, "taken start world");

        var died = Facts(startDupes: 0);
        var fresh = Claims();
        Equal(ClaimOutcome.Claimed, HomeClaimRules.Evaluate(true, fresh, KeyB, 0, FactsOf(died, 0), true, 0).Outcome);
        Equal(HomeArrival.PrintCrew, HomePicker.Build(Client(KeyB, Info(fresh, died)), 0).SelectedArrival);
    }

    static void ListenEndToEnd()
    {
        var claims = Claims();
        var players = Players();
        var facts = Facts();
        UniverseInfo HostInfo() => UniverseInfo.Build(true, claims, players, facts);

        int hostTarget = StartWorldRules.HostClaimTarget(false, HostInfo(), KeyHost);
        var hostDecision = HomeClaimRules.Evaluate(true, claims, KeyHost, hostTarget, FactsOf(facts, hostTarget), true, 0);
        Equal(ClaimOutcome.ClaimedExistingColony, hostDecision.Outcome);
        Equal(ClaimResult.Claimed, claims.TryClaim(KeyHost, hostTarget));

        var client = Client(KeyA, HostInfo());
        var view = HomePicker.Build(client, -1);
        True(RowOf(view, 0).State == HomeRowState.Taken && view.SelectedWorldId == 1 && view.CanChooseCrew, "client sees the host's home and picks a fresh one");
        True(client.TryBeginRequest(view.SelectedWorldId, 1, out int requestId, out _), "request sent");

        var decision = HomeClaimRules.Evaluate(true, claims, KeyA, 1, FactsOf(facts, 1), randomCrew: false, chosenCrewCount: 3);
        Equal(ClaimOutcome.Claimed, decision.Outcome);
        Equal(ClaimResult.Claimed, claims.TryClaim(KeyA, 1));
        facts[1] = new HomeWorldFacts(1, SharedUniverseLayout.HomeWorlds[1], "Forest Moonlet", false, true, 3, true, true);
        bool mine = client.OnResult(new ClaimResultData { RequestId = requestId, PlayerKey = KeyA, PlayerName = "Alice", WorldId = 1, Outcome = decision.Outcome, CrewSpawned = 3, Snapshot = HostInfo() });
        True(mine && client.Phase == ClaimClientPhase.HasHome && client.HomeWorldId == 1, "client owns its home");
        False(HomePicker.ShouldReopenAfterResult(mine, decision.Outcome, true));

        var after = HomePicker.Build(client, -1);
        True(after.Block == HomePickerBlock.HasHome && RowOf(after, 1).State == HomeRowState.Yours && RowOf(after, 1).LiveDuplicants == 3 && !after.CanClaim, "has home");
        True(after.SelectedWorldId == 1 && after.HomeWorldId == 1, "own home selected");
    }

    static void AutoOpen()
    {
        True(HomePicker.ShouldAutoOpen(ClaimClientPhase.Choosing, false, false), "first time with no home");
        False(HomePicker.ShouldAutoOpen(ClaimClientPhase.Choosing, true, false)); // the auto-claim test switch drives it
        False(HomePicker.ShouldAutoOpen(ClaimClientPhase.Choosing, false, true));
        foreach (var phase in new[] { ClaimClientPhase.WaitingForInfo, ClaimClientPhase.NotSharedUniverse, ClaimClientPhase.NothingOffered, ClaimClientPhase.Requested, ClaimClientPhase.HasHome })
            False(HomePicker.ShouldAutoOpen(phase, false, false));

        True(HomePicker.ShouldReopenAfterResult(true, ClaimOutcome.TakenByOther, true), "own picker request refused");
        False(HomePicker.ShouldReopenAfterResult(true, ClaimOutcome.Claimed, true));
        False(HomePicker.ShouldReopenAfterResult(true, ClaimOutcome.AlreadyYours, true));
        False(HomePicker.ShouldReopenAfterResult(false, ClaimOutcome.TakenByOther, true));
        False(HomePicker.ShouldReopenAfterResult(true, ClaimOutcome.Expired, false)); // sent by a test command
    }

    // ---- story traits -------------------------------------------------------------------------

    static void StoryParse()
    {
        foreach (string? none in new string?[] { null, "", "  ", "none", "NONE", "off", "false" })
        {
            True(StoryTraitSelection.TryParse(none, out var spec, out _) && spec.Mode == StoryTraitMode.None, $"'{none}' is none");
        }
        True(StoryTraitSelection.TryParse(" Random ", out var random, out _) && random.Mode == StoryTraitMode.Random, "random");
        True(StoryTraitSelection.TryParse("all", out var all, out _) && all.Mode == StoryTraitMode.All, "all");
        True(StoryTraitSelection.TryParse("MegaBrainTank, FossilHunt ,megabraintank", out var list, out _) && list.Mode == StoryTraitMode.List, "list");
        Sequence(new[] { "MegaBrainTank", "FossilHunt" }, list.Ids);
        Equal("MegaBrainTank,FossilHunt", list.ToString());
        Equal("random", random.ToString());

        foreach (string bad in new[] { "Mega Brain", "a,,b", "x;y", "FossilHunt,", string.Join(",", Enumerable.Range(0, 33).Select(i => "S" + i)) })
        {
            True(!StoryTraitSelection.TryParse(bad, out var spec, out string error) && error.Length > 0 && spec.Mode == StoryTraitMode.None, $"'{bad}' rejected");
        }
    }

    static void StoryChoose()
    {
        StoryTraitSelection.TryParse("none", out var none, out _);
        Equal(0, StoryTraitSelection.Choose(none, Stories, 1, out _).Count);
        StoryTraitSelection.TryParse("all", out var all, out _);
        Sequence(Stories, StoryTraitSelection.Choose(all, Stories, 1, out _));
        StoryTraitSelection.TryParse("fossilhunt,Unknown1,FossilHunt", out var list, out _);
        var listed = StoryTraitSelection.Choose(list, Stories, 1, out var unknown);
        Sequence(new[] { "FossilHunt" }, listed);
        Sequence(new[] { "Unknown1" }, unknown);

        StoryTraitSelection.TryParse("random", out var random, out _);
        var pick = StoryTraitSelection.Choose(random, Stories, 424242, out var none2);
        True(pick.Count == StoryTraitSelection.RandomCount && pick.Distinct().Count() == pick.Count && pick.All(Stories.Contains), "five distinct known stories");
        True(pick.Contains(StoryTraitSelection.AlwaysIncludedId), "always includes Hijacked Headquarters");
        Equal(0, none2.Count);
        Sequence(pick, StoryTraitSelection.Choose(random, Stories, 424242, out _));
        var sets = new HashSet<string>();
        for (int seed = 0; seed < 20; seed++)
            sets.Add(string.Join(",", StoryTraitSelection.Choose(random, Stories, seed, out _).OrderBy(s => s)));
        True(sets.Count >= 2, $"different seeds give different picks ({sets.Count})");

        var few = StoryTraitSelection.Choose(random, new[] { "A", "B", "C" }, 7, out _);
        True(few.Count == 3 && few.OrderBy(s => s).SequenceEqual(new[] { "A", "B", "C" }), "fewer stories than five");
        var two = StoryTraitSelection.Choose(random, new[] { "A", "HijackHeadquarters" }, 7, out _);
        True(two.Count == 2 && two.Contains("HijackHeadquarters"), "two stories");
        Equal("none", StoryTraitSelection.Describe(new string[0]));
        Equal("A,B", StoryTraitSelection.Describe(new[] { "A", "B" }));
    }

    static void EmptyAndNames()
    {
        var empty = new UniverseInfo { IsSharedUniverse = true };
        var view = HomePicker.Build(Client(KeyA, empty), -1);
        True(view.Rows.Count == 0 && view.Block == HomePickerBlock.NothingOffered && view.SelectedWorldId == -1, "empty universe");

        var claims = Claims();
        var facts = Facts();
        facts[2] = new HomeWorldFacts(2, SharedUniverseLayout.HomeWorlds[2], "", false, true, 0, false);
        var info = UniverseInfo.Build(true, claims, null, facts);
        Equal("SwampMoonlet", RowOf(HomePicker.Build(Client(KeyA, info), -1), 2).Name);
    }

    // ---- assertions ---------------------------------------------------------------------------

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
}
