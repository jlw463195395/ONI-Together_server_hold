using HarmonyLib;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	internal static class SharedUniversePatches
	{
		/// <summary>
		/// Attach the saved universe state to every SaveGame (vanilla adds its own save components the same way in
		/// <c>SaveGame.OnPrefabInit</c>). Empty for ordinary colonies apart from the remembered player names.
		/// </summary>
		[HarmonyPatch(typeof(SaveGame), nameof(SaveGame.OnPrefabInit))]
		internal static class SaveGame_OnPrefabInit_Patch
		{
			public static void Postfix(SaveGame __instance)
			{
				__instance.gameObject.AddOrGet<SharedUniverseState>();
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
