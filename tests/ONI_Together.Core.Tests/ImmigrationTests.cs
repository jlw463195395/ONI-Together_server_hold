using Shared.SharedUniverse;

/// <summary>Per-world printing pods: schedule, ticking and halting, ending, participation, save data, load plan, world resolution.</summary>
static class ImmigrationTests
{
    const string KeyHost = "steam:76561198000000001";
    const string KeyA = "guid:0123456789abcdef0123456789abcdef";
    const string KeyB = "guid:fedcba9876543210fedcba9876543210";

    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("print schedule clamps the print count and repairs a broken table", ScheduleClamps),
        ("tracked homes are the claimable homes with a printing pod", TrackedHomes),
        ("claimed homes and a listen server's start world take part", Participation),
        ("a home runs only while it takes part and its own pod works", Running),
        ("tick counts down running homes and opens printables at zero", TickCountsDown),
        ("tick ignores zero, negative and NaN steps", TickIgnoresBadSteps),
        ("ending one home consumes only its printables and starts its next interval", EndOneWorld),
        ("each home follows its own print count", IndependentSchedules),
        ("track keeps a tracked home, restart gives a fresh first interval", TrackAndRestart),
        ("an unclaimed home stays halted, then runs from its claim", HaltedUntilClaimed),
        ("a broken pod halts only its own home", PodHaltsOwnWorld),
        ("client copies host values into tracked homes only", ClientCopies),
        ("save data round trip keeps every home and the mode", SaveRoundTrip),
        ("restore repairs or drops malformed entries", RestoreRepairs),
        ("no saved data restores nothing and reads as shared", RestoreNothing),
        ("host load plan migrates vanilla's timer from an old or shared-mode save", HostLoadPlan),
        ("client load plan follows the host's save and never migrates", ClientLoadPlan),
        ("per-world mode needs a shared universe and the setting", ConfiguredMode),
        ("reads use the scoped pod, else the active tracked world, else the start world", ResolveWorld),
        ("only a claim that printed a crew restarts the timer", RestartsOnClaim),
        ("printables notification: owner and viewers only, everyone offline", NotificationRule),
        ("listen server end to end: two homes print independently and survive a save", ListenEndToEnd),
        ("dedicated server: the start world halts until someone claims it", DedicatedStartWorld),
    };

    // ---- fixtures -----------------------------------------------------------------------------

    static ImmigrationSchedule Schedule() => new ImmigrationSchedule(new[] { 100f, 200f, 300f }, new[] { 1, 1, 2 });

    static HomeWorldClaims Claims() => new HomeWorldClaims(new[] { 0, 1, 2, 3, 4, 5 });

    static WorldImmigrationModel Model(params int[] worlds)
    {
        var model = new WorldImmigrationModel { Mode = ImmigrationMode.PerWorld };
        foreach (int id in worlds)
            model.Track(id, Schedule());
        return model;
    }

    static System.Func<int, bool> RunningWhen(HomeWorldClaims claims, int start, bool dedicated, System.Func<int, bool>? podWorks = null)
    {
        return id => ImmigrationRules.IsRunning(ImmigrationRules.Participates(id, claims, start, dedicated), podWorks?.Invoke(id) ?? true);
    }

    static WorldPrintState At(WorldImmigrationModel model, int id) => model.Find(id) ?? throw new InvalidOperationException($"w{id} not tracked");

    // ---- schedule and participation -------------------------------------------------------------

    static void ScheduleClamps()
    {
        var s = Schedule();
        Equal(3, s.Count);
        Near(100f, s.InitialInterval);
        Near(100f, s.IntervalFor(-1));
        Near(300f, s.IntervalFor(2));
        Near(300f, s.IntervalFor(99));
        Equal(2, s.PrintsFor(5));
        Equal(1, s.PrintsFor(-3));

        var empty = new ImmigrationSchedule(null, new int[0]);
        Near(ImmigrationSchedule.FallbackInterval, empty.InitialInterval);
        Equal(1, empty.PrintsFor(0));

        var broken = new ImmigrationSchedule(new[] { float.NaN, -5f, 0f, float.PositiveInfinity }, null);
        Near(ImmigrationSchedule.FallbackInterval, broken.IntervalFor(0));
        Near(ImmigrationSchedule.FallbackInterval, broken.IntervalFor(1));
        Near(0f, broken.IntervalFor(2));
        Near(ImmigrationSchedule.FallbackInterval, broken.IntervalFor(3));
        Equal("600,600,0,600", broken.Describe());

        var shorter = new ImmigrationSchedule(new[] { 10f, 20f, 30f }, new[] { 4 });
        Equal(4, shorter.PrintsFor(2));
    }

    static void TrackedHomes()
    {
        Sequence(new[] { 0, 1, 3 }, ImmigrationRules.TrackedHomes(new[] { 3, 1, 0, 2, -1, 1 }, id => id != 2));
        Equal(0, ImmigrationRules.TrackedHomes(null, _ => true).Count);
    }

    static void Participation()
    {
        var claims = Claims();
        claims.TryClaim(KeyA, 2);
        claims.TryClaim(KeyB, 0);
        True(ImmigrationRules.Participates(2, claims, 0, false), "claimed home");
        True(ImmigrationRules.Participates(0, claims, 0, true), "claimed start world on a dedicated server");
        False(ImmigrationRules.Participates(3, claims, 0, false));
        False(ImmigrationRules.Participates(-1, claims, -1, false));

        var free = Claims();
        True(ImmigrationRules.Participates(0, free, 0, false), "listen server: start world is the host's home");
        False(ImmigrationRules.Participates(0, free, 0, true));
        True(ImmigrationRules.Participates(0, null, 0, false), "no claims yet: start world on a listen server");
        False(ImmigrationRules.Participates(1, null, 0, false));
    }

    static void Running()
    {
        True(ImmigrationRules.IsRunning(true, true), "takes part, pod works");
        False(ImmigrationRules.IsRunning(true, false));
        False(ImmigrationRules.IsRunning(false, true));
        False(ImmigrationRules.IsRunning(false, false));
    }

    // ---- ticking ------------------------------------------------------------------------------

    static void TickCountsDown()
    {
        var model = Model(0, 1, 2);
        model.SetTimeRemaining(2, 0.5f);
        var ready = new List<int>();
        model.Tick(0.2f, id => id != 1, ready);
        Near(99.8f, At(model, 0).TimeRemaining);
        Near(100f, At(model, 1).TimeRemaining);
        Near(0.3f, At(model, 2).TimeRemaining);
        Equal(0, ready.Count);

        model.Tick(0.4f, id => id != 1, ready);
        Near(0f, At(model, 2).TimeRemaining);
        True(At(model, 2).Available, "printables at zero");
        Sequence(new[] { 2 }, ready);

        ready.Clear();
        model.Tick(0.2f, _ => true, ready);
        Near(0f, At(model, 2).TimeRemaining);
        Equal(0, ready.Count);
        False(model.IsAvailable(0));
        True(model.IsAvailable(2), "stays available until ended");
    }

    static void TickIgnoresBadSteps()
    {
        var model = Model(0);
        model.Tick(0f, _ => true);
        model.Tick(-5f, _ => true);
        model.Tick(float.NaN, _ => true);
        Near(100f, At(model, 0).TimeRemaining);
    }

    // ---- ending -------------------------------------------------------------------------------

    static void EndOneWorld()
    {
        var model = Model(0, 1);
        model.SetTimeRemaining(0, 0f);
        model.SetTimeRemaining(1, 0f);
        model.Tick(0.2f, _ => true);
        True(model.IsAvailable(0) && model.IsAvailable(1), "both available");

        True(model.End(0, Schedule(), out int prints), "end w0");
        Equal(1, prints);
        False(model.IsAvailable(0));
        Equal(1, At(model, 0).SpawnIdx);
        Near(200f, At(model, 0).TimeRemaining);
        True(model.IsAvailable(1), "w1 keeps its printables");
        Equal(0, At(model, 1).SpawnIdx);

        model.End(0, Schedule(), out prints);
        Equal(2, prints);
        model.End(0, Schedule(), out _);
        Equal(3, At(model, 0).SpawnIdx);
        Near(300f, At(model, 0).TimeRemaining);

        False(model.End(7, Schedule(), out prints));
        Equal(1, prints);
    }

    static void IndependentSchedules()
    {
        var model = Model(0, 1);
        model.End(0, Schedule(), out _);
        model.End(0, Schedule(), out _);
        Near(300f, model.TotalWaitTime(0, Schedule()));
        Near(100f, model.TotalWaitTime(1, Schedule()));
        Near(100f, model.TotalWaitTime(9, Schedule()));
        Near(100f, model.TimeRemaining(9, Schedule()));
        False(model.IsAvailable(9));
    }

    static void TrackAndRestart()
    {
        var model = Model(4);
        model.End(4, Schedule(), out _);
        False(model.Track(4, Schedule()));
        Equal(1, At(model, 4).SpawnIdx);
        False(model.Track(-1, Schedule()));

        model.SetAvailable(4, true);
        True(model.Restart(4, Schedule()), "restart");
        Equal(0, At(model, 4).SpawnIdx);
        Near(100f, At(model, 4).TimeRemaining);
        False(model.IsAvailable(4));

        True(model.Restart(2, Schedule()), "restart tracks a new home");
        Sequence(new[] { 2, 4 }, model.Worlds.Select(w => w.WorldId).ToList());
    }

    static void HaltedUntilClaimed()
    {
        var claims = Claims();
        var model = Model(0, 3);
        var running = RunningWhen(claims, 0, false);
        for (int i = 0; i < 50; i++)
            model.Tick(1f, running);
        Near(50f, At(model, 0).TimeRemaining);
        Near(100f, At(model, 3).TimeRemaining);

        claims.TryClaim(KeyA, 3);
        model.Restart(3, Schedule());
        model.Tick(1f, running);
        Near(99f, At(model, 3).TimeRemaining);
    }

    static void PodHaltsOwnWorld()
    {
        var claims = Claims();
        claims.TryClaim(KeyA, 1);
        var model = Model(0, 1);
        model.Tick(10f, RunningWhen(claims, 0, false, id => id != 1));
        Near(90f, At(model, 0).TimeRemaining);
        Near(100f, At(model, 1).TimeRemaining);
    }

    static void ClientCopies()
    {
        var model = Model(0);
        False(model.SetTimeRemaining(5, 3f));
        False(model.SetAvailable(5, true));
        False(model.SetSpawnIdx(5, 2));
        True(model.SetTimeRemaining(0, 42f) && model.SetAvailable(0, true) && model.SetSpawnIdx(0, 2), "tracked");
        Near(42f, At(model, 0).TimeRemaining);
        True(At(model, 0).Available, "available");
        Equal(2, At(model, 0).SpawnIdx);
        model.SetTimeRemaining(0, float.PositiveInfinity);
        Near(ImmigrationSchedule.FallbackInterval, At(model, 0).TimeRemaining);
        model.SetTimeRemaining(0, -3f);
        Near(0f, At(model, 0).TimeRemaining);
        False(model.SetTimeRemaining(0, float.NaN));
        model.SetSpawnIdx(0, -4);
        Equal(0, At(model, 0).SpawnIdx);
    }

    // ---- save data ----------------------------------------------------------------------------

    static void SaveRoundTrip()
    {
        var model = Model(5, 0, 2);
        model.SetTimeRemaining(5, 12.5f);
        model.End(2, Schedule(), out _);
        model.SetTimeRemaining(0, 0f);
        model.SetAvailable(0, true);

        var data = model.Capture();
        Equal(ImmigrationSaveData.CurrentVersion, data.Version);
        Equal((int)ImmigrationMode.PerWorld, data.Mode);
        Sequence(new[] { 0, 2, 5 }, data.WorldIds);
        Sequence(new[] { 0 }, data.AvailableWorldIds);

        var copy = new WorldImmigrationModel();
        Equal(0, copy.Restore(data).Count);
        Equal(ImmigrationMode.PerWorld, copy.Mode);
        Equal(3, copy.Count);
        foreach (var world in model.Worlds)
        {
            var restored = At(copy, world.WorldId);
            Near(world.TimeRemaining, restored.TimeRemaining);
            Equal(world.Available, restored.Available);
            Equal(world.SpawnIdx, restored.SpawnIdx);
        }
    }

    static void RestoreRepairs()
    {
        var data = new ImmigrationSaveData
        {
            Version = ImmigrationSaveData.CurrentVersion + 1,
            Mode = 7,
            WorldIds = new List<int> { 0, -2, 0, 3, 4, 5, 6 },
            TimeRemaining = new List<float> { 10f, 1f, 2f, float.NaN, 40f, 50f },
            SpawnIdx = new List<int> { 1, 0, 0, 0, -3, 2 },
            AvailableWorldIds = new List<int> { 5, 9 },
        };
        var model = new WorldImmigrationModel();
        var warnings = model.Restore(data);
        // newer version, unknown mode, lengths, -2, repeated 0, NaN time of 3, raised print count of 4, untracked 9
        Equal(8, warnings.Count);
        Equal(ImmigrationMode.Shared, model.Mode);
        Sequence(new[] { 0, 4, 5 }, model.Worlds.Select(w => w.WorldId).ToList());
        Equal(0, At(model, 4).SpawnIdx);
        Near(10f, At(model, 0).TimeRemaining);
        True(At(model, 5).Available, "w5 available");
        False(At(model, 0).Available);
    }

    static void RestoreNothing()
    {
        var model = Model(0);
        Equal(0, model.Restore(null).Count);
        Equal(0, model.Count);
        Equal(ImmigrationMode.Shared, model.Mode);

        var model2 = Model(1);
        Equal(0, model2.Restore(new ImmigrationSaveData { Mode = 1, WorldIds = new List<int> { 1 } }).Count);
        Equal(0, model2.Count);
        Equal(ImmigrationMode.Shared, model2.Mode);
    }

    // ---- load plan, mode, resolution ------------------------------------------------------------

    static ImmigrationSaveData Saved(ImmigrationMode mode) => new ImmigrationSaveData { Version = ImmigrationSaveData.CurrentVersion, Mode = (int)mode };

    static void HostLoadPlan()
    {
        var oldSave = ImmigrationRules.PlanLoad(true, null, ImmigrationMode.PerWorld);
        Equal(ImmigrationMode.PerWorld, oldSave.Mode);
        True(oldSave.MigrateStartWorld, "old save: start world takes the global timer");
        True(ImmigrationRules.PlanLoad(true, new ImmigrationSaveData(), ImmigrationMode.PerWorld).MigrateStartWorld, "version 0");
        True(ImmigrationRules.PlanLoad(true, Saved(ImmigrationMode.Shared), ImmigrationMode.PerWorld).MigrateStartWorld, "ran shared since");
        False(ImmigrationRules.PlanLoad(true, Saved(ImmigrationMode.PerWorld), ImmigrationMode.PerWorld).MigrateStartWorld);

        var off = ImmigrationRules.PlanLoad(true, Saved(ImmigrationMode.PerWorld), ImmigrationMode.Shared);
        Equal(ImmigrationMode.Shared, off.Mode);
        False(off.MigrateStartWorld);
    }

    static void ClientLoadPlan()
    {
        var plan = ImmigrationRules.PlanLoad(false, Saved(ImmigrationMode.PerWorld), ImmigrationMode.Shared);
        Equal(ImmigrationMode.PerWorld, plan.Mode);
        False(plan.MigrateStartWorld);
        Equal(ImmigrationMode.Shared, ImmigrationRules.PlanLoad(false, Saved(ImmigrationMode.Shared), ImmigrationMode.PerWorld).Mode);
        Equal(ImmigrationMode.Shared, ImmigrationRules.PlanLoad(false, null, ImmigrationMode.PerWorld).Mode);
        False(ImmigrationRules.PlanLoad(false, null, ImmigrationMode.PerWorld).MigrateStartWorld);
    }

    static void ConfiguredMode()
    {
        Equal(ImmigrationMode.PerWorld, ImmigrationRules.ConfiguredMode(true, true));
        Equal(ImmigrationMode.Shared, ImmigrationRules.ConfiguredMode(true, false));
        Equal(ImmigrationMode.Shared, ImmigrationRules.ConfiguredMode(false, true));
    }

    static void ResolveWorld()
    {
        Equal(3, ImmigrationRules.ResolveWorld(3, 1, true, 0));
        Equal(3, ImmigrationRules.ResolveWorld(3, -1, false, 0));
        Equal(1, ImmigrationRules.ResolveWorld(-1, 1, true, 0));
        Equal(0, ImmigrationRules.ResolveWorld(-1, 7, false, 0));
        Equal(0, ImmigrationRules.ResolveWorld(-1, -1, false, 0));
    }

    static void RestartsOnClaim()
    {
        True(ImmigrationRules.RestartsOnClaim(ClaimOutcome.Claimed, 3), "fresh crew");
        False(ImmigrationRules.RestartsOnClaim(ClaimOutcome.Claimed, 0));
        False(ImmigrationRules.RestartsOnClaim(ClaimOutcome.ClaimedExistingColony, 0));
        False(ImmigrationRules.RestartsOnClaim(ClaimOutcome.AlreadyYours, 0));
    }

    static void NotificationRule()
    {
        // Owner decision: in a session only the home's owner and players viewing that world get the notification.
        True(ImmigrationRules.NotifiesLocalPlayer(podWorld: 1, localHome: 1, activeWorld: 0, inSession: true), "owner elsewhere");
        True(ImmigrationRules.NotifiesLocalPlayer(podWorld: 1, localHome: 0, activeWorld: 1, inSession: true), "viewer");
        True(ImmigrationRules.NotifiesLocalPlayer(podWorld: 1, localHome: -1, activeWorld: 1, inSession: true), "homeless viewer");
        False(ImmigrationRules.NotifiesLocalPlayer(podWorld: 1, localHome: 0, activeWorld: 0, inSession: true));
        False(ImmigrationRules.NotifiesLocalPlayer(podWorld: 2, localHome: -1, activeWorld: 0, inSession: true));
        // One player (offline) operates every pod; an unknown pod world falls back to vanilla.
        True(ImmigrationRules.NotifiesLocalPlayer(podWorld: 1, localHome: 0, activeWorld: 0, inSession: false), "offline");
        True(ImmigrationRules.NotifiesLocalPlayer(podWorld: -1, localHome: 0, activeWorld: 0, inSession: true), "unknown world");
    }

    // ---- end to end ---------------------------------------------------------------------------

    static void ListenEndToEnd()
    {
        const int start = 0;
        var schedule = Schedule();
        var claims = Claims();
        claims.TryClaim(KeyHost, start);

        // Old save: vanilla's global timer had 30 s left after two prints; the plan moves it to the start world.
        var model = new WorldImmigrationModel();
        var plan = ImmigrationRules.PlanLoad(true, null, ImmigrationRules.ConfiguredMode(true, true));
        model.Restore(null);
        model.Mode = plan.Mode;
        if (plan.MigrateStartWorld)
            model.Set(start, 30f, false, 2);
        foreach (int id in ImmigrationRules.TrackedHomes(claims.GetClaimableWorlds(), _ => true))
            model.Track(id, schedule);
        Equal(6, model.Count);
        Equal(2, At(model, start).SpawnIdx);

        // A client claims w2 and gets a crew: fresh timer from the claim.
        Equal(ClaimResult.Claimed, claims.TryClaim(KeyA, 2));
        if (ImmigrationRules.RestartsOnClaim(ClaimOutcome.Claimed, 3))
            model.Restart(2, schedule);

        var running = RunningWhen(claims, start, false);
        var ready = new List<int>();
        for (int i = 0; i < 600; i++)
            model.Tick(0.2f, running, ready);
        Sequence(new[] { 0, 2 }, ready);
        foreach (int idle in new[] { 1, 3, 4, 5 })
        {
            False(model.IsAvailable(idle));
            Near(100f, At(model, idle).TimeRemaining);
        }

        // The client prints at w2; the host's printables at w0 stay.
        model.End(2, schedule, out _);
        True(model.IsAvailable(start), "start world still available");
        False(model.IsAvailable(2));
        Near(200f, At(model, 2).TimeRemaining);

        var reloaded = new WorldImmigrationModel();
        reloaded.Restore(model.Capture());
        var again = ImmigrationRules.PlanLoad(true, model.Capture(), ImmigrationMode.PerWorld);
        False(again.MigrateStartWorld);
        True(reloaded.IsAvailable(start), "saved printables");
        Equal(1, At(reloaded, 2).SpawnIdx);
        Equal(2, At(reloaded, start).SpawnIdx);
    }

    static void DedicatedStartWorld()
    {
        const int start = 0;
        var claims = Claims();
        var model = Model(0, 1);
        var running = RunningWhen(claims, start, true);
        model.Tick(60f, running);
        Near(100f, At(model, start).TimeRemaining);

        // The first player takes over the start world (no new crew): its timer continues from where it halted.
        claims.TryClaim(KeyB, start);
        if (ImmigrationRules.RestartsOnClaim(ClaimOutcome.ClaimedExistingColony, 0))
            model.Restart(start, Schedule());
        model.Tick(60f, running);
        Near(40f, At(model, start).TimeRemaining);
        Near(100f, At(model, 1).TimeRemaining);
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

    static void Near(float expected, float actual)
    {
        if (Math.Abs(expected - actual) > 0.001f)
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    static void Sequence<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual)
    {
        if (!expected.SequenceEqual(actual))
            throw new InvalidOperationException($"expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
    }
}
