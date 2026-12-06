using System;
using System.IO;
using Shared.Helpers;
using Shared.OxySync;
using Shared.Sync;

internal static class BehaviourLookupAndCritterOrderTests
{
    private sealed class FakeBehaviour
    {
        public string Name { get; }
        public bool Dead { get; set; }
        public FakeBehaviour(string name) => Name = name;
    }

    public static readonly (string Name, System.Action Run)[] All =
    {
        ("BehaviourLookupIndex: NetId=0 objects never collide or enter index", ZeroNetIdObjectsNeverCollide),
        ("BehaviourLookupIndex: re-indexing from 0 to distinct NetIds preserves base BehaviourId", ReindexFromZeroPreservesBaseId),
        ("BehaviourLookupIndex: duplicate types on same non-zero NetId get distinct ids", DuplicateTypesOnSameNetIdGetDistinctIds),
        ("BehaviourLookupIndex: OverrideNetId evicts old key without leaking", OverrideNetIdEvictsOldKey),
        ("BehaviourLookupIndex: dead entry at base id is evicted for reloaded object", DeadEntryEvictedForReloadedObject),
        ("BehaviourLookupIndex: Remove cleans exact key and tolerates unindexed items", RemoveCleansExactKey),
        ("CritterOrderPayload: Attack with TopPriority round-trips cleanly", AttackWithPriorityRoundTrips),
        ("CritterOrderPayload: Attack cancel omits priority bytes (6 bytes)", AttackCancelIsCompact),
        ("CritterOrderPayload: Capture with UpdateMarkedPriority round-trips cleanly", CaptureFlagsRoundTrip),
        ("CritterOrderPayload: Capture cancel round-trips cleanly", CaptureCancelRoundTrips),
    };

    private static void ZeroNetIdObjectsNeverCollide()
    {
        var index = new BehaviourLookupIndex<FakeBehaviour>();
        int baseId = DeterministicHash.Hash32("ONI_Together.Networking.OxySync.Components.OxySyncEntityPositionHandler");
        var critters = new[]
        {
            new FakeBehaviour("LightBug0"),
            new FakeBehaviour("Crab0"),
            new FakeBehaviour("Crab1"),
            new FakeBehaviour("Crab2"),
        };

        foreach (var c in critters)
        {
            int resolved = index.Index(c, 0, baseId, b => b.Dead);
            AssertEqual(baseId, resolved);
            AssertFalse(index.IsIndexedAt(c, 0));
        }

        AssertEqual(0, index.Count);
        AssertFalse(index.TryGet(0, baseId, out _));
    }

    private static void ReindexFromZeroPreservesBaseId()
    {
        var index = new BehaviourLookupIndex<FakeBehaviour>();
        int baseId = DeterministicHash.Hash32("ONI_Together.Networking.OxySync.Components.OxySyncEntityPositionHandler");
        var crab0 = new FakeBehaviour("Crab0");
        var crab1 = new FakeBehaviour("Crab1");
        var crab2 = new FakeBehaviour("Crab2");

        // All three spawn with NetId == 0 before NetworkIdentity.OnSpawn()
        AssertEqual(baseId, index.Index(crab0, 0, baseId, b => b.Dead));
        AssertEqual(baseId, index.Index(crab1, 0, baseId, b => b.Dead));
        AssertEqual(baseId, index.Index(crab2, 0, baseId, b => b.Dead));

        // NetworkIdentity assigns real distinct NetIds
        const int net0 = -789641262;
        const int net1 = -1654074153;
        const int net2 = 953830502;
        AssertEqual(baseId, index.Index(crab0, net0, baseId, b => b.Dead));
        AssertEqual(baseId, index.Index(crab1, net1, baseId, b => b.Dead));
        AssertEqual(baseId, index.Index(crab2, net2, baseId, b => b.Dead));

        AssertEqual(3, index.Count);
        AssertTrue(index.IsIndexedAt(crab0, net0));
        AssertTrue(index.IsIndexedAt(crab1, net1));
        AssertTrue(index.IsIndexedAt(crab2, net2));
        AssertTrue(index.TryGet(net0, baseId, out var f0) && ReferenceEquals(f0, crab0));
        AssertTrue(index.TryGet(net1, baseId, out var f1) && ReferenceEquals(f1, crab1));
        AssertTrue(index.TryGet(net2, baseId, out var f2) && ReferenceEquals(f2, crab2));
    }

