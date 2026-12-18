using System;
using System.Collections.Generic;
using System.IO;
using Shared.Sync;

/// <summary>
/// Slice 4b (protocol 39): the host's thermal streams to a native-mirror client (ThermalSyncRules): the 0.05 K / 0.1 rad
/// codecs, the thresholds, the per-client shadow (age-out, prune, live swap), the caps, paused worlds and the client's
/// radiation expectation.
/// </summary>
static class TempRadCodecAndDeltaTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("thermal codec: temperatures round-trip at 0.05 K (error <= 0.025 K), clamps, never 0 K", KelvinCodec),
        ("thermal codec: building keys, building and item packets round-trip, the size estimate holds, splits stay under the line", PacketRoundTrip),
        ("thermal codec: radiation 0.1 rad steps, zero runs, duplicates dropped, round trip", RadiationCodec),
        ("thermal rules: buildings 1.0 K, 0.2 K fine (hot cells, temperature-control buildings)", BuildingFineRule),
        ("thermal rules: food bands and crossings at 255.15 K / 277.15 K; a rot state change always goes", FoodBands),
        ("thermal rules: radiation max(5, 5 %) and 0 <-> >0", RadiationRule),
        ("thermal shadow: age-out after 30 scans, prune after 64 (a paused world's entries stay)", ShadowAgeOut),
        ("thermal shadow: radiation zeros are confirmed, repeated once at the age-out, then forgotten (0 is the default)", RadiationZeroLifecycle),
        ("thermal scan: paused-world isolation, the global pause gate, the staggered clock", PausedIsolation),
        ("thermal shadow: a live swap clears one world's entries only (and that world's radiation cells)", LiveSwapForgetsOneWorld),
        ("thermal client: radiation expected-value tracking, no double delta before a write lands", RadiationExpectedTracking),
        ("thermal caps: the largest |delta| first, the zero lane apart, capped entries stay unsent", CapsKeepLargest),
        ("thermal client: an older scan's packet is stale, a restarted host stream is not", StaleScans),
        ("thermal scan: a zoomed-out viewport's radiation is read in a rotating band of rows within the budget", RowWindowRotates),
        ("thermal client: the radiation overlay holds the host values (no native deltas at elapsed 0), drops matching zeros, expires, forgets a rect", RadiationOverlayHolds),
    };

    static void Check(bool condition, string what)
    {
        if (!condition) throw new Exception(what);
    }

    static uint Key(int cell, int layer)
    {
        Check(ThermalSyncRules.TryBuildingKey(cell, layer, out uint key), $"key {cell}:{layer}");
        return key;
    }

    static void KelvinCodec()
    {
        for (int i = 0; i < 20000; i++)
        {
            float k = 0.05f + i * 0.0499f;
            float back = ThermalSyncRules.RoundKelvin(k);
            Check(Math.Abs(back - k) <= 0.025f + 1e-4f, $"{k} K round-trips within 0.025 K (got {back})");
        }
        Check(ThermalSyncRules.QuantizeKelvin(300f) == 6000, "300 K is 6000 steps");
        Check(ThermalCodec.VarintSize(ThermalSyncRules.QuantizeKelvin(819.15f)) == 2, "up to 819.15 K in 2 bytes");
        Check(ThermalCodec.VarintSize(ThermalSyncRules.QuantizeKelvin(820f)) == 3, "above in 3 bytes");
        Check(ThermalSyncRules.RoundKelvin(float.NaN) == ThermalSyncRules.MinKelvin, "NaN clamps to the minimum");
        Check(ThermalSyncRules.RoundKelvin(-5f) == ThermalSyncRules.MinKelvin && ThermalSyncRules.RoundKelvin(0f) == ThermalSyncRules.MinKelvin,
            "<= 0 K clamps to the minimum (PrimaryElement asserts on 0 K)");
        Check(ThermalSyncRules.RoundKelvin(1e9f) == ThermalSyncRules.MaxKelvin && ThermalSyncRules.RoundKelvin(float.PositiveInfinity) == ThermalSyncRules.MaxKelvin,
            "huge clamps to the maximum");
        Check(ThermalSyncRules.DequantizeKelvin(uint.MaxValue) == ThermalSyncRules.MaxKelvin, "a corrupt step decodes clamped");
        Check(ThermalSyncRules.RoundKelvin(ThermalSyncRules.MinKelvin) > 0f, "never 0 K");
    }

    static byte[] Encode(ThermalStream stream, uint seq, List<ThermalRecord> records, int start, int count)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms)) ThermalCodec.Write(w, stream, seq, records, start, count);
        return ms.ToArray();
    }

    static List<ThermalRecord> Decode(byte[] body, ThermalStream expected, uint expectedSeq)
    {
        var back = new List<ThermalRecord>();
        using var r = new BinaryReader(new MemoryStream(body));
        Check(ThermalCodec.Read(r, out uint seq, back) == expected && seq == expectedSeq, "stream kind and scan sequence");
        Check(r.BaseStream.Position == body.Length, "the whole body is read");
        return back;
    }

    static int Estimate(ThermalStream stream, List<ThermalRecord> records, uint seq)
    {
        int bytes = 1 + ThermalCodec.VarintSize(seq) + ThermalCodec.VarintSize(ThermalCodec.MaxRecords);
        uint next = 0;
        foreach (var rec in records)
        {
            bytes += ThermalCodec.RecordBytes(stream, rec, next);
            next = rec.Key + (uint)(stream == ThermalStream.Radiation && rec.Step == 0 ? rec.Run : 1);
        }
        return bytes;
    }

    static void PacketRoundTrip()
    {
        uint k = Key(123456, 37);
        Check(ThermalSyncRules.CellOfBuildingKey(k) == 123456 && ThermalSyncRules.LayerOfBuildingKey(k) == 37, "a key splits back into cell and layer");
        Check(!ThermalSyncRules.TryBuildingKey(-1, 1, out _) && !ThermalSyncRules.TryBuildingKey(1, 64, out _)
            && !ThermalSyncRules.TryBuildingKey(ThermalSyncRules.MaxKeyCell + 1, 0, out _), "out-of-range cells and layers have no key");
        Check(Key(5, 2) > Key(900000, 1), "keys sort by layer first");

        // A dense row of buildings on one layer plus a few on another: ~3 B each.
        var entries = new List<ThermalEntry>();
        for (int i = 0; i < 100; i++)
            entries.Add(new ThermalEntry { Key = Key(50000 + 2 * i, 1), Value = ThermalSyncRules.RoundKelvin(290f + i * 0.37f) });
        entries.Add(new ThermalEntry { Key = Key(70, 23), Value = ThermalSyncRules.RoundKelvin(5000f) });
        entries.Add(new ThermalEntry { Key = Key(71, 23), Value = ThermalSyncRules.RoundKelvin(1.5f) });
        var records = new List<ThermalRecord>();
        ThermalCodec.ToRecords(ThermalStream.Building, entries, records);
        Check(records.Count == 102 && ThermalCodec.EntriesCovered(records, 0, records.Count) == 102, "one record per building");
        byte[] body = Encode(ThermalStream.Building, 77, records, 0, records.Count);
        int estimate = Estimate(ThermalStream.Building, records, 77);
        Check(body.Length <= estimate && estimate - body.Length <= 1, $"the size estimate holds ({body.Length} vs {estimate})");
        Check(body.Length <= 4 + 3 * 100 + 2 * 8, $"about 3 B per building in a row (got {body.Length} B for 102)");
        var back = Decode(body, ThermalStream.Building, 77);
        for (int i = 0; i < records.Count; i++)
            Check(back[i].Key == records[i].Key && back[i].Step == records[i].Step, $"building record {i} round-trips");
        Check(Math.Abs(ThermalSyncRules.DequantizeKelvin(back[0].Step) - entries[0].Value) < 1e-3f, "the decoded temperature is what the shadow holds");

        // Items: any NetId (negative ones too), some with a rot state.
        var items = new List<ThermalEntry>
        {
            new ThermalEntry { Key = unchecked((uint)-123456789), Value = ThermalSyncRules.RoundKelvin(253.1f), State = ThermalSyncRules.PackRot(2, 1) },
            new ThermalEntry { Key = 42u, Value = ThermalSyncRules.RoundKelvin(310.55f) },
            new ThermalEntry { Key = 7u, Value = ThermalSyncRules.RoundKelvin(2000f), State = ThermalSyncRules.PackRot(0, 2) },
        };
        ThermalCodec.ToRecords(ThermalStream.Item, items, records);
        body = Encode(ThermalStream.Item, 5, records, 0, records.Count);
        Check(body.Length == Estimate(ThermalStream.Item, records, 5) - 1, "item sizes: 4 + 2/3 + state byte");
        Check(body.Length == 3 + (4 + 2 + 1) + (4 + 2) + (4 + 3 + 1), $"7 B per food item, 6 B per plain item (got {body.Length})");
        back = Decode(body, ThermalStream.Item, 5);
        Check(unchecked((int)back[0].Key) == -123456789 && back[0].State == items[0].State && back[1].State == 0 && back[2].State == items[2].State,
            "NetIds and rot states round-trip");
        for (int i = 0; i < 3; i++)
            Check(ThermalSyncRules.DequantizeKelvin(back[i].Step) == items[i].Value, $"item {i} temperature round-trips");

        // A big scan splits into packets under the line; together they hold everything.
        entries.Clear();
        for (int i = 0; i < 1500; i++)
            entries.Add(new ThermalEntry { Key = Key(i * 37 % 400000 + i, i % 7), Value = ThermalSyncRules.RoundKelvin(250f + i % 300) });
        ThermalCodec.ToRecords(ThermalStream.Building, entries, records);
        int total = 0, packets = 0;
        for (int start = 0; start < records.Count;)
        {
            int take = ThermalCodec.TakeRecords(ThermalStream.Building, records, start, 1000, ThermalSyncRules.MaxBodyBytes);
            Check(take >= 1, "every packet takes at least one record");
            body = Encode(ThermalStream.Building, 1000, records, start, take);
            Check(body.Length <= ThermalSyncRules.MaxBodyBytes, $"packet {packets} under the line ({body.Length} B)");
            back = Decode(body, ThermalStream.Building, 1000);
            for (int i = 0; i < take; i++)
                Check(back[i].Key == records[start + i].Key && back[i].Step == records[start + i].Step, "split records round-trip");
            total += take;
            start += take;
            packets++;
        }
        Check(total == records.Count && packets >= 2, $"split into {packets} packets, nothing lost");
    }

    static ThermalEntry Rad(int cell, float rads) => new ThermalEntry { Key = (uint)cell, Value = ThermalSyncRules.RoundRadiation(rads) };

    static void RadiationCodec()
    {
        Check(ThermalSyncRules.QuantizeRadiation(123.44f) == 1234 && Math.Abs(ThermalSyncRules.RoundRadiation(123.44f) - 123.4f) < 1e-3f, "0.1 rad steps");
        Check(ThermalSyncRules.IsZeroRadiation(0.04f) && !ThermalSyncRules.IsZeroRadiation(0.06f) && ThermalSyncRules.IsZeroRadiation(-3f)
            && ThermalSyncRules.IsZeroRadiation(float.NaN), "below half a step (and invalid) is 0");
        var entries = new List<ThermalEntry>
        {
            Rad(1000, 1234.5f), Rad(12, 0f), Rad(10, 0f), Rad(11, 0f), Rad(13, 55.5f), Rad(14, 0f), Rad(20, 0f), Rad(21, 0f),
            Rad(1001, 0.04f), Rad(11, 0f),
        };
        var records = new List<ThermalRecord>();
        ThermalCodec.ToRecords(ThermalStream.Radiation, entries, records);
        Check(entries.Count == 9, "the duplicate cell is dropped");
        Check(records.Count == 6, $"zero runs merge: 10-12, 13, 14, 20-21, 1000, 1001 (got {records.Count})");
        Check(records[0].Key == 10 && records[0].Step == 0 && records[0].Run == 3, "cells 10-12 are one zero run");
        Check(records[1].Key == 13 && records[1].Step == 555 && records[1].Run == 1, "a value is never a run");
        Check(records[3].Key == 20 && records[3].Run == 2 && records[5].Key == 1001 && records[5].Step == 0, "the other runs");
        Check(ThermalCodec.EntriesCovered(records, 0, records.Count) == 9, "the records cover every entry");
        byte[] body = Encode(ThermalStream.Radiation, 9, records, 0, records.Count);
        int estimate = Estimate(ThermalStream.Radiation, records, 9);
        Check(body.Length <= estimate && estimate - body.Length <= 1, $"the size estimate holds ({body.Length} vs {estimate})");
        var back = Decode(body, ThermalStream.Radiation, 9);
        for (int i = 0; i < records.Count; i++)
            Check(back[i].Key == records[i].Key && back[i].Step == records[i].Step && back[i].Run == records[i].Run, $"radiation record {i} round-trips");

        // A viewport's worth of zeros (the first confirmation of a fresh client) is a handful of bytes.
        entries.Clear();
        for (int y = 0; y < 80; y++)
            for (int x = 0; x < 120; x++)
                entries.Add(Rad(y * 1708 + x, 0f));
        ThermalCodec.ToRecords(ThermalStream.Radiation, entries, records);
        body = Encode(ThermalStream.Radiation, 9, records, 0, records.Count);
        Check(records.Count == 80 && body.Length < 80 * 5, $"80 rows of zeros in {records.Count} runs, {body.Length} B");
    }

    static void BuildingFineRule()
    {
        Check(!ThermalSyncRules.BuildingNeedsSend(300f, 300.9f, false) && ThermalSyncRules.BuildingNeedsSend(300f, 301.1f, false), "1 K coarse");
        Check(!ThermalSyncRules.BuildingNeedsSend(300f, 300.15f, true) && ThermalSyncRules.BuildingNeedsSend(300f, 300.25f, true), "0.2 K fine");
        Check(ThermalSyncRules.BuildingNeedsSend(300f, 298.5f, false), "a drop counts like a rise");
        var known = new ThermalShadowEntry { Value = 300f, SentScan = 10 };
        Check(ThermalSyncRules.DecideBuilding(false, default, 300f, false, 11, out float p) == ThermalSendReason.Unknown && p == ThermalSyncRules.UnknownPriority,
            "first sight goes");
        Check(ThermalSyncRules.DecideBuilding(true, known, 300.5f, false, 11, out _) == ThermalSendReason.None, "0.5 K, coarse: nothing");
        Check(ThermalSyncRules.DecideBuilding(true, known, 300.5f, true, 11, out p) == ThermalSendReason.Delta && Math.Abs(p - 0.5f) < 1e-4f,
            "0.5 K, fine: goes, priority |delta|");
        Check(ThermalSyncRules.DecideBuilding(true, known, 280f, false, 11, out p) == ThermalSendReason.Delta && Math.Abs(p - 20f) < 1e-4f, "20 K");

        // Through the collector: the fine flag decides, the shadow holds what was sent.
        var peer = new ThermalPeerShadow();
        var col = new ThermalCollector();
        uint hot = Key(100, 1), plain = Key(200, 1);
        col.Begin(peer, ThermalStream.Building, 1);
        col.OfferBuilding(hot, 0, 300f, true);
        col.OfferBuilding(plain, 0, 300f, false);
        col.Select();
        col.MarkSent(0, col.Selected.Count);
        col.Begin(peer, ThermalStream.Building, 2);
        col.OfferBuilding(hot, 0, 300.4f, true);
        col.OfferBuilding(plain, 0, 300.4f, false);
        Check(col.Selected.Count == 1 && col.Selected[0].Key == hot, "0.4 K: only the fine building");
        Check(peer.Buildings.TryGet(plain, out var e) && e.Value == 300f, "the shadow keeps the value sent");
    }

    static void FoodBands()
    {
        Check(ThermalSyncRules.InFoodBand(255.15f) && ThermalSyncRules.InFoodBand(253.2f) && ThermalSyncRules.InFoodBand(257.1f)
            && !ThermalSyncRules.InFoodBand(258f) && ThermalSyncRules.InFoodBand(276f) && ThermalSyncRules.InFoodBand(279.1f)
            && !ThermalSyncRules.InFoodBand(290f) && !ThermalSyncRules.InFoodBand(266f), "bands of 2 K around both thresholds");
        Check(ThermalSyncRules.CrossesFoodThreshold(255.3f, 255.0f) && ThermalSyncRules.CrossesFoodThreshold(277.0f, 277.2f)
            && !ThermalSyncRules.CrossesFoodThreshold(260f, 270f) && ThermalSyncRules.CrossesFoodThreshold(250f, 300f), "crossings");
        Check(ThermalSyncRules.ItemNeedsSend(255.16f, 255.14f, true), "a 0.02 K step across 255.15 K goes");
        Check(ThermalSyncRules.ItemNeedsSend(277.1f, 277.2f, true), "and across 277.15 K");
        Check(!ThermalSyncRules.ItemNeedsSend(255.20f, 255.16f, true), "0.04 K in the band, no crossing: nothing");
        Check(!ThermalSyncRules.ItemNeedsSend(256f, 256.15f, true) && ThermalSyncRules.ItemNeedsSend(256f, 256.25f, true), "0.2 K in the band");
        Check(!ThermalSyncRules.ItemNeedsSend(258.3f, 258.9f, true) && ThermalSyncRules.ItemNeedsSend(257.6f, 257.0f, true),
            "1 K outside the band; 0.2 K once either value is inside");
        Check(!ThermalSyncRules.ItemNeedsSend(300f, 300.9f, true) && ThermalSyncRules.ItemNeedsSend(300f, 301.1f, true), "1 K far from both");
        Check(!ThermalSyncRules.ItemNeedsSend(255.3f, 255.0f, false), "not food: no crossing rule, 1 K");

        byte refrigerated = ThermalSyncRules.PackRot(1, 0), frozen = ThermalSyncRules.PackRot(2, 0);
        Check(ThermalSyncRules.TryUnpackRot(frozen, out int level, out int atmosphere) && level == 2 && atmosphere == 0, "pack / unpack");
        Check(ThermalSyncRules.TryUnpackRot(ThermalSyncRules.PackRot(0, 2), out level, out atmosphere) && level == 0 && atmosphere == 2, "atmosphere bits");
        Check(!ThermalSyncRules.TryUnpackRot(0, out _, out _) && !ThermalSyncRules.TryUnpackRot(0x83, out _, out _)
            && !ThermalSyncRules.TryUnpackRot(0x8C, out _, out _) && !ThermalSyncRules.TryUnpackRot(0x90, out _, out _), "no state, or an invalid one");
        var e = new ThermalShadowEntry { Value = 270f, State = refrigerated, SentScan = 5 };
        Check(ThermalSyncRules.DecideItem(true, e, 270f, frozen, true, 6, out float p) == ThermalSendReason.State && p >= ThermalSyncRules.CrossingPriority,
            "a rot state change goes whatever the temperature");
        Check(ThermalSyncRules.DecideItem(true, e, 270.5f, refrigerated, true, 6, out _) == ThermalSendReason.None, "same state, 0.5 K outside the band");
        e.Value = 277.3f;
        Check(ThermalSyncRules.DecideItem(true, e, 277.1f, refrigerated, true, 6, out p) == ThermalSendReason.Crossing && p >= ThermalSyncRules.CrossingPriority,
            "a crossing outranks plain changes");
    }

    static void RadiationRule()
    {
        Check(!ThermalSyncRules.RadiationNeedsSend(50f, 54.9f) && ThermalSyncRules.RadiationNeedsSend(50f, 55.1f), "5 rads up to 100 rads");
        Check(!ThermalSyncRules.RadiationNeedsSend(100f, 105.1f) && ThermalSyncRules.RadiationNeedsSend(100f, 106f), "5 % of the larger value above");
        Check(!ThermalSyncRules.RadiationNeedsSend(1000f, 1045f) && ThermalSyncRules.RadiationNeedsSend(1000f, 1060f), "5 % above");
        Check(!ThermalSyncRules.RadiationNeedsSend(3f, 7f), "3 -> 7 rads: under 5, both non-zero");
        Check(ThermalSyncRules.RadiationNeedsSend(0f, 0.1f) && ThermalSyncRules.RadiationNeedsSend(0.2f, 0f), "0 <-> >0 always goes");
        Check(!ThermalSyncRules.RadiationNeedsSend(0f, 0.04f), "below half a step stays 0");
        var e = new ThermalShadowEntry { Value = 40f, SentScan = 3 };
        Check(ThermalSyncRules.DecideRadiation(true, true, e, 0f, 4, out float p, out bool forget) == ThermalSendReason.Crossing && !forget
            && p >= ThermalSyncRules.CrossingPriority, "a cell going to 0");
        Check(ThermalSyncRules.DecideRadiation(true, false, default, 0f, 4, out _, out _) == ThermalSendReason.None, "confirmed, no entry: the client has 0");
        Check(ThermalSyncRules.DecideRadiation(true, false, default, 9f, 4, out _, out _) == ThermalSendReason.Crossing, "... and the cell rises");
        Check(ThermalSyncRules.DecideRadiation(false, false, default, 0f, 4, out p, out _) == ThermalSendReason.Unknown && p == 0f,
            "never told: even a 0 goes (lowest priority)");
    }

    static void SendAll(ThermalCollector col)
    {
        col.Select();
        col.MarkSent(0, col.Selected.Count);
    }

    static void ShadowAgeOut()
    {
        var peer = new ThermalPeerShadow();
        var col = new ThermalCollector();
        uint key = Key(500, 1);
        col.Begin(peer, ThermalStream.Building, 100);
        col.OfferBuilding(key, 0, 300f, false);
        SendAll(col);
        Check(peer.Buildings.Count == 1 && col.SentByReason[(int)ThermalSendReason.Unknown] == 1, "first sight sent");
        for (uint scan = 101; scan < 100 + ThermalSyncRules.AgeOutScans; scan++)
        {
            col.Begin(peer, ThermalStream.Building, scan);
            col.OfferBuilding(key, 0, 300.4f, false);
            Check(col.Selected.Count == 0, $"scan {scan}: within 1 K, nothing");
        }
        col.Begin(peer, ThermalStream.Building, 100 + ThermalSyncRules.AgeOutScans);
        col.OfferBuilding(key, 0, 300.4f, false);
        Check(col.Selected.Count == 1 && col.Selected[0].Reason == ThermalSendReason.Aged, "30 scans later it goes again (a lost packet is repaired)");
        SendAll(col);
        Check(peer.Buildings.TryGet(key, out var e) && e.SentScan == 130 && Math.Abs(e.Value - 300.4f) < 1e-3f, "the refresh restarts the clock with the value now");

        // Prune: not sent again for 64 scans (out of view) -> gone; a paused world's entries stay.
        uint gone = Key(600, 1), paused = Key(700, 1);
        peer.Buildings.Set(gone, new ThermalShadowEntry { Value = 290f, SentScan = 100, World = 2 });
        peer.Buildings.Set(paused, new ThermalShadowEntry { Value = 290f, SentScan = 100, World = 3 });
        Check(peer.Prune(ThermalStream.Building, 163, w => w == 3) == 0, "63 scans: nothing pruned");
        Check(peer.Prune(ThermalStream.Building, 164, w => w == 3) == 1 && !peer.Buildings.TryGet(gone, out _) && peer.Buildings.TryGet(paused, out _)
            && peer.Buildings.TryGet(key, out _), "64 scans: the stale entry goes, the paused world's and the fresh one stay");
        peer.RadiationConfirmed.EnsureSize(1000);
        peer.RadiationConfirmed.Set(5);
        peer.Radiation.Set(5, new ThermalShadowEntry { Value = 30f, SentScan = 1 });
        Check(peer.Prune(ThermalStream.Radiation, 65) == 1 && !peer.RadiationConfirmed.Get(5), "a pruned radiation cell is unknown again");
    }

    static void RadiationZeroLifecycle()
    {
        var peer = new ThermalPeerShadow();
        peer.RadiationConfirmed.EnsureSize(100);
        var col = new ThermalCollector();
        col.Begin(peer, ThermalStream.Radiation, 1);
        col.OfferRadiation(5, 0, 0f);
        col.OfferRadiation(6, 0, 42f);
        Check(col.Selected.Count == 1, "the zero waits in its own lane");
        SendAll(col);
        Check(col.Sent == 2 && peer.RadiationConfirmed.Get(5) && peer.RadiationConfirmed.Get(6) && peer.Radiation.Count == 2, "both confirmed and in the shadow");
        col.Begin(peer, ThermalStream.Radiation, 2);
        col.OfferRadiation(5, 0, 0f);
        col.OfferRadiation(6, 0, 43f);
        Check(col.Select() == 0 && col.Selected.Count == 0, "unchanged (1 rad is under 5): nothing");
        col.Begin(peer, ThermalStream.Radiation, 31);
        col.OfferRadiation(5, 0, 0f);
        SendAll(col);
        Check(col.Sent == 1 && peer.Radiation.TryGet(5, out var e) && e.ZeroRepeated, "the age-out repeats the zero once");
        col.Begin(peer, ThermalStream.Radiation, 61);
        col.OfferRadiation(5, 0, 0f);
        Check(col.Forgotten == 1 && !peer.Radiation.TryGet(5, out _) && peer.RadiationConfirmed.Get(5), "then it is forgotten (still confirmed: the client has 0)");
        SendAll(col);
        Check(col.Sent == 0, "nothing sent for it");
        col.Begin(peer, ThermalStream.Radiation, 62);
        col.OfferRadiation(5, 0, 0f);
        Check(col.Select() == 0 && col.Selected.Count == 0, "a confirmed zero stays quiet");
        col.OfferRadiation(5, 0, 7f);
        Check(col.Selected.Count == 1 && col.Selected[0].Reason == ThermalSendReason.Crossing, "until it rises");
    }

    static void PausedIsolation()
    {
        var peer = new ThermalPeerShadow();
        var col = new ThermalCollector();
        var skips = new ThermalWorldSkips();
        uint a = Key(100, 1), b = Key(200, 1);
        col.Begin(peer, ThermalStream.Building, 1);
        col.OfferBuilding(a, 0, 300f, false);
        col.OfferBuilding(b, 1, 300f, false);
        SendAll(col);
        // World 1 pauses; both buildings change by 10 K.
        col.Begin(peer, ThermalStream.Building, 2);
        skips.Reset();
        skips.Set(0, ThermalSyncRules.Classify(false, false));
        skips.Set(1, ThermalSyncRules.Classify(true, false));
        foreach (var (key, world) in new[] { (a, 0), (b, 1) })
        {
            Check(skips.TryGet(world, out var skip), "looked up once per world and scan");
            if (skip != ThermalSkip.None) col.Hold(skip);
            else col.OfferBuilding(key, (byte)world, 310f, false);
        }
        SendAll(col);
        Check(col.Sent == 1 && col.SkippedPaused == 1, "only the running world's building goes");
        Check(peer.Buildings.TryGet(b, out var eb) && eb.Value == 300f && eb.SentScan == 1, "the paused world's shadow is untouched");
        Check(peer.Buildings.TryGet(a, out var ea) && ea.Value == 310f, "the running world's moves on");
        col.Begin(peer, ThermalStream.Building, 90);
        col.Hold(ThermalSkip.Paused);
        col.Hold(ThermalSkip.Swap);
        SendAll(col);
        Check(col.Sent == 0 && col.SkippedPaused == 1 && col.SkippedSwap == 1, "held entries are counted, never sent (no age-out either)");
        Check(ThermalSyncRules.Classify(false, true) == ThermalSkip.Swap && ThermalSyncRules.Classify(true, true) == ThermalSkip.Swap
            && ThermalSyncRules.Classify(true, false) == ThermalSkip.Paused && ThermalSyncRules.Classify(false, false) == ThermalSkip.None, "classification");
        skips.Reset();
        Check(!skips.TryGet(1, out _) && !skips.TryGet(300, out _), "a new scan looks again; no world above 255");

        // Global pause: one scan after the game ran, then nothing until it runs again.
        var gate = new ThermalPauseGate();
        gate.OnFrame(false);
        Check(gate.Allow(false), "running: scans");
        gate.OnFrame(false);
        gate.OnFrame(true);
        Check(gate.Allow(true), "the first scan after the game ran still goes (the state it paused in)");
        gate.OnFrame(true);
        Check(!gate.Allow(true) && !gate.Allow(true), "then nothing while paused");
        gate.OnFrame(false);
        gate.OnFrame(true);
        Check(gate.Allow(true) && !gate.Allow(true), "a brief resume lets exactly one scan through");
        gate.OnFrame(false);
        Check(gate.Allow(false) && gate.Allow(false), "running again: every due scan");

        // The three scans: once a second each, a third apart, one per frame; a hitch keeps the phases.
        var clock = new ThermalScanClock(1.0);
        Check(clock.Due(10.0) == 0 && clock.Due(10.0) == -1, "buildings first, one per call");
        Check(clock.Due(10.2) == -1 && clock.Due(10.34) == 1 && clock.Due(10.67) == 2 && clock.Due(10.99) == -1 && clock.Due(11.0) == 0, "staggered");
        Check(clock.Due(15.5) == 1 && clock.Due(15.5) == 2 && clock.Due(15.5) == 0 && clock.Due(15.5) == -1, "after a hitch each runs once, most overdue first");
        Check(clock.Due(15.66) == -1 && clock.Due(15.67) == 2 && clock.Due(16.0) == 0 && clock.Due(16.34) == 1, "and keeps its phase");
    }

    static void LiveSwapForgetsOneWorld()
    {
        const int width = 10;
        var peer = new ThermalPeerShadow();
        peer.RadiationConfirmed.EnsureSize(width * 10);
        // World 1: x 0..4, world 2: x 5..9.
        uint a = Key(1 * width + 2, 1), b = Key(1 * width + 7, 1);
        peer.Buildings.Set(a, new ThermalShadowEntry { Value = 300f, World = 1 });
        peer.Buildings.Set(b, new ThermalShadowEntry { Value = 300f, World = 2 });
        peer.Items.Set(7, new ThermalShadowEntry { Value = 280f, World = 1 });
        peer.Items.Set(8, new ThermalShadowEntry { Value = 280f, World = 2 });
        peer.Radiation.Set(12, new ThermalShadowEntry { Value = 50f, World = 1 });
        peer.Radiation.Set(17, new ThermalShadowEntry { Value = 50f, World = 2 });
        foreach (int cell in new[] { 3, 12, 17, 18 }) peer.RadiationConfirmed.Set(cell);
        int n = peer.ForgetWorld(1, 0, 0, 4, 9, width);
        Check(n == 3, $"three entries of world 1 forgotten (got {n})");
        Check(!peer.Buildings.TryGet(a, out _) && peer.Buildings.TryGet(b, out _), "buildings: world 2 stays");
        Check(!peer.Items.TryGet(7, out _) && peer.Items.TryGet(8, out _), "items: world 2 stays");
        Check(!peer.Radiation.TryGet(12, out _) && peer.Radiation.TryGet(17, out _), "radiation entries: world 2 stays");
        Check(!peer.RadiationConfirmed.Get(3) && !peer.RadiationConfirmed.Get(12) && peer.RadiationConfirmed.Get(17) && peer.RadiationConfirmed.Get(18)
            && peer.RadiationConfirmed.CountSet == 2, "world 1's cells are unknown again (confirmed zeros too), world 2's stay");
        var col = new ThermalCollector();
        col.Begin(peer, ThermalStream.Building, 5);
        col.OfferBuilding(a, 1, 300f, false);
        col.OfferBuilding(b, 2, 300f, false);
        Check(col.Selected.Count == 1 && col.Selected[0].Key == a && col.Selected[0].Reason == ThermalSendReason.Unknown,
            "after the ACK the swapped world's building goes as first sight");
        peer.Clear();
        Check(peer.Count == 0 && peer.RadiationConfirmed.CountSet == 0, "a client that leaves or reloads starts over");
    }

    static void RadiationExpectedTracking()
    {
        var exp = new RadiationExpectation(3);
        float grid = 10f;
        Check(exp.DeltaTo(4, 50f, grid, 100) == 40f, "first write: target - Grid");
        exp.Applied(4, 50f, 100);
        // The Grid still shows 10 (double-buffered native frames); the next packet says 60.
        float d2 = exp.DeltaTo(4, 60f, grid, 101);
        Check(d2 == 10f, $"only the difference to the pending value, not 50 again (got {d2})");
        exp.Applied(4, 60f, 101);
        Check(exp.DeltaTo(4, 60f, grid, 102) == 0f, "the same target again before it lands: no second delta");
        grid = 60f; // landed (a client without the tracking would hold 10 + 40 + 50 + 50 = 150)
        Check(exp.DeltaTo(4, 60f, grid, 104) == 0f && exp.DeltaTo(4, 55f, grid, 104) == -5f, "landed: the Grid is the basis again");
        Check(exp.Expire(103) == 0 && exp.Expire(104) == 1 && exp.Count == 0, "landed writes are forgotten");
        Check(exp.PendingBases == 2, "two lookups used the pending value");
        exp.Applied(1, 5f, 200);
        exp.Applied(2, 5f, 200);
        Check(exp.ForgetWhere(c => c == 1) == 1 && exp.Count == 1, "a live swap drops its rect's cells");
        exp.Clear();
        Check(exp.Count == 0, "a level load clears");
    }

    static void CapsKeepLargest()
    {
        var list = new List<ThermalEntry>();
        for (int i = 0; i < 10; i++) list.Add(new ThermalEntry { Key = (uint)i, Priority = i * 1.5f });
        Check(ThermalCap.Apply(list, 4) == 6 && list.Count == 4 && list[0].Key == 9 && list[3].Key == 6, "the four largest stay, largest first");
        Check(ThermalCap.Apply(list, 10) == 0 && list.Count == 4, "under the cap nothing is dropped");

        // A burst over the building cap: the largest changes go, the rest stay unsent for the next scan.
        var peer = new ThermalPeerShadow();
        var col = new ThermalCollector();
        int cap = ThermalSyncRules.MaxBuildingsPerScan, n = cap + 100;
        col.Begin(peer, ThermalStream.Building, 1);
        for (int i = 0; i < n; i++) col.OfferBuilding(Key(i, 1), 0, 300f, false);
        SendAll(col);
        Check(col.Capped == 100 && col.Sent == cap, "first sight is capped too");
        col.Begin(peer, ThermalStream.Building, 2);
        for (int i = 0; i < n; i++) col.OfferBuilding(Key(i, 1), 0, 302f + i * 0.01f, false);
        SendAll(col);
        Check(col.Capped == 100 && col.Sent == cap, "capped at the stream's limit");
        Check(peer.Buildings.TryGet(Key(0, 1), out var small) && small.Value == 300f, "the smallest change stays unsent (the shadow keeps the old value)");
        Check(peer.Buildings.TryGet(Key(cap - 1, 1), out var big) && Math.Abs(big.Value - ThermalSyncRules.RoundKelvin(302f + (cap - 1) * 0.01f)) < 1e-3f,
            "the largest went");
        Check(peer.Buildings.TryGet(Key(n - 1, 1), out _), "the ones first seen now went too (unknown outranks a 2 K change)");
        col.Begin(peer, ThermalStream.Building, 3);
        for (int i = 0; i < n; i++) col.OfferBuilding(Key(i, 1), 0, 302f + i * 0.01f, false);
        Check(col.Selected.Count == 100, $"the next scan sends the rest (got {col.Selected.Count})");

        // Radiation: first zeros have their own lane and cap.
        var rpeer = new ThermalPeerShadow();
        int cells = ThermalSyncRules.MaxZeroConfirmsPerScan + 50;
        rpeer.RadiationConfirmed.EnsureSize(cells + 10);
        col.Begin(rpeer, ThermalStream.Radiation, 1);
        for (int c = 0; c < cells; c++) col.OfferRadiation(c, 0, 0f);
        col.OfferRadiation(cells, 0, 500f);
        SendAll(col);
        Check(col.Capped == 50 && col.Sent == ThermalSyncRules.MaxZeroConfirmsPerScan + 1 && rpeer.RadiationConfirmed.Get(cells),
            "the value goes, the zero lane's cap of zeros goes, 50 wait");
        Check(!rpeer.RadiationConfirmed.Get(cells - 1), "an unsent zero stays unknown");
    }

    static void StaleScans()
    {
        Check(!ThermalSyncRules.IsStaleScan(false, 0, 5), "the first packet");
        Check(!ThermalSyncRules.IsStaleScan(true, 10, 10) && !ThermalSyncRules.IsStaleScan(true, 10, 11), "the same scan (split packets) and newer");
        Check(ThermalSyncRules.IsStaleScan(true, 10, 9) && ThermalSyncRules.IsStaleScan(true, 10, 1), "an older scan is dropped");
        Check(!ThermalSyncRules.IsStaleScan(true, 5000, 3), "far back: the host's stream restarted");
        Check(!ThermalSyncRules.IsStaleScan(true, uint.MaxValue, 2), "wrap-around counts forward");
    }

    static void RowWindowRotates()
    {
        int budget = ThermalSyncRules.MaxRadiationCellsPerScan, cursor = 0;
        Check(ThermalSyncRules.RowWindow(80, 120, budget, ref cursor, out int start) == 80 && start == 0 && cursor == 0, "a normal viewport is read whole");
        // 300 rows of 400 cells (zoomed out): 81 rows a scan, every row within 4 scans.
        var seen = new HashSet<int>();
        int scans = 0;
        while (seen.Count < 300 && scans < 10)
        {
            int n = ThermalSyncRules.RowWindow(300, 400, budget, ref cursor, out start);
            Check(n == budget / 400 && n * 400 <= budget, "a band within the budget");
            for (int k = 0; k < n; k++) seen.Add((start + k) % 300);
            scans++;
        }
        Check(seen.Count == 300 && scans == 4, $"every row within 4 scans (got {scans})");
        Check(ThermalSyncRules.RowWindow(0, 10, 100, ref cursor, out _) == 0 && ThermalSyncRules.RowWindow(10, 0, 100, ref cursor, out _) == 0, "empty viewports");
        cursor = 250;
        Check(ThermalSyncRules.RowWindow(100, 1000, 10000, ref cursor, out start) == 10 && start == 50 && cursor == 60, "the cursor wraps into the viewport of now");
    }

    static void RadiationOverlayHolds()
    {
        var o = new RadiationOverlay();
        // The host's values: kept, also a zero where the native field still shows the B0 client's stale value.
        Check(o.Set(10, 125f, 0f, 1.0) && o.Set(11, 0f, 37f, 1.0) && o.Set(12, 0f, 0f, 1.0), "sets");
        Check(o.Count == 2 && o.TryGet(10, out float v10) && v10 == 125f && o.TryGet(11, out float v11) && v11 == 0f, "a host value and a host zero over a stale native value are held");
        Check(!o.TryGet(12, out _), "a zero the native field already shows is not held");
        // A refresh updates in place; a zero once the native field agrees drops the cell.
        Check(o.Set(10, 118f, 125f, 2.0) && o.TryGet(10, out v10) && v10 == 118f && o.Count == 2, "refresh in place");
        Check(o.Set(11, 0f, 0f, 2.0) && !o.TryGet(11, out _) && o.Count == 1, "the zero is dropped once the field holds it");
        // Iteration covers exactly the held cells (what OnNativeFrame writes after every StepTheSim).
        o.Set(20, 5f, 0f, 3.0); o.Set(21, 6f, 0f, 3.0); o.Set(22, 7f, 0f, 3.0);
        var seen = new HashSet<int>();
        for (int i = 0; i < o.Count; i++) seen.Add(o.CellAt(i));
        Check(seen.SetEquals(new[] { 10, 20, 21, 22 }), "iteration = held cells");
        // A live swap forgets its rect; an old cell expires after 90 s of client run time.
        Check(o.ForgetWhere(c => c >= 20 && c <= 21) == 2 && o.Count == 2 && o.TryGet(22, out _) && !o.TryGet(20, out _), "forget a rect");
        Check(o.Expire(2.0 + RadiationOverlay.MaxAgeSeconds + 0.5) == 1 && o.TryGet(22, out _) && !o.TryGet(10, out _), "cell 10 (seen at 2 s) expires, 22 (3 s) stays");
        Check(o.Expire(3.0 + RadiationOverlay.MaxAgeSeconds + 0.5) == 1 && o.Count == 0, "then 22");
        // Growth past the first arrays keeps the index right.
        for (int c = 0; c < 5000; c++) o.Set(1000 + c, c + 1, 0f, 10.0);
        Check(o.Count == 5000 && o.TryGet(1000 + 4321, out float vb) && vb == 4322f, "growth");
        o.Clear();
        Check(o.Count == 0 && !o.TryGet(1000, out _), "clear");
    }
}
