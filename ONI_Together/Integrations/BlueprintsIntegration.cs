using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.Tools.Dig;
using ONI_Together.Networking.Packets.Tools.Sandbox;
using ONI_Together.Patches.GamePatches;
using UnityEngine;

namespace ONI_Together.Integrations
{
	/// <summary>
	/// Optional multiplayer bridge for "Blueprints fixed" (Workshop 2435244304).
	/// Blueprints places buildings/tiles/utilities via BuildingDef.Instantiate/Create and dig orders
	/// via KInstantiate(DigPlacer) directly, bypassing BuildTool/BaseUtilityBuildTool/DigTool.
	/// This runtime-discovered Harmony bridge forwards each placed blueprint cell through
	/// ONI_Together's sequenced command pipeline (clients) or broadcast packets (host) with zero
	/// hard dependency on Blueprints.dll.
	/// </summary>
	internal static class BlueprintsIntegration
	{
		private static FieldInfo _buildingConfigField;
		private static FieldInfo _tileConfigField;
		private static FieldInfo _utilityConfigField;
		private static PropertyInfo _cfgDefProp;
		private static PropertyInfo _cfgOrientationProp;
		private static PropertyInfo _cfgElementsProp;
		private static PropertyInfo _cfgFlagsProp;
		private static PropertyInfo _instantBuildProp;
		private static bool _initialized;

		public static void Initialize(Harmony harmony)
		{
			// Ensure optional DGSM2 integration initializes at OnAllModsLoaded even when Blueprints is absent.
			ImmigrantScreenPatch.InitializeDgsmIntegration(harmony);

			if (_initialized || harmony == null)
				return;

			try
			{
				Assembly bpAsm = null;
				foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
				{
					string name = asm.GetName().Name;
					if (string.Equals(name, "Blueprints", StringComparison.OrdinalIgnoreCase))
					{
						bpAsm = asm;
						break;
					}
				}
				if (bpAsm == null)
					return;

				Type buildingVisual = FindType(bpAsm, "BuildingVisual");
				Type tileVisual = FindType(bpAsm, "TileVisual");
				Type utilityVisual = FindType(bpAsm, "UtilityVisual");
				Type digVisual = FindType(bpAsm, "DigVisual");
				Type configType = FindType(bpAsm, "BuildingConfig");
				Type stateType = FindType(bpAsm, "BlueprintsState");

				if (configType == null)
					return;

				const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
				_cfgDefProp = configType.GetProperty("BuildingDef", AnyInstance);
				_cfgOrientationProp = configType.GetProperty("Orientation", AnyInstance);
				_cfgElementsProp = configType.GetProperty("SelectedElements", AnyInstance);
				_cfgFlagsProp = configType.GetProperty("Flags", AnyInstance);
				_instantBuildProp = stateType?.GetProperty("InstantBuild", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);

				int patched = 0;
				if (buildingVisual != null)
				{
					_buildingConfigField = buildingVisual.GetField("buildingConfig", AnyInstance);
					var m = buildingVisual.GetMethod("TryUse", AnyInstance, null, new[] { typeof(int) }, null);
					if (_buildingConfigField != null && m != null)
					{
						harmony.Patch(m, postfix: new HarmonyMethod(typeof(BlueprintsIntegration), nameof(BuildingVisualTryUsePostfix)));
						patched++;
					}
				}
				if (tileVisual != null)
				{
					_tileConfigField = tileVisual.GetField("buildingConfig", AnyInstance);
					var m = tileVisual.GetMethod("TryUse", AnyInstance, null, new[] { typeof(int) }, null);
					if (_tileConfigField != null && m != null)
					{
						harmony.Patch(m, postfix: new HarmonyMethod(typeof(BlueprintsIntegration), nameof(TileVisualTryUsePostfix)));
						patched++;
					}
				}
				if (utilityVisual != null)
				{
					_utilityConfigField = utilityVisual.GetField("buildingConfig", AnyInstance);
					var m = utilityVisual.GetMethod("TryUse", AnyInstance, null, new[] { typeof(int) }, null);
					if (_utilityConfigField != null && m != null)
					{
						harmony.Patch(m, postfix: new HarmonyMethod(typeof(BlueprintsIntegration), nameof(UtilityVisualTryUsePostfix)));
						patched++;
					}
				}
				if (digVisual != null)
				{
					var m = digVisual.GetMethod("TryUse", AnyInstance, null, new[] { typeof(int) }, null);
					if (m != null)
					{
						harmony.Patch(
							m,
							prefix: new HarmonyMethod(typeof(BlueprintsIntegration), nameof(DigVisualTryUsePrefix)),
							postfix: new HarmonyMethod(typeof(BlueprintsIntegration), nameof(DigVisualTryUsePostfix)));
						patched++;
					}
				}

				_initialized = true;
				DebugConsole.Log($"[BlueprintsIntegration] Patched {patched}/4 Blueprints visual handlers for multiplayer sync.");
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BlueprintsIntegration] Optional integration skipped: {ex.Message}");
			}
		}

