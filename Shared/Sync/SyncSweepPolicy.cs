using System.Collections.Generic;

namespace Shared.Sync
{
	/// <summary>
	/// Which Prioritizable.SetMasterPriority calls are announced, and which entries a host relays.
	/// Night 2026-12-15: 2,033 of the host's 2,146 registry lookup failures (and 1,577 on the client) were
	/// PrioritizeStatePackets for DigPlacer NetIds. A construction site stamps its own priority on the dig markers
	/// in its footprint (Constructable.PlaceDiggables / OnPriorityChanged); each side does that itself, at its own
	/// time, so the receiver often had no such marker (yet, or any more), and the host passed the miss on to everyone.
	/// </summary>
	public static class PriorityRelayPolicy
	{
		/// <summary>
		/// A priority set by a player is announced. One a construction site hands down to its dig markers is not:
		/// the site's own priority is the replicated value and every side derives the markers' from it.
		/// </summary>
		public static bool ShouldAnnounce(bool applyingRemote, bool derivedFromConstructionSite)
		{
			return !applyingRemote && !derivedFromConstructionSite;
		}

		/// <summary>Host relay: only the entries the host itself resolved go on to the clients.</summary>
		public static List<T> Resolved<T>(IReadOnlyList<T> entries, IReadOnlyList<bool> resolved)
		{
			var result = new List<T>();
			if (entries == null || resolved == null)
				return result;
			int count = entries.Count < resolved.Count ? entries.Count : resolved.Count;
			for (int i = 0; i < count; i++)
			{
				if (resolved[i])
					result.Add(entries[i]);
			}
			return result;
		}
	}

	/// <summary>Objects only the host makes (clients run no chores), which must stay out of host/client reconciliation.</summary>
	public static class HostOnlyHelperRules
	{
		/// <summary>The storage a repair errand collects its materials in (Repairable.CreateStorageProxy).</summary>
		public const string RepairableStorageProxyId = "RepairableStorageProxy";

		/// <summary>
		/// A storage holder no client has: listing it in a chunk's storage state made the client back the whole
		/// chunk off for 60 s ("unresolved holder"), 8 times that night, and stalled the chunk's real corrections.
		/// </summary>
		public static bool IsHostOnlyStorageHolder(string prefabId)
		{
			return prefabId == RepairableStorageProxyId;
		}
	}

	/// <summary>ComplexFabricator's "has material needs cached, but no open fetches" state.</summary>
	public static class FabricatorNeedsRules
	{
		/// <summary>
		/// A fabricator that is not operational never refreshes its queue (RefreshAndStartNextOrder returns early),
		/// so once its fetches are delivered the cached needs stay and Sim1000ms warns every game second
		/// (12,848 lines from one Gourmet Cooking Station without gas). Nothing is missing any more: clear them.
		/// An operational fabricator recomputes on its own (queueDirty), so it is left alone.
		/// </summary>
		public static bool ShouldClearStaleNeeds(bool operational, int cachedNeedCount, int openFetchListCount)
		{
			return !operational && cachedNeedCount > 0 && openFetchListCount == 0;
		}
	}

	/// <summary>Suit storages are not reconciled (Equippable holders): what the host pushes for them itself.</summary>
	public static class SuitStorageRules
	{
		public const float MergeEpsilon = 0.000001f;

		/// <summary>
		/// A chunk that grew inside a suit by merging (the CO2 a suited duplicant breathes out: Storage.Store is not
		/// called, so nothing told the clients and theirs stayed at the first 0.02 kg). The tank gas itself is
		/// SuitTankSyncPacket's, and a chunk that was just created was announced by Storage.Store.
		/// </summary>
		public static bool ShouldPushMergedChunk(bool holderIsEquippable, bool isTankElement, float chunkMassAfter, float addedMass)
		{
			if (!holderIsEquippable || isTankElement)
				return false;
			if (float.IsNaN(chunkMassAfter) || float.IsNaN(addedMass) || addedMass <= 0f)
				return false;
			return chunkMassAfter > addedMass + MergeEpsilon;
		}
	}

	/// <summary>Reef geyser (BreathingGeyser) inhale/exhale phase: the host flips it, clients follow.</summary>
	public static class BreathingGeyserPhaseRules
	{
		/// <summary>
		/// Only the host may flip the phase (StopInhaling / StopExhaling). A client's storage merely follows the
		/// host's through reconciliation, so its own "full" / "empty" moments came seconds late or early.
		/// </summary>
		public static bool AllowLocalFlip(bool isClient)
		{
			return !isClient;
		}

		public static float Encode(bool exhaling)
		{
			return exhaling ? 1f : 0f;
		}

		public static bool Decode(float value)
		{
			return value > 0.5f;
		}

		/// <summary>The host repeats the phase at an interval; a clock that went backwards (new session) is due at once.</summary>
		public static bool RefreshDue(float now, float dueAt, float interval)
		{
			return now >= dueAt || dueAt - now > interval;
		}
	}

	/// <summary>What a look at the planted cell found (PlantableSeed.TryPlant, host).</summary>
	public enum PlantedDecorLookup
	{
		/// <summary>The plant is not in Grid.Objects yet: it registers in its OnSpawn, after TryPlant returned.</summary>
		NotThereYet = 0,
		/// <summary>A decor plant (no Growing) was found and announced.</summary>
		Announced = 1,
		/// <summary>A crop: Growing.OnSpawn announces those.</summary>
		AnnouncedElsewhere = 2,
	}

	/// <summary>Announcing a wild decor plant a seed or a Pip planted, once it has spawned.</summary>
	public static class PlantedDecorRules
	{
		/// <summary>A plant spawns on the frame after TryPlant; a few more cover a late Start. Nothing planted: give up.</summary>
		public const int MaxWaitFrames = 5;

		public static bool KeepWaiting(PlantedDecorLookup found)
		{
			return found == PlantedDecorLookup.NotThereYet;
		}
	}

	/// <summary>Which equippables the suit state sync (SuitTankSyncPacket) follows.</summary>
	public static class ClothingSyncRules
	{
		/// <summary>
		/// Suits (a tank or durability) are tracked on both sides. Clothing has neither: the host alone tracks it,
		/// for its location (worn by a duplicant, stored, loose), so that putting it on reaches the clients.
		/// Clothing means the Outfit slot; other equippables without suit parts (the Toy slot's balloon) are not followed.
		/// </summary>
		public static bool Tracks(bool hasSuitParts, bool isClothing, bool isClient)
		{
			if (hasSuitParts)
				return true;
			return isClothing && !isClient;
		}
	}
}
