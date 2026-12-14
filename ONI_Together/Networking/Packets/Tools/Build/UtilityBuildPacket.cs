using HarmonyLib;
using Newtonsoft.Json;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Architecture;
using Steamworks;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Shared.Profiling;
using Shared.Sync;
using UnityEngine;
using static TUNING.BUILDINGS.UPGRADES;

namespace ONI_Together.Networking.Packets.Tools.Build
{
	public class UtilityBuildPacket : IPacket
	{
		private const int MaxPathNodeCount = 8192;
		private const int MaxMaterialTagCount = 64;

		/// <summary>
		/// Gets a value indicating whether incoming messages are currently being processed.
		/// Use in patches to prevent recursion when applying tool changes.
		/// </summary>
		public static bool ProcessingIncoming { get; private set; } = false;
		public static PrioritySetting IncomingPriority { get; private set; }

		public ulong[] PathChunks;
		public List<string> MaterialTags = [];
		public string PrefabID, FacadeID;
		public PrioritySetting Priority;
		public bool InstantBuild;

		public UtilityBuildPacket() { }

		public UtilityBuildPacket(string prefabId, List<BaseUtilityBuildTool.PathNode> nodes, List<string> mats, string skin, bool instantBuild = false)
		{
			using var _ = Profiler.Scope();

			PrefabID = prefabId ?? string.Empty;
			PathChunks = BuildingUtils.EncodeUtilityPathWithValidity(nodes ?? []);
			MaterialTags = mats ?? [];
			FacadeID = skin ?? string.Empty;
			InstantBuild = instantBuild;

			if (PlanScreen.Instance)
				Priority = PlanScreen.Instance.GetBuildingPriority();
		}
		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(PrefabID);
			writer.Write(FacadeID);
			writer.Write(PathChunks?.Length ?? 0);
			if (PathChunks != null)
			{
				for (int i = 0; i < PathChunks.Length; i++)
					writer.Write(PathChunks[i]);
			}
			writer.Write(MaterialTags.Count);
			foreach (var tag in MaterialTags)
				writer.Write(tag);
			writer.Write((int)Priority.priority_class);
			writer.Write(Priority.priority_value);
			writer.Write(InstantBuild);
		}


		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			PrefabID = reader.ReadString();
			FacadeID = reader.ReadString();

			int chunkCount = reader.ReadInt32();
			if (chunkCount < 0 || chunkCount > MaxPathNodeCount)
			{
				DebugConsole.LogWarning($"[UtilityBuildPacket] Invalid chunk count: {chunkCount}");
				PathChunks = null;
				MaterialTags = [];
				return;
			}
			PathChunks = new ulong[chunkCount];
			for (int i = 0; i < chunkCount; i++)
				PathChunks[i] = reader.ReadUInt64();

			int matCount = reader.ReadInt32();
			if (matCount < 0 || matCount > MaxMaterialTagCount)
			{
				DebugConsole.LogWarning($"[UtilityBuildPacket] Invalid material tag count: {matCount}");
				PathChunks = null;
				MaterialTags = [];
				return;
			}
			MaterialTags = new List<string>(matCount);
			for (int i = 0; i < matCount; i++)
				MaterialTags.Add(reader.ReadString());

