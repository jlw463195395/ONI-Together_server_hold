using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools.Build;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Worldgen entities are spawned by the host only. On the client, TrySpawn is blocked so fog-of-war
	/// reveals never duplicate host spawns. On the host, POI BuildingCompletes spawned during TrySpawn
	/// are immediately broadcast as BuildCompletePacket (before Door/BuildingConfig OnSpawn hooks fire)
	/// so clients construct the building in the same frame instead of dropping initial config packets
	/// and waiting 3 s for EntityReconciler.
	/// </summary>
	[HarmonyPatch(typeof(WorldGenSpawner.Spawnable), nameof(WorldGenSpawner.Spawnable.TrySpawn))]
	internal static class WorldGenSpawnable_TrySpawn_ClientPatch
	{
		internal static int HostSpawnDepth;

		private static bool Prefix(out bool __state)
		{
			__state = false;
			if (MultiplayerSession.IsClient)
				return false;

			if (MultiplayerSession.IsHostInSession && Game.Instance != null && Game.Instance.isSpawned && !GameServerHardSync.IsHardSyncInProgress)
			{
				HostSpawnDepth++;
				__state = true;
			}
			return true;
		}

		private static void Finalizer(bool __state)
		{
			if (__state && HostSpawnDepth > 0)
				HostSpawnDepth--;
		}
	}

	[HarmonyPatch(typeof(BuildingComplete), "OnSpawn")]
	internal static class WorldGenPoiBuildingBroadcastPatch
	{
		[HarmonyPriority(Priority.First)]
		private static void Prefix(BuildingComplete __instance)
		{
			if (WorldGenSpawnable_TrySpawn_ClientPatch.HostSpawnDepth <= 0)
				return;
			if (!MultiplayerSession.IsHostInSession || __instance == null || __instance.Def == null)
				return;
			if (__instance.GetComponent<RocketModuleCluster>() != null)
				return;

			int cell = Grid.PosToCell(__instance);
			if (!Grid.IsValidCell(cell))
				return;

			try
			{
				__instance.gameObject.AddOrGet<NetworkIdentity>().RegisterIdentity();

				var pe = __instance.GetComponent<PrimaryElement>();
				var deconstructable = __instance.GetComponent<Deconstructable>();
				var materials = new List<string>();
				if (deconstructable != null && deconstructable.constructionElements != null && deconstructable.constructionElements.Length > 0)
				{
					for (int i = 0; i < deconstructable.constructionElements.Length; i++)
						materials.Add(deconstructable.constructionElements[i].Name);
				}
				else if (pe != null && pe.Element != null)
				{
					materials.Add(pe.Element.tag.Name);
				}

				var rotatable = __instance.GetComponent<Rotatable>();
				var facade = __instance.GetComponent<BuildingFacade>();
				var visualizer = __instance.GetComponent<KAnimGraphTileVisualizer>();

				PacketSender.SendToAllClients(new BuildCompletePacket
				{
					Cell = cell,
					PrefabID = __instance.Def.PrefabID,
					Orientation = rotatable != null ? rotatable.GetOrientation() : Orientation.Neutral,
					MaterialTags = materials,
					Temperature = pe != null ? pe.Temperature : __instance.Def.Temperature,
					FacadeID = facade != null && !string.IsNullOrEmpty(facade.CurrentFacade) ? facade.CurrentFacade : "DEFAULT_FACADE",
					UtilityConnectionFlags = visualizer != null ? visualizer.Connections : (UtilityConnections)0,
					ObjectLayer = __instance.Def.ObjectLayer,
				});
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[WorldGenPoiBroadcast] Failed to broadcast POI building '{__instance.Def.PrefabID}': {ex.Message}");
			}
		}
	}
}
