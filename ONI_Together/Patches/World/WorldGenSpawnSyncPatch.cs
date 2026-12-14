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
	/// Worldgen entities are spawned by the host only. On the client, TrySpawn/Spawn are blocked so fog-of-war
	/// reveals never duplicate host spawns. On the host, POI BuildingCompletes created during WorldGenSpawner
	/// reveals/dig-outs are tracked from TemplateLoader.PlaceBuilding until BuildingComplete.OnSpawn (which Unity
	/// defers to Start() after TrySpawn/Spawn returns) and immediately broadcast as BuildCompletePacket (before
	/// Operational/Door/BuildingConfig OnSpawn hooks fire) so both live and hot-joining clients construct the
	/// building in FIFO order instead of dropping initial packets or waiting for viewport-scoped EntityReconciler.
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

	[HarmonyPatch(typeof(WorldGenSpawner.Spawnable), "Spawn")]
	internal static class WorldGenSpawnable_Spawn_Patch
	{
		private static bool Prefix(out bool __state)
		{
			__state = false;
			if (MultiplayerSession.IsClient)
				return false;

			if (MultiplayerSession.IsHostInSession && Game.Instance != null && Game.Instance.isSpawned && !GameServerHardSync.IsHardSyncInProgress)
			{
				WorldGenSpawnable_TrySpawn_ClientPatch.HostSpawnDepth++;
				__state = true;
			}
			return true;
		}

		private static void Finalizer(bool __state)
		{
			if (__state && WorldGenSpawnable_TrySpawn_ClientPatch.HostSpawnDepth > 0)
				WorldGenSpawnable_TrySpawn_ClientPatch.HostSpawnDepth--;
		}
	}

	[HarmonyPatch(typeof(TemplateLoader), nameof(TemplateLoader.PlaceBuilding))]
	internal static class WorldGenTemplateLoader_PlaceBuilding_Patch
	{
		private static void Postfix(GameObject __result)
		{
			if (WorldGenSpawnable_TrySpawn_ClientPatch.HostSpawnDepth <= 0)
				return;
			if (!MultiplayerSession.IsHostInSession || __result == null)
				return;
			if (!__result.TryGetComponent<BuildingComplete>(out var bc) || bc == null || bc.Def == null)
				return;
			if (bc.GetComponent<RocketModuleCluster>() != null)
				return;

			// BuildingComplete.OnSpawn normally runs deferred on Unity's Start() after Spawn() returns.
			// Record its instance ID so WorldGenPoiBuildingBroadcastPatch still fires when OnSpawn runs.
			if (!bc.isSpawned)
				WorldGenPoiBuildingBroadcastPatch.MarkPendingPoiBuilding(__result.GetInstanceID());
		}
	}

	[HarmonyPatch(typeof(BuildingComplete), "OnSpawn")]
	internal static class WorldGenPoiBuildingBroadcastPatch
	{
		private static readonly HashSet<int> _pendingPoiBuildingIds = new HashSet<int>();

		public static void ResetOnLevelLoad() => _pendingPoiBuildingIds.Clear();

		internal static void MarkPendingPoiBuilding(int instanceId) => _pendingPoiBuildingIds.Add(instanceId);

		[HarmonyPriority(Priority.First)]
		private static void Prefix(BuildingComplete __instance)
		{
			if (!MultiplayerSession.IsHostInSession || __instance == null || __instance.Def == null)
				return;
			int instanceId = __instance.gameObject.GetInstanceID();
			bool fromWorldGen = _pendingPoiBuildingIds.Remove(instanceId)
				|| WorldGenSpawnable_TrySpawn_ClientPatch.HostSpawnDepth > 0;
			if (!fromWorldGen)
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
