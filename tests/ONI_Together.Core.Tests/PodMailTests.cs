using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.SharedUniverse;

/// <summary>Printing-pod mail: transit timing, capacity, eligibility, destinations, save data, reconciliation, wire format.</summary>
static class PodMailTests
{
    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("mail transit: half a cycle by default, 0 = instant, clamped", TransitTiming),
        ("mail shipments come due in arrival order; fast-forward never goes before now", DueAndFastForward),
        ("mail capacity: clamped to the storage, nothing while inactive, full at the locker margin", Capacity),
        ("mail outbox offers locker categories without critters; only items are mailable", Eligibility),
        ("mail destinations: other claimed homes with a pod, cycling, refusals in order", Destinations),
        ("mail delivery falls back to the sender, else waits", DeliveryFallback),
        ("mail save data round trip keeps ids, times and items", SaveRoundTrip),
        ("mail save data: old saves are empty, broken entries are dropped with a reason", SaveMigrationAndRepair),
        ("mail reconcile keeps present items, drops empty shipments, returns orphans", Reconcile),
        ("mail snapshot round trip and bounds", SnapshotRoundTrip),
        ("mail dynamic units follow selected items (units, kcal, kg, mixed)", DynamicUnits),
    };

    static void TransitTiming()
    {
        Near(0.5f, PodMailRules.ClampTransitCycles(float.NaN));
        Near(0.5f, PodMailRules.ClampTransitCycles(-1f));
        Near(0f, PodMailRules.ClampTransitCycles(0f));
        Near(2f, PodMailRules.ClampTransitCycles(2f));
        Near(PodMailRules.MaxTransitCycles, PodMailRules.ClampTransitCycles(float.PositiveInfinity));
        Near(300f, PodMailRules.TransitSeconds(PodMailRules.DefaultTransitCycles));
        Near(0f, PodMailRules.TransitSeconds(0f));
        Near(400f, PodMailRules.ArrivalTime(100f, 300f));
        Near(100f, PodMailRules.ArrivalTime(100f, -5f));
        Near(100f, PodMailRules.ArrivalTime(100f, float.NaN));
        Near(250f, PodMailRules.Remaining(400f, 150f));
        Near(0f, PodMailRules.Remaining(400f, 500f));
        True(PodMailRules.HasArrived(400f, 400f), "arrives exactly on time");
        False(PodMailRules.HasArrived(400f, 399.9f));

        var model = new PodMailModel();
        var instant = model.Add(1, 2, 50f, 0f, new[] { 7 });
        True(PodMailRules.HasArrived(instant.ArriveAt, 50f), "instant mail is due when it leaves");
    }

    static void DueAndFastForward()
    {
        var model = new PodMailModel();
        var late = model.Add(1, 2, 0f, 300f, new[] { 1, 2 });
        var early = model.Add(2, 1, 10f, 100f, new[] { 3 });
        var other = model.Add(1, 3, 20f, 100f, new[] { 4, 4, 5 });
        Equal(2, other.ItemIds.Count);
        Equal(1, late.Id);
        Equal(4, model.NextId);
        Equal(0, model.Due(100f).Count);
        Sequence(new[] { early.Id, other.Id }, model.Due(120f).Select(s => s.Id).ToList());
        Equal(1, model.FastForward(late.Id, 50f, 120f));
        Near(250f, late.ArriveAt);
        Equal(1, model.FastForward(late.Id, 1000f, 120f));
        Near(120f, late.ArriveAt);
        Equal(0, model.FastForward(null, 0f, 120f)); // everything is due already; nothing moves back
        // Ties on arrival time go by id.
        Sequence(new[] { early.Id, late.Id, other.Id }, model.Due(120f).Select(s => s.Id).ToList());
        True(model.Remove(early.Id), "remove");
        False(model.Remove(early.Id));
        Equal(2, model.Count);
        Equal(0, model.From(2).Count());
        Equal(1, model.To(3).Count());
    }

    static void Capacity()
    {
        Near(PodMailRules.DefaultCapacityKg, PodMailRules.ClampCapacity(float.NaN, 20000f));
        Near(0f, PodMailRules.ClampCapacity(-5f, 20000f));
        Near(PodMailRules.MaxCapacityKg, PodMailRules.ClampCapacity(50000f, 100000f));
        Near(500f, PodMailRules.ClampCapacity(800f, 500f));
        Near(800f, PodMailRules.ClampCapacity(800f, 0f));
        Near(0f, PodMailRules.EffectiveCapacity(false, 800f, 20000f));
        Near(800f, PodMailRules.EffectiveCapacity(true, 800f, 20000f));
        True(PodMailRules.IsFull(999.6f, 1000f, 0.5f), "within the locker margin");
        False(PodMailRules.IsFull(999.4f, 1000f, 0.5f));
        False(PodMailRules.IsFull(0f, 0f, 0.5f));
        False(PodMailRules.IsFull(10f, 0f, 0.5f));
        False(PodMailRules.IsFull(0f, 0.2f, 0.5f));
        True(PodMailRules.IsFull(0.1f, 0.2f, 0.5f), "a tiny capacity is full with anything in it");
    }

    static void Eligibility()
    {
        // Protocol 22: Egg is excluded alongside BagableCreature/SwimmingCreature so eggs never hatch/crack in sealed Transit storage.
        var categories = PodMailRules.OutboxCategories(new string?[] { "Metal", "Edible", "BagableCreature", "Metal", "", null, "Liquid", "SwimmingCreature", "Egg", "Breathable" });
        Sequence(new[] { "Metal", "Edible", "Liquid", "Breathable" }, categories);
        Equal(0, PodMailRules.OutboxCategories(null).Count);
        True(PodMailRules.IsMailable(MailObjectKind.Item), "items");
        False(PodMailRules.IsMailable(MailObjectKind.Duplicant));
        False(PodMailRules.IsMailable(MailObjectKind.Critter));
        False(PodMailRules.IsMailable(MailObjectKind.Other));
    }

    static void Destinations()
    {
        var homes = new[] { 5, 2, -1, 2, 8 };
        Sequence(new[] { 2, 8 }, PodMailRules.Destinations(5, homes));
        Equal(0, PodMailRules.Destinations(5, null).Count);
        True(PodMailRules.IsValidDestination(5, 8, homes), "another home");
        False(PodMailRules.IsValidDestination(5, 5, homes));
        False(PodMailRules.IsValidDestination(5, 3, homes));
        False(PodMailRules.IsValidDestination(5, -1, homes));
        var list = PodMailRules.Destinations(5, homes);
        Equal(2, PodMailRules.NextDestination(PodMailRules.NoDestination, list));
        Equal(8, PodMailRules.NextDestination(2, list));
        Equal(2, PodMailRules.NextDestination(8, list));
        Equal(2, PodMailRules.NextDestination(99, list));
        Equal(PodMailRules.NoDestination, PodMailRules.NextDestination(2, new List<int>()));

        Equal(PodMailRefusal.Disabled, PodMailRules.CheckSend(false, true, 5, 8, homes, 3));
        Equal(PodMailRefusal.NotClaimed, PodMailRules.CheckSend(true, false, 5, 8, homes, 3));
        Equal(PodMailRefusal.NoDestination, PodMailRules.CheckSend(true, true, 5, -1, homes, 3));
        Equal(PodMailRefusal.BadDestination, PodMailRules.CheckSend(true, true, 5, 5, homes, 3));
        Equal(PodMailRefusal.BadDestination, PodMailRules.CheckSend(true, true, 5, 3, homes, 3));
        Equal(PodMailRefusal.Empty, PodMailRules.CheckSend(true, true, 5, 8, homes, 0));
        Equal(PodMailRefusal.None, PodMailRules.CheckSend(true, true, 5, 8, homes, 1));
    }

    static void DeliveryFallback()
    {
        var pods = new HashSet<int> { 1, 2 };
        Equal(2, PodMailRules.DeliveryWorld(1, 2, pods.Contains));
        Equal(1, PodMailRules.DeliveryWorld(1, 7, pods.Contains));
        Equal(-1, PodMailRules.DeliveryWorld(6, 7, pods.Contains));
    }

    static void SaveRoundTrip()
    {
        var model = new PodMailModel();
        model.Add(1, 2, 10f, 300f, new[] { 11, 12 });
        model.Add(2, 1, 20f, 0f, new int[0]);
        model.Add(3, 1, 30f, 60f, new[] { 13 });
        model.Remove(2);
        var data = model.Capture();
        Equal(MailSaveData.CurrentVersion, data.Version);
        Sequence(new[] { 2, 1 }, data.ItemCounts);
        Sequence(new[] { 11, 12, 13 }, data.ItemIds);

        var copy = new PodMailModel();
        Equal(0, copy.Restore(data).Count);
        Equal(2, copy.Count);
        Equal(4, copy.NextId);
        var first = copy.Find(1)!;
        Equal(1, first.FromWorld);
        Equal(2, first.ToWorld);
        Near(10f, first.DispatchedAt);
        Near(310f, first.ArriveAt);
        Sequence(new[] { 11, 12 }, first.ItemIds);
        Sequence(new[] { 13 }, copy.Find(3)!.ItemIds);
        Equal(4, copy.Add(1, 3, 0f, 1f, new[] { 14 }).Id);
    }

    static void SaveMigrationAndRepair()
    {
        var model = new PodMailModel();
        model.Add(1, 2, 0f, 1f, new[] { 1 });
        Equal(0, model.Restore(null).Count);
        Equal(0, model.Count);
        Equal(0, model.Restore(new MailSaveData { Version = 0, Ids = { 1 } }).Count);
        Equal(0, model.Count);
        Equal(1, model.NextId);

        var broken = new MailSaveData
        {
            Version = MailSaveData.CurrentVersion,
            NextId = 2,
            Ids = { 5, 5, 6, 7, 9 },
            FromWorlds = { 1, 1, 2, 3, 1 },
            ToWorlds = { 2, 2, 2, 1, 2 },
            DispatchedAt = { 0f, 0f, 0f, float.NaN, 0f },
            ArriveAt = { 100f, 100f, 100f, 50f, 70f },
            ItemCounts = { 2, 1, 1, 2, 5 },
            ItemIds = { 1, 2, 3, 4, 2, 6 },
        };
        var warnings = model.Restore(broken);
        // 5 kept (items 1, 2); the second 5 is repeated; 6 has no route (2->2); 7 lists item 2 again (kept in 5 only) and
        // item 6, and its NaN dispatch time becomes 0; 9 runs past the end of the item list.
        Sequence(new[] { 5, 7 }, model.Shipments.Select(s => s.Id).ToList());
        Sequence(new[] { 1, 2 }, model.Find(5)!.ItemIds);
        Sequence(new[] { 6 }, model.Find(7)!.ItemIds);
        Near(0f, model.Find(7)!.DispatchedAt);
        Equal(8, model.NextId); // above every kept id, even though the save said 2
        True(warnings.Any(w => w.Contains("repeated")), "repeated id reported");
        True(warnings.Any(w => w.Contains("no valid route")), "bad route reported");
        True(warnings.Any(w => w.Contains("past the end")), "overrun reported");
        True(warnings.Any(w => w.Contains("listed twice")), "duplicate item reported");

        var shortLists = new MailSaveData { Version = 1, Ids = { 1, 2 }, FromWorlds = { 1 }, ToWorlds = { 2, 3 }, DispatchedAt = { 0f, 0f }, ArriveAt = { 1f, 2f }, ItemCounts = { 0, 0 } };
        var w2 = model.Restore(shortLists);
        Equal(1, model.Count);
        True(w2.Any(w => w.Contains("differ in length")), "length mismatch reported");

        var future = new MailSaveData { Version = 99, Ids = { 3 }, FromWorlds = { 1 }, ToWorlds = { 2 }, DispatchedAt = { 0f }, ArriveAt = { 1f }, ItemCounts = { 0 } };
        True(model.Restore(future).Any(w => w.Contains("newer")), "a newer version is read with a warning");
        Equal(1, model.Count);
    }

    static void Reconcile()
    {
        var model = new PodMailModel();
        var a = model.Add(1, 2, 0f, 10f, new[] { 10, 11, 12 });
        var b = model.Add(1, 3, 0f, 10f, new[] { 11, 13 });
        var c = model.Add(2, 1, 0f, 10f, new[] { 20 });
        var transit = new Dictionary<int, List<int>>
        {
            [1] = new List<int> { 10, 11, 13, 14 },
            [2] = new List<int> { 21 },
        };
        var result = model.Reconcile(transit);
        Sequence(new[] { 10, 11 }, a.ItemIds);
        Sequence(new[] { 13 }, b.ItemIds);
        Equal(null, model.Find(c.Id));
        Sequence(new[] { c.Id }, result.RemovedShipments);
        Sequence(new[] { 14 }, result.Orphans[1]);
        Sequence(new[] { 21 }, result.Orphans[2]);
        True(result.Warnings.Count >= 4, "every repair is reported");
        Equal(0, new PodMailModel().Reconcile(new Dictionary<int, List<int>>()).Warnings.Count);
    }

    static void SnapshotRoundTrip()
    {
        var snap = new PodMailSnapshot { Enabled = true, TransitSeconds = 300f, HostTime = 1234.5f };
        snap.Pods.Add(new PodMailPodView { World = 3, Active = true, OwnerKey = "guid:0123456789abcdef0123456789abcdef", OwnerName = "Ana", WorldName = "Terra", Destination = 5, AutoSend = true, Outbox = new byte[] { 1, 2, 3 }, Transit = new byte[0] });
        snap.Pods.Add(new PodMailPodView { World = 5, OwnerName = new string('x', 500) });
        var ship = new PodMailShipmentView { Id = 4, From = 3, To = 5, ArriveAt = 1500f, Mass = 120.5f, ItemCount = 3 };
        for (int i = 0; i < PodMailSnapshot.MaxLines + 4; i++)
            ship.Lines.Add(new MailLine { Tag = "Tag" + i, Mass = i, Units = i * 2 });
        snap.Shipments.Add(ship);

        var copy = RoundTrip(snap);
        True(copy.Enabled, "enabled");
        Near(300f, copy.TransitSeconds);
        Near(1234.5f, copy.HostTime);
        Equal(2, copy.Pods.Count);
        var pod = copy.FindPod(3)!;
        Equal("Ana", pod.OwnerName);
        Equal("Terra", pod.WorldName);
        Equal(5, pod.Destination);
        True(pod.AutoSend && pod.Active, "pod flags");
        Sequence(new byte[] { 1, 2, 3 }, pod.Outbox);
        Equal(0, pod.Transit.Length);
        Equal(PodMailSnapshot.MaxText, copy.FindPod(5)!.OwnerName.Length);
        Equal(null, copy.FindPod(9));
        var s = copy.Shipments.Single();
        Equal(4, s.Id);
        Equal(PodMailSnapshot.MaxLines, s.Lines.Count);
        Near(120.5f, s.Mass);
        Equal("Tag2", s.Lines[2].Tag);
        Near(4f, s.Lines[2].Units);

        Throws(() => PodMailSnapshot.Read(new BinaryReader(new MemoryStream(new byte[] { 9 }))));
        var tooMany = new MemoryStream();
        using (var w = new BinaryWriter(tooMany, System.Text.Encoding.UTF8, true))
        {
            w.Write(PodMailSnapshot.FormatVersion); w.Write(true); w.Write(0f); w.Write(0f); w.Write(PodMailSnapshot.MaxPods + 1);
        }
        tooMany.Position = 0;
        Throws(() => PodMailSnapshot.Read(new BinaryReader(tooMany)));
    }

    static void DynamicUnits()
    {
        // Empty -> kg
        Equal(PodMailUnitKind.MassKg, PodMailUnits.Resolve(Array.Empty<PodMailItemSpec>()).Kind);

        // Seeds (1 kg/unit) -> Units
        var seedMode = PodMailUnits.Resolve(new[] { new PodMailItemSpec(false, 0f, true, 1f) });
        Equal(PodMailUnitKind.Units, seedMode.Kind);
        True(seedMode.WholeValues, "units use whole numbers");
        Near(5f, seedMode.KgToDisplay(5f));
        Near(5f, seedMode.DisplayToKg(5f, 20000f));
        Near(200f, seedMode.SliderMaxDisplay(10f, 20000f));
        Near(500f, seedMode.SliderMaxDisplay(500f, 20000f)); // never clips existing value

        // Atmo Suits (200 kg/unit) -> Units with 200 kg conversion
        var suitMode = PodMailUnits.Resolve(new[] { new PodMailItemSpec(false, 0f, true, 200f) });
        Equal(PodMailUnitKind.Units, suitMode.Kind);
        Near(2f, suitMode.KgToDisplay(400f));
        Near(600f, suitMode.DisplayToKg(3f, 20000f));
        Near(100f, suitMode.SliderMaxDisplay(400f, 20000f)); // capped at 20000/200 = 100

        // Mixed unit weights (seed 1 kg + suit 200 kg) -> fallback to MassKg
        var mixedUnits = PodMailUnits.Resolve(new[]
        {
            new PodMailItemSpec(false, 0f, true, 1f),
            new PodMailItemSpec(false, 0f, true, 200f),
        });
        Equal(PodMailUnitKind.MassKg, mixedUnits.Kind);

        // Uniform food (Berry Sludge 4000 kcal/kg) -> Kcal
        var foodMode = PodMailUnits.Resolve(new[] { new PodMailItemSpec(true, 4000f, false, 1f) });
        Equal(PodMailUnitKind.Kcal, foodMode.Kind);
        Near(4000f, foodMode.KgToDisplay(1f));
        Near(2.5f, foodMode.DisplayToKg(10000f, 20000f));

        // Mixed food + ore -> MassKg
        var mixedFood = PodMailUnits.Resolve(new[]
        {
            new PodMailItemSpec(true, 4000f, false, 1f),
            new PodMailItemSpec(false, 0f, false, 1f),
        });
        Equal(PodMailUnitKind.MassKg, mixedFood.Kind);
    }

    // ---- helpers ----------------------------------------------------------------------------

    static PodMailSnapshot RoundTrip(PodMailSnapshot snap)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
            snap.Write(w);
        ms.Position = 0;
        return PodMailSnapshot.Read(new BinaryReader(ms));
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

    static void Near(float expected, float actual)
    {
        if (Math.Abs(expected - actual) > 0.001f)
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    static void Sequence<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual)
    {
        if (expected.Count != actual.Count || !expected.SequenceEqual(actual))
            throw new InvalidOperationException($"expected [{string.Join(",", expected)}], got [{string.Join(",", actual)}]");
    }

    static void Throws(System.Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new InvalidOperationException("expected InvalidDataException");
    }
}
