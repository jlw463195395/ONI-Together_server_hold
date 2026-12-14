using System;
using System.Collections.Generic;
using Shared.Sync;

/// <summary>Pure rules behind the 2026-12-15 night sync sweep (Shared/Sync/SyncSweepPolicy.cs).</summary>
internal static class SyncSweepTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("sweep: a construction site's derived dig-marker priority is not announced", DerivedPriorityIsNotAnnounced),
		("sweep: host relays only the priority entries it resolved", HostRelaysResolvedOnly),
		("sweep: the repair material proxy is a host-only storage holder", RepairProxyIsHostOnly),
		("sweep: stale fabricator needs are cleared only while not operational", StaleFabricatorNeeds),
		("sweep: only a merged non-tank chunk in a suit is pushed", SuitMergedChunkPush),
		("sweep: only the host flips the reef geyser phase", ReefGeyserPhaseRules),
		("sweep: a planted decor plant is announced once it has spawned", PlantedDecorAnnounce),
		("sweep: the host tracks clothing for its location, clients do not", ClothingTracking),
	};

	private static void Expect(bool condition, string what)
	{
		if (!condition)
			throw new Exception(what);
	}

	private static void DerivedPriorityIsNotAnnounced()
	{
		Expect(PriorityRelayPolicy.ShouldAnnounce(applyingRemote: false, derivedFromConstructionSite: false), "a player's own change is announced");
		Expect(!PriorityRelayPolicy.ShouldAnnounce(applyingRemote: false, derivedFromConstructionSite: true), "a site stamping its dig markers is not");
		Expect(!PriorityRelayPolicy.ShouldAnnounce(applyingRemote: true, derivedFromConstructionSite: false), "applying a remote change is not echoed");
		Expect(!PriorityRelayPolicy.ShouldAnnounce(applyingRemote: true, derivedFromConstructionSite: true), "neither when both hold");
	}

	private static void HostRelaysResolvedOnly()
	{
		var entries = new List<int> { 10, 20, 30, 40 };
		var all = PriorityRelayPolicy.Resolved(entries, new List<bool> { true, true, true, true });
		Expect(all.Count == 4, "everything resolved is relayed whole");

		var some = PriorityRelayPolicy.Resolved(entries, new List<bool> { false, true, false, true });
		Expect(some.Count == 2 && some[0] == 20 && some[1] == 40, "unresolved entries are dropped, order kept");

		var none = PriorityRelayPolicy.Resolved(entries, new List<bool> { false, false, false, false });
		Expect(none.Count == 0, "nothing resolved, nothing relayed");

		var shortFlags = PriorityRelayPolicy.Resolved(entries, new List<bool> { true });
		Expect(shortFlags.Count == 1 && shortFlags[0] == 10, "an entry without a flag (apply threw midway) is not relayed");

		Expect(PriorityRelayPolicy.Resolved<int>(null, new List<bool>()).Count == 0, "null entries are tolerated");
		Expect(PriorityRelayPolicy.Resolved(entries, null).Count == 0, "null flags are tolerated");
	}

	private static void RepairProxyIsHostOnly()
	{
		Expect(HostOnlyHelperRules.IsHostOnlyStorageHolder("RepairableStorageProxy"), "the repair proxy is host only");
		Expect(!HostOnlyHelperRules.IsHostOnlyStorageHolder("StorageLocker"), "a storage bin is replicated");
		Expect(!HostOnlyHelperRules.IsHostOnlyStorageHolder("SleepLocator"), "a locator has no storage to exclude");
		Expect(!HostOnlyHelperRules.IsHostOnlyStorageHolder(null), "null is not a helper");
		Expect(!HostOnlyHelperRules.IsHostOnlyStorageHolder(""), "empty is not a helper");
	}

	private static void StaleFabricatorNeeds()
	{
		// The night's case: Gourmet Cooking Station without gas, both ingredients delivered, materialNeedCache=2, fetchListList=0.
		Expect(FabricatorNeedsRules.ShouldClearStaleNeeds(operational: false, cachedNeedCount: 2, openFetchListCount: 0), "not operational, needs cached, no fetches: clear");
		Expect(!FabricatorNeedsRules.ShouldClearStaleNeeds(operational: true, cachedNeedCount: 2, openFetchListCount: 0), "operational: the game refreshes the queue itself");
		Expect(!FabricatorNeedsRules.ShouldClearStaleNeeds(operational: false, cachedNeedCount: 2, openFetchListCount: 1), "a fetch is still open: the need is real");
		Expect(!FabricatorNeedsRules.ShouldClearStaleNeeds(operational: false, cachedNeedCount: 0, openFetchListCount: 0), "nothing cached: nothing to clear");
	}

	private static void SuitMergedChunkPush()
	{
		// 0.02 kg CO2 merged into a 0.26 kg chunk inside a worn Atmo Suit.
		Expect(SuitStorageRules.ShouldPushMergedChunk(true, false, 0.28f, 0.02f), "a grown CO2 chunk in a suit is pushed");
		// The first 0.02 kg made a new chunk: Storage.Store announced it already.
		Expect(!SuitStorageRules.ShouldPushMergedChunk(true, false, 0.02f, 0.02f), "a fresh chunk is not pushed twice");
		// A dock refilling oxygen merges every tick: that is SuitTankSyncPacket's.
		Expect(!SuitStorageRules.ShouldPushMergedChunk(true, true, 40f, 0.5f), "the tank gas is not pushed here");
		// Any other building's buffer is the reconciler's (and would be a packet per tick).
		Expect(!SuitStorageRules.ShouldPushMergedChunk(false, false, 100f, 1f), "non-suit storages are not pushed here");
		Expect(!SuitStorageRules.ShouldPushMergedChunk(true, false, float.NaN, 0.02f), "NaN mass is ignored");
		Expect(!SuitStorageRules.ShouldPushMergedChunk(true, false, 1f, 0f), "a zero add is ignored");
		Expect(!SuitStorageRules.ShouldPushMergedChunk(true, false, 1f, float.NaN), "a NaN add is ignored");
	}

	private static void ReefGeyserPhaseRules()
	{
		Expect(BreathingGeyserPhaseRules.AllowLocalFlip(isClient: false), "host (and single player) flips the phase itself");
		Expect(!BreathingGeyserPhaseRules.AllowLocalFlip(isClient: true), "a client waits for the host");
		Expect(BreathingGeyserPhaseRules.Decode(BreathingGeyserPhaseRules.Encode(true)), "exhaling survives the round trip");
		Expect(!BreathingGeyserPhaseRules.Decode(BreathingGeyserPhaseRules.Encode(false)), "inhaling survives the round trip");
		Expect(!BreathingGeyserPhaseRules.RefreshDue(now: 10f, dueAt: 25f, interval: 20f), "not due before the interval");
		Expect(BreathingGeyserPhaseRules.RefreshDue(now: 25f, dueAt: 25f, interval: 20f), "due at the interval");
		Expect(BreathingGeyserPhaseRules.RefreshDue(now: 1f, dueAt: 500f, interval: 20f), "a due time far ahead (clock restarted) is due at once");
	}

	private static void PlantedDecorAnnounce()
	{
		Expect(PlantedDecorRules.KeepWaiting(PlantedDecorLookup.NotThereYet), "not on the grid yet: look again next frame");
		Expect(!PlantedDecorRules.KeepWaiting(PlantedDecorLookup.Announced), "announced: done");
		Expect(!PlantedDecorRules.KeepWaiting(PlantedDecorLookup.AnnouncedElsewhere), "a crop is Growing.OnSpawn's: done");
		Expect(PlantedDecorRules.MaxWaitFrames >= 2 && PlantedDecorRules.MaxWaitFrames <= 30, "the wait is at least the spawn frame and stays short");
	}

	private static void ClothingTracking()
	{
		Expect(ClothingSyncRules.Tracks(hasSuitParts: true, isClothing: false, isClient: false), "host tracks a suit");
		Expect(ClothingSyncRules.Tracks(hasSuitParts: true, isClothing: false, isClient: true), "a client tracks a suit (its resync request)");
		Expect(ClothingSyncRules.Tracks(hasSuitParts: false, isClothing: true, isClient: false), "host tracks clothing");
		Expect(!ClothingSyncRules.Tracks(hasSuitParts: false, isClothing: true, isClient: true), "a client does not ask about clothing");
		Expect(!ClothingSyncRules.Tracks(hasSuitParts: false, isClothing: false, isClient: false), "anything else (a balloon in the Toy slot) is not tracked");
	}
}
