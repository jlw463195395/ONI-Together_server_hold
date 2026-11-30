using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Tools.Build;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>TestHarness commands of the rocket sync (kept here so TestHarness only dispatches).</summary>
	internal static class RocketCommands
	{
		private const string DefaultEngine = "KeroseneEngineClusterSmall";
		private const string DefaultHabitat = "HabitatModuleSmall";
		private const string PadPrefab = "LaunchPad";

		/// <summary>
		/// rockets [NAME]: every Clustercraft (NetId, name, hex, status, modules bottom to top with cell and NetId, '~' = site,
		/// interior world) and every world (id, offset, size, interior, parent) as this instance sees it, plus the sync
		/// counters; a client first compares itself with the host's last craft states. NAME also writes rockets_NAME.json.
		/// </summary>
		public static string Rockets(string[] a, System.Func<string, object, string> writeJson)
		{
			var cluster = ClusterManager.Instance;
			if (cluster == null)
				return "no ClusterManager (not in a game)";
			string check = MultiplayerSession.IsClient ? RocketCraftStateSync.Recheck() : "host";
			var crafts = RocketCraftStateSync.Snapshot();
			var line = new StringBuilder();
			var craftList = new List<object>();
			foreach (var craft in crafts)
			{
				line.Append(' ').Append(craft.Describe(StatusName(craft.Status)));
				var entry = new Dictionary<string, object>
				{
					["netId"] = craft.NetId,
					["name"] = craft.Name,
					["status"] = StatusName(craft.Status),
					["location"] = $"{craft.Q},{craft.R}",
					["padNetId"] = craft.PadNetId,
					["modules"] = craft.Modules.Select(m => (object)new Dictionary<string, object>
					{
						["prefab"] = m.Prefab,
						["cell"] = m.Cell,
						["netId"] = m.NetId,
						["complete"] = m.Complete,
					}).ToList(),
					["interior"] = craft.HasInterior ? craft.Interior.WorldId : -1,
					["interiorOffset"] = craft.HasInterior ? $"{craft.Interior.OffsetX},{craft.Interior.OffsetY}" : string.Empty,
					["interiorSize"] = craft.HasInterior ? $"{craft.Interior.Width}x{craft.Interior.Height}" : string.Empty,
					["interiorTemplate"] = craft.HasInterior ? craft.Interior.Template : string.Empty,
					["describe"] = craft.Describe(StatusName(craft.Status)),
				};
				var craftObject = RocketFlightOps.FindCraft(craft.NetId);
				if (craftObject != null)
					RocketFlightCommands.AddCraftFields(entry, craftObject);
				craftList.Add(entry);
			}
			var worlds = new List<object>();
			int interiors = 0;
			foreach (var world in cluster.WorldContainers)
			{
				if (world == null)
					continue;
				if (world.IsModuleInterior)
					interiors++;
				worlds.Add(new Dictionary<string, object>
				{
					["id"] = world.id,
					["name"] = world.worldName ?? string.Empty,
					["interior"] = world.IsModuleInterior,
					["parent"] = world.ParentWorldId,
					["offset"] = $"{world.WorldOffset.x},{world.WorldOffset.y}",
					["size"] = $"{world.WorldSize.x}x{world.WorldSize.y}",
				});
			}
			string counters = $"{RocketAssemblySync.Describe()} | {RocketInteriorSync.Describe()} | {RocketCraftStateSync.Describe()} | {RocketFlightSync.Describe()} | {RocketFlightOps.Describe()} | {SpaceStateSync.Describe()} | {InteriorCellResync.Describe()} | {SpaceStateSync.FogSummary(out _, out _)}";
			string summary = $"crafts={crafts.Count} worlds={worlds.Count} interiors={interiors} grid={Grid.WidthInCells}x{Grid.HeightInCells} pending={RocketInteriorSync.PendingCount}/{RocketInteriorSync.DeferredCount}{line} | {counters} {RocketSyncSwitch.Describe()}";
			if (a.Length > 1)
			{
				var top = new Dictionary<string, object>
				{
					["host"] = MultiplayerSession.IsHost,
					["grid"] = $"{Grid.WidthInCells}x{Grid.HeightInCells}",
					["crafts"] = craftList,
					["worlds"] = worlds,
					["check"] = check,
					["counters"] = counters,
				};
				RocketFlightCommands.AddTopFields(top);
				summary = writeJson("rockets_" + a[1], top) + " " + summary;
			}
			return summary;
		}

		/// <summary>
		/// Test only, host or offline: ONI's own debug instant build (DebugHandler.InstantBuildMode around the side screens'
		/// calls), so the ops reach clients exactly like a player's.
		///   rocketbuild findpad [WORLD]          a cell of WORLD (default: the active one) where a launch pad fits with room above
		///   rocketbuild pad CELL|find [WORLD]    builds a LaunchPad there (clients get it as BuildCompletePacket)
		///   rocketbuild above MODULE PREFAB      adds one module above MODULE (NetId, cell:N, craft:NETID:top|bottom|N)
		///   rocketbuild PAD [ENGINE] [HABITAT]   engine + habitat on PAD (NetId, cell, "first"); defaults KeroseneEngineClusterSmall,
		///                                        HabitatModuleSmall
		/// </summary>
		public static string Build(string[] a)
		{
			if (ClusterManager.Instance == null || Grid.WidthInCells == 0)
				return "not in a game";
			if (MultiplayerSession.IsClient)
				return "host only (clients: rocketop, which asks the host)";
			if (a.Length < 2)
				return "usage: rocketbuild findpad [world] | pad <cell|find> [world] | above <module> <prefab> | <pad netId|cell|first> [engine] [habitat]";
			string sub = a[1].ToLowerInvariant();
			if (sub == "findpad")
			{
				int found = FindPadCell(a.Length > 2 ? ParseInt(a[2], -1) : ClusterManager.Instance.activeWorldId, out string why);
				return found >= 0 ? $"padcell={found} {Xy(found)}" : $"no pad location: {why}";
			}
			if (sub == "pad")
			{
				if (a.Length < 3)
					return "usage: rocketbuild pad <cell|find> [world]";
				int cell = a[2] == "find" ? FindPadCell(a.Length > 3 ? ParseInt(a[3], -1) : ClusterManager.Instance.activeWorldId, out _) : ParseInt(a[2], -1);
				return BuildPad(cell);
			}
			if (sub == "above")
			{
				if (a.Length < 4)
					return "usage: rocketbuild above <module> <prefab>";
				var module = ResolveTarget(a[2], pad: false);
				if (module == null)
					return $"no rocket module '{a[2]}'";
				var reorderable = module.GetComponent<ReorderableBuilding>();
				if (reorderable == null)
					return $"module '{a[2]}' has no ReorderableBuilding";
				var def = Assets.GetBuildingDef(a[3]);
				if (def == null)
					return $"unknown module prefab '{a[3]}'";
				bool savedMode = DebugHandler.InstantBuildMode;
				DebugHandler.InstantBuildMode = true;
				try
				{
					var added = reorderable.AddModule(def, def.DefaultElements());
					return added != null
						? $"above {a[3]}={RocketAssemblySync.NetIdOf(added)}@{Grid.PosToCell(added)}"
						: $"{a[3]}=FAILED";
				}
				finally
				{
					DebugHandler.InstantBuildMode = savedMode;
				}
			}
			if (a.Length > 4)
				return "extras: use rocketbuild above (one module per command)";

			var pad = ResolveTarget(a[1], pad: true);
			if (pad == null)
				return $"no launch pad '{a[1]}'";
			var engineDef = Assets.GetBuildingDef(a.Length > 2 ? a[2] : DefaultEngine);
			var habitatDef = Assets.GetBuildingDef(a.Length > 3 ? a[3] : DefaultHabitat);
			if (engineDef == null || habitatDef == null)
				return "unknown engine or habitat prefab";
			bool saved = DebugHandler.InstantBuildMode;
			DebugHandler.InstantBuildMode = true;
			try
			{
				var engine = pad.GetComponent<LaunchPad>().AddBaseModule(engineDef, engineDef.DefaultElements());
				if (engine == null)
					return "the game did not build the engine";
				var habitat = engine.GetComponent<ReorderableBuilding>().AddModule(habitatDef, habitatDef.DefaultElements());
				if (habitat == null)
					return "the game did not build the habitat";
				var craft = RocketAssemblySync.CraftOf(habitat) ?? RocketAssemblySync.CraftOf(engine);
				return $"built craft={(craft != null ? RocketAssemblySync.NetIdOf(craft.gameObject) : 0)} '{(craft != null ? craft.Name : string.Empty)}' engine={RocketAssemblySync.NetIdOf(engine)}@{Grid.PosToCell(engine)} habitat={RocketAssemblySync.NetIdOf(habitat)}@{Grid.PosToCell(habitat)}";
			}
			finally
			{
				DebugHandler.InstantBuildMode = saved;
			}
		}

		/// <summary>
		/// rocketop base PAD PREFAB | add MODULE PREFAB | convert MODULE PREFAB | remove MODULE | up MODULE | down MODULE:
		/// the side screens' own calls with default materials. On a client they become requests to the host.
		/// PAD/MODULE: NetId, "cell:N", "first" (pad), or "craft:NETID:top|bottom|N" (module N from the bottom).
		/// </summary>
		public static string Op(string[] a)
		{
			if (ClusterManager.Instance == null || Grid.WidthInCells == 0)
				return "not in a game";
			if (a.Length < 3)
				return "usage: rocketop base <pad> <prefab> | add|convert <module> <prefab> | remove|up|down <module>";
			RocketOpKind kind;
			switch (a[1].ToLowerInvariant())
			{
				case "base": kind = RocketOpKind.AddBase; break;
				case "add": kind = RocketOpKind.Add; break;
				case "convert": kind = RocketOpKind.Convert; break;
				case "remove": kind = RocketOpKind.Remove; break;
				case "up": kind = RocketOpKind.SwapUp; break;
				case "down": kind = RocketOpKind.SwapDown; break;
				default: return $"unknown op '{a[1]}'";
			}
			var target = ResolveTarget(a[2], kind == RocketOpKind.AddBase);
			if (target == null)
				return $"no {(kind == RocketOpKind.AddBase ? "launch pad" : "rocket module")} '{a[2]}'";
			BuildingDef def = null;
			if (RocketModuleOp.NeedsPrefab(kind))
			{
				def = a.Length > 3 ? Assets.GetBuildingDef(a[3]) : null;
				if (def == null)
					return "unknown module prefab";
			}
			int before = RocketAssemblySync.RequestsSent;
			var result = RocketAssemblySync.Invoke(kind, target, def, def != null ? def.DefaultElements() : null, selectOnComplete: false);
			if (RocketAssemblySync.RequestsSent > before)
				return $"requested {kind} on {RocketAssemblySync.NetIdOf(target)}@{Grid.PosToCell(target)} (the host answers; see rockets)";
			return $"done {kind} on {RocketAssemblySync.NetIdOf(target)}@{Grid.PosToCell(target)}" + (result != null ? $" -> {result.PrefabID().Name} {RocketAssemblySync.NetIdOf(result)}@{Grid.PosToCell(result)}" : string.Empty);
		}

		private static string BuildPad(int cell)
		{
			var def = Assets.GetBuildingDef(PadPrefab);
			if (def == null)
				return "no LaunchPad building (Spaced Out off?)";
			if (!Grid.IsValidCell(cell))
				return $"bad cell {cell}";
			if (!def.IsValidPlaceLocation(null, cell, Orientation.Neutral, out string reason))
				return $"a pad does not fit at {cell} {Xy(cell)}: {reason}";
			var materials = def.DefaultElements();
			const float temperature = 293.15f;
			var pad = def.Build(cell, Orientation.Neutral, null, materials, temperature, "DEFAULT_FACADE", playsound: false, GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f);
			if (pad == null)
				return "the game did not build the pad";
			if (MultiplayerSession.IsHostInSession)
			{
				// What the host sends when a duplicant finishes a building; instant builds do not finish a site.
				PacketSender.SendToAllClients(new BuildCompletePacket
				{
					Cell = cell,
					PrefabID = def.PrefabID,
					Orientation = Orientation.Neutral,
					MaterialTags = materials.Select(t => t.Name).ToList(),
					Temperature = temperature,
					FacadeID = "DEFAULT_FACADE",
					ObjectLayer = def.ObjectLayer,
				});
			}
			return $"pad={RocketAssemblySync.NetIdOf(pad)}@{cell} {Xy(cell)}";
		}

		/// <summary>The highest cell of the world where the game accepts a launch pad and 7 x 32 cells above it are open.</summary>
		private static int FindPadCell(int worldId, out string why)
		{
			why = string.Empty;
			var world = ClusterManager.Instance.GetWorld(worldId);
			var def = Assets.GetBuildingDef(PadPrefab);
			if (world == null || def == null)
			{
				why = world == null ? $"no world {worldId}" : "no LaunchPad building";
				return -1;
			}
			int minX = (int)world.minimumBounds.x, maxX = (int)world.maximumBounds.x;
			int minY = (int)world.minimumBounds.y, maxY = (int)world.maximumBounds.y;
			for (int y = maxY - 34; y >= minY + 2; y--)
			{
				for (int x = minX + 4; x <= maxX - 4; x++)
				{
					if (!Open(world.id, x, y, 3, 32))
						continue;
					int cell = Grid.XYToCell(x, y);
					if (def.IsValidPlaceLocation(null, cell, Orientation.Neutral, out _))
						return cell;
				}
			}
			why = $"nothing fits in world {worldId}";
			return -1;
		}

		private static bool Open(int worldId, int x, int y, int halfWidth, int height)
		{
			for (int dy = 0; dy <= height; dy++)
			{
				for (int dx = -halfWidth; dx <= halfWidth; dx++)
				{
					int cell = Grid.XYToCell(x + dx, y + dy);
					if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] != worldId || Grid.Solid[cell] || Grid.Element[cell].IsLiquid)
						return false;
					if (Grid.Objects[cell, (int)ObjectLayer.Building] != null)
						return false;
				}
			}
			return true;
		}

		private static GameObject ResolveTarget(string token, bool pad)
		{
			if (pad && token == "first")
			{
				var pads = Object.FindObjectsByType<LaunchPad>(FindObjectsSortMode.None);
				return pads.Where(p => p != null).OrderBy(p => Grid.PosToCell(p)).Select(p => p.gameObject).FirstOrDefault();
			}
			if (token.StartsWith("craft:"))
			{
				var parts = token.Split(':');
				int netId = parts.Length > 1 ? ParseInt(parts[1], 0) : 0;
				var craft = global::Components.Clustercrafts.Items.FirstOrDefault(c => c != null && RocketAssemblySync.NetIdOf(c.gameObject) == netId);
				if (craft == null || craft.ModuleInterface == null)
					return null;
				var modules = craft.ModuleInterface.ClusterModules.Select(r => r != null ? r.Get() : null).Where(m => m != null).OrderBy(m => Grid.PosToCell(m)).ToList();
				if (modules.Count == 0)
					return null;
				string which = parts.Length > 2 ? parts[2] : "top";
				int index = which == "bottom" ? 0 : which == "top" ? modules.Count - 1 : ParseInt(which, -1);
				return index >= 0 && index < modules.Count ? modules[index].gameObject : null;
			}
			if (token.StartsWith("cell:"))
				return RocketAssemblySync.Resolve(pad ? RocketOpKind.AddBase : RocketOpKind.Add, 0, ParseInt(token.Substring(5), -1));
			int number = ParseInt(token, int.MinValue);
			if (number == int.MinValue)
				return null;
			return RocketAssemblySync.Resolve(pad ? RocketOpKind.AddBase : RocketOpKind.Add, number, number);
		}

		private static string StatusName(byte status) => ((Clustercraft.CraftStatus)status).ToString();

		private static string Xy(int cell)
		{
			Grid.CellToXY(cell, out int x, out int y);
			return $"({x},{y})";
		}

		private static int ParseInt(string text, int fallback) =>
			int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;
	}
}