		private static Type FindType(Assembly asm, string shortName)
		{
			try
			{
				return asm.GetTypes().FirstOrDefault(t => t != null && t.Name == shortName);
			}
			catch (ReflectionTypeLoadException rtle)
			{
				return rtle.Types.FirstOrDefault(t => t != null && t.Name == shortName);
			}
		}

		private static bool IsInstantBuild()
		{
			try
			{
				if (_instantBuildProp != null && _instantBuildProp.GetValue(null) is bool b && b)
					return true;
			}
			catch { }
			return DebugHandler.InstantBuildMode || (Game.Instance != null && Game.Instance.SandboxModeActive && SandboxToolParameterMenu.instance != null && SandboxToolParameterMenu.instance.settings.InstantBuild);
		}

		private static void BuildingVisualTryUsePostfix(object __instance, int cellParam, bool __result)
		{
			if (!__result) return;
			SyncBuildingOrTile(_buildingConfigField?.GetValue(__instance), cellParam);
		}

		private static void TileVisualTryUsePostfix(object __instance, int cellParam, bool __result)
		{
			if (!__result) return;
			var cfg = _tileConfigField?.GetValue(__instance);
			ApplyLocalTilePriority(cfg, cellParam);
			SyncBuildingOrTile(cfg, cellParam);
		}

		// Blueprints.TileVisual.TryUse does not set Prioritizable.SetMasterPriority locally (unlike BuildingVisual/UtilityVisual/DigVisual),
		// causing local client tile sites to diverge from the ToolScopes.CurrentToolPriority() synced to the host.
		private static void ApplyLocalTilePriority(object cfg, int cell)
		{
			try
			{
				if (cfg == null || IsInstantBuild() || !Grid.IsValidCell(cell))
					return;
				var def = _cfgDefProp?.GetValue(cfg) as BuildingDef;
				if (def == null)
					return;
				GameObject placed = null;
				if (def.ReplacementLayer != ObjectLayer.NumLayers)
				{
					var rep = Grid.Objects[cell, (int)def.ReplacementLayer];
					if (rep != null && rep.GetComponent<Constructable>() != null)
						placed = rep;
				}
				if (placed == null && def.TileLayer != ObjectLayer.NumLayers)
				{
					var tile = Grid.Objects[cell, (int)def.TileLayer];
					if (tile != null && tile.GetComponent<Constructable>() != null)
						placed = tile;
				}
				if (placed == null)
				{
					var obj = Grid.Objects[cell, (int)def.ObjectLayer];
					if (obj != null && obj.GetComponent<Constructable>() != null)
						placed = obj;
				}
				if (placed != null && placed.TryGetComponent<Prioritizable>(out var prioritizable))
				{
					using (CommandGuards.Apply())
						prioritizable.SetMasterPriority(ToolScopes.CurrentToolPriority());
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BlueprintsIntegration] ApplyLocalTilePriority failed at cell {cell}: {ex.Message}");
			}
		}