    private static void DuplicateTypesOnSameNetIdGetDistinctIds()
    {
        var index = new BehaviourLookupIndex<FakeBehaviour>();
        int baseId = DeterministicHash.Hash32("FewSyncVarBehaviour");
        var a = new FakeBehaviour("A");
        var b = new FakeBehaviour("B");
        var c = new FakeBehaviour("C");

        AssertEqual(baseId, index.Index(a, 42, baseId, x => x.Dead));
        AssertEqual(baseId + 1, index.Index(b, 42, baseId, x => x.Dead));
        AssertEqual(baseId + 2, index.Index(c, 42, baseId, x => x.Dead));
        AssertEqual(3, index.Count);

        AssertTrue(index.TryGet(42, baseId, out var fa) && ReferenceEquals(fa, a));
        AssertTrue(index.TryGet(42, baseId + 1, out var fb) && ReferenceEquals(fb, b));
        AssertTrue(index.TryGet(42, baseId + 2, out var fc) && ReferenceEquals(fc, c));
    }

    private static void OverrideNetIdEvictsOldKey()
    {
        var index = new BehaviourLookupIndex<FakeBehaviour>();
        int baseId = DeterministicHash.Hash32("OxySyncEntityPositionHandler");
        var a = new FakeBehaviour("A");
        var b = new FakeBehaviour("B");

        AssertEqual(baseId, index.Index(a, 100, baseId, x => x.Dead));
        AssertEqual(baseId + 1, index.Index(b, 100, baseId, x => x.Dead));

        // OverrideNetId(100 -> 200) re-indexes both cleanly
        AssertEqual(baseId, index.Index(a, 200, baseId, x => x.Dead));
        AssertEqual(baseId + 1, index.Index(b, 200, baseId, x => x.Dead));

        AssertEqual(2, index.Count);
        AssertFalse(index.TryGet(100, baseId, out _));
        AssertFalse(index.TryGet(100, baseId + 1, out _));
        AssertFalse(index.IsIndexedAt(a, 100));
        AssertTrue(index.IsIndexedAt(a, 200));
        AssertTrue(index.TryGet(200, baseId, out var fa) && ReferenceEquals(fa, a));
        AssertTrue(index.TryGet(200, baseId + 1, out var fb) && ReferenceEquals(fb, b));
    }

    private static void DeadEntryEvictedForReloadedObject()
    {
        var index = new BehaviourLookupIndex<FakeBehaviour>();
        int baseId = DeterministicHash.Hash32("OxySyncEntityPositionHandler");
        var oldObj = new FakeBehaviour("Old");
        var newObj = new FakeBehaviour("New");

        AssertEqual(baseId, index.Index(oldObj, 77, baseId, x => x.Dead));
        oldObj.Dead = true;

        int resolved = index.Index(newObj, 77, baseId, x => x.Dead);
        AssertEqual(baseId, resolved);
        AssertEqual(1, index.Count);
        AssertTrue(index.TryGet(77, baseId, out var found) && ReferenceEquals(found, newObj));
        AssertFalse(index.IsIndexedAt(oldObj, 77));
    }

    private static void RemoveCleansExactKey()
    {
        var index = new BehaviourLookupIndex<FakeBehaviour>();
        int baseId = DeterministicHash.Hash32("TestBehaviour");
        var item = new FakeBehaviour("X");

        AssertFalse(index.Remove(item));
        index.Index(item, 55, baseId, x => x.Dead);
        AssertEqual(1, index.Count);
        AssertTrue(index.Remove(item));
        AssertEqual(0, index.Count);
        AssertFalse(index.TryGet(55, baseId, out _));
        AssertFalse(index.Remove(item));
    }

