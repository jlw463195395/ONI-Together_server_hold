using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using ONI_Together.DebugTools;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	internal static class PodMailPatches
	{
		/// <summary>
		/// Every printing pod (the Headquarters building) carries the mail components from the start, so their contents load
		/// with the save: SaveLoadRoot restores components by type and index, and skips data for components a prefab lacks
		/// (a save opened without the mod loses only the mail storages' items). Order matters: the outbox must be the first
		/// Storage (FilteredStorage, TreeFilterable and the mod's storage handlers take the first one), the transit storage
		/// the second. Everything stays inert until <see cref="PodMailState"/> activates a pod.
		/// </summary>
		[HarmonyPatch(typeof(HeadquartersConfig), nameof(HeadquartersConfig.ConfigureBuildingTemplate))]
		internal static class HeadquartersConfig_ConfigureBuildingTemplate_Patch
		{
			public static void Postfix(GameObject go)
			{
				if (go.GetComponent<Storage>() != null)
				{
					DebugConsole.LogWarning("[PodMail] The printing pod already has a storage; pod mail is not added.");
					return;
				}
				var outbox = go.AddComponent<Storage>();
				outbox.storageID = PodMailbox.OutboxStorageId;
				outbox.showInUI = false;
				outbox.allowItemRemoval = true;
				outbox.showDescriptor = false;
				outbox.storageFilters = OutboxFilters();
				outbox.storageFullMargin = TUNING.STORAGE.STORAGE_LOCKER_FILLED_MARGIN;
				outbox.fetchCategory = Storage.FetchCategory.GeneralStorage;
				outbox.capacityKg = PodMailRules.MaxCapacityKg;
				outbox.showCapacityStatusItem = false;
				outbox.showCapacityAsMainStatus = false;

				var transit = go.AddComponent<Storage>();
				transit.storageID = PodMailbox.TransitStorageId;
				transit.showInUI = false;
				transit.allowItemRemoval = false;
				transit.allowSettingOnlyFetchMarkedItems = false;
				transit.showDescriptor = false;
				transit.fetchCategory = Storage.FetchCategory.Building;
				transit.capacityKg = 1000000f;
				transit.showCapacityStatusItem = false;
				transit.showCapacityAsMainStatus = false;
				transit.SetDefaultStoredItemModifiers(new List<Storage.StoredItemModifier>
				{
					Storage.StoredItemModifier.Hide,
					Storage.StoredItemModifier.Seal,
					Storage.StoredItemModifier.Insulate,
					Storage.StoredItemModifier.Preserve,
				});

				var filterable = go.AddOrGet<TreeFilterable>();
				filterable.storageToFilterTag = PodMailbox.OutboxStorageId;
				filterable.tintOnNoFiltersSet = false;
				filterable.showUserMenu = false;
				filterable.copySettingsEnabled = false;
				go.AddOrGet<Prioritizable>();
				go.AddOrGet<PodMailbox>();
			}
		}

		/// <summary>Storage-locker categories plus food and bottled / canistered fluids; never critters.</summary>
		private static List<Tag> OutboxFilters()
		{
			var candidates = TUNING.STORAGEFILTERS.STORAGE_LOCKERS_STANDARD
				.Concat(TUNING.STORAGEFILTERS.FOOD)
				.Concat(TUNING.STORAGEFILTERS.LIQUIDS)
				.Concat(TUNING.STORAGEFILTERS.GASES)
				.Select(tag => tag.Name);
			return PodMailRules.OutboxCategories(candidates).Select(name => new Tag(name)).ToList();
		}

		[HarmonyPatch(typeof(DetailsScreen), nameof(DetailsScreen.OnPrefabInit))]
		internal static class DetailsScreen_OnPrefabInit_PodMailPatch
		{
			public static void Postfix()
			{
				try
				{
					PUIUtils.AddSideScreenContent<PodMailSideScreen>();
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[PodMail] Side screen not added: {ex.Message}");
				}
			}
		}
	}
}
