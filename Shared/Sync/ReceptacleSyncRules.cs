using System;

namespace Shared.Sync
{
	/// <summary>
	/// Pure wire-format and UI-state rules for SingleEntityReceptacle / EggIncubator synchronization.
	/// Shared between ONI_Together runtime patches and Core.Tests.
	/// </summary>
	public static class ReceptacleSyncRules
	{
		public const char FilterSeparator = '|';

		/// <summary>
		/// Packs entityTag and optional additionalFilterTag into a single BuildingConfigPacket StringValue.
		/// </summary>
		public static string EncodeOrderTagNames(string? entityTag, string? additionalFilterTag)
		{
			if (string.IsNullOrEmpty(entityTag))
				return string.Empty;
			if (string.IsNullOrEmpty(additionalFilterTag))
				return entityTag!;
			return entityTag + FilterSeparator + additionalFilterTag;
		}

		/// <summary>
		/// Decodes a packed "EntityTag|FilterTag" string (or legacy plain "EntityTag").
		/// </summary>
		public static void DecodeOrderTagNames(string? encoded, out string entityTag, out string additionalFilterTag)
		{
			entityTag = string.Empty;
			additionalFilterTag = string.Empty;
			if (string.IsNullOrEmpty(encoded))
				return;

			int sep = encoded!.IndexOf(FilterSeparator);
			if (sep < 0)
			{
				entityTag = encoded.Trim();
				return;
			}

			entityTag = encoded.Substring(0, sep).Trim();
			additionalFilterTag = sep + 1 < encoded.Length ? encoded.Substring(sep + 1).Trim() : string.Empty;
		}

		/// <summary>
		/// True when a client receptacle should render the "Awaiting Delivery + Cancel" UI state
		/// even though its local FetchChore is intentionally null (host-authoritative chores).
		/// </summary>
		public static bool ShouldShowClientAwaitingDelivery(
			bool isClientInSession,
			bool isOccupied,
			bool hasLocalFetchChore,
			bool hasValidRequestedTag)
		{
			return isClientInSession && !isOccupied && !hasLocalFetchChore && hasValidRequestedTag;
		}

		/// <summary>
		/// True when ReceptacleSideScreen toggle state should remain selectable (not disabled)
		/// despite zero world inventory — e.g. IncubatorSideScreen (RequiresAvailableAmountToDeposit == false).
		/// </summary>
		public static bool ShouldToggleBeEnabled(bool validRotation, bool requiresAvailableAmount, float availableAmount)
		{
			if (!validRotation)
				return false;
			return !requiresAvailableAmount || availableAmount > 0f;
		}

		/// <summary>
		/// True when an incubator's incubation/buff state drifted enough to broadcast a lightweight sync update.
		/// </summary>
		public static bool ShouldBroadcastIncubatorState(
			bool hadPrevious,
			float prevIncubation,
			bool prevHasSongBuff,
			float currentIncubation,
			bool currentHasSongBuff,
			float minDelta = 1.5f)
		{
			if (!hadPrevious)
				return true;
			if (prevHasSongBuff != currentHasSongBuff)
				return true;
			return Math.Abs(currentIncubation - prevIncubation) >= minDelta;
		}

		/// <summary>
		/// StorageStorePatch may mark an item AnnouncedToClients ONLY when StorageItemPacket can actually
		/// instantiate it on clients (non-constructable storage AND CanCreateOnClient == true).
		/// Setting AnnouncedToClients=true for creatures (CanCreateOnClient == false) poisoned downstream
		/// spawn announcers (IncubationMonitor_SpawnBaby_Patch &amp; CreatureMultiplayerInitializer), causing
		/// incubator-hatched babies to never spawn on clients while the EggShell did.
		/// </summary>
		public static bool ShouldMarkStorageItemAnnounced(bool canCreateOnClient, bool isConstructableStorage)
		{
			return canCreateOnClient && !isConstructableStorage;
		}

		/// <summary>
		/// When a brand-new living creature is stored directly into a non-duplicant storage before its
		/// spawn has been announced (e.g. EggIncubator.StoreBaby or traps), broadcast SpawnPrefabPacket first.
		/// </summary>
		public static bool ShouldBroadcastCreatureBeforeStorage(bool isDupeStorage, bool isLivingCreature, bool alreadyAnnounced)
		{
			return !isDupeStorage && isLivingCreature && !alreadyAnnounced;
		}
	}
}
