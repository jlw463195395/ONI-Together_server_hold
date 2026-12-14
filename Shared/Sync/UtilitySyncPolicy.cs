using System;

namespace Shared.Sync
{
	/// <summary>
	/// Pure decision rules for utility drag path validity, orphan visual-grid cleanup,
	/// transit tube entrance charge sync, poisoned tube-above-entrance healing, and
	/// conduit-emptying cancel suppression during teardown.
	/// </summary>
	public static class UtilitySyncPolicy
	{
		public const float TubeChargeRatioEpsilon = 0.02f;

		/// <summary>
		/// Mirrors <c>BaseUtilityBuildTool.CheckValidPathPiece</c> and additionally requires
		/// place/build validity when no utility already occupies <c>TileLayer</c> so
		/// <c>ApplyPathToConduitSystem</c> can never stamp orphan visual connections on blocked cells.
		/// </summary>
		public static bool IsPathCellValid(
			bool isValidBuildingCell,
			bool notInTiles,
			bool hasFoundationTile,
			bool hasDoor,
			bool hasBlockingObjectLayer,
			bool hasBlockingTileLayer,
			bool hasExistingUtilityOnTileLayer,
			bool isPlaceAndBuildValid)
		{
			if (!isValidBuildingCell)
				return false;
			if (notInTiles && (hasFoundationTile || hasDoor))
				return false;
			if (hasBlockingObjectLayer || hasBlockingTileLayer)
				return false;
			if (!hasExistingUtilityOnTileLayer && !isPlaceAndBuildValid)
				return false;
			return true;
		}

		/// <summary>
		/// Post-BuildPath invariant: a cell that had no utility and no visual connections before
		/// BuildPath, and still has no utility and no physical connections afterward, must never
		/// retain newly stamped visual connections.
		/// </summary>
		public static bool ShouldClearOrphanVisualCell(
			bool wasEmptyBefore,
			int preVisualConnections,
			bool isStillEmptyAfter,
			int postPhysicalConnections,
			int postVisualConnections)
		{
			return wasEmptyBefore
				&& preVisualConnections == 0
				&& isStillEmptyAfter
				&& postPhysicalConnections == 0
				&& postVisualConnections != 0;
		}

		/// <summary>
		/// Decides whether a <c>TravelTubeEntrance</c> above-entrance cell carries a poisoned
		/// downward connection pointing into the entrance body (which cannot contain a tube).
		/// </summary>
		public static bool ShouldClearPoisonedTubeDownEdge(
			int physicalConnections,
			int visualConnections,
			int belowCellVisualConnections,
			bool belowHasTubeOrReplacement,
			int downMask,
			int upMask)
		{
			if (belowHasTubeOrReplacement)
				return false;
			return (physicalConnections & downMask) != 0
				|| (visualConnections & downMask) != 0
				|| (belowCellVisualConnections & upMask) != 0;
		}

		/// <summary>
		/// Delta gate for <c>TravelTubeEntrance</c> normalized charge ratio ([0..1]) and launch-ready flag.
		/// Always broadcasts on first sample, on launch-readiness transitions, on empty/full boundary crossings,
		/// or once the normalized ratio moves by at least <paramref name="epsilon"/>.
		/// </summary>
		public static bool ShouldSyncTubeEntranceCharge(
			bool hasPrevious,
			float prevRatio,
			bool prevHasLaunchPower,
			float nextRatio,
			bool nextHasLaunchPower,
			float epsilon = TubeChargeRatioEpsilon)
		{
			if (!hasPrevious)
				return true;
			if (prevHasLaunchPower != nextHasLaunchPower)
				return true;
			float clampedPrev = BuildingVisualDeltaPolicy.Clamp01(prevRatio);
			float clampedNext = BuildingVisualDeltaPolicy.Clamp01(nextRatio);
			return BuildingVisualDeltaPolicy.ShouldSend(true, clampedPrev, clampedNext, epsilon);
		}

		/// <summary>
		/// Client: the stored joules for a synced charge ratio. <c>TravelTubeEntrance.HasLaunchPower</c> is
		/// <c>availableJoules &gt; joulesPerLaunch</c> and drives the entrance's ready / notready states, so the value is
		/// kept on the side of that threshold the host reported even when <c>ratio * capacity</c> rounds across it.
		/// </summary>
		public static float TubeEntranceJoulesFor(float ratio, float capacity, float joulesPerLaunch, bool hostHasLaunchPower)
		{
			float joules = BuildingVisualDeltaPolicy.Clamp01(ratio) * capacity;
			if (joulesPerLaunch <= 0f)
				return joules;
			if (hostHasLaunchPower && !(joules > joulesPerLaunch))
			{
				float step = joulesPerLaunch * 1e-6f;
				return joulesPerLaunch + (step > 1e-3f ? step : 1e-3f);
			}
			if (!hostHasLaunchPower && joules > joulesPerLaunch)
				return joulesPerLaunch;
			return joules;
		}

		/// <summary>
		/// <c>EmptyConduitWorkable.OnCleanUp</c> and <c>EmptySolidConduitWorkable.OnCleanUp</c>
		/// unconditionally invoke <c>CancelEmptying()</c> even on conduits being deconstructed that
		/// were never marked for emptying. Only broadcast a cancellation when an active empty-pipe
		/// order is being cancelled outside teardown.
		/// </summary>
		public static bool ShouldCancelConduitEmptyingSync(bool hasChore, float elapsedTime, bool isCleaningUp)
		{
			if (isCleaningUp)
				return false;
			return hasChore || elapsedTime >= 0f;
		}
	}
}