    private static byte[] Serialize(CritterOrderPayload payload)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        payload.Write(bw);
        bw.Flush();
        return ms.ToArray();
    }

    private static CritterOrderPayload Deserialize(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes);
        using var br = new BinaryReader(ms);
        return CritterOrderPayload.Read(br);
    }

    private static void AttackWithPriorityRoundTrips()
    {
        var original = new CritterOrderPayload
        {
            NetId = -1654074153,
            Kind = CritterOrderKind.Attack,
            Enabled = true,
            HasPriority = true,
            UpdateMarkedPriority = false,
            PriorityClass = 1, // topPriority (Yellow Alert !!)
            PriorityValue = 5,
        };
        var bytes = Serialize(original);
        AssertEqual(14, bytes.Length);
        var copy = Deserialize(bytes);
        AssertEqual(original.NetId, copy.NetId);
        AssertEqual(original.Kind, copy.Kind);
        AssertTrue(copy.Enabled);
        AssertTrue(copy.HasPriority);
        AssertFalse(copy.UpdateMarkedPriority);
        AssertEqual(1, copy.PriorityClass);
        AssertEqual(5, copy.PriorityValue);
    }

    private static void AttackCancelIsCompact()
    {
        var original = new CritterOrderPayload
        {
            NetId = 953830502,
            Kind = CritterOrderKind.Attack,
            Enabled = false,
            HasPriority = false,
        };
        var bytes = Serialize(original);
        AssertEqual(6, bytes.Length);
        var copy = Deserialize(bytes);
        AssertEqual(original.NetId, copy.NetId);
        AssertEqual(CritterOrderKind.Attack, copy.Kind);
        AssertFalse(copy.Enabled);
        AssertFalse(copy.HasPriority);
        AssertFalse(copy.UpdateMarkedPriority);
    }

    private static void CaptureFlagsRoundTrip()
    {
        var original = new CritterOrderPayload
        {
            NetId = 167161952,
            Kind = CritterOrderKind.Capture,
            Enabled = true,
            HasPriority = true,
            UpdateMarkedPriority = true,
            PriorityClass = 0, // basic
            PriorityValue = 9,
        };
        var bytes = Serialize(original);
        AssertEqual(14, bytes.Length);
        var copy = Deserialize(bytes);
        AssertEqual(original.NetId, copy.NetId);
        AssertEqual(CritterOrderKind.Capture, copy.Kind);
        AssertTrue(copy.Enabled);
        AssertTrue(copy.HasPriority);
        AssertTrue(copy.UpdateMarkedPriority);
        AssertEqual(0, copy.PriorityClass);
        AssertEqual(9, copy.PriorityValue);
    }

    private static void CaptureCancelRoundTrips()
    {
        var original = new CritterOrderPayload
        {
            NetId = -789556828,
            Kind = CritterOrderKind.Capture,
            Enabled = false,
            HasPriority = false,
            UpdateMarkedPriority = false,
        };
        var bytes = Serialize(original);
        AssertEqual(6, bytes.Length);
        var copy = Deserialize(bytes);
        AssertEqual(original.NetId, copy.NetId);
        AssertEqual(CritterOrderKind.Capture, copy.Kind);
        AssertFalse(copy.Enabled);
        AssertFalse(copy.HasPriority);
        AssertFalse(copy.UpdateMarkedPriority);
    }

    private static void AssertTrue(bool value)
    {
        if (!value) throw new Exception("Expected true");
    }

    private static void AssertFalse(bool value)
    {
        if (value) throw new Exception("Expected false");
    }

    private static void AssertEqual<T>(T expected, T actual)
    {
        if (!Equals(expected, actual))
            throw new Exception($"Expected {expected}, got {actual}");
    }
}
