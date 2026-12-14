using System.Collections.Generic;

namespace Shared.Sync
{
	/// <summary>
	/// When a client may drop its own "relocate here" marker (MovePickupablePlacer) without hearing from the host.
	/// The host destroys its marker as soon as every movable is delivered (or gone); a client's marker never runs
	/// the delivery chore, so it is finished when nothing it lists is still pending.
	/// </summary>
	public static class MovePlacerRules
	{
		public enum MovableState
		{
			/// <summary>Destroyed or unresolved reference.</summary>
			Gone,
			/// <summary>Lies outside any storage on the marker's own cell: delivered.</summary>
			LooseOnPlacerCell,
			/// <summary>Elsewhere, or still carried / bagged in a storage.</summary>
			Pending,
		}

		/// <summary>True when no movable is pending. An empty list counts as finished (the host destroys an empty marker).</summary>
		public static bool IsFinished(IEnumerable<MovableState> movables)
		{
			if (movables == null)
				return true;
			foreach (var state in movables)
			{
				if (state == MovableState.Pending)
					return false;
			}
			return true;
		}
	}
}
