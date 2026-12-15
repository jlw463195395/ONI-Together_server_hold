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
				// The filter is shown on the mail card (PodMailCard), under the destination and send controls: keep it short.
				filterable.uiHeight = TreeFilterable.UISideScreenHeight.Short;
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

		private static CapacityControlSideScreen _activeCapacityScreen;

		/// <summary>Rebinds an open CapacityControlSideScreen when PodMailbox filters or remote capacity change.</summary>
		public static void RefreshActiveCapacityScreen(PodMailbox box)
		{
			var screen = _activeCapacityScreen;
			if (box == null || screen == null || !screen.gameObject.activeInHierarchy)
				return;
			if (screen.target as PodMailbox != box)
				return;
			ApplyPodMailCapacityUi(screen, box);
		}

		internal static void ApplyPodMailCapacityUi(CapacityControlSideScreen screen, PodMailbox box)
		{
			if (screen == null || box == null)
				return;
			box.RefreshUnitMode();
			float maxDisp = box.DisplayMaxCapacity;
			float curDisp = Mathf.Clamp(box.KgToDisplay(box.UserMaxCapacity), 0f, maxDisp);
			if (screen.slider != null)
			{
				screen.slider.wholeNumbers = box.DisplayWholeValues;
				screen.slider.minValue = 0f;
				screen.slider.maxValue = maxDisp;
				screen.slider.value = curDisp;
			}
			if (screen.unitsLabel != null)
				screen.unitsLabel.text = box.DisplayUnitLabel;
			if (screen.numberInput != null)
			{
				screen.numberInput.decimalPlaces = box.DisplayWholeValues ? 0 : 1;
				screen.numberInput.minValue = 0f;
				screen.numberInput.maxValue = maxDisp;
				screen.numberInput.currentValue = curDisp;
				screen.numberInput.SetDisplayValue(FormatSliderNumber(curDisp, box.DisplayWholeValues));
			}
		}

		private static string FormatSliderNumber(float value, bool whole)
		{
			return whole
				? Mathf.RoundToInt(value).ToString()
				: value.ToString("0.#");
		}

		// The pod's filter and capacity screens live on the mail card (PodMailCard embeds its own instances), never in the
		// Printing Pod's side screen column, where they pushed the mail controls and the search box out of view.
		[HarmonyPatch(typeof(TreeFilterableSideScreen), nameof(TreeFilterableSideScreen.IsValidForTarget))]
		internal static class TreeFilterableSideScreen_IsValidForTarget_PodMailPatch
		{
			public static void Postfix(GameObject target, ref bool __result)
			{
				if (__result && target != null && target.TryGetComponent<PodMailbox>(out _))
					__result = false;
			}
		}

		[HarmonyPatch(typeof(CapacityControlSideScreen), nameof(CapacityControlSideScreen.IsValidForTarget))]
		internal static class CapacityControlSideScreen_IsValidForTarget_PodMailPatch
		{
			public static void Postfix(GameObject target, ref bool __result)
			{
				if (__result && target != null && target.TryGetComponent<PodMailbox>(out _))
					__result = false;
			}
		}

		[HarmonyPatch(typeof(CapacityControlSideScreen), nameof(CapacityControlSideScreen.SetTarget))]
		internal static class CapacityControlSideScreen_SetTarget_PodMailPatch
		{
			public static void Prefix(CapacityControlSideScreen __instance, GameObject new_target)
			{
				if (__instance == null)
					return;
				// Restore vanilla slider settings when switching away from a PodMailbox.
				if (new_target == null || new_target.GetComponent<PodMailbox>() == null)
				{
					if (__instance.slider != null)
						__instance.slider.wholeNumbers = false;
					if (__instance.numberInput != null)
						__instance.numberInput.decimalPlaces = 1;
				}
			}

			public static void Postfix(CapacityControlSideScreen __instance, GameObject new_target)
			{
				if (__instance == null)
					return;
				if (new_target != null && new_target.TryGetComponent<PodMailbox>(out var box))
				{
					_activeCapacityScreen = __instance;
					ApplyPodMailCapacityUi(__instance, box);
				}
				else if (_activeCapacityScreen == __instance)
				{
					_activeCapacityScreen = null;
				}
			}
		}

		[HarmonyPatch(typeof(CapacityControlSideScreen), nameof(CapacityControlSideScreen.UpdateMaxCapacity))]
		internal static class CapacityControlSideScreen_UpdateMaxCapacity_PodMailPatch
		{
			public static bool Prefix(CapacityControlSideScreen __instance, float newValue)
			{
				if (__instance == null || __instance.target is not PodMailbox box)
					return true;

				box.UserMaxCapacity = box.DisplayToKg(newValue);
				float disp = box.KgToDisplay(box.UserMaxCapacity);
				if (__instance.slider != null)
					__instance.slider.value = disp;
				if (__instance.numberInput != null)
					__instance.numberInput.SetDisplayValue(FormatSliderNumber(disp, box.DisplayWholeValues));
				PodMailSideScreen.RefreshOpen();
				return false;
			}
		}

		[HarmonyPatch(typeof(CapacityControlSideScreen), nameof(CapacityControlSideScreen.UpdateMaxCapacityLabel))]
		internal static class CapacityControlSideScreen_UpdateMaxCapacityLabel_PodMailPatch
		{
			public static bool Prefix(CapacityControlSideScreen __instance)
			{
				if (__instance == null || __instance.target is not PodMailbox box)
					return true;

				float disp = box.KgToDisplay(box.UserMaxCapacity);
				if (__instance.numberInput != null)
					__instance.numberInput.SetDisplayValue(FormatSliderNumber(disp, box.DisplayWholeValues));
				return false;
			}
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