			Priority = new PrioritySetting(
					(PriorityScreen.PriorityClass)reader.ReadInt32(),
					reader.ReadInt32());
			InstantBuild = reader.ReadBoolean();
		}

		/// <summary>
		/// Authoritative check mirroring <c>BaseUtilityBuildTool.CheckValidPathPiece</c> and additionally
		/// verifying place/build validity when <c>TileLayer</c> is currently empty, so <c>ApplyPathToConduitSystem</c>
		/// never stamps orphan visual connections onto blocked cells (e.g. a TravelTube dragged into a TravelTubeEntrance).
		/// </summary>
		internal static bool IsValidUtilityPathCell(BuildingDef def, int cell)
		{
			if (def == null || !Grid.IsValidBuildingCell(cell))
				return false;

			bool notInTiles = def.BuildLocationRule == BuildLocationRule.NotInTiles;
			bool hasFoundationTile = Grid.Objects[cell, (int)ObjectLayer.FoundationTile] != null;
			bool hasDoor = Grid.HasDoor[cell];

			GameObject obj = Grid.Objects[cell, (int)def.ObjectLayer];
			bool hasBlockingObjectLayer = obj != null && obj.GetComponent<KAnimGraphTileVisualizer>() == null;

			GameObject tileObj = def.TileLayer != ObjectLayer.NumLayers ? Grid.Objects[cell, (int)def.TileLayer] : null;
			bool hasBlockingTileLayer = tileObj != null && tileObj.GetComponent<KAnimGraphTileVisualizer>() == null;
			bool hasExistingUtilityOnTileLayer = tileObj != null && !hasBlockingTileLayer;

			bool isPlaceAndBuildValid = true;
			if (!hasExistingUtilityOnTileLayer && !hasBlockingObjectLayer && !hasBlockingTileLayer
				&& !(notInTiles && (hasFoundationTile || hasDoor)))
			{
				Vector3 pos = Grid.CellToPosCBC(cell, Grid.SceneLayer.Building);
				isPlaceAndBuildValid = def.IsValidBuildLocation(null, pos, Orientation.Neutral)
					&& def.IsValidPlaceLocation(null, pos, Orientation.Neutral, out _);
			}

			return UtilitySyncPolicy.IsPathCellValid(
				isValidBuildingCell: true,
				notInTiles: notInTiles,
				hasFoundationTile: hasFoundationTile,
				hasDoor: hasDoor,
				hasBlockingObjectLayer: hasBlockingObjectLayer,
				hasBlockingTileLayer: hasBlockingTileLayer,
				hasExistingUtilityOnTileLayer: hasExistingUtilityOnTileLayer,
				isPlaceAndBuildValid: isPlaceAndBuildValid);
		}

		private static bool IsUtilityCellEmpty(BuildingDef def, int cell)
		{
			if (!Grid.IsValidCell(cell))
				return false;
			if (def.TileLayer != ObjectLayer.NumLayers && Grid.Objects[cell, (int)def.TileLayer] != null)
				return false;
			if (def.ReplacementLayer != ObjectLayer.NumLayers && Grid.Objects[cell, (int)def.ReplacementLayer] != null)
				return false;
			return true;
		}

		private static void RefreshCellAndCardinalNeighbors(BuildingDef def, int cell)
		{
			if (def.TileLayer == ObjectLayer.NumLayers)
				return;

			int[] cells =
			{
				cell,
				Grid.CellLeft(cell),
				Grid.CellRight(cell),
				Grid.CellAbove(cell),
				Grid.CellBelow(cell),
			};
			for (int i = 0; i < cells.Length; i++)
			{
				int c = cells[i];
				if (!Grid.IsValidCell(c))
					continue;
				TileVisualizer.RefreshCell(c, def.TileLayer, def.ReplacementLayer);
				GameObject go = Grid.Objects[c, (int)def.TileLayer];
				if (go != null && go.TryGetComponent<KAnimGraphTileVisualizer>(out var vis) && vis != null)
					vis.Refresh();
			}
		}

		public void OnDispatched()
		{
			using var scope = Profiler.Scope();

			DebugConsole.Log("[UtilityBuildPacket] OnDispatched");
			if (PathChunks == null || PathChunks.Length == 0)
			{
				DebugConsole.LogWarning("[UtilityBuildPacket] Received empty path, ignoring.");
				return;
			}

			List<BaseUtilityBuildTool.PathNode> path = new List<BaseUtilityBuildTool.PathNode>();
			for (int c = 0; c < PathChunks.Length; c++)
			{
				ulong chunk = PathChunks[c];
				int[] chunkCells = BuildingUtils.DecodeUtilityPathChunk((uint)(chunk & 0xFFFFFFFF)); /// Lower 32 bits of the ulong chunk contain the packed path data (firstCell + direction-run segments).
				if (chunkCells == null) continue;

				uint validityMask = (uint)(chunk >> 32);
				for (int j = 0; j < chunkCells.Length; j++)
				{
					path.Add(new BaseUtilityBuildTool.PathNode
					{
						cell = chunkCells[j],
						valid = (validityMask & (1u << j)) != 0
					});
				}
			}

			if (path.Count == 0)
			{
				DebugConsole.LogWarning("[UtilityBuildPacket] Decoded empty path, ignoring.");
				return;
			}

			var def = Assets.GetBuildingDef(PrefabID);
			if (def == null)
			{
				DebugConsole.LogError($"[UtilityBuildPacket] Unknown PrefabID: {PrefabID}");
				return;
			}

			var selected_elements = MaterialTags.Select(t => TagManager.Create(t)).ToList();
			if (selected_elements.Count == 0)
			{
				selected_elements.AddRange(def.DefaultElements());
			}
			///mirrored from BuildMenu OnRecipeElementsFullySelected
			BaseUtilityBuildTool tool = def.BuildingComplete.TryGetComponent<Wire>(out _) ? WireBuildTool.Instance : UtilityBuildTool.Instance;

			///caching existing stuff on the tool
			var cachedDef = tool.def;
			var cachedFacade = tool.facadeID;
			List<BaseUtilityBuildTool.PathNode> cachedPath = tool.path != null ? [.. tool.path] : [];
			IList<Tag> cachedMaterials = tool.selectedElements != null ? [.. tool.selectedElements] : [];
			var cachedMgr = tool.conduitMgr;

			IHaveUtilityNetworkMgr conduitManagerHaver = def.BuildingComplete.GetComponent<IHaveUtilityNetworkMgr>();

			tool.def = def;
			tool.facadeID = string.IsNullOrEmpty(FacadeID) ? "DEFAULT_FACADE" : FacadeID;
			tool.path = path;
			tool.selectedElements = selected_elements;
			tool.conduitMgr = conduitManagerHaver.GetNetworkManager();

			IncomingPriority = Priority;
			ProcessingIncoming = true;
			bool cachedInstantBuildMode = DebugHandler.InstantBuildMode;
			DebugHandler.InstantBuildMode = InstantBuild;
			try
			{
				// BuildPath refuses cells outside the active world (see BuildPacket.QueueBuild).
				int scopeCell = path[0].cell;
				for (int i = 0; i < path.Count; i++)
				{
					if (Grid.IsValidCell(path[i].cell))
					{
						scopeCell = path[i].cell;
						break;
					}
				}

				using (ONI_Together.Commands.ToolScopes.ActiveWorldOf(scopeCell))
				{
					var conduitMgr = tool.conduitMgr;
					bool[] wasEmpty = new bool[path.Count];
					UtilityConnections[] preVisual = new UtilityConnections[path.Count];
					bool hasAnyValid = false;

					for (int i = 0; i < path.Count; i++)
					{
						var node = path[i];
						if (node.valid && !IsValidUtilityPathCell(def, node.cell))
						{
							node.valid = false;
							path[i] = node;
						}
						if (node.valid)
							hasAnyValid = true;

						wasEmpty[i] = IsUtilityCellEmpty(def, node.cell);
						preVisual[i] = conduitMgr != null && Grid.IsValidCell(node.cell)
							? conduitMgr.GetConnections(node.cell, is_physical_building: false)
							: (UtilityConnections)0;
					}

					if (!hasAnyValid)
						return;

					tool.BuildPath();

					// Post-BuildPath invariant: if any empty cell somehow received orphan visualGrid bits
					// (e.g. TryPlace returned null due to a race), clear both the cell and its reciprocal neighbor bits.
					if (conduitMgr != null)
					{
						for (int i = 0; i < path.Count; i++)
						{
							int c = path[i].cell;
							if (!Grid.IsValidCell(c))
								continue;
							bool isStillEmpty = IsUtilityCellEmpty(def, c);
							UtilityConnections postPhys = conduitMgr.GetConnections(c, is_physical_building: true);
							UtilityConnections postVis = conduitMgr.GetConnections(c, is_physical_building: false);
							if (UtilitySyncPolicy.ShouldClearOrphanVisualCell(wasEmpty[i], (int)preVisual[i], isStillEmpty, (int)postPhys, (int)postVis))
							{
								conduitMgr.ClearCell(c, is_physical_building: false);
								RefreshCellAndCardinalNeighbors(def, c);
								DebugConsole.Log($"[UtilityBuildPacket] Cleared orphan visualGrid bits {postVis} on empty cell {c} ({def.PrefabID}).");
							}
						}
					}
				}

				foreach (BaseUtilityBuildTool.PathNode node in path)
				{
					if (!node.valid || !Grid.IsValidCell(node.cell))
						continue;
					GameObject gameObject = Grid.Objects[node.cell, (int)def.TileLayer];
					if (gameObject == null)
						continue;
					if (gameObject.TryGetComponent<Prioritizable>(out var prioritizable))
						prioritizable?.SetMasterPriority(Priority);
					if (gameObject.TryGetComponent<KAnimGraphTileVisualizer>(out var vis))
					{
						vis.UpdateConnections(vis.Connections);
						vis.Refresh();
					}
				}
			}
			finally
			{
				DebugHandler.InstantBuildMode = cachedInstantBuildMode;
				ProcessingIncoming = false;
				tool.def = cachedDef;
				tool.facadeID = cachedFacade;
				tool.path = cachedPath;
				tool.selectedElements = cachedMaterials;
				tool.conduitMgr = cachedMgr;
			}
		}
	}

	/// <summary>
	/// BaseUtilityBuildTool.BuildPath() calls PlanScreen.Instance.GetBuildingPriority() directly, which
	/// throws NullReferenceException if the local player has never opened PlanScreen yet. Return the
	/// incoming packet's priority during remote utility builds without hijacking PlanScreen or active tool.
	/// </summary>
	[HarmonyPatch(typeof(PlanScreen), nameof(PlanScreen.GetBuildingPriority))]
	internal static class PlanScreen_GetBuildingPriority_UtilityPatch
	{
		public static bool Prefix(PlanScreen __instance, ref PrioritySetting __result)
		{
			if (UtilityBuildPacket.ProcessingIncoming)
			{
				__result = UtilityBuildPacket.IncomingPriority;
				return false;
			}
			if (__instance?.ProductInfoScreen?.materialSelectionPanel?.PriorityScreen == null)
			{
				__result = new PrioritySetting(PriorityScreen.PriorityClass.basic, 5);
				return false;
			}
			return true;
		}
	}
}
