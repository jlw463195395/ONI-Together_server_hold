using System;
using Shared.Commands;
using Shared.Sync;

internal static class UtilitySyncAuditTests
{
	private const int UpBit = 1 << 2;
	private const int DownBit = 1 << 3;

	public static readonly (string Name, System.Action Run)[] All =
	{
		("utility path cell validity blocks occupied/not-in-tiles/unplaceable cells", UtilityPathCellValidityRules),
		("utility post-BuildPath orphan visual-grid cleanup invariant", OrphanVisualCleanupRules),
		("poisoned tube-above-entrance Down edge detection", PoisonedTubeAboveEntranceRules),
		("travel tube entrance charge delta gating", TubeEntranceChargeDeltaRules),
		("conduit cancel-emptying suppresses cleanup and unmarked conduits", CancelConduitEmptyingRules),
		("command link never re-keys a cell guess to a removed building's NetId (bug #6)", LinkRefusesUnprovenCellGuess),
		("command link moves a NetId only onto the identified object", LinkIdentifiedObjectRules),
		("command link has no target without an object or a host NetId", LinkNoTargetRules),
	};

	private static void UtilityPathCellValidityRules()
	{
		// Valid empty buildable cell
		if (!UtilitySyncPolicy.IsPathCellValid(true, true, false, false, false, false, false, true))
			throw new Exception("Valid buildable cell should pass");

		// TravelTube dragged into TravelTubeEntrance top cell: ObjectLayer.Building occupied without visualizer
		if (UtilitySyncPolicy.IsPathCellValid(true, true, false, false, true, false, false, false))
			throw new Exception("Occupied ObjectLayer without visualizer must be rejected");

		// NotInTiles dragged across FoundationTile or Door
		if (UtilitySyncPolicy.IsPathCellValid(true, true, true, false, false, false, false, true))
			throw new Exception("NotInTiles on foundation tile must be rejected");
		if (UtilitySyncPolicy.IsPathCellValid(true, true, false, true, false, false, false, true))
			throw new Exception("NotInTiles on door must be rejected");

		// Regular wire/conduit (notInTiles == false) inside a FoundationTile is allowed
		if (!UtilitySyncPolicy.IsPathCellValid(true, false, true, true, false, false, false, true))
			throw new Exception("Anywhere utility inside tile/door should pass");

		// Empty cell failing IsValidBuildLocation/IsValidPlaceLocation must be rejected
		if (UtilitySyncPolicy.IsPathCellValid(true, false, false, false, false, false, false, false))
			throw new Exception("Unplaceable empty cell must be rejected");

		// Existing utility on TileLayer (upgrade or connecting existing segments) passes even when TryPlace(replace:false) is false
		if (!UtilitySyncPolicy.IsPathCellValid(true, true, false, false, false, false, true, false))
			throw new Exception("Existing utility on TileLayer should remain valid");

		// Invalid building cell always rejected
		if (UtilitySyncPolicy.IsPathCellValid(false, false, false, false, false, false, true, true))
			throw new Exception("Invalid building cell must be rejected");
	}

	private static void OrphanVisualCleanupRules()
	{
		// Empty before & after, newly gained visual bit, zero physical -> clear
		if (!UtilitySyncPolicy.ShouldClearOrphanVisualCell(true, 0, true, 0, UpBit))
			throw new Exception("Newly poisoned empty cell must be cleared");

		// Already had a building before or after -> never clear
		if (UtilitySyncPolicy.ShouldClearOrphanVisualCell(false, 0, true, 0, UpBit))
			throw new Exception("Cell that was non-empty before must not be cleared");
		if (UtilitySyncPolicy.ShouldClearOrphanVisualCell(true, 0, false, 0, UpBit))
			throw new Exception("Cell that received a site must not be cleared");

		// Already had pre-existing visual or physical connections -> do not clear
		if (UtilitySyncPolicy.ShouldClearOrphanVisualCell(true, UpBit, true, 0, UpBit))
			throw new Exception("Pre-existing visual state must not be cleared by this guard");
		if (UtilitySyncPolicy.ShouldClearOrphanVisualCell(true, 0, true, UpBit, UpBit))
			throw new Exception("Cell with physical connections must not be cleared");
		if (UtilitySyncPolicy.ShouldClearOrphanVisualCell(true, 0, true, 0, 0))
			throw new Exception("Clean empty cell needs no cleanup");
	}

