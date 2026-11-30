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
				__instance.gameObject.AddOrGet<PodMailState>();
			}
		}

		/// <summary>Names for the cluster file <c>worldgen/clusters/OniTogetherSharedUniverse.yaml</c> (shipped in ModAssets).</summary>
		[HarmonyPatch(typeof(Db), nameof(Db.Initialize))]
		internal static class Db_Initialize_Patch
		{
			public static void Postfix()
			{
				Strings.Add(SharedUniverseLayout.NameStringKey, "ONI Together Shared Universe");
				Strings.Add(SharedUniverseLayout.DescriptionStringKey,
					"Multiplayer universe for ONI Together: " + SharedUniverseLayout.HomeWorlds.Count
					+ " starting moonlets for players to claim (Terra, Forest, Swamp, Prehistoric, Aquatic, Ceres) and shared outer worlds. "
					+ "Requires Spaced Out! and the Frosty, Prehistoric and Aquatic planet packs.");
			}
		}
	}
}
