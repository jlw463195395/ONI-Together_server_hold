using System.Text.RegularExpressions;
using Shared.OxySync;
using Shared.SharedUniverse;

/// <summary>Interest-group ids, player keys/registry, home claims, universe save data and the cluster YAML.</summary>
static class SharedUniverseTests
{
    const string KeyA = "guid:0123456789abcdef0123456789abcdef";
    const string KeyB = "guid:fedcba9876543210fedcba9876543210";
    const string KeyC = "steam:76561198000000001";

    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("chunk ids round-trip for every chunk of sampled worlds", ChunkIdsRoundTrip),
        ("chunk ids round-trip for every world", ChunkIdsRoundTripAllWorlds),
        ("chunk ids are unique on a 1850x306 grid with 16 worlds", ChunkIdsUniqueOnUniverseGrid),
        ("old formula collided where the new one does not", OldFormulaCollided),
        ("chunk ids are positive, tagged and never broadcast", ChunkIdsTagged),
        ("out-of-range chunk parts are rejected or clamped", ChunkIdsRange),
        ("rect collects overlapping chunks once, clipped", ChunkRectCollects),
        ("empty or inverted rect collects nothing", ChunkRectEmpty),
        ("a cell is in the rect's chunks exactly when CollectRect has its chunk", ChunkOverlapsRectMatchesCollect),
        ("group descriptions", ChunkDescribe),
        ("steam and guid keys normalize and persist", KeysNormalize),
        ("malformed keys are rejected", KeysRejectMalformed),
        ("connection keys are session-only", KeysConnectionSessionOnly),
        ("registry binds a new player", RegistryBindsNew),
        ("reconnect on a new LAN id keeps the key and name", RegistryReconnectKeepsKey),
        ("second handshake on one connection refreshes", RegistryRefresh),
        ("key on a new connection drops the stale binding", RegistryMoved),
        ("recycled connection id displaces the old key", RegistryDisplaced),
        ("session end keeps players remembered", RegistryUnbindAll),
        ("names are sanitized with fallbacks", RegistryNames),
        ("forget refuses online players", RegistryForget),
        ("malformed key is rejected by the registry", RegistryRejects),
        ("claim succeeds once per player", ClaimOnce),
        ("claim rejects taken, unknown and second homes", ClaimRejects),
        ("session-only keys cannot claim", ClaimNeedsPersistentKey),
        ("release frees the world for others", ClaimRelease),
        ("transfer moves a home to a player without one", ClaimTransfer),
        ("admin release frees any world", ClaimAdminRelease),
        ("claim import drops invalid entries", ClaimImport),
        ("universe save data round-trips", SaveRoundTrip),
        ("restore tolerates ragged lists and bad keys", SaveRestoreTolerant),
        ("capture skips session-only players, keeps orphan claims", SaveCaptureFilters),
        ("claimable update keeps claims that still fit", SaveClaimableUpdate),
        ("layout matches home worlds and cluster ids", LayoutMatching),
        ("cluster yaml agrees with SharedUniverseLayout", LayoutYamlConsistent),
        ("scale and start-style preset yamls agree with SharedUniverseLayout", PresetYamlsConsistent),
    };

    // ---- interest-group ids -------------------------------------------------------------------

    static void ChunkIdsRoundTrip()
    {
        foreach (int world in new[] { 0, 1, 2, 127, 128, 254, 255 })
            for (int cy = 0; cy < InterestGroupIds.MaxChunksPerAxis; cy++)
                for (int cx = 0; cx < InterestGroupIds.MaxChunksPerAxis; cx++)
                {
                    True(InterestGroupIds.TryPack(world, cx, cy, out int id), "pack");
                    True(InterestGroupIds.TryUnpack(id, out int w, out int x, out int y), "unpack");
                    if (w != world || x != cx || y != cy)
                        throw new InvalidOperationException($"round trip ({world},{cx},{cy}) -> ({w},{x},{y})");
                }
    }

    static void ChunkIdsRoundTripAllWorlds()
    {
        var seen = new HashSet<int>();
        for (int world = 0; world <= InterestGroupIds.MaxWorldId; world++)
            foreach (int c in new[] { 0, 1, 511, 512, 1022, 1023 })
                foreach (int d in new[] { 0, 1023 })
                {
                    True(InterestGroupIds.TryPack(world, c, d, out int a), "pack a");
                    True(InterestGroupIds.TryPack(world, d, c, out int b), "pack b");
                    True(InterestGroupIds.TryUnpack(a, out int w, out int x, out int y) && w == world && x == c && y == d, "unpack a");
                    seen.Add(a);
                    seen.Add(b);
                }
        // 256 worlds x 6 x 2 ordered pairs each way; (c, d) == (d, c) only for c in {0, 1023} matching d.
        Equal(256 * (6 * 2 * 2 - 4), seen.Count);
    }

    static void ChunkIdsUniqueOnUniverseGrid()
    {
        // Planned universe: BestFit packs 16 worlds into roughly 1850 x 306 cells.
        var seen = new HashSet<int>();
        int chunksX = (1850 + 15) / 16, chunksY = (306 + 15) / 16;
        for (int world = 0; world < 16; world++)
            for (int cy = 0; cy < chunksY; cy++)
                for (int cx = 0; cx < chunksX; cx++)
                    True(seen.Add(InterestGroupIds.ForCell(world, cx * 16 + 3, cy * 16 + 7, 16)), $"duplicate at w{world} {cx},{cy}");
        Equal(16 * chunksX * chunksY, seen.Count);
    }

    static void OldFormulaCollided()
    {
        static int Old(int world, int cx, int cy) => (world + 1) * 10000 + cy * 100 + cx;
        // Cell x=1600 (chunk 100) on row 0 hit the same id as chunk (0, 1): the reason for the change.
        Equal(Old(0, 100, 0), Old(0, 0, 1));
        True(InterestGroupIds.ForCell(0, 1600, 0, 16) != InterestGroupIds.ForCell(0, 0, 16, 16), "new ids differ");
        // Old ids of world 0 spilled into world 1 at chunk row 100 (y = 1600 cells).
        Equal(Old(0, 0, 100), Old(1, 0, 0));
        True(InterestGroupIds.ForCell(0, 0, 1600, 16) != InterestGroupIds.ForCell(1, 0, 0, 16), "new world ids differ");
    }

    static void ChunkIdsTagged()
    {
        foreach (int world in new[] { 0, 255 })
            foreach (int c in new[] { 0, 1023 })
            {
                True(InterestGroupIds.TryPack(world, c, c, out int id), "pack");
                True(id > 0 && id != InterestGroupIds.Broadcast, "positive");
                True(id >= InterestGroupIds.ChunkTag, "tag bit");
                True(InterestGroupIds.IsChunkGroup(id), "is chunk");
            }
        True(InterestGroupIds.TryPack(0, 0, 0, out int zero) && zero == InterestGroupIds.ChunkTag, "origin is the tag alone");
    }

    static void ChunkIdsRange()
    {
        False(InterestGroupIds.TryPack(-1, 0, 0, out int bad1));
        Equal(InterestGroupIds.Broadcast, bad1);
        False(InterestGroupIds.TryPack(256, 0, 0, out _));
        False(InterestGroupIds.TryPack(0, 1024, 0, out _));
        False(InterestGroupIds.TryPack(0, 0, -1, out _));
        True(InterestGroupIds.TryPack(3, 1023, 0, out int edge), "edge");
        Equal(edge, InterestGroupIds.PackClamped(3, 5000, -7));
        Equal(0, InterestGroupIds.ChunkOf(-15, 16));
        Equal(0, InterestGroupIds.ChunkOf(15, 16));
        Equal(1, InterestGroupIds.ChunkOf(16, 16));
        Equal(0, InterestGroupIds.ChunkOf(100, 0));
    }

    static void ChunkRectCollects()
    {
        var ids = new List<int>();
        InterestGroupIds.CollectRect(2, 10, 20, 40, 33, 16, ids); // x chunks 0..2, y chunks 1..2
        Equal(6, ids.Count);
        Equal(6, new HashSet<int>(ids).Count);
        foreach (int id in ids)
        {
            True(InterestGroupIds.TryUnpack(id, out int w, out int cx, out int cy), "unpack");
            True(w == 2 && cx >= 0 && cx <= 2 && cy >= 1 && cy <= 2, $"chunk {cx},{cy}");
        }

        ids.Clear();
        InterestGroupIds.CollectRect(0, -100, -100, 20, 20, 16, ids); // clipped to chunks 0..1
        Equal(4, ids.Count);
    }

    static void ChunkRectEmpty()
    {
        var ids = new List<int>();
        InterestGroupIds.CollectRect(0, 50, 50, 50, 80, 16, ids);
        InterestGroupIds.CollectRect(0, 50, 50, 80, 40, 16, ids);
        InterestGroupIds.CollectRect(300, 0, 0, 16, 16, 16, ids);
        Equal(0, ids.Count);
    }

    // Play test 1: the host subscribes a client to the chunks its camera rect overlaps, but the client asked for a position
    // resync of every stale entity up to two chunks beyond its view; entities there never get updates, so each was
    // re-requested every 2 s for good. The client now asks only inside the subscribed chunks (ChunkOverlapsRect).
    static void ChunkOverlapsRectMatchesCollect()
    {
        var rects = new[] { (10, 20, 40, 33), (0, 0, 16, 16), (17, 5, 18, 6), (100, 40, 357, 200), (5, 5, 5, 9) };
        foreach (var (x0, y0, x1, y1) in rects)
        {
            var ids = new HashSet<int>();
            InterestGroupIds.CollectRect(3, x0, y0, x1, y1, 16, ids);
            for (int y = 0; y < 260; y += 3)
                for (int x = 0; x < 420; x += 3)
                {
                    bool expected = ids.Contains(InterestGroupIds.ForCell(3, x, y, 16));
                    if (InterestGroupIds.ChunkOverlapsRect(x, y, x0, y0, x1, y1, 16) != expected)
                        throw new System.Exception($"rect {x0},{y0}-{x1},{y1} cell {x},{y}: expected {expected}");
                }
        }
        // A 2-chunk ring around the view rect [100, 357) x [40, 200) is outside: chunks 6..22 x 2..12 only.
        True(!InterestGroupIds.ChunkOverlapsRect(100 - 17, 120, 100, 40, 357, 200, 16), "left ring");
        True(!InterestGroupIds.ChunkOverlapsRect(357 + 20, 120, 100, 40, 357, 200, 16), "right ring");
        True(!InterestGroupIds.ChunkOverlapsRect(200, 200 + 10, 100, 40, 357, 200, 16), "top ring");
        True(InterestGroupIds.ChunkOverlapsRect(96, 120, 100, 40, 357, 200, 16), "same chunk as the left edge");
        True(InterestGroupIds.ChunkOverlapsRect(367, 199, 100, 40, 357, 200, 16), "same chunk as the right edge");
    }

    static void ChunkDescribe()
    {
        Equal("-1 (broadcast)", InterestGroupIds.Describe(-1));
        Equal("custom 7", InterestGroupIds.Describe(7));
        Equal("custom 10101", InterestGroupIds.Describe(10101)); // an old-formula id is not a chunk id
        True(InterestGroupIds.TryPack(4, 12, 34, out int id), "pack");
        Equal("w4 chunk 12,34", InterestGroupIds.Describe(id));
    }

    // ---- player keys --------------------------------------------------------------------------

    static void KeysNormalize()
    {
        Equal("steam:76561198000000001", PlayerKey.FromSteamId(76561198000000001UL));
        True(PlayerKey.TryNormalize("  STEAM:76561198000000001 ", out string? steam) && steam == KeyC, "steam normalize");
        True(PlayerKey.TryNormalize("GUID:0123456789ABCDEF0123456789ABCDEF\n", out string? guid) && guid == KeyA, "guid normalize");
        string fresh = PlayerKey.NewGuidKey();
        True(PlayerKey.IsValid(fresh) && PlayerKey.IsPersistent(fresh), "new guid key");
        True(fresh != PlayerKey.NewGuidKey(), "guid keys differ");
        True(PlayerKey.TryGetSteamId(KeyC, out ulong id) && id == 76561198000000001UL, "steam id");
        False(PlayerKey.TryGetSteamId(KeyA, out _));
        Equal("guid:01234567...", PlayerKey.Abbreviate(KeyA));
    }

    static void KeysRejectMalformed()
    {
        foreach (string? bad in new[] { null, "", "   ", "steam:", "steam:0", "steam:-5", "steam:0123", "steam:12a",
                     "steam:123456789012345678901", "guid:1234", "guid:" + new string('0', 32), "guid:" + new string('g', 32),
                     "player:1", "76561198000000001", "guid:0123456789abcdef0123456789abcdef0" })
        {
            False(PlayerKey.TryNormalize(bad, out _));
            False(PlayerKey.IsValid(bad));
        }
        False(PlayerKey.IsValid(" " + KeyA)); // valid only in normalized form
        Throws(() => PlayerKey.FromSteamId(0));
        Throws(() => PlayerKey.FromGuid(Guid.Empty));
    }

    static void KeysConnectionSessionOnly()
    {
        string conn = PlayerKey.ForConnection(3);
        Equal("conn:3", conn);
        True(PlayerKey.IsValid(conn), "valid");
        False(PlayerKey.IsPersistent(conn));
    }

    // ---- registry -----------------------------------------------------------------------------

    static void RegistryBindsNew()
    {
        var r = new PlayerRegistry();
        var result = r.Bind(KeyA, 2, "Alice");
        Equal(BindOutcome.NewPlayer, result.Outcome);
        True(r.TryGetKey(2, out string? key) && key == KeyA, "key by connection");
        True(r.TryGetConnection(KeyA, out ulong conn) && conn == 2, "connection by key");
        True(r.TryGetPlayer(KeyA, out PlayerInfo? p) && p.DisplayName == "Alice" && p.IsOnline, "record");
        Equal(1, r.Count);
        Equal(1, r.OnlineCount);
    }

    static void RegistryReconnectKeepsKey()
    {
        var r = new PlayerRegistry();
        r.Bind(KeyA, 2, "Alice");
        True(r.Unbind(2, out string? gone) && gone == KeyA, "unbind");
        False(r.TryGetConnection(KeyA, out _));
        True(r.TryGetPlayer(KeyA, out PlayerInfo? offline) && !offline.IsOnline && offline.DisplayName == "Alice", "remembered offline");

        var again = r.Bind(KeyA, 3, ""); // LAN reconnect: new peer id, name not resent
        Equal(BindOutcome.Reconnected, again.Outcome);
        True(r.TryGetConnection(KeyA, out ulong conn) && conn == 3, "new connection");
        False(r.TryGetKey(2, out _));
        True(r.TryGetPlayer(KeyA, out PlayerInfo? p) && p.DisplayName == "Alice", "name kept");
        Equal(1, r.Count);
    }

    static void RegistryRefresh()
    {
        var r = new PlayerRegistry();
        r.Bind(KeyA, 2, "Alice");
        Equal(BindOutcome.Refreshed, r.Bind(KeyA, 2, "Alice2").Outcome);
        True(r.TryGetPlayer(KeyA, out PlayerInfo? p) && p.DisplayName == "Alice2", "renamed");
        Equal(1, r.OnlineCount);
    }

    static void RegistryMoved()
    {
        var r = new PlayerRegistry();
        r.Bind(KeyA, 2, "Alice");
        var moved = r.Bind(KeyA, 5, "Alice");
        Equal(BindOutcome.Moved, moved.Outcome);
        Equal(2UL, moved.PreviousConnectionId ?? 0);
        False(r.TryGetKey(2, out _));
        False(r.Unbind(2, out _)); // late disconnect of the stale connection changes nothing
        True(r.TryGetConnection(KeyA, out ulong conn) && conn == 5, "still online on 5");
    }

    static void RegistryDisplaced()
    {
        var r = new PlayerRegistry();
        r.Bind(KeyA, 2, "Alice");
        var result = r.Bind(KeyB, 2, "Bob"); // Alice's disconnect was missed and peer id 2 was recycled
        Equal(BindOutcome.NewPlayer, result.Outcome);
        Equal(KeyA, result.DisplacedKey);
        True(r.TryGetPlayer(KeyA, out PlayerInfo? alice) && !alice.IsOnline, "alice offline");
        True(r.TryGetKey(2, out string? key) && key == KeyB, "bob on 2");
        Equal(1, r.OnlineCount);
    }

    static void RegistryUnbindAll()
    {
        var r = new PlayerRegistry();
        r.Bind(KeyA, 2, "Alice");
        r.Bind(KeyC, 76561198000000001UL, "Carol");
        r.UnbindAll();
        Equal(0, r.OnlineCount);
        Equal(2, r.Count);
        var list = r.Snapshot();
        Equal(KeyA, list[0].Key); // first-seen order
        Equal(KeyC, list[1].Key);
    }

    static void RegistryNames()
    {
        Equal("Bob", PlayerRegistry.SanitizeName("  Bo\u0007b \n", null));
        Equal("Old", PlayerRegistry.SanitizeName("   ", "Old"));
        Equal(PlayerRegistry.DefaultDisplayName, PlayerRegistry.SanitizeName(null, null));
        Equal(PlayerRegistry.MaxDisplayNameLength, PlayerRegistry.SanitizeName(new string('x', 200), null).Length);
        string emoji = new string('a', PlayerRegistry.MaxDisplayNameLength - 1) + "\U0001F600";
        Equal(PlayerRegistry.MaxDisplayNameLength - 1, PlayerRegistry.SanitizeName(emoji, null).Length); // no split surrogate
    }

    static void RegistryForget()
    {
        var r = new PlayerRegistry();
        r.Bind(KeyA, 2, "Alice");
        False(r.Forget(KeyA));
        r.Unbind(2, out _);
        True(r.Forget(KeyA), "forget offline");
        Equal(0, r.Count);
    }

    static void RegistryRejects()
    {
        var r = new PlayerRegistry();
        var result = r.Bind("nonsense", 2, "X");
        Equal(BindOutcome.Rejected, result.Outcome);
        False(result.Accepted);
        Equal(0, r.Count);
        False(r.Remember("steam:0", "X"));
    }

    // ---- home claims --------------------------------------------------------------------------

    static HomeWorldClaims NewClaims() => new HomeWorldClaims(new[] { 0, 3, 5 });

    static void ClaimOnce()
    {
        var c = NewClaims();
        Equal(ClaimResult.Claimed, c.TryClaim(KeyA, 3));
        Equal(ClaimResult.AlreadyYours, c.TryClaim(KeyA, 3));
        True(c.TryGetHome(KeyA, out int home) && home == 3, "home");
        True(c.TryGetOwner(3, out string? owner) && owner == KeyA, "owner");
        Sequence(new[] { 0, 5 }, c.GetUnclaimedWorlds());
        Equal(1, c.ClaimedCount);
    }

    static void ClaimRejects()
    {
        var c = NewClaims();
        c.TryClaim(KeyA, 3);
        Equal(ClaimResult.TakenByOther, c.TryClaim(KeyB, 3));
        Equal(ClaimResult.NotClaimable, c.TryClaim(KeyB, 4));
        Equal(ClaimResult.AlreadyHasHome, c.TryClaim(KeyA, 5));
        Equal(ClaimResult.InvalidPlayer, c.TryClaim("x", 5));
        Equal(ClaimResult.Claimed, c.TryClaim(KeyB, 5));
        Equal(ClaimResult.NotClaimable, new HomeWorldClaims(new[] { -1 }).TryClaim(KeyA, -1));
    }

    static void ClaimNeedsPersistentKey()
    {
        var c = NewClaims();
        Equal(ClaimResult.InvalidPlayer, c.TryClaim(PlayerKey.ForConnection(2), 0));
        Equal(TransferResult.InvalidPlayer, c.Transfer(KeyA, PlayerKey.ForConnection(2)));
    }

    static void ClaimRelease()
    {
        var c = NewClaims();
        c.TryClaim(KeyA, 3);
        True(c.Release(KeyA, out int released) && released == 3, "release");
        // A miss reports -1, not 0 (world 0 is the start world; the "universe" harness line printed home=0).
        False(c.TryGetHome(KeyA, out int none));
        Equal(-1, none);
        False(c.Release(KeyA, out int notReleased));
        Equal(-1, notReleased);
        False(c.TryGetHome(KeyB, out int never));
        Equal(-1, never);
        Equal(ClaimResult.Claimed, c.TryClaim(KeyB, 3));
        Equal(ClaimResult.Claimed, c.TryClaim(KeyA, 0));
    }

    static void ClaimTransfer()
    {
        var c = NewClaims();
        c.TryClaim(KeyA, 3);
        c.TryClaim(KeyB, 5);
        Equal(TransferResult.TargetHasHome, c.Transfer(KeyA, KeyB));
        Equal(TransferResult.SamePlayer, c.Transfer(KeyA, KeyA));
        Equal(TransferResult.NoHome, c.Transfer(KeyC, "guid:00000000000000000000000000000001"));
        Equal(TransferResult.Transferred, c.Transfer(KeyA, KeyC));
        False(c.TryGetHome(KeyA, out _));
        True(c.TryGetHome(KeyC, out int home) && home == 3, "moved home");
        True(c.TryGetOwner(3, out string? owner) && owner == KeyC, "new owner");
        Equal(2, c.ClaimedCount);
    }

    static void ClaimAdminRelease()
    {
        var c = NewClaims();
        c.TryClaim(KeyA, 5);
        True(c.ReleaseWorld(5, out string? prev) && prev == KeyA, "admin release");
        False(c.ReleaseWorld(5, out _));
        False(c.TryGetHome(KeyA, out _));
        Equal(ClaimResult.Claimed, c.TryClaim(KeyA, 0));
    }

    static void ClaimImport()
    {
        var c = NewClaims();
        var rejected = c.Import(new[]
        {
            new KeyValuePair<string, int>(KeyA, 3),
            new KeyValuePair<string, int>(KeyB, 3),  // taken
            new KeyValuePair<string, int>(KeyA, 5),  // second home
            new KeyValuePair<string, int>(KeyC, 9),  // not claimable
            new KeyValuePair<string, int>("bad", 0), // malformed
            new KeyValuePair<string, int>(KeyA, 3),  // duplicate of the first: fine
        });
        Equal(4, rejected.Count);
        Equal(1, c.ClaimedCount);
    }

    // ---- universe save data -------------------------------------------------------------------

    static void SaveRoundTrip()
    {
        var state = new UniverseState();
        state.SetClaimableWorlds(new[] { 0, 3, 5 });
        state.Players.Bind(KeyA, 2, "Alice");
        state.Players.Bind(KeyC, 76561198000000001UL, "Carol");
        state.Claims.TryClaim(KeyA, 3);

        var data = state.Capture();
        Sequence(new[] { KeyA, KeyC }, data.PlayerKeys);
        Sequence(new[] { "Alice", "Carol" }, data.PlayerNames);
        Sequence(new[] { 3, -1 }, data.HomeWorldIds);
        Sequence(new[] { 0, 3, 5 }, data.ClaimableWorldIds);
        True(data.ClaimableResolved, "resolved");

        var loaded = new UniverseState();
        Equal(0, loaded.Restore(data).Count);
        Equal(2, loaded.Players.Count);
        Equal(0, loaded.Players.OnlineCount); // connections never persist
        True(loaded.Claims.TryGetHome(KeyA, out int home) && home == 3, "home restored");
        True(loaded.ClaimableResolved, "resolved restored");
        Sequence(new[] { 0, 5 }, loaded.Claims.GetUnclaimedWorlds());
        True(loaded.Players.TryGetPlayer(KeyC, out PlayerInfo? carol) && carol.DisplayName == "Carol", "name restored");
    }

    static void SaveRestoreTolerant()
    {
        var data = new UniverseSaveData
        {
            Version = UniverseSaveData.CurrentVersion + 1,
            PlayerKeys = new List<string> { KeyA, "junk", KeyB, KeyC },
            PlayerNames = new List<string> { "Alice" },
            HomeWorldIds = new List<int> { 3, 0, 3 },
            ClaimableWorldIds = new List<int> { 0, 3 },
            ClaimableResolved = true,
        };
        var state = new UniverseState();
        var warnings = state.Restore(data);
        True(warnings.Count >= 4, $"warnings: {string.Join(" | ", warnings)}"); // version, lengths, junk key, B's taken claim
        Equal(3, state.Players.Count);
        True(state.Claims.TryGetHome(KeyA, out int home) && home == 3, "first claim wins");
        False(state.Claims.TryGetHome(KeyB, out _));
        True(state.Players.TryGetPlayer(KeyB, out PlayerInfo? b) && b.DisplayName == PlayerRegistry.DefaultDisplayName, "default name");

        var empty = new UniverseState();
        Equal(0, empty.Restore(new UniverseSaveData()).Count);
        Equal(0, empty.Restore(null!).Count);
        False(empty.ClaimableResolved);
    }

    static void SaveCaptureFilters()
    {
        var state = new UniverseState();
        state.SetClaimableWorlds(new[] { 1, 2 });
        state.Players.Bind(PlayerKey.ForConnection(9), 9, "Legacy");
        state.Claims.TryClaim(KeyB, 2); // owner never handshaked (e.g. forgotten)
        var data = state.Capture();
        Sequence(new[] { KeyB }, data.PlayerKeys);
        Sequence(new[] { 2 }, data.HomeWorldIds);
        Sequence(new[] { PlayerRegistry.DefaultDisplayName }, data.PlayerNames);
    }

    static void SaveClaimableUpdate()
    {
        var state = new UniverseState();
        False(state.ClaimableResolved);
        state.SetClaimableWorlds(new[] { 0, 3, 5 });
        state.Claims.TryClaim(KeyA, 3);
        state.Claims.TryClaim(KeyB, 5);
        var dropped = state.SetClaimableWorlds(new[] { 0, 3 });
        Equal(1, dropped.Count);
        True(state.Claims.TryGetHome(KeyA, out int home) && home == 3, "kept");
        False(state.Claims.TryGetHome(KeyB, out _));
    }

    // ---- layout ---------------------------------------------------------------------------------

    static void LayoutMatching()
    {
        True(SharedUniverseLayout.IsSharedUniverseCluster("clusters/OniTogetherSharedUniverse"), "id");
        True(SharedUniverseLayout.IsSharedUniverseCluster(" clusters\\oniTogetherSharedUniverse"), "id normalized");
        False(SharedUniverseLayout.IsSharedUniverseCluster("expansion1::clusters/SandstoneStartCluster"));
        False(SharedUniverseLayout.IsSharedUniverseCluster(null));
        True(SharedUniverseLayout.IsHomeWorld("dlc2::worlds/CeresSpacedOutAsteroid"), "home");
        False(SharedUniverseLayout.IsHomeWorld("expansion1::worlds/IdealLandingSite"));
        False(SharedUniverseLayout.IsHomeWorld("worlds/TerraMoonlet")); // scope matters
        var ids = SharedUniverseLayout.SelectClaimableWorlds(new[]
        {
            new KeyValuePair<int, string>(4, "expansion1::worlds/ForestMoonlet"),
            new KeyValuePair<int, string>(0, "expansion1::worlds/TerraMoonlet"),
            new KeyValuePair<int, string>(1, "expansion1::worlds/IdealLandingSite"),
            new KeyValuePair<int, string>(-1, "expansion1::worlds/SwampMoonlet"),
        });
        Sequence(new[] { 0, 4 }, ids);
        Equal(6, SharedUniverseLayout.HomeWorlds.Count);
    }

    /// <summary>Every shipped variant (2-6 homes; tools/worldgen/gen_shared_universe_layouts.py writes them).</summary>
    static void LayoutYamlConsistent()
    {
        foreach (int homes in SharedUniverseLayout.SupportedHomeCounts)
        {
            try { CheckLayoutYaml(homes); }
            catch (Exception ex) { throw new InvalidOperationException($"{SharedUniverseLayout.ClusterFileNameFor(homes)}.yaml: {ex.Message}", ex); }
        }
    }

    static void CheckLayoutYaml(int homes)
    {
        string path = FindRepoFile(Path.Combine("ONI_Together", "ModAssets", "worldgen", "clusters", SharedUniverseLayout.ClusterFileNameFor(homes) + ".yaml"));
        string[] lines = File.ReadAllLines(path);
        var expectedHomes = SharedUniverseLayout.HomeWorldsFor(homes);

        string Scalar(string key)
        {
            foreach (string line in lines)
            {
                var m = Regex.Match(line, "^" + Regex.Escape(key) + @":\s*(.*?)\s*(#.*)?$");
                if (m.Success) return m.Groups[1].Value;
            }
            throw new InvalidOperationException($"missing top-level '{key}'");
        }

        Equal(SharedUniverseLayout.NameStringKeyFor(homes), Scalar("name"));
        Equal(SharedUniverseLayout.DescriptionStringKeyFor(homes), Scalar("description"));
        string dlcs = Scalar("requiredDlcIds");
        Equal("[" + string.Join(", ", SharedUniverseLayout.RequiredDlcIdsFor(homes)) + "]", dlcs);
        int startIndex = int.Parse(Scalar("startWorldIndex"));
        int numRings = int.Parse(Scalar("numRings"));

        // Parse worldPlacements: "- world: X" opens a placement; locationType/min/max belong to it.
        var worlds = new List<(string World, string Location, int Min, int Max)>();
        bool inPlacements = false;
        string? world = null, location = null;
        int min = -1, max = -1;
        void Flush()
        {
            if (world != null) worlds.Add((world, location ?? "Cluster", min, max));
            world = null; location = null; min = max = -1;
        }
        foreach (string raw in lines)
        {
            string line = Regex.Replace(raw, @"\s+#.*$", "");
            if (line.StartsWith("worldPlacements:")) { inPlacements = true; continue; }
            if (inPlacements && line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith("-") && !line.StartsWith("#"))
            {
                Flush();
                inPlacements = false;
            }
            if (!inPlacements) continue;
            var w = Regex.Match(line, @"^- world:\s*(\S+)");
            if (w.Success) { Flush(); world = w.Groups[1].Value; continue; }
            var lt = Regex.Match(line, @"^\s+locationType:\s*(\S+)");
            if (lt.Success) location = lt.Groups[1].Value;
            var mn = Regex.Match(line, @"^\s+min:\s*(\d+)");
            if (mn.Success) min = int.Parse(mn.Groups[1].Value);
            var mx = Regex.Match(line, @"^\s+max:\s*(\d+)");
            if (mx.Success) max = int.Parse(mx.Groups[1].Value);
        }
        Flush();

        Equal(SharedUniverseLayout.WorldPlacementCountFor(homes), worlds.Count);
        if (homes == SharedUniverseLayout.DefaultHomeCount)
            Equal(SharedUniverseLayout.WorldPlacementCount, worlds.Count);
        Equal(worlds.Count, worlds.Select(p => p.World).Distinct().Count());
        Sequence(expectedHomes.ToArray(), worlds.Where(p => SharedUniverseLayout.IsHomeWorld(p.World)).Select(p => p.World).ToList());
        Equal(SharedUniverseLayout.HomeWorlds[0], worlds[startIndex].World);
        // Every world's DLC is required (homes only add their own pack; shared worlds are all Spaced Out).
        foreach (var p in worlds)
            True(dlcs.Contains(SharedUniverseLayout.DlcIdOfWorld(p.World)), $"{p.World} needs {SharedUniverseLayout.DlcIdOfWorld(p.World)}");
        // DLC POIs (biome ore fields of the packs) only when that pack is required.
        foreach (string raw in lines)
        {
            var poi = Regex.Match(raw, @"^\s+- (HarvestableSpacePOI_DLC(\d)\w+)");
            if (poi.Success)
                True(dlcs.Contains("DLC" + poi.Groups[2].Value + "_ID"), $"{poi.Groups[1].Value} without DLC{poi.Groups[2].Value}_ID");
        }
        Equal(homes, SharedUniverseLayout.HomeCountOf(SharedUniverseLayout.ClusterIdFor(homes)));
        True(Scalar("coordinatePrefix").Length > 0, "coordinatePrefix");
        Equal(1, worlds.Count(p => p.Location == "StartWorld"));
        Equal("StartWorld", worlds[startIndex].Location);
        True(worlds[startIndex].Min == 0 && worlds[startIndex].Max == 0, "start world at ring 0");
        foreach (var p in worlds)
            True(p.Min >= 0 && p.Min <= p.Max && p.Max < numRings, $"{p.World} rings {p.Min}-{p.Max} within numRings {numRings}");
        // 188: layout v1's OilyMoonlet (unused by every vanilla cluster) failed worldgen on every seed that reached it.
        foreach (var p in worlds)
            False(SharedUniverseLayout.UnusedVanillaWorlds.Contains(p.World));
    }

    static void PresetYamlsConsistent()
    {
        foreach (var (scale, style) in SharedUniverseLayout.AllPresets)
        {
            string clusterId = SharedUniverseLayout.ClusterIdFor(scale, style);
            True(SharedUniverseLayout.IsSharedUniverseCluster(clusterId), clusterId);
            True(SharedUniverseLayout.TryParsePreset(clusterId, out var parsedScale, out var parsedStyle), clusterId);
            Equal(scale, parsedScale);
            Equal(style, parsedStyle);
            Equal(SharedUniverseLayout.HomeCountFor(scale), SharedUniverseLayout.HomeCountOf(clusterId));

            string path = FindRepoFile(Path.Combine("ONI_Together", "ModAssets", "worldgen", "clusters", SharedUniverseLayout.ClusterFileNameFor(scale, style) + ".yaml"));
            string[] lines = File.ReadAllLines(path);
            var expectedHomes = SharedUniverseLayout.HomeWorldsFor(scale, style);

            string Scalar(string key)
            {
                foreach (string line in lines)
                {
                    var m = Regex.Match(line, "^" + Regex.Escape(key) + @":\s*(.*?)\s*(#.*)?$");
                    if (m.Success) return m.Groups[1].Value;
                }
                throw new InvalidOperationException($"{clusterId}: missing top-level '{key}'");
            }

            Equal(SharedUniverseLayout.NameStringKeyFor(scale, style), Scalar("name"));
            Equal(SharedUniverseLayout.DescriptionStringKeyFor(scale, style), Scalar("description"));
            string dlcs = Scalar("requiredDlcIds");
            Equal("[" + string.Join(", ", SharedUniverseLayout.RequiredDlcIdsFor(scale, style)) + "]", dlcs);
            int startIndex = int.Parse(Scalar("startWorldIndex"));
            int numRings = int.Parse(Scalar("numRings"));

            var worlds = new List<(string World, string Location, int Min, int Max)>();
            bool inPlacements = false;
            string? world = null, location = null;
            int min = -1, max = -1;
            void Flush()
            {
                if (world != null) worlds.Add((world, location ?? "Cluster", min, max));
                world = null; location = null; min = max = -1;
            }
            foreach (string raw in lines)
            {
                string line = Regex.Replace(raw, @"\s+#.*$", "");
                if (line.StartsWith("worldPlacements:")) { inPlacements = true; continue; }
                if (inPlacements && line.Length > 0 && !char.IsWhiteSpace(line[0]) && !line.StartsWith("-") && !line.StartsWith("#"))
                {
                    Flush();
                    inPlacements = false;
                }
                if (!inPlacements) continue;
                var w = Regex.Match(line, @"^- world:\s*(\S+)");
                if (w.Success) { Flush(); world = w.Groups[1].Value; continue; }
                var lt = Regex.Match(line, @"^\s+locationType:\s*(\S+)");
                if (lt.Success) location = lt.Groups[1].Value;
                var mn = Regex.Match(line, @"^\s+min:\s*(\d+)");
                if (mn.Success) min = int.Parse(mn.Groups[1].Value);
                var mx = Regex.Match(line, @"^\s+max:\s*(\d+)");
                if (mx.Success) max = int.Parse(mx.Groups[1].Value);
            }
            Flush();

            Equal(SharedUniverseLayout.WorldPlacementCountFor(scale), worlds.Count);
            Equal(worlds.Count, worlds.Select(p => p.World).Distinct().Count());
            Sequence(expectedHomes.ToArray(), worlds.Where(p => SharedUniverseLayout.IsHomeWorld(p.World)).Select(p => p.World).ToList());
            Equal(expectedHomes[0], worlds[startIndex].World);
            foreach (var h in expectedHomes)
            {
                True(SharedUniverseLayout.IsHomeWorld(h), h);
                True(SharedUniverseLayout.FindHomeProfile(h).Biome != HomeBiome.Unknown, h + " biome");
            }
            foreach (var p in worlds)
            {
                True(dlcs.Contains(SharedUniverseLayout.DlcIdOfWorld(p.World)), $"{clusterId}: {p.World} needs {SharedUniverseLayout.DlcIdOfWorld(p.World)}");
                True(p.Min >= 0 && p.Min <= p.Max && p.Max < numRings, $"{clusterId}: {p.World} rings {p.Min}-{p.Max} within numRings {numRings}");
                False(SharedUniverseLayout.UnusedVanillaWorlds.Contains(p.World));
            }
            // Verify every poiPlacement with canSpawnDuplicates=false has numToSpawn <= pois.Count
            // (otherwise ProcGenGame.Cluster.AssignClusterLocations throws ArgumentOutOfRangeException).
            bool inPois = false;
            int poiListCount = 0, poiSpawn = 0;
            bool poiDups = false;
            void CheckPoi()
            {
                if (poiListCount > 0 && !poiDups && poiSpawn > poiListCount)
                    throw new InvalidOperationException($"{clusterId}: poiPlacement numToSpawn={poiSpawn} > pois.Count={poiListCount} without canSpawnDuplicates");
                poiListCount = 0; poiSpawn = 0; poiDups = false;
            }
            foreach (string raw in lines)
            {
                string line = Regex.Replace(raw, @"\s+#.*$", "");
                if (line.StartsWith("poiPlacements:")) { inPois = true; continue; }
                if (!inPois) continue;
                if (line.StartsWith("- pois:")) { CheckPoi(); continue; }
                if (Regex.IsMatch(line, @"^\s{4}-\s+\S+")) poiListCount++;
                var ns = Regex.Match(line, @"^\s+numToSpawn:\s*(\d+)");
                if (ns.Success) poiSpawn = int.Parse(ns.Groups[1].Value);
                if (Regex.IsMatch(line, @"^\s+canSpawnDuplicates:\s*true")) poiDups = true;
            }
            CheckPoi();
        }
    }

    static string FindRepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        string fromCwd = Path.Combine(Directory.GetCurrentDirectory(), relative);
        if (File.Exists(fromCwd)) return fromCwd;
        throw new FileNotFoundException($"{relative} not found above {AppContext.BaseDirectory}");
    }

    // ---- asserts ----------------------------------------------------------------------------------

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

    static void Throws(System.Action action)
    {
        try { action(); }
        catch (ArgumentException) { return; }
        throw new InvalidOperationException("expected an ArgumentException");
    }
}