	private static void PoisonedTubeAboveEntranceRules()
	{
		// TravelTube at (1178, 204) with anim=UD pointing into TravelTubeEntrance at (1178, 203)
		if (!UtilitySyncPolicy.ShouldClearPoisonedTubeDownEdge(UpBit, UpBit | DownBit, UpBit, false, DownBit, UpBit))
			throw new Exception("Poisoned visual Down edge must be detected");
		if (!UtilitySyncPolicy.ShouldClearPoisonedTubeDownEdge(UpBit | DownBit, UpBit | DownBit, 0, false, DownBit, UpBit))
			throw new Exception("Poisoned physical Down edge must be detected");
		if (!UtilitySyncPolicy.ShouldClearPoisonedTubeDownEdge(UpBit, UpBit, UpBit, false, DownBit, UpBit))
			throw new Exception("Orphan Up bit on entrance body cell must be detected");

		// Clean tube pointing only Up -> no cleanup
		if (UtilitySyncPolicy.ShouldClearPoisonedTubeDownEdge(UpBit, UpBit, 0, false, DownBit, UpBit))
			throw new Exception("Clean tube above entrance must not trigger heal");

		// If below cell actually holds a tube/replacement, never touch it
		if (UtilitySyncPolicy.ShouldClearPoisonedTubeDownEdge(UpBit | DownBit, UpBit | DownBit, UpBit, true, DownBit, UpBit))
			throw new Exception("Cell with real tube below must not be cleared");
	}

	private static void TubeEntranceChargeDeltaRules()
	{
		if (!UtilitySyncPolicy.ShouldSyncTubeEntranceCharge(false, 0f, false, 0f, false))
			throw new Exception("First charge sample must always send");

		// Small charging tick below 2% epsilon with same launch readiness -> suppress
		if (UtilitySyncPolicy.ShouldSyncTubeEntranceCharge(true, 0.50f, true, 0.51f, true))
			throw new Exception("Sub-epsilon charge delta should be suppressed");

		// Crossing launch readiness threshold (0.24 -> 0.2501) -> send immediately even below epsilon
		if (!UtilitySyncPolicy.ShouldSyncTubeEntranceCharge(true, 0.245f, false, 0.255f, true))
			throw new Exception("HasLaunchPower flip must broadcast immediately");

		// Reaching full charge (0.99 -> 1.0) -> send immediately
		if (!UtilitySyncPolicy.ShouldSyncTubeEntranceCharge(true, 0.99f, true, 1.0f, true))
			throw new Exception("Reaching full charge must broadcast immediately");

		// Reaching empty (0.01 -> 0.0) -> send immediately
		if (!UtilitySyncPolicy.ShouldSyncTubeEntranceCharge(true, 0.01f, false, 0.0f, false))
			throw new Exception("Reaching empty charge must broadcast immediately");

		// Delta >= 2% -> send
		if (!UtilitySyncPolicy.ShouldSyncTubeEntranceCharge(true, 0.50f, true, 0.525f, true))
			throw new Exception("Charge delta >= epsilon must broadcast");
	}

	private static void CancelConduitEmptyingRules()
	{
		// Deconstructing an unmarked conduit (OnCleanUp calls CancelEmptying) -> suppress
		if (UtilitySyncPolicy.ShouldCancelConduitEmptyingSync(false, -1f, true))
			throw new Exception("Unmarked conduit during cleanup must be suppressed");
		if (UtilitySyncPolicy.ShouldCancelConduitEmptyingSync(true, 1.5f, true))
			throw new Exception("Marked conduit during cleanup must be suppressed");
		if (UtilitySyncPolicy.ShouldCancelConduitEmptyingSync(false, -1f, false))
			throw new Exception("Unmarked conduit outside cleanup must be suppressed");

		// Genuine player cancellation of an active empty-pipe order -> send
		if (!UtilitySyncPolicy.ShouldCancelConduitEmptyingSync(true, -1f, false))
			throw new Exception("Active chore cancel outside cleanup must broadcast");
		if (!UtilitySyncPolicy.ShouldCancelConduitEmptyingSync(false, 0.5f, false))
			throw new Exception("In-progress empty cancel outside cleanup must broadcast");
	}

	private static void ExpectLink(LinkDecision expected, LinkDecision actual, string what)
	{
		if (expected != actual)
			throw new Exception($"{what}: expected {expected}, got {actual}");
	}

