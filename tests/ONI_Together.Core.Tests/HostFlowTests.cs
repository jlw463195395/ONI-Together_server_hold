using Shared.Networking;
using Shared.SharedUniverse;

/// <summary>Host dialog (M6): layout variants, option validation, request and settings mapping, environment overrides.</summary>
static class HostFlowTests
{
    const int LobbyMin = 2, LobbyMax = 16;

    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("layout variants: ids, file names, homes and DLC per home count", Variants),
        ("every variant id counts as a shared universe, other clusters do not", VariantIds),
        ("host options: defaults from the saved settings and validation per field", Validation),
        ("host options: request carries variant, seed or random seed, transport and lobby", Request),
        ("host options: dedicated maps to pause-while-empty, play-as-host does not", SettingsMapping),
        ("host options: lobby size suggestion and cycle buttons", Cycles),
        ("environment overrides keep winning over saved settings", EnvironmentOverrides),
        ("new universe request text keeps the harness format", RequestText),
        ("host address detector prefers Tailscale 100.64/10 over LAN and skips virtual/down adapters", AddressDetection),
        ("host options presets: scale, start style, research, schedules and pod mail", PresetOptions),
    };

    static void Variants()
    {
        Sequence(new[] { 2, 3, 4, 5, 6 }, SharedUniverseLayout.SupportedHomeCounts);
        Equal(SharedUniverseLayout.ClusterFileName, SharedUniverseLayout.ClusterFileNameFor(6));
        Equal(SharedUniverseLayout.ClusterId, SharedUniverseLayout.ClusterIdFor(6));
        Equal("clusters/OniTogetherSharedUniverseH3", SharedUniverseLayout.ClusterIdFor(3));
        Equal(SharedUniverseLayout.NameStringKey, SharedUniverseLayout.NameStringKeyFor(6));
        Equal("STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_H4.NAME", SharedUniverseLayout.NameStringKeyFor(4));
        Equal(SharedUniverseLayout.WorldPlacementCount, SharedUniverseLayout.WorldPlacementCountFor(6));
        Equal(12, SharedUniverseLayout.WorldPlacementCountFor(2));
        Sequence(new[] { "expansion1::worlds/TerraMoonlet", "expansion1::worlds/ForestMoonlet" }, SharedUniverseLayout.HomeWorldsFor(2));
        Sequence(new[] { "EXPANSION1_ID" }, SharedUniverseLayout.RequiredDlcIdsFor(2));
        Sequence(new[] { "EXPANSION1_ID" }, SharedUniverseLayout.RequiredDlcIdsFor(3));
        Sequence(new[] { "EXPANSION1_ID", "DLC4_ID" }, SharedUniverseLayout.RequiredDlcIdsFor(4));
        Sequence(new[] { "EXPANSION1_ID", "DLC4_ID", "DLC5_ID" }, SharedUniverseLayout.RequiredDlcIdsFor(5));
        Sequence(SharedUniverseLayout.RequiredDlcIds, SharedUniverseLayout.RequiredDlcIdsFor(6));
        Equal("DLC2_ID", SharedUniverseLayout.DlcIdOfWorld("dlc2::worlds/CeresSpacedOutAsteroid"));
        Equal("EXPANSION1_ID", SharedUniverseLayout.DlcIdOfWorld("expansion1::worlds/IdealLandingSite"));
        foreach (int bad in new[] { 0, 1, 7, 8, -6 })
        {
            False(SharedUniverseLayout.IsSupportedHomeCount(bad));
            Throws(() => SharedUniverseLayout.ClusterIdFor(bad));
        }
    }

    static void VariantIds()
    {
        foreach (int homes in SharedUniverseLayout.SupportedHomeCounts)
        {
            string id = SharedUniverseLayout.ClusterIdFor(homes);
            True(SharedUniverseLayout.IsSharedUniverseCluster(id), id);
            True(SharedUniverseLayout.IsSharedUniverseCluster(id.ToUpperInvariant()), id + " upper case");
            True(SharedUniverseLayout.IsSharedUniverseCluster(" " + id.Replace('/', '\\') + " "), id + " backslash");
            Equal(homes, SharedUniverseLayout.HomeCountOf(id));
        }
        foreach (string? other in new string?[] { null, "", "clusters/OniTogetherSharedUniverseH7", "clusters/OniTogetherSharedUniverseH", "expansion1::clusters/SwampStartCluster", "clusters/OniTogetherSharedUniverse2" })
        {
            False(SharedUniverseLayout.IsSharedUniverseCluster(other));
            Equal(0, SharedUniverseLayout.HomeCountOf(other));
        }
    }

    static void Validation()
    {
        var saved = new ServerModeValues { DedicatedServer = true, PerWorldImmigration = false, StoryTraits = " random ", Homes = 4 };
        var o = HostUniverseOptions.From(saved, "192.168.0.5", 9000, steamAvailable: true);
        Equal(4, o.Homes);
        Equal("random", o.StoryTraits);
        False(o.PerWorldImmigration);
        True(o.Dedicated, "dedicated from saved");
        Equal(HostTransport.Steam, o.Transport);
        Equal("192.168.0.5", o.Ip);
        Equal("9000", o.PortText);
        True(o.TryValidate(LobbyMin, LobbyMax, out var none, out _), "defaults valid");
        Equal(HostProblem.None, none);

        var lan = HostUniverseOptions.From(new ServerModeValues { Homes = 9, StoryTraits = "" }, null, 0, steamAvailable: false);
        Equal(HostTransport.Lan, lan.Transport);
        Equal(SharedUniverseLayout.DefaultHomeCount, lan.Homes);
        Equal("none", lan.StoryTraits);
        Equal("127.0.0.1", lan.Ip);
        Equal("8080", lan.PortText);

        Problem(HostProblem.ColonyName, x => x.ColonyName = "bad/name");
        Problem(HostProblem.ColonyName, x => x.ColonyName = new string('a', NewUniverseRequest.MaxColonyNameLength + 1));
        Problem(HostProblem.Seed, x => x.SeedText = "-1");
        Problem(HostProblem.Seed, x => x.SeedText = "12a");
        Problem(HostProblem.Seed, x => x.SeedText = "2147483648");
        Problem(HostProblem.Homes, x => x.Homes = 7);
        Problem(HostProblem.StoryTraits, x => x.StoryTraits = "Bad Id!");
        Problem(HostProblem.Ip, x => { x.Transport = HostTransport.Lan; x.Ip = " "; });
        Problem(HostProblem.Port, x => { x.Transport = HostTransport.Lan; x.PortText = "70000"; });
        Problem(HostProblem.LobbySize, x => x.LobbySizeText = "1");
        Problem(HostProblem.LobbySize, x => x.LobbySizeText = "17");
        // Steam ignores the LAN fields; blank / Chinese colony names, blank seed and the largest seed are fine.
        Valid(x => { x.Transport = HostTransport.Steam; x.Ip = ""; x.PortText = "x"; });
        Valid(x => x.ColonyName = "我们的 宇宙-1");
        Valid(x => { x.SeedText = " 2147483647 "; x.LobbySizeText = "16"; });
        Valid(x => x.StoryTraits = "MegaBrainTank,FossilHunt");
    }

    static void Request()
    {
        var o = new HostUniverseOptions { ColonyName = " Our Universe ", SeedText = "424244", Homes = 3, Transport = HostTransport.Lan, Ip = " 192.168.0.9 ", PortText = "8090" };
        var r = o.ToRequest(randomSeed: 5, LobbyMin, LobbyMax);
        Equal(424244, r.Seed);
        Equal("clusters/OniTogetherSharedUniverseH3", r.ClusterId);
        Equal("Our Universe", r.ColonyName);
        Equal(HostTransport.Lan, r.Transport);
        Equal("192.168.0.9", r.Ip);
        Equal(8090, r.Port);
        True(r.Interactive, "a host who plays picks the crew");
        Equal(3, r.LobbySize);

        var random = new HostUniverseOptions { Transport = HostTransport.Steam, Dedicated = true };
        var rr = random.ToRequest(randomSeed: 77, LobbyMin, LobbyMax);
        Equal(77, rr.Seed);
        Equal(SharedUniverseLayout.ClusterId, rr.ClusterId);
        True(rr.ColonyName == null, "blank colony name keeps ONI's");
        Equal(HostTransport.Steam, rr.Transport);
        False(rr.Interactive); // a dedicated server embarks with the default crew by itself
        Equal(7, rr.LobbySize);
        Equal(0, new HostUniverseOptions().ToRequest(-3, LobbyMin, LobbyMax).Seed);
        Throws(() => new HostUniverseOptions { SeedText = "x" }.ToRequest(1, LobbyMin, LobbyMax));
    }

    static void SettingsMapping()
    {
        var saved = new ServerModeValues { PauseWhileEmpty = true, ResumeWhenAllReady = false, CommandPipeline = false, StoryTraits = "all" };
        var play = new HostUniverseOptions { Dedicated = false, PerWorldImmigration = false, StoryTraits = "megabraintank, FossilHunt", Homes = 5 }.ApplyTo(saved);
        False(play.DedicatedServer);
        False(play.PauseWhileEmpty);
        False(play.ResumeWhenAllReady); // a listen host keeps its own resume choice
        False(play.PerWorldImmigration);
        False(play.CommandPipeline);    // not a dialog option
        Equal("megabraintank,FossilHunt", play.StoryTraits);
        Equal(5, play.Homes);
        True(saved.PauseWhileEmpty, "the saved values are not changed in place");

        var server = new HostUniverseOptions { Dedicated = true, StoryTraits = "RANDOM" }.ApplyTo(saved);
        True(server.DedicatedServer, "dedicated");
        True(server.PauseWhileEmpty, "dedicated pauses while empty");
        False(server.ResumeWhenAllReady, "all modes stay paused until manual play");
        Equal("random", server.StoryTraits);
        Equal(6, server.Homes);
    }

    static void Cycles()
    {
        Equal(6, HostUniverseOptions.SuggestedLobbySize(6, false, LobbyMin, LobbyMax));
        Equal(7, HostUniverseOptions.SuggestedLobbySize(6, true, LobbyMin, LobbyMax));
        Equal(2, HostUniverseOptions.SuggestedLobbySize(0, false, LobbyMin, LobbyMax));
        Equal(4, HostUniverseOptions.SuggestedLobbySize(6, true, LobbyMin, 4));
        Equal(9, new HostUniverseOptions { Homes = 2, LobbySizeText = "9" }.EffectiveLobbySize(LobbyMin, LobbyMax));
        Equal(3, HostUniverseOptions.NextHomes(2));
        Equal(2, HostUniverseOptions.NextHomes(6));
        Equal(2, HostUniverseOptions.NextHomes(99));
        Equal("random", HostUniverseOptions.NextStoryTraits("none"));
        Equal("all", HostUniverseOptions.NextStoryTraits("random"));
        Equal("none", HostUniverseOptions.NextStoryTraits("all"));
        Equal("none", HostUniverseOptions.NextStoryTraits("MegaBrainTank"));
        Equal("random", HostUniverseOptions.NextStoryTraits("garbage id!"));
        Equal(StoryTraitMode.List, HostUniverseOptions.StoryMode("MegaBrainTank"));
    }

    static void EnvironmentOverrides()
    {
        var saved = new ServerModeValues { DedicatedServer = false, StoryTraits = "none", PerWorldImmigration = true, CommandPipeline = true };
        var plain = ServerModeSettings.Effective(saved, _ => null, out var none);
        Equal(ServerModeOverride.None, none);
        Equal(saved.ToString(), plain.ToString());

        var env = new Dictionary<string, string>
        {
            [ServerModeSettings.ServerEnv] = "1",
            [ServerModeSettings.StoryTraitsEnv] = " all ",
            [ServerModeSettings.PerWorldImmigrationEnv] = "Shared",
            [ServerModeSettings.CommandPipelineEnv] = "off",
        };
        var forced = ServerModeSettings.Effective(saved, k => env.TryGetValue(k, out var v) ? v : null, out var all);
        True(forced.DedicatedServer && forced.PauseWhileEmpty && !forced.ResumeWhenAllReady, "ONI_TOGETHER_SERVER=1 keeps manual resume");
        Equal("all", forced.StoryTraits);
        False(forced.PerWorldImmigration);
        False(forced.CommandPipeline);
        Equal(ServerModeOverride.Server | ServerModeOverride.StoryTraits | ServerModeOverride.PerWorldImmigration | ServerModeOverride.CommandPipeline, all);
        Sequence(new[] { "ONI_TOGETHER_SERVER", "ONI_TOGETHER_STORY_TRAITS", "ONI_TOGETHER_PER_WORLD_IMMIGRATION", "ONI_TOGETHER_COMMAND_PIPELINE" }, ServerModeSettings.OverrideNames(all));
        False(saved.DedicatedServer);

        // Unknown values leave the setting (as before the settings screen); ONI_TOGETHER_SERVER needs exactly "1".
        foreach (string word in new[] { "", "yes", "2", "maybe" })
        {
            Equal(null, ServerModeSettings.ParsePerWorld(word));
            Equal(null, ServerModeSettings.ParseOnOff(word));
        }
        False(ServerModeSettings.ServerForced("true"));
        False(ServerModeSettings.ServerForced(" 1"));
        Equal(true, ServerModeSettings.ParsePerWorld("per-world"));
        Equal(true, ServerModeSettings.ParseOnOff("ON"));
        Equal(false, ServerModeSettings.ParseOnOff("0"));
        // A dialog opened under the variables writes the saved values back, not the variables'.
        var dialog = new HostUniverseOptions { Dedicated = true, StoryTraits = "all", PerWorldImmigration = false, Homes = 3 }.ApplyTo(saved);
        var stored = ServerModeSettings.KeepOverridden(dialog, saved, all);
        False(stored.DedicatedServer);
        False(stored.PauseWhileEmpty);
        Equal("none", stored.StoryTraits);
        True(stored.PerWorldImmigration, "per-world kept");
        True(stored.CommandPipeline, "pipeline kept");
        Equal(3, stored.Homes);
        var free = ServerModeSettings.KeepOverridden(dialog, saved, ServerModeOverride.None);
        True(free.DedicatedServer && free.PauseWhileEmpty, "no override: the dialog's values");
        True(ServerModeSettings.TestOnlyEnv.Contains("ONI_TOGETHER_AUTO"), "test-only list");
        False(ServerModeSettings.TestOnlyEnv.Contains(ServerModeSettings.ServerEnv));
    }

    static void RequestText()
    {
        True(NewUniverseRequest.TryParse("new|424242|127.0.0.1|8090|OTUniverseTest", out var r, out _), "parse");
        Equal("seed=424242 cluster=clusters/OniTogetherSharedUniverse listen=127.0.0.1:8090 colony=OTUniverseTest", r.ToString());
        Equal(HostTransport.Lan, r.Transport);
        False(r.Interactive);
        Equal(0, r.LobbySize);
        True(NewUniverseRequest.TryParse("new|1|||Two|clusters/OniTogetherSharedUniverseH2", out var two, out _), "variant via harness");
        Equal(2, SharedUniverseLayout.HomeCountOf(two.ClusterId));
        var steam = new NewUniverseRequest { Seed = 3, Transport = HostTransport.Steam, Interactive = true, LobbySize = 7 };
        Equal("seed=3 cluster=clusters/OniTogetherSharedUniverse listen=steam colony=(random) interactive lobby=7", steam.ToString());
    }

    static void AddressDetection()
    {
        True(HostAddressDetector.IsTailscaleIpv4("100.64.0.1"), "lower bound");
        True(HostAddressDetector.IsTailscaleIpv4("100.127.255.254"), "upper bound");
        False(HostAddressDetector.IsTailscaleIpv4("100.63.255.255"));
        False(HostAddressDetector.IsTailscaleIpv4("100.128.0.0"));
        False(HostAddressDetector.IsTailscaleIpv4("192.168.0.10"));

        var best = HostAddressDetector.SelectBest(new[]
        {
            new AddressCandidate("127.0.0.1", "Loopback", true, true),
            new AddressCandidate("192.168.0.50", "Ethernet", true, false),
            new AddressCandidate("100.88.12.34", "Tailscale Tunnel", true, false),
            new AddressCandidate("100.90.1.2", "Other", true, false),
        });
        Equal("100.88.12.34", best.Ip);
        Equal(HostAddressKind.Tailscale, best.Kind);

        var lan = HostAddressDetector.SelectBest(new[]
        {
            new AddressCandidate("172.20.0.1", "vEthernet (WSL)", true, false),
            new AddressCandidate("100.88.12.34", "Tailscale (Down)", false, false),
            new AddressCandidate("192.168.1.25", "Wi-Fi", true, false),
        });
        Equal("192.168.1.25", lan.Ip);
        Equal(HostAddressKind.Lan, lan.Kind);

        var fallback = HostAddressDetector.SelectBest(new[]
        {
            new AddressCandidate("169.254.1.5", "APIPA", true, false),
            new AddressCandidate("127.0.0.1", "Loopback", true, true),
        });
        Equal("127.0.0.1", fallback.Ip);
        Equal(HostAddressKind.Loopback, fallback.Kind);
    }

    static void PresetOptions()
    {
        var o = new HostUniverseOptions
        {
            UsePreset = true,
            Scale = UniverseScale.Large,
            StartStyle = UniverseStartStyle.Mixed,
            PerPlayerResearch = false,
            PerPlayerSchedules = false,
            PodMail = true,
            PodMailTransitCycles = 0f,
            Transport = HostTransport.Lan,
            Ip = "100.88.1.2",
            PortText = "8090",
        };
        var req = o.ToRequest(424244, LobbyMin, LobbyMax);
        Equal("clusters/OniTogetherSharedUniverseLargeMixed", req.ClusterId);
        Equal(12, req.LobbySize);
        Equal(8090, req.Port);

        var applied = o.ApplyTo(new ServerModeValues());
        Equal(UniverseScale.Large, applied.Scale);
        Equal(UniverseStartStyle.Mixed, applied.StartStyle);
        False(applied.PerPlayerResearch);
        False(applied.PerPlayerSchedules);
        True(applied.PodMail, "mail on");
        Equal(0f, applied.PodMailTransitCycles);

        Equal(UniverseScale.Large, HostUniverseOptions.NextScale(UniverseScale.Standard));
        Equal(UniverseScale.Standard, HostUniverseOptions.NextScale(UniverseScale.Large));
        Equal(UniverseStartStyle.Classic, HostUniverseOptions.NextStartStyle(UniverseStartStyle.Moonlet));
        Equal(UniverseStartStyle.Mixed, HostUniverseOptions.NextStartStyle(UniverseStartStyle.Classic));
        Equal(UniverseStartStyle.Moonlet, HostUniverseOptions.NextStartStyle(UniverseStartStyle.Mixed));

        bool mailOn = true; float mailCycles = 0.5f;
        HostUniverseOptions.CyclePodMail(ref mailOn, ref mailCycles);
        True(mailOn && mailCycles == 0f, "0.5 -> instant");
        HostUniverseOptions.CyclePodMail(ref mailOn, ref mailCycles);
        True(mailOn && mailCycles == 1f, "instant -> 1.0");
        HostUniverseOptions.CyclePodMail(ref mailOn, ref mailCycles);
        False(mailOn);
        HostUniverseOptions.CyclePodMail(ref mailOn, ref mailCycles);
        True(mailOn && mailCycles == 0.5f, "off -> 0.5");
    }

    // ---- helpers ----------------------------------------------------------------------------------

    static HostUniverseOptions Valid() => new HostUniverseOptions { Transport = HostTransport.Lan };

    static void Problem(HostProblem expected, System.Action<HostUniverseOptions> change)
    {
        var o = Valid();
        change(o);
        False(o.TryValidate(LobbyMin, LobbyMax, out var problem, out string detail));
        Equal(expected, problem);
        True(detail.Length > 0, "detail for " + expected);
    }

    static void Valid(System.Action<HostUniverseOptions> change)
    {
        var o = Valid();
        change(o);
        True(o.TryValidate(LobbyMin, LobbyMax, out var problem, out string detail), $"valid ({problem}: {detail})");
    }

    static void Throws(System.Action body)
    {
        try { body(); }
        catch (Exception) { return; }
        throw new InvalidOperationException("expected an exception");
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
