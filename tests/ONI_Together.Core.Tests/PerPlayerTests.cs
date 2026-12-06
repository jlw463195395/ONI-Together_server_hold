using Shared.SharedUniverse;

/// <summary>M6 per-player research (queues, routing, migration, wire) and per-player schedules (visibility, views, migration).</summary>
static class PerPlayerTests
{
    const string KeyHost = "steam:76561198000000001";
    const string KeyA = "guid:0123456789abcdef0123456789abcdef";
    const string KeyB = "guid:fedcba9876543210fedcba9876543210";

    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("research queue is the target's incomplete prerequisites, lowest tier first", QueueOrder),
        ("research queue skips completed techs and is empty for a finished or unknown target", QueueSkipsComplete),
        ("two players on the same tech share its progress; finishing it advances both queues", SharedTechFinishesBoth),
        ("points go to the station world's owner, else the default owner", Routing),
        ("default owner: listen host, else the earliest-seen home owner, else unowned", DefaultOwner),
        ("migration hands vanilla's queue to the start world's owner", MigrationOwner),
        ("load plan: host migrates old or global saves, client follows the host", ResearchLoadPlans),
        ("per-player research needs a shared universe and the setting", ResearchConfiguredMode),
        ("the start world's claimer inherits the unowned queue", InheritUnowned),
        ("research save data round trip and repair", ResearchSaveRoundTrip),
        ("research snapshot round trip drops bad entries and rejects bad counts", ResearchSnapshotRoundTrip),
        ("schedule visibility: own, shared and holding my duplicants", ScheduleVisibility),
        ("home schedule is the owner's lowest index", HomeSchedule),
        ("schedule view cycles owners then all", ViewCycle),
        ("saved schedule owners align by index, else by name", AlignSaved),
        ("schedule migration: majority owner keeps it, others get copies", ScheduleMigration),
        ("schedule migration keeps existing owners and ignores unclaimed worlds", ScheduleMigrationKeeps),
        ("schedule load plan and configured mode", ScheduleLoadPlans),
        ("schedule ownership snapshot round trip", OwnershipSnapshotRoundTrip),
        ("player defaults: priorities, consumables, proximity, auto-disinfect isolation", PlayerDefaultsIsolation),
        ("player defaults: save data and wire snapshot round trip with version ordering", PlayerDefaultsRoundTripAndVersion),
        ("table owner visibility: own home + unclaimed/outer worlds, hides other homes", TableOwnerVisibilityRules),
    };

    // ---- fixtures -----------------------------------------------------------------------------

    /// <summary>Basic(0) -> Farming(1) -> Ranching(2); Basic -> Power(1) -> Plastics(2, needs Farming too); Space(3) <- Plastics.</summary>
    sealed class Tree : ITechTree
    {
        private readonly Dictionary<string, (int Tier, string[] Pre)> _techs = new Dictionary<string, (int, string[])>
        {
            ["Basic"] = (0, new string[0]),
            ["Farming"] = (1, new[] { "Basic" }),
            ["Power"] = (1, new[] { "Basic" }),
            ["Ranching"] = (2, new[] { "Farming" }),
            ["Plastics"] = (2, new[] { "Power", "Farming" }),
            ["Space"] = (3, new[] { "Plastics" }),
        };
        public readonly HashSet<string> Complete = new HashSet<string>();
        public bool Exists(string id) => _techs.ContainsKey(id);
        public int Tier(string id) => _techs.TryGetValue(id, out var t) ? t.Tier : 0;
        public IReadOnlyList<string> Prerequisites(string id) => _techs.TryGetValue(id, out var t) ? t.Pre : new string[0];
        public bool IsComplete(string id) => Complete.Contains(id);
    }

    // ---- research -----------------------------------------------------------------------------

    static void QueueOrder()
    {
        var tree = new Tree();
        Sequence(new[] { "Basic", "Power", "Farming", "Plastics", "Space" }, ResearchQueues.Build("Space", tree));
        Equal("Basic", ResearchQueues.Active("Space", tree));
        Sequence(new[] { "Basic", "Farming", "Ranching" }, ResearchQueues.Build("Ranching", tree));
    }

    static void QueueSkipsComplete()
    {
        var tree = new Tree();
        tree.Complete.Add("Basic");
        tree.Complete.Add("Power");
        Sequence(new[] { "Farming", "Plastics" }, ResearchQueues.Build("Plastics", tree));
        tree.Complete.Add("Farming");
        tree.Complete.Add("Plastics");
        Equal(0, ResearchQueues.Build("Plastics", tree).Count);
        Equal(0, ResearchQueues.Build("NoSuchTech", tree).Count);
        Equal(0, ResearchQueues.Build(null, tree).Count);
        True(ResearchQueues.Active("Plastics", tree) == null, "finished target has no active tech");
    }

    static void SharedTechFinishesBoth()
    {
        var tree = new Tree();
        var model = new PlayerResearchModel { Mode = ResearchMode.PerPlayer };
        True(model.SetTarget(KeyA, "Ranching"), "A sets");
        True(model.SetTarget(KeyB, "Plastics"), "B sets");
        False(model.SetTarget(KeyB, "Plastics"));
        Equal("Basic", model.Active(KeyA, tree));
        Equal("Basic", model.Active(KeyB, tree));
        Sequence(new[] { KeyB, KeyA }.OrderBy(k => k, StringComparer.Ordinal).ToList(), model.OwnersResearching("Basic", tree));
        tree.Complete.Add("Basic");
        Equal("Farming", model.Active(KeyA, tree));
        Equal("Power", model.Active(KeyB, tree));
        tree.Complete.Add("Farming");
        tree.Complete.Add("Ranching");
        Sequence(new[] { KeyA }, model.PruneCompleted(tree));
        True(model.TargetOf(KeyA) == null, "A's finished target is cleared");
        Equal("Plastics", model.TargetOf(KeyB));
        Sequence(new[] { "Power", "Plastics" }, model.Queue(KeyB, tree));
        True(model.SetTarget(KeyB, null), "clear");
        Equal(0, model.Count);
    }

    static void Routing()
    {
        System.Func<int, string?> owners = id => id == 1 ? KeyA : id == 2 ? KeyB : null;
        Equal(KeyA, ResearchRouting.RouteOwner(1, owners, KeyHost));
        Equal(KeyB, ResearchRouting.RouteOwner(2, owners, KeyHost));
        Equal(KeyHost, ResearchRouting.RouteOwner(7, owners, KeyHost));
        Equal(KeyHost, ResearchRouting.RouteOwner(-1, owners, KeyHost));
        Equal(ResearchRouting.Unowned, ResearchRouting.RouteOwner(7, owners, null));
        Equal(KeyHost, ResearchRouting.RouteOwner(1, null, KeyHost));
    }

    static void DefaultOwner()
    {
        Equal(KeyHost, ResearchRouting.DefaultOwner(false, KeyHost, new[] { KeyA }));
        Equal(KeyA, ResearchRouting.DefaultOwner(true, KeyHost, new[] { KeyA, KeyB }));
        Equal(KeyB, ResearchRouting.DefaultOwner(true, null, new[] { "bogus", KeyB }));
        Equal(ResearchRouting.Unowned, ResearchRouting.DefaultOwner(true, KeyHost, new string[0]));
        Equal(KeyA, ResearchRouting.DefaultOwner(false, "", new[] { KeyA }));
    }

    static void MigrationOwner()
    {
        Equal(KeyA, ResearchRouting.MigrationOwner(true, KeyA, KeyHost));
        Equal(KeyHost, ResearchRouting.MigrationOwner(false, null, KeyHost));
        Equal(ResearchRouting.Unowned, ResearchRouting.MigrationOwner(true, null, KeyHost));
        Equal(KeyB, ResearchRouting.MigrationOwner(false, KeyB, KeyHost));
    }

    static void ResearchLoadPlans()
    {
        var none = ResearchRules.PlanLoad(true, null, ResearchMode.PerPlayer);
        Equal(ResearchMode.PerPlayer, none.Mode);
        True(none.Migrate, "old save migrates");
        var global = new ResearchSaveData { Version = 1, Mode = (int)ResearchMode.Global };
        True(ResearchRules.PlanLoad(true, global, ResearchMode.PerPlayer).Migrate, "global save migrates");
        var per = new ResearchSaveData { Version = 1, Mode = (int)ResearchMode.PerPlayer };
        False(ResearchRules.PlanLoad(true, per, ResearchMode.PerPlayer).Migrate);
        var back = ResearchRules.PlanLoad(true, per, ResearchMode.Global);
        Equal(ResearchMode.Global, back.Mode);
        False(back.Migrate);
        var client = ResearchRules.PlanLoad(false, per, ResearchMode.Global);
        Equal(ResearchMode.PerPlayer, client.Mode);
        False(client.Migrate);
        Equal(ResearchMode.Global, ResearchRules.PlanLoad(false, null, ResearchMode.PerPlayer).Mode);
    }

    static void ResearchConfiguredMode()
    {
        Equal(ResearchMode.PerPlayer, ResearchRules.ConfiguredMode(true, true));
        Equal(ResearchMode.Global, ResearchRules.ConfiguredMode(true, false));
        Equal(ResearchMode.Global, ResearchRules.ConfiguredMode(false, true));
    }

    static void InheritUnowned()
    {
        var model = new PlayerResearchModel();
        True(model.SetTarget(ResearchRouting.Unowned, "Plastics"), "unowned slot");
        True(model.InheritUnowned(KeyA), "A inherits");
        Equal("Plastics", model.TargetOf(KeyA));
        True(model.TargetOf(ResearchRouting.Unowned) == null, "slot emptied");
        model.SetTarget(ResearchRouting.Unowned, "Space");
        False(model.InheritUnowned(KeyA));
        False(model.InheritUnowned("bogus"));
        Equal("Space", model.TargetOf(""));
    }

    static void ResearchSaveRoundTrip()
    {
        var model = new PlayerResearchModel { Mode = ResearchMode.PerPlayer };
        model.SetTarget(KeyA, "Space");
        model.SetTarget(ResearchRouting.Unowned, "Ranching");
        var data = model.Capture();
        Equal(ResearchSaveData.CurrentVersion, data.Version);
        Equal((int)ResearchMode.PerPlayer, data.Mode);
        var copy = new PlayerResearchModel();
        Equal(0, copy.Restore(data).Count);
        Equal("Space", copy.TargetOf(KeyA));
        Equal("Ranching", copy.TargetOf(""));

        var broken = new ResearchSaveData { Version = 1, OwnerKeys = new List<string> { KeyA, "bogus", KeyB }, TargetTechIds = new List<string> { "Space", "Basic" } };
        var warnings = copy.Restore(broken);
        Equal(2, warnings.Count);
        Equal(1, copy.Count);
        Equal(0, copy.Restore(null).Count);
        Equal(0, copy.Count);
    }

    static void ResearchSnapshotRoundTrip()
    {
        var s = new PlayerResearchSnapshot { Version = 7, Mode = ResearchMode.PerPlayer, DefaultOwner = KeyHost };
        s.Entries.Add(new PlayerResearchSnapshot.Entry { OwnerKey = KeyA, OwnerName = "Alice", TargetTechId = "Space" });
        s.Entries.Add(new PlayerResearchSnapshot.Entry { OwnerKey = "", OwnerName = "", TargetTechId = "Basic" });
        s.Points.Add(new PlayerResearchSnapshot.Progress { TechId = "Basic", TypeId = "basic", Points = 12.5f });
        s.Points.Add(new PlayerResearchSnapshot.Progress { TechId = "Power", TypeId = "basic", Points = float.NaN });
        var copy = RoundTrip(s.Write, PlayerResearchSnapshot.Read);
        Equal(7, copy.Version);
        Equal(ResearchMode.PerPlayer, copy.Mode);
        Equal(KeyHost, copy.DefaultOwner);
        Equal(2, copy.Entries.Count);
        Equal("Alice", copy.Entries[0].OwnerName);
        Equal(2, copy.Targets().Count);
        Equal(1, copy.Points.Count);
        True(Math.Abs(copy.Points[0].Points - 12.5f) < 0.001f, "points");

        var bad = new MemoryStream();
        using (var w = new BinaryWriter(bad, System.Text.Encoding.UTF8, true))
        {
            w.Write(PlayerResearchSnapshot.FormatVersion);
            w.Write(1); // Version
            w.Write(1); // Mode
            w.Write(string.Empty);
            w.Write(-3);
        }
        bad.Position = 0;
        Throws(() => PlayerResearchSnapshot.Read(new BinaryReader(bad)));
    }

    // ---- schedules ----------------------------------------------------------------------------

    static void ScheduleVisibility()
    {
        True(ScheduleRules.IsVisible(ScheduleMode.Shared, KeyA, KeyB, false), "shared mode shows all");
        True(ScheduleRules.IsVisible(ScheduleMode.PerPlayer, ScheduleRules.ViewAll, KeyB, false), "all view");
        True(ScheduleRules.IsVisible(ScheduleMode.PerPlayer, KeyA, KeyA, false), "own");
        True(ScheduleRules.IsVisible(ScheduleMode.PerPlayer, KeyA, null, false), "ownerless");
        True(ScheduleRules.IsVisible(ScheduleMode.PerPlayer, KeyA, KeyB, true), "holds my duplicant");
        False(ScheduleRules.IsVisible(ScheduleMode.PerPlayer, KeyA, KeyB, false));
    }

    static void HomeSchedule()
    {
        var owners = new List<string?> { null, KeyB, KeyA, KeyB };
        Equal(1, ScheduleRules.HomeSchedule(owners, KeyB));
        Equal(2, ScheduleRules.HomeSchedule(owners, KeyA));
        Equal(-1, ScheduleRules.HomeSchedule(owners, KeyHost));
        Equal(-1, ScheduleRules.HomeSchedule(owners, null));
    }

    static void ViewCycle()
    {
        var owners = new List<string> { KeyA, KeyB };
        Equal(KeyB, ScheduleRules.NextView(owners, KeyA));
        Equal(ScheduleRules.ViewAll, ScheduleRules.NextView(owners, KeyB));
        Equal(KeyA, ScheduleRules.NextView(owners, ScheduleRules.ViewAll));
        Equal(KeyA, ScheduleRules.NextView(owners, KeyHost));
        Equal(ScheduleRules.ViewAll, ScheduleRules.NextView(new List<string>(), KeyA));
    }

    static void AlignSaved()
    {
        var saved = ScheduleRules.Capture(ScheduleMode.PerPlayer, new List<string?> { KeyA, null, KeyB }, new List<string> { "Day", "Night", "Bob" });
        var same = ScheduleRules.AlignSaved(new List<string> { "Day", "Night", "Bob" }, saved);
        Sequence(new List<string?> { KeyA, null, KeyB }, same);
        var renamedButSameCount = ScheduleRules.AlignSaved(new List<string> { "X", "Y", "Z" }, saved);
        Equal(KeyB, renamedButSameCount[2]);
        var shorter = ScheduleRules.AlignSaved(new List<string> { "Bob", "Day" }, saved);
        Sequence(new List<string?> { KeyB, KeyA }, shorter);
        Equal(2, ScheduleRules.AlignSaved(new List<string> { "a", "b" }, null).Count);
    }

    static void ScheduleMigration()
    {
        var facts = new List<ScheduleFacts>
        {
            new ScheduleFacts { DupeOwners = new List<string?> { KeyA, KeyA, KeyB, null, KeyHost } },
            new ScheduleFacts { DupeOwners = new List<string?>() },
            new ScheduleFacts { DupeOwners = new List<string?> { KeyB, KeyA } },
        };
        var plan = ScheduleRules.PlanMigration(facts);
        Sequence(new List<string?> { KeyA, null, KeyA }, plan.Owners);
        Equal(3, plan.Splits.Count);
        Equal(0, plan.Splits[0].SourceIndex);
        Equal(KeyB, plan.Splits[0].NewOwner);
        Sequence(new[] { 2 }, plan.Splits[0].Dupes);
        Equal(KeyHost, plan.Splits[1].NewOwner);
        Sequence(new[] { 4 }, plan.Splits[1].Dupes);
        Equal(2, plan.Splits[2].SourceIndex);
        Equal(KeyB, plan.Splits[2].NewOwner);
        Sequence(new[] { 0 }, plan.Splits[2].Dupes);
    }

    static void ScheduleMigrationKeeps()
    {
        var facts = new List<ScheduleFacts>
        {
            new ScheduleFacts { Owner = KeyB, DupeOwners = new List<string?> { KeyA, KeyA, KeyB } },
            new ScheduleFacts { DupeOwners = new List<string?> { null, null } },
        };
        var plan = ScheduleRules.PlanMigration(facts);
        Sequence(new List<string?> { KeyB, null }, plan.Owners);
        Equal(1, plan.Splits.Count);
        Equal(KeyA, plan.Splits[0].NewOwner);
        Sequence(new[] { 0, 1 }, plan.Splits[0].Dupes);
        Equal(0, ScheduleRules.PlanMigration(null!).Owners.Count);
    }

    static void ScheduleLoadPlans()
    {
        True(ScheduleRules.PlanLoad(true, null, ScheduleMode.PerPlayer, out var m1), "old save migrates");
        Equal(ScheduleMode.PerPlayer, m1);
        var per = new ScheduleSaveData { Version = 1, Mode = (int)ScheduleMode.PerPlayer };
        False(ScheduleRules.PlanLoad(true, per, ScheduleMode.PerPlayer, out _));
        False(ScheduleRules.PlanLoad(true, per, ScheduleMode.Shared, out var m2));
        Equal(ScheduleMode.Shared, m2);
        False(ScheduleRules.PlanLoad(false, per, ScheduleMode.Shared, out var m3));
        Equal(ScheduleMode.PerPlayer, m3);
        Equal(ScheduleMode.PerPlayer, ScheduleRules.ConfiguredMode(true, true));
        Equal(ScheduleMode.Shared, ScheduleRules.ConfiguredMode(false, true));
    }

    static void OwnershipSnapshotRoundTrip()
    {
        var s = new ScheduleOwnershipSnapshot { Mode = ScheduleMode.PerPlayer, Full = true };
        s.Entries.Add(new ScheduleOwnershipSnapshot.Entry { Index = 0, OwnerKey = KeyA, Name = "Default" });
        s.Entries.Add(new ScheduleOwnershipSnapshot.Entry { Index = 1, OwnerKey = "bogus", Name = "Other" });
        var copy = RoundTrip(s.Write, ScheduleOwnershipSnapshot.Read);
        Equal(ScheduleMode.PerPlayer, copy.Mode);
        True(copy.Full, "full");
        Equal(2, copy.Entries.Count);
        Equal(KeyA, copy.Entries[0].OwnerKey);
        Equal(string.Empty, copy.Entries[1].OwnerKey);
        True(copy.Describe().Contains("#1 Other=shared"), copy.Describe());
    }

    // ---- player defaults & table visibility ---------------------------------------------------

    static void PlayerDefaultsIsolation()
    {
        var model = new PlayerDefaultsModel();
        True(model.SetPersonalPriority(KeyA, "Dig", 5), "A sets Dig=5");
        True(model.SetPersonalPriority(KeyA, "Build", 0), "A sets Build=0");
        False(model.SetPersonalPriority(KeyA, "Dig", 5));
        Equal(5, model.GetPersonalPriority(KeyA, "Dig"));
        Equal(3, model.GetPersonalPriority(KeyB, "Dig")); // B stays clean default

        True(model.SetConsumablePermitted(KeyA, "MushBar", false), "A forbids MushBar");
        True(model.IsConsumableForbidden(KeyA, "MushBar"), "A forbidden");
        False(model.IsConsumableForbidden(KeyB, "MushBar")); // B stays permitted
        True(model.SetConsumablePermitted(KeyA, "MushBar", true), "A re-permits MushBar");
        False(model.IsConsumableForbidden(KeyA, "MushBar"));

        True(model.SetAdvancedPersonalPriorities(KeyA, true), "A enables proximity");
        True(model.GetAdvancedPersonalPriorities(KeyA), "A proximity true");
        False(model.GetAdvancedPersonalPriorities(KeyB));

        True(model.SetAutoDisinfect(KeyA, false, 25000), "A sets auto-disinfect");
        model.GetAutoDisinfect(KeyA, out bool aEn, out int aGerms);
        model.GetAutoDisinfect(KeyB, out bool bEn, out int bGerms);
        False(aEn);
        Equal(25000, aGerms);
        True(bEn, "B default auto-disinfect on");
        Equal(PlayerDefaultsEntry.DefaultMinGermCount, bGerms);

        // Client optimistic update does not bump authoritative version.
        int vBefore = model.Version;
        True(model.SetPersonalPriority(KeyB, "Cook", 4, bumpVersion: false), "optimistic update");
        Equal(vBefore, model.Version);

        // ResetPersonalPriorities bumps version ONLY when at least one priority actually changes.
        var defaultMap = new Dictionary<string, int> { ["Dig"] = 3, ["Build"] = 3 };
        int vResetBefore = model.Version;
        True(model.ResetPersonalPriorities(KeyA, defaultMap), "A resets non-default priorities");
        Equal(vResetBefore + 1, model.Version);
        Equal(3, model.GetPersonalPriority(KeyA, "Dig"));
        False(model.ResetPersonalPriorities(KeyA, defaultMap));
        Equal(vResetBefore + 1, model.Version); // No-op reset must NOT bump version
        True(model.ResetPersonalPriorities(KeyHost, defaultMap), "Host initializes defaults");
        Equal(vResetBefore + 2, model.Version);
        False(model.ResetPersonalPriorities(KeyHost, defaultMap));
        Equal(vResetBefore + 2, model.Version);
    }

    static void PlayerDefaultsRoundTripAndVersion()
    {
        var host = new PlayerDefaultsModel();
        host.SetPersonalPriority(KeyHost, "Dig", 5);
        host.SetConsumablePermitted(KeyHost, "RawEgg", false);
        host.SetAdvancedPersonalPriorities(KeyHost, true);
        host.SetAutoDisinfect(KeyHost, false, 50000);
        host.SetPersonalPriority(KeyA, "Research", 4);

        // Save/restore round trip.
        var saved = host.Capture();
        Equal(PlayerDefaultsSaveData.CurrentVersion, saved.Version);
        var restored = new PlayerDefaultsModel();
        restored.Restore(saved);
        Equal(5, restored.GetPersonalPriority(KeyHost, "Dig"));
        True(restored.IsConsumableForbidden(KeyHost, "RawEgg"), "restored forbidden");
        True(restored.GetAdvancedPersonalPriorities(KeyHost), "restored proximity");
        restored.GetAutoDisinfect(KeyHost, out bool en, out int germs);
        False(en);
        Equal(50000, germs);
        Equal(4, restored.GetPersonalPriority(KeyA, "Research"));

        // Wire snapshot round trip + monotonic version rejection.
        var snapNew = host.BuildSnapshot();
        var copyNew = RoundTrip(snapNew.Write, PlayerDefaultsSnapshot.Read);
        var client = new PlayerDefaultsModel();
        True(client.ApplySnapshot(copyNew), "apply newer snapshot");
        Equal(5, client.GetPersonalPriority(KeyHost, "Dig"));

        var staleSnap = new PlayerDefaultsSnapshot { Version = snapNew.Version - 1 };
        False(client.ApplySnapshot(staleSnap));
        Equal(5, client.GetPersonalPriority(KeyHost, "Dig"));
    }

    static void TableOwnerVisibilityRules()
    {
        True(TableOwnerVisibility.IsWorldVisible(false, KeyA, KeyB), "shared mode shows all");
        True(TableOwnerVisibility.IsWorldVisible(true, ScheduleRules.ViewAll, KeyB), "all view shows all");
        True(TableOwnerVisibility.IsWorldVisible(true, KeyA, KeyA), "own home visible");
        True(TableOwnerVisibility.IsWorldVisible(true, KeyA, null), "unclaimed outer world/rocket visible");
        True(TableOwnerVisibility.IsWorldVisible(true, KeyA, string.Empty), "empty owner visible");
        False(TableOwnerVisibility.IsWorldVisible(true, KeyA, KeyB));
        False(TableOwnerVisibility.IsMinionVisible(true, KeyA, KeyB));
        True(TableOwnerVisibility.IsMinionVisible(true, KeyA, null), "outer world minion visible");
    }

    // ---- helpers ------------------------------------------------------------------------------

    static T RoundTrip<T>(System.Action<BinaryWriter> write, System.Func<BinaryReader, T> read)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
            write(w);
        ms.Position = 0;
        return read(new BinaryReader(ms));
    }

    static void Throws(System.Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new InvalidOperationException("expected InvalidDataException");
    }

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