	private static void LinkRefusesUnprovenCellGuess()
	{
		// 2026-12-15, Player_local_night.log L7816: the farm tile 870961076 at cell 405585 was removed, the cell
		// fallback found WireComplete -724061842 (its own deterministic NetId) and it was re-keyed to the tile's NetId.
		ExpectLink(LinkDecision.Unproven,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, -724061842, 870961076, -724061842, false, true),
			"wire in the cell of a removed farm tile");
		// L17144 / L17484 / L17533: the same with the liquid pipes through three hydroponic tiles.
		ExpectLink(LinkDecision.Unproven,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, 1315044407, 280578795, 1315044407, false, true),
			"liquid pipe 509477");
		ExpectLink(LinkDecision.Unproven,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, 1315044404, 280578792, 1315044404, false, true),
			"liquid pipe 509478");
		ExpectLink(LinkDecision.Unproven,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, 1315044405, 280578793, 1315044405, false, true),
			"liquid pipe 509479");
		// A guess whose deterministic NetId differs from both its current one and the host's stays as it is.
		ExpectLink(LinkDecision.Unproven,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, 11, 22, 33, false, true),
			"guess with a third NetId");
		// The guess is provably the host's object when the host's NetId is its own deterministic one: that is the
		// way back for an object re-keyed by mistake earlier.
		ExpectLink(LinkDecision.Link,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, 870961076, -724061842, -724061842, false, true),
			"mis-keyed wire back to its own NetId");
		// ... but never onto a NetId another live object holds.
		ExpectLink(LinkDecision.HostIdTaken,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, 870961076, -724061842, -724061842, true, true),
			"own NetId held by another live object");
		// A guess that already carries the host's NetId needs nothing.
		ExpectLink(LinkDecision.AlreadyLinked,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, 42, 42, 7, false, true),
			"guess already linked");
	}

	private static void LinkIdentifiedObjectRules()
	{
		// The client's own site (its NetId) and the host's site under another NetId: link.
		ExpectLink(LinkDecision.Link,
			CommandLinkRules.Decide(LinkTargetSource.Identified, 5, 9, 0, false, true),
			"identified object");
		ExpectLink(LinkDecision.AlreadyLinked,
			CommandLinkRules.Decide(LinkTargetSource.Identified, 9, 9, 0, false, true),
			"identified object with the host's NetId");
		// Already linked wins over every refusal: nothing is moved.
		ExpectLink(LinkDecision.AlreadyLinked,
			CommandLinkRules.Decide(LinkTargetSource.Identified, 9, 9, 0, true, false),
			"already linked with stale flags");
		// Site against finished building (BuildLinkRules) still refuses.
		ExpectLink(LinkDecision.KindMismatch,
			CommandLinkRules.Decide(LinkTargetSource.Identified, 5, 9, 0, false, false),
			"other kind");
		ExpectLink(LinkDecision.KindMismatch,
			CommandLinkRules.Decide(LinkTargetSource.Identified, 5, 9, 0, true, false),
			"other kind and taken");
		// The host's NetId names another live object here: taking it would strip that object of its NetId.
		ExpectLink(LinkDecision.HostIdTaken,
			CommandLinkRules.Decide(LinkTargetSource.Identified, 5, 9, 0, true, true),
			"host NetId held by another live object");
		if (CommandLinkRules.Describe(LinkDecision.Unproven) == CommandLinkRules.Describe(LinkDecision.HostIdTaken))
			throw new Exception("refusal reasons must read differently in the log");
	}

	private static void LinkNoTargetRules()
	{
		ExpectLink(LinkDecision.NoTarget,
			CommandLinkRules.Decide(LinkTargetSource.None, 5, 9, 0, false, true), "no object");
		ExpectLink(LinkDecision.NoTarget,
			CommandLinkRules.Decide(LinkTargetSource.Identified, 5, 0, 0, false, true), "no host NetId");
		ExpectLink(LinkDecision.NoTarget,
			CommandLinkRules.Decide(LinkTargetSource.Identified, 0, 9, 0, false, true), "object without a NetId");
		ExpectLink(LinkDecision.NoTarget,
			CommandLinkRules.Decide(LinkTargetSource.CellGuess, 0, 9, 9, false, true), "guess without a NetId");
	}
}
