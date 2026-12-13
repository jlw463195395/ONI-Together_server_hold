using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>What a rocket op's prefix saw before the game's method ran (the target can move or go during the call).</summary>
	internal struct RocketOpState
	{
		public bool Instant;
		public int TargetNetId;
		public int TargetCell;

		public static RocketOpState Capture(RocketOpKind kind, GameObject target) => new RocketOpState
		{
			Instant = RocketAssemblySync.LocalInstant(kind),
			TargetNetId = RocketAssemblySync.NetIdOf(target),
			TargetCell = target != null ? Grid.PosToCell(target) : -1,
		};
	}

	internal static class RocketSyncPatches
	{
		// --- craft identity: the Clustercraft carries a saved NetworkIdentity like buildings do ---

		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.OnPrefabInit))]
		internal static class Clustercraft_OnPrefabInit_Patch
		{
			public static void Postfix(Clustercraft __instance) => __instance.gameObject.AddOrGet<NetworkIdentity>();
		}

		// Ensure rocket interior doors carry NetworkIdentity on prefab init so SaveLoadRoot preserves their NetId
		// across host+client save/reload and single-world rollback (fixes HostOnly ClustercraftInteriorDoor divergence).
		[HarmonyPatch(typeof(ClustercraftInteriorDoorConfig), nameof(ClustercraftInteriorDoorConfig.CreatePrefab))]
		internal static class ClustercraftInteriorDoorConfig_CreatePrefab_Patch
		{
			public static void Postfix(GameObject __result)
			{
				if (__result == null)
					return;
				var saveRoot = __result.GetComponent<SaveLoadRoot>();
				if (saveRoot != null)
					ONI_Together.Misc.Utils.TryDeclareOptionalComponent<NetworkIdentity>(saveRoot);
				__result.AddOrGet<NetworkIdentity>();
			}
		}

		// --- assembly: side-screen calls (client -> request, host -> broadcast) ---

		[HarmonyPatch(typeof(LaunchPad), nameof(LaunchPad.AddBaseModule))]
		internal static class LaunchPad_AddBaseModule_Patch
		{
			public static bool Prefix(LaunchPad __instance, BuildingDef moduleDefID, IList<Tag> elements, ref GameObject __result, out RocketOpState __state)
			{
				__state = RocketOpState.Capture(RocketOpKind.AddBase, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
					return true;
				RocketAssemblySync.Request(RocketOpKind.AddBase, __instance.gameObject, moduleDefID, elements);
				__result = null;
				return false;
			}

			public static void Postfix(LaunchPad __instance, BuildingDef moduleDefID, IList<Tag> elements, GameObject __result, RocketOpState __state) =>
				RocketAssemblySync.OnHostApplied(RocketOpKind.AddBase, __state.TargetNetId, __state.TargetCell, __instance.gameObject, moduleDefID, elements, __result, __state.Instant);
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.AddModule))]
		internal static class ReorderableBuilding_AddModule_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, BuildingDef def, IList<Tag> buildMaterials, ref GameObject __result, out RocketOpState __state)
			{
				__state = RocketOpState.Capture(RocketOpKind.Add, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
					return true;
				RocketAssemblySync.Request(RocketOpKind.Add, __instance.gameObject, def, buildMaterials);
				__result = null;
				return false;
			}

			public static void Postfix(ReorderableBuilding __instance, BuildingDef def, IList<Tag> buildMaterials, GameObject __result, RocketOpState __state) =>
				RocketAssemblySync.OnHostApplied(RocketOpKind.Add, __state.TargetNetId, __state.TargetCell, __instance.gameObject, def, buildMaterials, __result, __state.Instant);
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.ConvertModule))]
		internal static class ReorderableBuilding_ConvertModule_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, BuildingDef toModule, IList<Tag> materials, ref GameObject __result, out RocketOpState __state)
			{
				__state = RocketOpState.Capture(RocketOpKind.Convert, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
				{
					RocketAssemblySync.OwnDestruction(__instance.gameObject);
					return true;
				}
				RocketAssemblySync.Request(RocketOpKind.Convert, __instance.gameObject, toModule, materials);
				__result = null;
				return false;
			}

			public static void Postfix(ReorderableBuilding __instance, BuildingDef toModule, IList<Tag> materials, GameObject __result, RocketOpState __state) =>
				RocketAssemblySync.OnHostApplied(RocketOpKind.Convert, __state.TargetNetId, __state.TargetCell, __instance.gameObject, toModule, materials, __result, __state.Instant);
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.RemoveModule))]
		internal static class ReorderableBuilding_RemoveModule_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, out RocketOpState __state)
			{
				__state = RocketOpState.Capture(RocketOpKind.Remove, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
				{
					RocketAssemblySync.OwnDestruction(__instance.gameObject);
					return true;
				}
				RocketAssemblySync.Request(RocketOpKind.Remove, __instance.gameObject, null, null);
				return false;
			}

			public static void Postfix(ReorderableBuilding __instance, RocketOpState __state) =>
				RocketAssemblySync.OnHostApplied(RocketOpKind.Remove, __state.TargetNetId, __state.TargetCell, __instance.gameObject, null, null, null, __state.Instant);
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.SwapWithAbove))]
		internal static class ReorderableBuilding_SwapWithAbove_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, out RocketOpState __state)
			{
				__state = RocketOpState.Capture(RocketOpKind.SwapUp, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
					return true;
				RocketAssemblySync.Request(RocketOpKind.SwapUp, __instance.gameObject, null, null);
				return false;
			}

			public static void Postfix(ReorderableBuilding __instance, RocketOpState __state) =>
				RocketAssemblySync.OnHostApplied(RocketOpKind.SwapUp, __state.TargetNetId, __state.TargetCell, __instance.gameObject, null, null, null, __state.Instant);
		}

		[HarmonyPatch(typeof(ReorderableBuilding), nameof(ReorderableBuilding.SwapWithBelow))]
		internal static class ReorderableBuilding_SwapWithBelow_Patch
		{
			public static bool Prefix(ReorderableBuilding __instance, out RocketOpState __state)
			{
				__state = RocketOpState.Capture(RocketOpKind.SwapDown, __instance.gameObject);
				if (!RocketAssemblySync.ClientMustRedirect)
					return true;
				RocketAssemblySync.Request(RocketOpKind.SwapDown, __instance.gameObject, null, null);
				return false;
			}

			public static void Postfix(ReorderableBuilding __instance, RocketOpState __state) =>
				RocketAssemblySync.OnHostApplied(RocketOpKind.SwapDown, __state.TargetNetId, __state.TargetCell, __instance.gameObject, null, null, null, __state.Instant);
		}

		/// <summary>The module calls place with the active-world rule; lifted for served requests and replays only.</summary>
		[HarmonyPatch(typeof(BuildingDef), nameof(BuildingDef.TryPlace), new[] { typeof(GameObject), typeof(Vector3), typeof(Orientation), typeof(IList<Tag>), typeof(string), typeof(bool), typeof(int) })]
		internal static class BuildingDef_TryPlace_Patch
		{
			public static void Prefix(ref bool restrictToActiveWorld)
			{
				if (RocketAssemblySync.AnyWorldPlacement)
					restrictToActiveWorld = false;
			}
		}

		/// <summary>Deconstruction refunds are the host's while a client replays a Convert.</summary>
		[HarmonyPatch(typeof(Deconstructable), nameof(Deconstructable.SpawnItemsFromConstruction), new[] { typeof(float), typeof(byte), typeof(int), typeof(WorkerBase) })]
		internal static class Deconstructable_SpawnItemsFromConstruction_Patch
		{
			public static bool Prefix(ref List<GameObject> __result)
			{
				if (RocketAssemblySync.NoRefunds == 0 || !MultiplayerSession.IsClient)
					return true;
				__result = new List<GameObject>();
				RocketInteriorSync.SkippedSpawns++;
				return false;
			}
		}

		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.AddModule))]
		internal static class CraftModuleInterface_AddModule_Patch
		{
			public static void Postfix(CraftModuleInterface __instance) => RocketCraftStateSync.MarkDirty(__instance.GetComponent<Clustercraft>());
		}

		[HarmonyPatch(typeof(CraftModuleInterface), nameof(CraftModuleInterface.RemoveModule))]
		internal static class CraftModuleInterface_RemoveModule_Patch
		{
			public static void Postfix(CraftModuleInterface __instance) => RocketCraftStateSync.MarkDirty(__instance.GetComponent<Clustercraft>());
		}

		// --- interior worlds ---

		[HarmonyPatch(typeof(TemplateLoader), nameof(TemplateLoader.PlaceOtherEntities))]
		internal static class TemplateLoader_PlaceOtherEntities_Patch
		{
			public static bool Prefix(TemplateClasses.Prefab prefab, int root_cell, ref GameObject __result)
			{
				if (prefab == null || prefab.id != ClustercraftInteriorDoorConfig.ID)
					return true;
				int cell = Grid.OffsetCell(root_cell, prefab.location_x, prefab.location_y);
				if (!RocketInteriorSync.TryReuseExistingHostDoor(cell, out var existing))
					return true;
				__result = existing;
				return false;
			}
		}

		[HarmonyPatch(typeof(ClustercraftExteriorDoor), nameof(ClustercraftExteriorDoor.OnSpawn))]
		internal static class ClustercraftExteriorDoor_OnSpawn_Patch
		{
			public static void Prefix(ClustercraftExteriorDoor __instance) => RocketInteriorSync.CurrentDoor = __instance;

			/// <summary>On a client a habitat whose module has no craft (built without its site) used to throw here.</summary>
			public static System.Exception Finalizer(ClustercraftExteriorDoor __instance, System.Exception __exception)
			{
				RocketInteriorSync.CurrentDoor = null;
				if (__exception == null || !MultiplayerSession.IsClient)
					return __exception;
				RocketInteriorSync.DoorSpawnFailed(__instance, __exception);
				return null;
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.CreateRocketInteriorWorld))]
		internal static class ClusterManager_CreateRocketInteriorWorld_Patch
		{
			public static bool Prefix(GameObject craft_go, string interiorTemplateName, System.Action callback, ref WorldContainer __result)
			{
				if (RocketInteriorSync.MayCreate(craft_go, interiorTemplateName, callback))
					return true;
				__result = null;
				return false;
			}

			public static void Postfix(GameObject craft_go, string interiorTemplateName, WorldContainer __result) =>
				RocketInteriorSync.AfterCreate(craft_go, interiorTemplateName, __result);

			/// <summary>A throw skips the postfix: the forced id and area must not leak into the next world the game makes.</summary>
			public static System.Exception Finalizer(System.Exception __exception)
			{
				if (__exception != null)
					RocketInteriorSync.AbortForcedInPlace();
				return __exception;
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.GetNextWorldId))]
		internal static class ClusterManager_GetNextWorldId_Patch
		{
			public static bool Prefix(ref int __result)
			{
				if (!RocketInteriorSync.Forced.HasValue)
					return true;
				__result = RocketInteriorSync.Forced.Value.WorldId;
				return false;
			}
		}

		/// <summary>The game's free-space pick for a new interior; a client creating the host's world gets the host's area.</summary>
		[HarmonyPatch(typeof(BestFit), nameof(BestFit.GetGridOffset))]
		internal static class BestFit_GetGridOffset_Patch
		{
			public static bool Prefix(Vector2I newWorldSize, ref Vector2I newWorldOffset, ref Vector2I __result)
			{
				if (!RocketInteriorSync.Forced.HasValue)
					return true;
				var spec = RocketInteriorSync.Forced.Value;
				newWorldOffset = new Vector2I(spec.OffsetX, spec.OffsetY);
				// Same answer shape as the game's: the grid size the new world needs (the check above rejects a taller grid).
				__result = new Vector2I(Grid.WidthInCells, System.Math.Max(newWorldSize.y + spec.OffsetY, Grid.HeightInCells));
				if (newWorldSize.x != spec.Width || newWorldSize.y != spec.Height)
					RocketInteriorSync.Mismatched++;
				return false;
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.DestoryRocketInteriorWorld))]
		internal static class ClusterManager_DestoryRocketInteriorWorld_Patch
		{
			/// <summary>
			/// Host: announce. Client: a habitat whose interior never came (removed before the announcement, or a door the
			/// guard above caught) has nothing to destroy; the game's LogError for that is a crash dialog, so skip it.
			/// </summary>
			public static bool Prefix(int world_id, ClustercraftExteriorDoor door)
			{
				RocketInteriorSync.OnHostDestroying(world_id, door);
				if (!MultiplayerSession.IsClient || ClusterManager.Instance == null)
					return true;
				var world = ClusterManager.Instance.GetWorld(world_id);
				return world != null && world.IsModuleInterior;
			}
		}

		// --- interior teardown on clients: the host's results arrive as entities ---

		[HarmonyPatch(typeof(WorldContainer), nameof(WorldContainer.SpacePodAllDupes))]
		internal static class WorldContainer_SpacePodAllDupes_Patch
		{
			public static bool Prefix(WorldContainer __instance, AxialI sourceLocation, SimHashes podElement, out EscapePodHostCapture.State __state)
			{
				__state = default;
				if (!SkipOnClient())
					return false;
				__state = EscapePodHostCapture.Begin(__instance, sourceLocation, podElement);
				return true;
			}

			public static void Postfix(EscapePodHostCapture.State __state)
			{
				EscapePodHostCapture.End(__state);
			}
		}

		[HarmonyPatch(typeof(WorldContainer), nameof(WorldContainer.TransferResourcesToParentWorld))]
		internal static class WorldContainer_TransferResourcesToParentWorld_Patch
		{
			public static bool Prefix() => SkipOnClient();
		}

		[HarmonyPatch(typeof(WorldContainer), nameof(WorldContainer.TransferResourcesToDebris))]
		internal static class WorldContainer_TransferResourcesToDebris_Patch
		{
			public static bool Prefix(WorldContainer __instance)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				if (__instance != null && GameScenePartitioner.Instance != null)
				{
					var entries = ListPool<ScenePartitionerEntry, WorldContainer>.Allocate();
					GameScenePartitioner.Instance.GatherEntries(
						(int)__instance.minimumBounds.x,
						(int)__instance.minimumBounds.y,
						__instance.Width,
						__instance.Height,
						GameScenePartitioner.Instance.pickupablesLayer,
						entries);
					for (int i = 0; i < entries.Count; i++)
					{
						if (entries[i].obj is Pickupable item && item != null && item.gameObject != null)
						{
							// Living duplicants stay intact for EscapePodBatchPacket to serialize into escape pods;
							// on the host SpacePodAllDupes already moved them out before TransferResourcesToDebris ran.
							if ((item.HasTag(GameTags.BaseMinion) || item.GetComponent<MinionIdentity>() != null)
								&& !item.HasTag(GameTags.Dead))
							{
								continue;
							}
							ONI_Together.Misc.Utils.DestroyReplicatedItem(item.gameObject);
						}
					}
					entries.Recycle();
				}
				return SkipOnClient();
			}
		}

		/// <summary>Interior buildings go without the refund spawn on clients (the host's refunds reach them as items).</summary>
		[HarmonyPatch(typeof(WorldContainer), nameof(WorldContainer.TransferBuildingMaterials))]
		internal static class WorldContainer_TransferBuildingMaterials_Patch
		{
			public static bool Prefix(WorldContainer __instance, ref HashSet<int> noRefundTiles)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				noRefundTiles = new HashSet<int>();
				RocketInteriorSync.DeleteBuildingsWithoutRefund(__instance);
				return false;
			}
		}

		// --- client crash guards: a habitat whose interior is not here (yet) is "not boarded", not an exception ---
		// Rocket conditions are evaluated every second on every machine (RocketProcessConditionDisplayTarget.Sim1000ms,
		// CraftModuleInterface.Sim4000ms) and any exception or logged error opens ONI's crash dialog. Without a paired
		// interior door ClustercraftExteriorDoor.TargetCell() throws; without an interior the control-station condition does.

		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.CheckPilotBoarded))]
		internal static class PassengerRocketModule_CheckPilotBoarded_Patch
		{
			public static bool Prefix(PassengerRocketModule __instance, ref bool __result) => NotBoardedWithoutInterior(__instance, ref __result);
		}

		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.CheckPassengersBoarded))]
		internal static class PassengerRocketModule_CheckPassengersBoarded_Patch
		{
			public static bool Prefix(PassengerRocketModule __instance, ref bool __result) => NotBoardedWithoutInterior(__instance, ref __result);
		}

		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.CheckExtraPassengers))]
		internal static class PassengerRocketModule_CheckExtraPassengers_Patch
		{
			public static bool Prefix(PassengerRocketModule __instance, ref bool __result) => NotBoardedWithoutInterior(__instance, ref __result);
		}

		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.GetCrewBoardedFraction))]
		internal static class PassengerRocketModule_GetCrewBoardedFraction_Patch
		{
			// The game's own global Tuple<T, U> (Assembly-CSharp-firstpass), not System.Tuple: with System.Tuple Harmony
			// refuses the prefix ("Cannot assign method return type") and PatchAll aborts the whole mod load.
			public static bool Prefix(PassengerRocketModule __instance, ref global::Tuple<int, int> __result)
			{
				if (!InteriorMissingOnClient(__instance))
					return true;
				__result = new global::Tuple<int, int>(0, 0);
				return false;
			}
		}

		/// <summary>Crew move orders and door permissions are the host's (duplicant AI); on clients they only threw.</summary>
		[HarmonyPatch(typeof(PassengerRocketModule), nameof(PassengerRocketModule.RefreshOrders))]
		internal static class PassengerRocketModule_RefreshOrders_Patch
		{
			public static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(ConditionHasControlStation), nameof(ConditionHasControlStation.EvaluateCondition))]
		internal static class ConditionHasControlStation_EvaluateCondition_Patch
		{
			public static bool Prefix(ConditionHasControlStation __instance, ref ProcessCondition.Status __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				var craft = __instance.module != null ? __instance.module.CraftInterface : null;
				if (craft != null && craft.GetComponent<WorldContainer>() != null)
					return true;
				__result = ProcessCondition.Status.Failure;
				return false;
			}
		}

		private static bool InteriorMissingOnClient(PassengerRocketModule module)
		{
			if (!MultiplayerSession.IsClient || module == null)
				return false;
			var door = module.GetComponent<ClustercraftExteriorDoor>();
			return door == null || !door.HasTargetWorld();
		}

		private static bool NotBoardedWithoutInterior(PassengerRocketModule module, ref bool result)
		{
			if (!InteriorMissingOnClient(module))
				return true;
			result = false;
			return false;
		}

		private static bool SkipOnClient()
		{
			if (!MultiplayerSession.IsClient)
				return true;
			RocketInteriorSync.SkippedSpawns++;
			return false;
		}
	}
}
