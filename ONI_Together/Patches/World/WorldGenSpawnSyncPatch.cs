using HarmonyLib;
using ONI_Together.Networking;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Worldgen entities are spawned by the host only. WorldGenSpawner keeps every worldgen plant, critter, prop, item and
	/// building pending until its cell is revealed (and its world discovered); each instance reveals its own fog with its
	/// own copies of the duplicants, at slightly different moments, so a client spawned what its reveal reached first:
	/// 188, shared universe, right after a claim: 54 client-only objects 18-33 cells around the new home (Oxyfern,
	/// LeafyPlant, ForestTree, Squirrel, ...), each with a client NetId; when the host reveals the same cells later its
	/// copy arrives next to the client's. The host's spawns already reach the clients: Scenario.SpawnPrefab
	/// (ScenarioSpawnPrefabPatch) for plants, critters and props, the Pickupable.OnSpawn announcements for items and ores,
	/// EntityReconciler for buildings. Blocking TrySpawn also keeps a client from registering buried items, whose spawn
	/// after digging is the host's as well.
	/// </summary>
	[HarmonyPatch(typeof(WorldGenSpawner.Spawnable), nameof(WorldGenSpawner.Spawnable.TrySpawn))]
	internal static class WorldGenSpawnable_TrySpawn_ClientPatch
	{
		private static bool Prefix() => !MultiplayerSession.IsClient;
	}
}
