using System.Collections.Generic;
using Shared.Sync;

static class DesyncRulesTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("desync: a fresh spawn supersedes a removal of an older object with its NetId", FreshSpawnSupersedes),
        ("desync: a parked spawn is discarded by a removal that arrived while it waited", ParkedSpawnDiscarded),
        ("desync: a fresh spawn leaves the removal to another parked spawn of the NetId", FreshSpawnKeepsParkedRemoval),
        ("desync: build links only between the same kind of object", BuildLinkKinds),
        ("desync: no ground removal for equipment contents, still for duplicant storage", GroundRemovalRules),
        ("desync: status sync stops for stored items only", StoredStatusRules),
        ("desync: cluster hazard adoption picks the nearest copy without a NetId", HazardAdoption),
        ("desync: axial hex distance", AxialDistance),
        ("desync: shadow table promotes the newest live shadow", ShadowPromotesNewestLive),
        ("desync: shadow table drops dead shadows and empties", ShadowDropsDead),
        ("desync: removing a shadow keeps the others", ShadowRemove),
        ("desync: cell gated queue finds parked items", QueueAny),
        ("desync: config fallback never re-keys on the host", ConfigRekey),
    };

    static void FreshSpawnSupersedes()
    {
        Check.Equal(PendingRemovalRules.SpawnOutcome.Spawn, PendingRemovalRules.Decide(false, false, false));
        Check.Equal(PendingRemovalRules.SpawnOutcome.SupersedeAndSpawn, PendingRemovalRules.Decide(false, true, false));
    }

    static void ParkedSpawnDiscarded()
    {
        Check.Equal(PendingRemovalRules.SpawnOutcome.DiscardRemoved, PendingRemovalRules.Decide(true, true, false));
        Check.Equal(PendingRemovalRules.SpawnOutcome.DiscardRemoved, PendingRemovalRules.Decide(true, true, true));
        Check.Equal(PendingRemovalRules.SpawnOutcome.Spawn, PendingRemovalRules.Decide(true, false, false));
    }

    static void FreshSpawnKeepsParkedRemoval()
    {
        Check.Equal(PendingRemovalRules.SpawnOutcome.SpawnKeepPending, PendingRemovalRules.Decide(false, true, true));
    }

    static void BuildLinkKinds()
    {
        Check.True(BuildLinkRules.KindMatches(BuildLinkRules.Site, localIsSite: true));
        Check.False(BuildLinkRules.KindMatches(BuildLinkRules.Site, localIsSite: false));
        Check.True(BuildLinkRules.KindMatches(BuildLinkRules.Finished, localIsSite: false));
        Check.False(BuildLinkRules.KindMatches(BuildLinkRules.Finished, localIsSite: true));
        Check.True(BuildLinkRules.KindMatches(0, localIsSite: true));
        Check.True(BuildLinkRules.KindMatches(7, localIsSite: false));
    }

    static void GroundRemovalRules()
    {
        Check.True(RemovalBroadcastRules.ShouldBroadcastGroundRemoval(true, false, false, false));
        Check.False(RemovalBroadcastRules.ShouldBroadcastGroundRemoval(false, false, false, false));
        Check.False(RemovalBroadcastRules.ShouldBroadcastGroundRemoval(true, true, false, false));
        Check.False(RemovalBroadcastRules.ShouldBroadcastGroundRemoval(true, false, true, holderIsEquipment: true));
        Check.True(RemovalBroadcastRules.ShouldBroadcastGroundRemoval(true, false, true, holderIsEquipment: false));
        Check.True(RemovalBroadcastRules.ShouldBroadcastGroundRemoval(true, false, false, holderIsEquipment: true));
    }

    static void StoredStatusRules()
    {
        Check.True(StoredItemSyncRules.SuppressStatusSync(true, true, false));
        Check.False(StoredItemSyncRules.SuppressStatusSync(true, false, false));
        Check.False(StoredItemSyncRules.SuppressStatusSync(false, true, false));
        Check.False(StoredItemSyncRules.SuppressStatusSync(true, true, true));
    }

    static void HazardAdoption()
    {
        var c = new List<(bool SamePrefab, bool SameDestination, bool HasNetId, int Q, int R)>
        {
            (true, true, true, 0, 0),    // already named
            (true, false, false, 1, 0),  // other world
            (false, true, false, 1, 0),  // other prefab
            (true, true, false, 5, -2),
            (true, true, false, 2, 0),
        };
        Check.Equal(4, ClusterHazardAdoption.Pick(c, 2, 1));
        Check.Equal(3, ClusterHazardAdoption.Pick(c, 5, -2));
        c.RemoveAt(4);
        c.RemoveAt(3);
        Check.Equal(-1, ClusterHazardAdoption.Pick(c, 0, 0));
    }

    static void AxialDistance()
    {
        Check.Equal(0, ClusterHazardAdoption.AxialDistance(3, -1, 3, -1));
        Check.Equal(1, ClusterHazardAdoption.AxialDistance(0, 0, 1, -1));
        Check.Equal(3, ClusterHazardAdoption.AxialDistance(0, 0, 2, 1));
        Check.Equal(4, ClusterHazardAdoption.AxialDistance(-2, 0, 2, 0));
    }

    sealed class Obj { public bool Alive = true; public int Id; }

    static void ShadowPromotesNewestLive()
    {
        var t = new IdentityShadowTable<Obj>();
        var a = new Obj { Id = 5 };
        var b = new Obj { Id = 5 };
        t.Add(5, a);
        t.Add(5, b);
        t.Add(5, b);
        Check.Equal(2, t.Count);
        Check.True(ReferenceEquals(b, t.TakeLive(5, o => o.Alive && o.Id == 5)));
        Check.True(ReferenceEquals(a, t.TakeLive(5, o => o.Alive && o.Id == 5)));
        Check.True(t.TakeLive(5, o => true) == null);
        Check.Equal(0, t.Count);
    }

    static void ShadowDropsDead()
    {
        var t = new IdentityShadowTable<Obj>();
        var a = new Obj { Id = 9, Alive = false };
        var b = new Obj { Id = 8 };
        t.Add(9, a);
        t.Add(9, b);
        Check.True(t.TakeLive(9, o => o.Alive && o.Id == 9) == null);
        Check.Equal(0, t.Count);
    }

    static void ShadowRemove()
    {
        var t = new IdentityShadowTable<Obj>();
        var a = new Obj { Id = 1 };
        var b = new Obj { Id = 1 };
        t.Add(1, a);
        t.Add(1, b);
        Check.True(t.Remove(1, b));
        Check.False(t.Remove(1, b));
        Check.False(t.Remove(2, a));
        Check.True(ReferenceEquals(a, t.TakeLive(1, null)));
        t.Add(3, a);
        t.Clear();
        Check.Equal(0, t.Count);
    }

    static void ConfigRekey()
    {
        Check.False(ConfigRekeyRules.ShouldRekey(true, true, false));
        Check.False(ConfigRekeyRules.ShouldRekey(true, false, false));
        Check.True(ConfigRekeyRules.ShouldRekey(false, true, true));
        Check.True(ConfigRekeyRules.ShouldRekey(false, false, false));
        Check.False(ConfigRekeyRules.ShouldRekey(false, false, true));
    }

    static void QueueAny()
    {
        var q = new CellGatedQueue<int>(4, 3);
        Check.False(q.Any(x => x == 2));
        q.Enqueue(1, 10, 0);
        q.Enqueue(2, 11, 0);
        Check.True(q.Any(x => x == 2));
        Check.False(q.Any(x => x == 3));
        Check.False(q.Any(null));
    }
}
