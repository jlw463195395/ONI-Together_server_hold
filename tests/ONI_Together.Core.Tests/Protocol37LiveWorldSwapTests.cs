#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using Shared.Networking;
using Shared.ServerMode;
using Shared.SharedUniverse;

internal static class Protocol37LiveWorldSwapTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("P37 HotJoin: SpeedGovernanceModel.SeedDesiredSpeedIfUnset preserves existing votes and prevents 1x drag", SpeedSeedDoesNotDragTeammates),
        ("P37 HotJoin: WorldTimelineModel.ApplySnapshot detects pause-then-resume during join load via TotalPausedSeconds", TimelineDetectsPauseResumeDuringHotJoin),
        ("P37 HotJoin: TcpTransferPacer.IsSameLanSubnetOrLoopback exempts direct LAN only, paces RFC1918 VPN tunnels", TcpPacerSubnetDistinguishesLanFromVpn),
        ("P37 HotJoin: TcpTransferPacer.ComputeCoordinatedTcpCap coordinates with live UDP traffic and keeps floor", TcpPacerCoordinatesWithLiveUdp),
        ("P37 LiveSwap: LiveWorldSwapRules enforces home-planet-only eligibility with deterministic fallback reasons", LiveSwapEligibilityRules),
        ("P37 LiveSwap: LiveWorldSwapRules.AllocateUniqueNetId is deterministic, non-zero, and collision-free", AllocateUniqueNetIdCollisionFree),
        ("P37 LiveSwap: LiveWorldSwapPayload binary + zlib round-trip preserves all slices and entity groups", LiveSwapPayloadRoundTrip),
        ("P37 LiveSwap: ExtractSimSaveRect extracts exact sub-world Main, Disease, and Backwall tiles", ExtractSimSaveRectAccuracy),
        ("P37 LiveSwap: ExtractTargetWorldForLiveSwap deduplicates InstanceIDs + NetIds (incl. inline Storage/Rail), remaps proxies/suits, and enforces spawn order", ExtractTargetWorldDedupAndOrder),
    };

    private static void SpeedSeedDoesNotDragTeammates()
    {
        var gov = new SpeedGovernanceModel();
        gov.SetPlayerDesiredSpeed("guid:alice", 2); // 3x

        // Bob joins while Alice is running at 3x: seeding Bob's unset speed keeps Alice at 3x!
        gov.SeedDesiredSpeedIfUnset("guid:bob", 2);
        var bothRunning = new[]
        {
            new SpeedVoter("guid:alice", "Alice", hasRunningOwnedHome: true, hasAnyOwnedHome: true),
            new SpeedVoter("guid:bob", "Bob", hasRunningOwnedHome: true, hasAnyOwnedHome: true),
        };
        var d1 = gov.Evaluate(bothRunning);
        AssertEqual(2, d1.EffectiveSpeed);
        AssertFalse(d1.WasClamped);

        // If Bob explicitly voted 1x earlier, SeedDesiredSpeedIfUnset must NEVER overwrite his explicit preference.
        gov.SetPlayerDesiredSpeed("guid:bob", 0);
        gov.SeedDesiredSpeedIfUnset("guid:bob", 2);
        var d2 = gov.Evaluate(bothRunning);
        AssertEqual(0, d2.EffectiveSpeed);
        AssertTrue(d2.WasClamped);
        AssertEqual("guid:bob", d2.LimitingPlayerKey ?? "");
    }

    private static void TimelineDetectsPauseResumeDuringHotJoin()
    {
        // Client loaded snapshot taken at t=1000 while w4 was running (TotalPausedSeconds=50).
        var client = new WorldTimelineModel();
        var e0 = client.GetOrCreate(4, 950.0);
        e0.TotalPausedSeconds = 50.0;
        e0.PauseReason = WorldPauseReason.None;

        // While client was loading, w4 paused for 120s and resumed BEFORE client reached Ready:
        // Host snapshot at t=1200 has w4 running with TotalPausedSeconds=170.
        var hostSnap = new WorldTimelineSnapshot
        {
            Enabled = true,
            HostGlobalTime = 1200.0,
            Worlds = new List<WorldTimelineEntry>
            {
                new WorldTimelineEntry
                {
                    WorldId = 4,
                    ActiveSeconds = 1030.0,
                    TotalPausedSeconds = 170.0,
                    PauseReason = WorldPauseReason.None,
                    PausedSinceGlobalTime = -1.0,
                }
            }
        };

        var resumed = client.ApplySnapshot(hostSnap);
        AssertEqual(1, resumed.Count);
        AssertEqual(4, resumed[0].WorldId);
        AssertTrue(Math.Abs(resumed[0].ShiftSeconds - 120.0) < 0.001);
    }

    private static void TcpPacerSubnetDistinguishesLanFromVpn()
    {
        var localSubnets = new List<(IPAddress, IPAddress)>
        {
            (IPAddress.Parse("192.168.0.188"), IPAddress.Parse("255.255.255.0")),
        };

        // Loopback & same /24 LAN bypass pacing
        AssertTrue(TcpTransferPacer.IsSameLanSubnetOrLoopback(IPAddress.Loopback, localSubnets));
        AssertTrue(TcpTransferPacer.IsSameLanSubnetOrLoopback(IPAddress.Parse("192.168.0.42"), localSubnets));
        AssertTrue(TcpTransferPacer.IsSameLanSubnetOrLoopback(IPAddress.Parse("::ffff:192.168.0.99"), localSubnets));

        // Remote RFC1918 VPN tunnel (ZeroTier / WireGuard / Tailscale CGNAT) MUST be paced!
        AssertFalse(TcpTransferPacer.IsSameLanSubnetOrLoopback(IPAddress.Parse("10.147.17.5"), localSubnets));
        AssertFalse(TcpTransferPacer.IsSameLanSubnetOrLoopback(IPAddress.Parse("172.22.0.10"), localSubnets));
        AssertFalse(TcpTransferPacer.IsSameLanSubnetOrLoopback(IPAddress.Parse("100.88.12.34"), localSubnets));
        AssertFalse(TcpTransferPacer.IsSameLanSubnetOrLoopback(IPAddress.Parse("192.168.1.50"), localSubnets));
        AssertFalse(TcpTransferPacer.IsSameLanSubnetOrLoopback(IPAddress.Parse("203.0.113.10"), localSubnets));
    }

    private static void TcpPacerCoordinatesWithLiveUdp()
    {
        // Solo joiner (0 other active players): full configured TCP cap
        AssertEqual(384 * 1024, TcpTransferPacer.ComputeCoordinatedTcpCap(384 * 1024, 500 * 1024, 0, 0));

        // 2 other active players consuming 250 KB/s out of 500 KB/s total cap -> leaves 250 KB/s for TCP
        AssertEqual(250 * 1024, TcpTransferPacer.ComputeCoordinatedTcpCap(384 * 1024, 500 * 1024, 250 * 1024, 2));

        // Saturated UDP -> still preserves safe 64 KB/s TCP floor so joiner does not time out
        AssertEqual(64 * 1024, TcpTransferPacer.ComputeCoordinatedTcpCap(384 * 1024, 500 * 1024, 490 * 1024, 4));

        // Unlimited LAN (0) stays unlimited
        AssertEqual(0, TcpTransferPacer.ComputeCoordinatedTcpCap(0, 500 * 1024, 300 * 1024, 3));
    }

    private static void LiveSwapEligibilityRules()
    {
        AssertTrue(LiveWorldSwapRules.CanUseLiveSwap(true, false, false, true, false, out string rOk) && rOk == "");
        AssertFalse(LiveWorldSwapRules.CanUseLiveSwap(false, false, false, true, false, out string rNonHome));
        AssertEqual("not-home-world", rNonHome);
        AssertFalse(LiveWorldSwapRules.CanUseLiveSwap(true, true, false, true, false, out string rRocket));
        AssertEqual("rocket-interior", rRocket);
        AssertFalse(LiveWorldSwapRules.CanUseLiveSwap(true, false, true, true, false, out string rConflict));
        AssertEqual("cross-world-conflict", rConflict);
        AssertFalse(LiveWorldSwapRules.CanUseLiveSwap(true, false, false, false, false, out string rDisabled));
        AssertEqual("live-swap-disabled", rDisabled);
        AssertFalse(LiveWorldSwapRules.CanUseLiveSwap(true, false, false, true, true, out string rBusy));
        AssertEqual("operation-in-progress", rBusy);
    }

    private static void AllocateUniqueNetIdCollisionFree()
    {
        var used = new HashSet<int> { 1, -1, 42, 999 };
        int seed1 = 1234567;
        int seed2 = 1234567;
        var used2 = new HashSet<int>(used);

        var seq1 = new List<int>();
        for (int i = 0; i < 2000; i++)
        {
            int id = LiveWorldSwapRules.AllocateUniqueNetId(ref seed1, used);
            AssertTrue(id != 0);
            seq1.Add(id);
        }
        // Determinism: identical seed + identical used set produces identical sequence!
        for (int i = 0; i < 2000; i++)
        {
            int id2 = LiveWorldSwapRules.AllocateUniqueNetId(ref seed2, used2);
            AssertEqual(seq1[i], id2);
        }
        AssertEqual(2004, used.Count);
    }

    private static void LiveSwapPayloadRoundTrip()
    {
        var original = new LiveWorldSwapPayload
        {
            SwapId = 7,
            WorldId = 4,
            Rect = new WorldRect(4, 100, 200, 4, 3),
            GridWidth = 256,
            GridHeight = 384,
            GlobalTimeAtSwap = 404500.25,
            TimeDeltaT1MinusT0 = 312.5,
            TargetActiveSeconds = 350000.0,
            TargetTotalPausedSeconds = 54500.25,
            OutputMaxInstanceId = 987654,
            WorldName = "寒霜主星",
            CheckpointLabel = "周期 674 (30%)",
            RequesterName = "Alice",
            MergedKSerializationDirectory = new byte[] { 1, 2, 3, 4 },
            SimMainRect = new byte[4 * 3 * 16],
            SimDiseaseRect = new byte[4 * 3 * 8],
            SimBackwallRect = new byte[4 * 3 * 12],
            GridVisibleRect = new byte[] { 255, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255 },
            GridSpawnableRect = new byte[12],
            GridDamageRect = new byte[12 * 4],
            SolidConduitEntriesForW = new byte[] { 0, 0, 0, 0 },
            HasImmigrationData = true,
            ImmigrationTimeRemaining = 142.5f,
            ImmigrationSpawnIdx = 22,
            ImmigrationAvailable = true,
        };
        original.SimMainRect[0] = 0xAB;
        original.SimBackwallRect[11] = 0xCD;
        original.GasConduitsForW.Add(new SwappedConduitCell(51300, 12345, 0.85f, 295.15f, 0, 0));
        original.LiquidConduitsForW.Add(new SwappedConduitCell(51301, 54321, 10.0f, 310.0f, 99, 500));
        original.EntombedItemsForW.Add(new SwappedEntombedItem(51302, 777, 500f, 300f, 0, 0));
        original.FallingWaterForW.Add(new SwappedFallingWaterParticle(101.5f, 201.2f, 0f, -2.5f, 4, 54321, 0, 42f, 290f, 0));
        original.UnstableGroundForW.Add(new SwappedUnstableGround(102.5f, 202.0f, 0f, 888, 1200f, 295f, 0, 0));
        original.ScheduleBindingsForW.Add(new SwappedScheduleBinding(20001, "夜班", 2));
        original.EntityGroups.Add(new KsavPrefabGroup
        {
            PrefabTag = "Tile",
            Records = new List<SaveLoadRootRecord>
            {
                MakeRecord("Tile", 101.5f, 201.0f, instanceId: 50001, netId: 777001),
            }
        });

        byte[] compressed = original.ToCompressedBytes();
        var decoded = LiveWorldSwapPayload.FromCompressedBytes(compressed);

        AssertEqual(original.SwapId, decoded.SwapId);
        AssertEqual(original.WorldId, decoded.WorldId);
        AssertEqual(original.Rect.OffsetX, decoded.Rect.OffsetX);
        AssertEqual(original.Rect.OffsetY, decoded.Rect.OffsetY);
        AssertEqual(original.Rect.Width, decoded.Rect.Width);
        AssertEqual(original.Rect.Height, decoded.Rect.Height);
        AssertEqual(original.GridWidth, decoded.GridWidth);
        AssertEqual(original.GridHeight, decoded.GridHeight);
        AssertTrue(Math.Abs(original.TimeDeltaT1MinusT0 - decoded.TimeDeltaT1MinusT0) < 0.0001);
        AssertEqual(original.WorldName, decoded.WorldName);
        AssertEqual(original.CheckpointLabel, decoded.CheckpointLabel);
        AssertEqual(original.RequesterName, decoded.RequesterName);
        AssertEqual((byte)0xAB, decoded.SimMainRect[0]);
        AssertEqual((byte)0xCD, decoded.SimBackwallRect[11]);
        AssertEqual(1, decoded.GasConduitsForW.Count);
        AssertEqual(51300, decoded.GasConduitsForW[0].Cell);
        AssertEqual(1, decoded.LiquidConduitsForW.Count);
        AssertEqual(1, decoded.EntombedItemsForW.Count);
        AssertEqual(1, decoded.FallingWaterForW.Count);
        AssertEqual(1, decoded.UnstableGroundForW.Count);
        AssertEqual(1, decoded.ScheduleBindingsForW.Count);
        AssertEqual("夜班", decoded.ScheduleBindingsForW[0].ScheduleName);
        AssertEqual(20001, decoded.ScheduleBindingsForW[0].DupeInstanceId);
        AssertTrue(decoded.HasImmigrationData && decoded.ImmigrationAvailable && decoded.ImmigrationSpawnIdx == 22);
        AssertEqual(1, decoded.EntityGroups.Count);
        AssertTrue(decoded.EntityGroups[0].Records[0].TryReadNetworkIdentityNetId(out int decodedNetId) && decodedNetId == 777001);
    }

    private static void ExtractSimSaveRectAccuracy()
    {
        const int gw = 8, gh = 6;
        const int sw = gw + 2, sh = gh + 2;
        int simCells = sw * sh;
        int totalLen = SimSaveSection.HeaderSize + simCells * (16 + 8 + 12);
        byte[] raw = new byte[totalLen];
        int mainBase = SimSaveSection.HeaderSize;
        int disBase = mainBase + simCells * 16;
        int bwBase = disBase + simCells * 8;

        for (int y = 0; y < gh; y++)
        {
            for (int x = 0; x < gw; x++)
            {
                int simCell = (y + 1) * sw + (x + 1);
                int marker = y * 100 + x;
                Buffer.BlockCopy(BitConverter.GetBytes(marker), 0, raw, mainBase + simCell * 16, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(marker + 1000), 0, raw, disBase + simCell * 8, 4);
                Buffer.BlockCopy(BitConverter.GetBytes(marker + 2000), 0, raw, bwBase + simCell * 12, 4);
            }
        }

        var sim = new SimSaveSection { Version = SimSaveSection.ExpectedVersion, SimWidth = sw, SimHeight = sh, RawBytes = raw };
        var rect = new WorldRect(4, 3, 2, 4, 3);
        SingleWorldSaveSplicer.ExtractSimSaveRect(sim, rect, out byte[] mainRect, out byte[] disRect, out byte[] bwRect);

        AssertEqual(4 * 3 * 16, mainRect.Length);
        AssertEqual(4 * 3 * 8, disRect.Length);
        AssertEqual(4 * 3 * 12, bwRect.Length);

        // Verify local (lx=2, ly=1) corresponds to global (x=5, y=3) -> marker = 305!
        int localIdx = 1 * 4 + 2;
        AssertEqual(305, BitConverter.ToInt32(mainRect, localIdx * 16));
        AssertEqual(1305, BitConverter.ToInt32(disRect, localIdx * 8));
        AssertEqual(2305, BitConverter.ToInt32(bwRect, localIdx * 12));
    }

    private static void ExtractTargetWorldDedupAndOrder()
    {
        // Target world W=4 sits at x=[100..150), y=[0..50); other world W=0 sits at x=[0..50), y=[0..50).
        var targetRect = new WorldRect(4, 100, 0, 50, 50);

        // Live save has W0 building with colliding InstanceID=500 and colliding NetId=88888, plus W0 solid conduit item with NetId=99999.
        var liveSaveGame = MakeRecord("SaveGame", 0, 0, 1, 0);
        liveSaveGame.Components.Add(new SaveComponentBlob
        {
            TypeName = "SolidConduitSerializer",
            RawBytes = BuildSolidConduitBlob(new[]
            {
                (Cell: 5 * 200 + 10, Tag: "SandStone", Root: MakeRecord("SandStone", 10, 5, instanceId: 600, netId: 99999))
            }),
        });

        var liveDoc = new SaveFileDocument
        {
            SimSave = new SimSaveSection { Version = 15, SimWidth = 202, SimHeight = 52 },
            Ksav = new KsavSection
            {
                Groups = new List<KsavPrefabGroup>
                {
                    new KsavPrefabGroup { PrefabTag = "SaveGame", Records = new List<SaveLoadRootRecord> { liveSaveGame } },
                    new KsavPrefabGroup
                    {
                        PrefabTag = "Battery",
                        Records = new List<SaveLoadRootRecord>
                        {
                            MakeRecord("Battery", 10.5f, 10f, instanceId: 500, netId: 88888),
                            MakeRecord("Battery", 110.5f, 10f, instanceId: 501, netId: 11111),
                        }
                    },
                }
            }
        };

        // Historical save has W4 entities in scrambled order + colliding dupe ID=500 + zero NetId + colliding NetId=88888 + paired proxy + worn suit + solid conduit item!
        var histDupe = MakeRecord("Minion", 112.5f, 12f, instanceId: 500, netId: 88888);
        histDupe.Components.Add(new SaveComponentBlob { TypeName = "MinionIdentity", RawBytes = new byte[4] });

        var histProxy = MakeRecord("MinionAssignablesProxy", 0f, 0f, instanceId: 510, netId: 0);
        histProxy.Components.Add(new SaveComponentBlob { TypeName = "MinionAssignablesProxy", RawBytes = BitConverter.GetBytes(500) });

        var histSuit = MakeRecord("Atmo_Suit", 0f, 0f, instanceId: 511, netId: 77777);
        byte[] eqBlob = new byte[12];
        Buffer.BlockCopy(BitConverter.GetBytes(4), 0, eqBlob, 3, 4);
        Buffer.BlockCopy(BitConverter.GetBytes(510), 0, eqBlob, 7, 4);
        histSuit.Components.Add(new SaveComponentBlob { TypeName = "Equippable", RawBytes = eqBlob });

        var histSaveGame = MakeRecord("SaveGame", 0, 0, 1, 0);
        histSaveGame.Components.Add(new SaveComponentBlob
        {
            TypeName = "SolidConduitSerializer",
            RawBytes = BuildSolidConduitBlob(new[]
            {
                (Cell: 5 * 200 + 10, Tag: "SandStone", Root: MakeRecord("SandStone", 10, 5, instanceId: 601, netId: 10001)),
                (Cell: 5 * 200 + 120, Tag: "IgneousRock", Root: MakeRecord("IgneousRock", 120, 5, instanceId: 600, netId: 99999)),
            }),
        });

        var histDoc = new SaveFileDocument
        {
            SimSave = new SimSaveSection { Version = 15, SimWidth = 202, SimHeight = 52 },
            Ksav = new KsavSection
            {
                Groups = new List<KsavPrefabGroup>
                {
                    new KsavPrefabGroup { PrefabTag = "SaveGame", Records = new List<SaveLoadRootRecord> { histSaveGame } },
                    new KsavPrefabGroup { PrefabTag = "TileUnderConstruction", Records = new List<SaveLoadRootRecord> { MakeRecord("TileUnderConstruction", 115f, 10f, 701, 20001) } },
                    new KsavPrefabGroup { PrefabTag = "StickerBomb", Records = new List<SaveLoadRootRecord> { MakeRecord("StickerBomb", 116f, 10f, 702, 20002) } },
                    new KsavPrefabGroup { PrefabTag = "Atmo_Suit", Records = new List<SaveLoadRootRecord> { histSuit } },
                    new KsavPrefabGroup { PrefabTag = "MinionAssignablesProxy", Records = new List<SaveLoadRootRecord> { histProxy } },
                    new KsavPrefabGroup { PrefabTag = "Minion", Records = new List<SaveLoadRootRecord> { histDupe } },
                    new KsavPrefabGroup { PrefabTag = "Tile", Records = new List<SaveLoadRootRecord> { MakeRecord("Tile", 111f, 10f, 703, 20003) } },
                    new KsavPrefabGroup { PrefabTag = "Battery", Records = new List<SaveLoadRootRecord> { MakeRecord("Battery", 12f, 12f, 900, 30001) } }, // W0 -> excluded!
                }
            }
        };

        var opts = new SingleWorldSpliceOptions
        {
            TargetWorld = targetRect,
            IsSimCellOccupierPrefab = tag => tag == "Tile",
        };

        var extract = SingleWorldSaveSplicer.ExtractTargetWorldForLiveSwap(liveDoc, histDoc, opts, extraUsedNetIds: new[] { 20003 });

        // Verify W0 Battery was excluded and all 6 W4 groups are in exact spawn order:
        // Tile (SimCellOccupier) -> Minion -> MinionAssignablesProxy -> Atmo_Suit -> StickerBomb -> TileUnderConstruction!
        AssertEqual(6, extract.EntityGroups.Count);
        AssertEqual("Tile", extract.EntityGroups[0].PrefabTag);
        AssertEqual("Minion", extract.EntityGroups[1].PrefabTag);
        AssertEqual("MinionAssignablesProxy", extract.EntityGroups[2].PrefabTag);
        AssertEqual("Atmo_Suit", extract.EntityGroups[3].PrefabTag);
        AssertEqual("StickerBomb", extract.EntityGroups[4].PrefabTag);
        AssertEqual("TileUnderConstruction", extract.EntityGroups[5].PrefabTag);

        // Verify dupe InstanceID 500 was remapped AND proxy target_instance_id followed the remap!
        AssertTrue(extract.RemappedInstanceIds.TryGetValue(500, out int mappedDupeId) && mappedDupeId > 500);
        AssertTrue(extract.EntityGroups[1].Records[0].TryReadKPrefabInstanceId(out int actualDupeId) && actualDupeId == mappedDupeId);
        AssertTrue(extract.EntityGroups[2].Records[0].TryReadMinionProxyTargetId(out int actualProxyTarget) && actualProxyTarget == mappedDupeId);

        // Verify colliding NetIds (88888 on dupe, 20003 on Tile from extraUsedNetIds) and zero NetId (0 on proxy) were ALL canonicalized to non-zero unique IDs!
        AssertTrue(extract.EntityGroups[0].Records[0].TryReadNetworkIdentityNetId(out int tileNid) && tileNid != 0 && tileNid != 20003);
        AssertTrue(extract.EntityGroups[1].Records[0].TryReadNetworkIdentityNetId(out int dupeNid) && dupeNid != 0 && dupeNid != 88888);
        AssertTrue(extract.EntityGroups[2].Records[0].TryReadNetworkIdentityNetId(out int proxyNid) && proxyNid != 0);

        // Verify ONLY W4 solid conduit item was extracted AND both its colliding InstanceID (600) & NetId (99999) were deduplicated!
        var railItems = SingleWorldSaveSplicer.ReadSolidConduitEntries(extract.SolidConduitEntriesForTarget);
        AssertEqual(1, railItems.Count);
        AssertEqual("IgneousRock", railItems[0].Tag);
        AssertTrue(railItems[0].Root.TryReadKPrefabInstanceId(out int railId) && railId != 600);
        AssertTrue(railItems[0].Root.TryReadNetworkIdentityNetId(out int railNid) && railNid != 99999 && railNid != 0);
    }

    private static SaveLoadRootRecord MakeRecord(string tag, float x, float y, int instanceId, int netId)
    {
        var rec = new SaveLoadRootRecord
        {
            PrefabTag = tag,
            PosX = x,
            PosY = y,
            RotW = 1f,
            ScaleX = 1f,
            ScaleY = 1f,
            ScaleZ = 1f,
        };
        rec.Components.Add(new SaveComponentBlob { TypeName = "KPrefabID", RawBytes = BitConverter.GetBytes(instanceId) });
        if (netId >= 0)
            rec.Components.Add(new SaveComponentBlob { TypeName = SaveLoadRootRecord.NetworkIdentityTypeName, RawBytes = BitConverter.GetBytes(netId) });
        return rec;
    }

    private static byte[] BuildSolidConduitBlob((int Cell, string Tag, SaveLoadRootRecord Root)[] entries)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(entries.Length);
        foreach (var e in entries)
        {
            w.Write(e.Cell);
            SingleWorldSaveSplicer.WriteKleiString(w, e.Tag);
            SingleWorldSaveSplicer.WriteSaveLoadRoot(w, e.Root);
        }
        w.Flush();
        return ms.ToArray();
    }

    private static void AssertTrue(bool cond, string? msg = null) { if (!cond) throw new Exception(msg ?? "Expected true"); }
    private static void AssertFalse(bool cond, string? msg = null) { if (cond) throw new Exception(msg ?? "Expected false"); }
    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"Expected '{expected}', got '{actual}'");
    }
}
