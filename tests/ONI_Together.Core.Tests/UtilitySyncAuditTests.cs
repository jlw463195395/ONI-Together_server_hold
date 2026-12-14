using System;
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
}
