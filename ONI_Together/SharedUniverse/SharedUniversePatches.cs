using System.Collections.Generic;
using HarmonyLib;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	internal static class SharedUniversePatches
	{
		/// <summary>
		/// Attach the saved universe state and the per-world printing pod timers to every SaveGame (vanilla adds its own save
		/// components the same way in <c>SaveGame.OnPrefabInit</c>). Empty for ordinary colonies apart from the remembered
		/// player names and the (unused) shared-immigration mode.
		/// </summary>
		[HarmonyPatch(typeof(SaveGame), nameof(SaveGame.OnPrefabInit))]
		internal static class SaveGame_OnPrefabInit_Patch
		{
			public static void Postfix(SaveGame __instance)
			{
				__instance.gameObject.AddOrGet<SharedUniverseState>();
				__instance.gameObject.AddOrGet<WorldImmigrationState>();
				__instance.gameObject.AddOrGet<PlayerResearchState>();
				__instance.gameObject.AddOrGet<PlayerScheduleState>();
				__instance.gameObject.AddOrGet<PlayerDefaultsState>();
				__instance.gameObject.AddOrGet<PodMailState>();
				__instance.gameObject.AddOrGet<WorldTimelineState>();
			}
		}

		/// <summary>
		/// Names for the cluster files <c>worldgen/clusters/OniTogetherSharedUniverse*.yaml</c> (shipped in ModAssets, one per
		/// home count), in the game's language (the mod's strings are translated before Db.Initialize).
		/// </summary>
		[HarmonyPatch(typeof(Db), nameof(Db.Initialize))]
		internal static class Db_Initialize_Patch
		{
			public static void Postfix()
			{
				var cluster = ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.NAME;
				foreach (int homes in SharedUniverseLayout.SupportedHomeCounts)
				{
					string name = homes == SharedUniverseLayout.DefaultHomeCount
						? (string)cluster
						: string.Format(ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.NAME_HOMES, homes);
					Strings.Add(SharedUniverseLayout.NameStringKeyFor(homes), name);
					Strings.Add(SharedUniverseLayout.DescriptionStringKeyFor(homes), Description(homes));
				}
				foreach (var preset in SharedUniverseLayout.AllPresets)
				{
					if (preset.Scale == UniverseScale.Standard && preset.Style == UniverseStartStyle.Moonlet)
						continue; // already registered above as DefaultHomeCount
					string name;
					if (preset.Scale == UniverseScale.Medium24)
					{
						name = (string)ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.NAME_24_CLASSIC;
					}
					else if (preset.Scale == UniverseScale.Large)
					{
						name = preset.Style == UniverseStartStyle.Classic ? (string)ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.NAME_LARGE_CLASSIC
							: preset.Style == UniverseStartStyle.Mixed ? (string)ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.NAME_LARGE_MIXED
							: (string)ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.NAME_LARGE;
					}
					else
					{
						name = preset.Style == UniverseStartStyle.Mixed
							? (string)ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.NAME_MIXED
							: (string)ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.NAME_CLASSIC;
					}
					Strings.Add(SharedUniverseLayout.NameStringKeyFor(preset.Scale, preset.Style), name);
					Strings.Add(SharedUniverseLayout.DescriptionStringKeyFor(preset.Scale, preset.Style), Description(preset.Scale, preset.Style));
				}
			}

			internal static string Description(int homes)
			{
				var biomes = new List<string>();
				foreach (string world in SharedUniverseLayout.HomeWorldsFor(homes))
					biomes.Add(HomePickerText.Biome(SharedUniverseLayout.FindHomeProfile(world).Biome));
				return string.Format(ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.DESCRIPTION, homes, string.Join(", ", biomes), DlcNames(SharedUniverseLayout.RequiredDlcIdsFor(homes)));
			}

			internal static string Description(UniverseScale scale, UniverseStartStyle style)
			{
				var worlds = SharedUniverseLayout.HomeWorldsFor(scale, style);
				var biomes = new List<string>();
				foreach (string world in worlds)
					biomes.Add(HomePickerText.Biome(SharedUniverseLayout.FindHomeProfile(world).Biome));
				return string.Format(ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.DESCRIPTION, worlds.Count, string.Join(", ", biomes), DlcNames(SharedUniverseLayout.RequiredDlcIdsFor(scale, style)));
			}

			/// <summary>"Spaced Out! and the Frosty Planet Pack" style list of DLC names.</summary>
			internal static string DlcNames(IEnumerable<string> dlcIds)
			{
				var names = new List<string>();
				foreach (string dlc in dlcIds)
				{
					switch (dlc)
					{
						case "EXPANSION1_ID": names.Add(ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.DLC_EXPANSION1); break;
						case "DLC2_ID": names.Add(ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.DLC_DLC2); break;
						case "DLC4_ID": names.Add(ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.DLC_DLC4); break;
						case "DLC5_ID": names.Add(ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.DLC_DLC5); break;
						default: names.Add(dlc); break;
					}
				}
				if (names.Count <= 1)
					return string.Join(string.Empty, names);
				return string.Join(", ", names.GetRange(0, names.Count - 1)) + ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CLUSTER.LIST_AND + names[names.Count - 1];
			}
		}
	}
}