		private static void SyncBuildingOrTile(object cfg, int cell)
		{
			try
			{
				if (cfg == null || !MultiplayerSession.InActiveSession || CommandGuards.Applying || !Grid.IsValidCell(cell))
					return;

				var def = _cfgDefProp?.GetValue(cfg) as BuildingDef;
				if (def == null)
					return;

				var orientation = _cfgOrientationProp?.GetValue(cfg) is Orientation o ? o : Orientation.Neutral;
				var elements = (_cfgElementsProp?.GetValue(cfg) as IList<Tag>) ?? def.DefaultElements();
				if (elements == null || elements.Count == 0)
					return;

				bool instant = IsInstantBuild();
				if (CommandClient.Routes)
				{
					var order = new SiteOrder
					{
						PrefabId = def.PrefabID,
						Orientation = orientation,
						Materials = elements.Select(t => t.ToString()).ToList(),
						Facade = "DEFAULT_FACADE",
						Priority = ToolScopes.CurrentToolPriority(),
						Instant = instant,
					};
					CommandClient.Capture(Shared.Commands.PlayerCommandKind.Build, Array.Empty<byte>(), cell, order.ToBytes());
					return;
				}

				PacketSender.SendToAllOtherPeers(new BuildPacket(
					def.PrefabID,
					cell,
					orientation,
					elements,
					def.ObjectLayer,
					instant));
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BlueprintsIntegration] SyncBuildingOrTile failed at cell {cell}: {ex.Message}");
			}
		}

		private static void UtilityVisualTryUsePostfix(object __instance, int cellParam, bool __result)
		{
			try
			{
				if (!__result || !MultiplayerSession.InActiveSession || CommandGuards.Applying || !Grid.IsValidCell(cellParam))
					return;

				var cfg = _utilityConfigField?.GetValue(__instance);
				if (cfg == null)
					return;

				var def = _cfgDefProp?.GetValue(cfg) as BuildingDef;
				if (def == null)
					return;

				var elements = (_cfgElementsProp?.GetValue(cfg) as IList<Tag>) ?? def.DefaultElements();
				if (elements == null || elements.Count == 0)
					return;

				var matStrings = elements.Select(t => t.ToString()).ToList();
				bool instant = IsInstantBuild();

				// Build a path starting at cellParam, plus edges to already-placed neighbors matching blueprint Flags
				// so parallel pipes/wires preserve their exact intended connections.
				var path = new List<BaseUtilityBuildTool.PathNode>(5)
				{
					new BaseUtilityBuildTool.PathNode { cell = cellParam, valid = true }
				};
				int flags = _cfgFlagsProp?.GetValue(cfg) is int f ? f : 0;
				if (flags != 0)
				{
					var conns = (UtilityConnections)flags;
					TryAppendConnectedNeighbor(path, cellParam, def.TileLayer, conns, UtilityConnections.Left, Grid.CellLeft(cellParam));
					TryAppendConnectedNeighbor(path, cellParam, def.TileLayer, conns, UtilityConnections.Right, Grid.CellRight(cellParam));
					TryAppendConnectedNeighbor(path, cellParam, def.TileLayer, conns, UtilityConnections.Up, Grid.CellAbove(cellParam));
					TryAppendConnectedNeighbor(path, cellParam, def.TileLayer, conns, UtilityConnections.Down, Grid.CellBelow(cellParam));
				}

				var packet = new UtilityBuildPacket(def.PrefabID, path, matStrings, "DEFAULT_FACADE", instant);
				if (CommandClient.Routes)
				{
					byte[] header = UtilityBuildCommandHandler.Header(packet);
					CommandClient.CaptureAll(Shared.Commands.PlayerCommandKind.UtilityBuild, header, path.Select(n => n.cell).ToList());
					return;
				}

				PacketSender.SendToAllOtherPeers(packet);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BlueprintsIntegration] UtilityVisual sync failed at cell {cellParam}: {ex.Message}");
			}
		}

		private static void TryAppendConnectedNeighbor(List<BaseUtilityBuildTool.PathNode> path, int cell, ObjectLayer tileLayer, UtilityConnections flags, UtilityConnections bit, int neighbor)
		{
			if ((flags & bit) == 0 || !Grid.IsValidCell(neighbor))
				return;
			if (Grid.Objects[neighbor, (int)tileLayer] == null)
				return;
			path.Add(new BaseUtilityBuildTool.PathNode { cell = neighbor, valid = true });
			path.Add(new BaseUtilityBuildTool.PathNode { cell = cell, valid = true });
		}

		private static bool DigVisualTryUsePrefix(int cellParam, ref bool __result)
		{
			try
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || CommandGuards.Applying || !IsInstantBuild())
					return true;

				// Prevent clients from locally running WorldDamage.Instance.DestroyCell out-of-sync with the host.
				if (SaveGame.Instance != null && SaveGame.Instance.sandboxEnabled && Grid.IsValidCell(cellParam) && Grid.Solid[cellParam])
				{
					PacketSender.SendToAllOtherPeers(SandboxToolPacket.Capture(SandboxToolAction.Destroy, cellParam, 0));
					__result = true;
				}
				else
				{
					__result = false;
				}
				return false;
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BlueprintsIntegration] DigVisualTryUsePrefix failed at cell {cellParam}: {ex.Message}");
				return true;
			}
		}

		private static void DigVisualTryUsePostfix(int cellParam, bool __result)
		{
			try
			{
				if (!__result || !MultiplayerSession.InActiveSession || DiggablePacket.ProcessingIncoming || CommandGuards.Applying || !Grid.IsValidCell(cellParam))
					return;

				// Instant-build dig destroys cells directly via WorldDamage.DestroyCell (host broadcasts DigCompletePacket;
				// clients route via DigVisualTryUsePrefix). Never send a normal DigPlacer order for instant digs.
				if (IsInstantBuild())
					return;

				if (MultiplayerSession.IsClient)
					WorldStateSyncer.RecentLocalDigs.Mark(cellParam, Shared.Time.MonotonicClock.Seconds);

				if (CommandClient.Routes)
				{
					CommandClient.Capture(Shared.Commands.PlayerCommandKind.Dig, DigCommandHandler.Header(), cellParam,
						DigCommandHandler.Data(0, ToolScopes.CurrentToolPriority()));
					return;
				}

				PacketSender.SendToAllOtherPeers(new DiggablePacket(cellParam, 0, ToolScopes.CurrentToolPriority()));
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BlueprintsIntegration] DigVisual sync failed at cell {cellParam}: {ex.Message}");
			}
		}
	}
}
