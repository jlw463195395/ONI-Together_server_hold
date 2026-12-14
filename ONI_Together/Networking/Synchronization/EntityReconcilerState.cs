using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Patches.World;
using Shared.ServerMode;
using Shared.Sync;
using Shared.Time;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
	internal static partial class EntityReconciler
	{
		/// <summary>Host: what one chunk holds, with what a client needs to recreate it.</summary>
		private static EntityChunkStatePacket BuildState(int chunk)
		{
			int width = Grid.WidthInCells;
			var state = new EntityChunkStatePacket { GridWidth = width, Chunk = chunk };
			foreach (var building in global::Components.BuildingCompletes.Items)
			{
				if (!Counts(building)) continue;
				int cell = Grid.PosToCell(building);
				if (EntityDigest.ChunkOf(cell, width) != chunk) continue;
				var pe = building.GetComponent<PrimaryElement>();
				var deconstructable = building.GetComponent<Deconstructable>();
				var materials = deconstructable != null && deconstructable.constructionElements != null && deconstructable.constructionElements.Length > 0
					? deconstructable.constructionElements.Select(t => t.Name).ToList()
					: new List<string> { pe != null && pe.Element != null ? pe.Element.tag.Name : "" };
				var visualizer = building.GetComponent<KAnimGraphTileVisualizer>();
				var facade = building.GetComponent<BuildingFacade>();
				state.Buildings.Add(new EntityChunkStatePacket.BuildingEntry
				{
					Cell = cell,
					PrefabId = building.Def.PrefabID,
					Orientation = OrientationOf(building),
					ObjectLayer = (int)building.Def.ObjectLayer,
					Temperature = pe != null ? pe.Temperature : building.Def.Temperature,
					Facade = facade != null && !string.IsNullOrEmpty(facade.CurrentFacade) ? facade.CurrentFacade : "DEFAULT_FACADE",
					Materials = materials,
					Connections = visualizer != null ? (int)visualizer.Connections : 0,
				});
			}
			foreach (var item in global::Components.Pickupables.Items)
			{
				if (!Counts(item, out var identity)) continue;
				int cell = Grid.PosToCell(item);
				if (EntityDigest.ChunkOf(cell, width) != chunk) continue;
				var pe = item.GetComponent<PrimaryElement>();
				var kpid = item.GetComponent<KPrefabID>();
				bool element = PickupablePatches.IsElementResource(item.gameObject, pe);
				var position = item.transform.position;
				state.Items.Add(new EntityChunkStatePacket.ItemEntry
				{
					NetId = identity.NetId,
					IsElement = element,
					Hash = element ? pe.Element.id.GetHashCode() : kpid.PrefabTag.GetHashCode(),
					Name = element ? pe.Element.id.ToString() : kpid.PrefabTag.Name,
					X = position.x, Y = position.y, Z = position.z,
					Mass = pe.Mass, Temperature = pe.Temperature, DiseaseIdx = pe.DiseaseIdx, DiseaseCount = pe.DiseaseCount,
				});
			}
			return state;
		}

		/// <summary>Client: make one chunk match the host's list.</summary>
		internal static void ApplyChunkState(EntityChunkStatePacket state)
		{
			if (MultiplayerSession.IsHost || state.GridWidth != Grid.WidthInCells || !Utils.IsInGame()) return;
			StatesApplied++;
			int width = Grid.WidthInCells;
			int built = 0, removed = 0, spawned = 0, moved = 0;
			var removedNames = new List<string>();

			var hostBuildings = new HashSet<BuildingReconcileKey>(
				state.Buildings.Select(b => new BuildingReconcileKey(b.Cell, b.ObjectLayer, b.PrefabId, b.Orientation)));
			var localBuildings = new HashSet<BuildingReconcileKey>();
			var extraBuildings = new List<(GameObject Go, int Cell, int ObjectLayer)>();
			var extraItems = new List<GameObject>();
			foreach (var building in global::Components.BuildingCompletes.Items)
			{
				if (!Counts(building)) continue;
				int cell = Grid.PosToCell(building);
				if (EntityDigest.ChunkOf(cell, width) != state.Chunk) continue;
				int layer = (int)building.Def.ObjectLayer;
				var key = new BuildingReconcileKey(cell, layer, building.Def.PrefabID, OrientationOf(building));
				localBuildings.Add(key);
				if (!hostBuildings.Contains(key)) extraBuildings.Add((building.gameObject, cell, layer));
			}

			// Slots where a replacement building is about to be built via BuildCompletePacket:
			// hand over the existing Grid.Objects entry (on ObjectLayer or TileLayer for cross-layer
			// replacements like Tile <-> WireBridgeHighWattage) to BuildCompletePacket.TryReplaceExistingBuilding
			// so solid tiles (SimCellOccupier) and utilities replace cleanly without Vacuum self-destruction.
			var replacementSlots = new HashSet<(int Cell, int Layer)>();
			foreach (var b in state.Buildings)
			{
				var key = new BuildingReconcileKey(b.Cell, b.ObjectLayer, b.PrefabId, b.Orientation);
				if (!localBuildings.Contains(key))
				{
					replacementSlots.Add((b.Cell, b.ObjectLayer));
					var targetDef = Assets.GetBuildingDef(b.PrefabId);
					if (targetDef != null && targetDef.TileLayer != ObjectLayer.NumLayers)
						replacementSlots.Add((b.Cell, (int)targetDef.TileLayer));
				}
			}

			var hostItems = new HashSet<int>(state.Items.Select(i => i.NetId));
			foreach (var item in global::Components.Pickupables.Items)
			{
				if (!Counts(item, out var identity)) continue;
				if (EntityDigest.ChunkOf(Grid.PosToCell(item), width) != state.Chunk) continue;
				if (!hostItems.Contains(identity.NetId)) extraItems.Add(item.gameObject);
			}

			foreach (var entry in extraBuildings)
			{
				var go = entry.Go;
				if (go == null) continue;
				bool isReplacedSlot = replacementSlots.Contains((entry.Cell, entry.ObjectLayer));
				if (!isReplacedSlot && go.TryGetComponent<BuildingComplete>(out var extraBc) && extraBc != null && extraBc.Def != null && extraBc.Def.TileLayer != ObjectLayer.NumLayers)
					isReplacedSlot = replacementSlots.Contains((entry.Cell, (int)extraBc.Def.TileLayer));
				if (isReplacedSlot
					&& Grid.IsValidCell(entry.Cell)
					&& (Grid.Objects[entry.Cell, entry.ObjectLayer] == go
						|| (go.TryGetComponent<BuildingComplete>(out var extraBc2) && extraBc2?.Def != null && extraBc2.Def.TileLayer != ObjectLayer.NumLayers && Grid.Objects[entry.Cell, (int)extraBc2.Def.TileLayer] == go))
					&& (go.GetComponent<SimCellOccupier>() != null || go.GetComponent<IHaveUtilityNetworkMgr>() != null))
				{
					// Leave for BuildCompletePacket's safe replacement path below.
					removedNames.Add(EntityDump.PrefabOf(go));
					removed++;
					continue;
				}
				removedNames.Add(EntityDump.PrefabOf(go));
				go.DeleteObject();
				removed++;
			}

			foreach (var go in extraItems)
			{
				removedNames.Add(EntityDump.PrefabOf(go));
				go.DeleteObject();
				removed++;
			}

			foreach (var b in state.Buildings)
			{
				if (localBuildings.Contains(new BuildingReconcileKey(b.Cell, b.ObjectLayer, b.PrefabId, b.Orientation))) continue;
				new BuildCompletePacket
				{
					Cell = b.Cell, PrefabID = b.PrefabId, Orientation = (Orientation)b.Orientation,
					MaterialTags = b.Materials ?? new List<string>(), Temperature = b.Temperature, FacadeID = b.Facade,
					UtilityConnectionFlags = (UtilityConnections)b.Connections, ObjectLayer = (ObjectLayer)b.ObjectLayer,
				}.OnDispatched();
				built++;
			}

			foreach (var i in state.Items)
			{
				var position = new Vector3(i.X, i.Y, i.Z);
				if (NetworkIdentityRegistry.Exists(i.NetId) && NetworkIdentityRegistry.TryGetGameObject(i.NetId, out var known))
				{
					int before = Grid.PosToCell(known);
					ItemAnnouncements.ApplyToKnownItem(known, position, i.IsElement, i.Mass, i.Temperature);
					if (Grid.PosToCell(known) != before) moved++;
					continue;
				}
				var spawn = i.IsElement
					? new SpawnPrefabPacket(i.NetId, i.Hash, position, i.Mass, i.Temperature, i.DiseaseIdx, i.DiseaseCount, i.Name)
					: new SpawnPrefabPacket(i.NetId, i.Hash, position, i.Name) { Mass = i.Mass, Temperature = i.Temperature, DiseaseIndex = i.DiseaseIdx, DiseaseCount = i.DiseaseCount };
				spawn.OnDispatched();
				spawned++;
			}

			Built += built; Removed += removed; Spawned += spawned; Moved += moved;
			if (built + removed + spawned + moved > 0)
			{
				if (DebugConsole.VerboseEnabled)
				{
					EntityDigest.ChunkXY(state.Chunk, width, out int cx, out int cy); // same x,y as the overlay's "wN chunk x,y"
					DebugConsole.LogVerbose($"[EntityReconciler] chunk {state.Chunk} ({cx},{cy}): built {built}, removed {removed} ({string.Join(",", removedNames.Take(6))}), spawned {spawned}, moved {moved}");
				}
				else if (ClientApplyLogLimiter.ShouldEmit(state.Chunk, MonotonicClock.Seconds, 30.0, out int suppressed))
				{
					EntityDigest.ChunkXY(state.Chunk, width, out int cx, out int cy);
					DebugConsole.Log($"[EntityReconciler] Reconciled chunk {state.Chunk} ({cx},{cy}): built={built} removed={removed} ({string.Join(",", removedNames.Take(6))}) spawned={spawned} moved={moved}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
				}
			}
		}
	}

	/// <summary>Starts the reconciler with the world and tells the host's schedule which chunks changed.</summary>
	[HarmonyPatch]
	internal static class EntityReconcilerPatches
	{
		[HarmonyPatch(typeof(Game), "OnSpawn")]
		[HarmonyPostfix]
		private static void GameSpawned()
		{
			EntityReconciler.EnsureRunner();
			EntityReconciler.ResetDiagnosticLimiters();
			StorageReconciler.Reset();
			CritterRemovalSync.Reset();
			DuplicantDeathSync.EnsureRunner();
		}

		[HarmonyPatch(typeof(Pickupable), nameof(Pickupable.OnSpawn))]
		[HarmonyPostfix]
		private static void ItemSpawned(Pickupable __instance) => EntityReconciler.MarkChanged(Grid.PosToCell(__instance));

		[HarmonyPatch(typeof(Pickupable), nameof(Pickupable.OnCleanUp))]
		[HarmonyPrefix]
		private static void ItemCleanedUp(Pickupable __instance) => EntityReconciler.MarkChanged(Grid.PosToCell(__instance));

		[HarmonyPatch(typeof(BuildingComplete), nameof(BuildingComplete.OnSpawn))]
		[HarmonyPostfix]
		private static void BuildingSpawned(BuildingComplete __instance) => EntityReconciler.MarkChanged(Grid.PosToCell(__instance));

		[HarmonyPatch(typeof(BuildingComplete), nameof(BuildingComplete.OnCleanUp))]
		[HarmonyPrefix]
		private static void BuildingCleanedUp(BuildingComplete __instance) => EntityReconciler.MarkChanged(Grid.PosToCell(__instance));
	}
}
