using System.Collections.Generic;
using System.Globalization;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>
	/// TestHarness "commands" (kept here so TestHarness only dispatches):
	///  commands [NAME]                         counters of this instance (client: pending / accepted / rejected / oldest
	///                                          pending / last rejections; host: per-player sequencing); NAME also writes
	///                                          commands_NAME.json
	///  commands mode on|off|config             host: switch every client to the pipeline or the legacy packets
	///  commands obstacle add CELL [CELL..]     host: host-only obstacle, every command entry on the cell is refused
	///  commands obstacle clear|list            host
	///  commands obstacle build PREFAB CELL ELEMENT
	///                                          host: a finished building only the host has (no packet is sent), so the
	///                                          game's own placement rules refuse a client's site there
	///  commands setting CELL CONFIG VALUE [NETID]
	///                                          client: a raw side-screen change through the pipeline (VALUE: a number, or
	///                                          a tag name for string settings); a bogus NETID / empty cell forces a refusal
	///  commands flush                          client: send the open batch now
	///  commands tool mop|dig|prioritize|harvest|menudecon|menucancel CELL [ARG]
	///                                          drives a vanilla tool / menu action the way a player does (dig = the dig
	///                                          tool's drag with its uproot layer, ARG nouproot turns that off; prioritize
	///                                          ARG = priority 1-9, harvest ARG = on|off; menucancel cancels a site or a
	///                                          deconstruct order), so the tool patches route it
	/// Cells are Grid cell indices or "x,y".
	/// </summary>
	internal static class CommandHarness
	{
		public static string Execute(string[] a, System.Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : string.Empty;
			switch (sub)
			{
				case "mode":
					return Mode(a);
				case "obstacle":
					return Obstacle(a);
				case "setting":
					return Setting(a);
				case "flush":
					CommandClient.Flush();
					return "flushed; " + CommandClient.Describe();
				case "tool":
					return Tool(a);
				default:
					string line = MultiplayerSession.IsHost ? CommandHost.Describe() : CommandClient.Describe();
					if (sub.Length > 0)
					{
						var data = new Dictionary<string, object>
						{
							["host"] = MultiplayerSession.IsHost,
							["tick"] = CommandHost.ServerTick,
							["pipeline"] = MultiplayerSession.IsHost ? (object)CommandHost.Snapshot() : CommandClient.Snapshot(),
							["routedSettings"] = SettingCommandHandler.Routed,
							["unresolvedUtility"] = UtilityBuildCommandHandler.Unresolved,
							["unresolvedObjects"] = BuildingActionCommandHandler.Unresolved,
						};
						line = writeJson("commands_" + a[1], data) + " " + line;
					}
					return line;
			}
		}

		private static string Mode(string[] a)
		{
			if (!MultiplayerSession.IsHost)
				return "mode: host only";
			if (a.Length < 3)
				return $"mode: enabled={CommandHost.Enabled}";
			switch (a[2].ToLowerInvariant())
			{
				case "on": CommandHost.SetEnabled(true); break;
				case "off": CommandHost.SetEnabled(false); break;
				case "config": CommandHost.SetEnabled(null); break;
				default: return "usage: commands mode on|off|config";
			}
			return $"mode: enabled={CommandHost.Enabled} (sent to every client)";
		}

		private static string Obstacle(string[] a)
		{
			if (!MultiplayerSession.IsHost)
				return "obstacle: host only";
			string what = a.Length > 2 ? a[2].ToLowerInvariant() : "list";
			switch (what)
			{
				case "add":
					var added = new List<int>();
					for (int i = 3; i < a.Length; i++)
					{
						int cell = ParseCell(a[i]);
						if (!Grid.IsValidCell(cell))
							return $"invalid cell {a[i]}";
						CommandHost.AddObstacle(cell);
						added.Add(cell);
					}
					return $"obstacles +{added.Count}: {string.Join(",", CommandHost.Obstacles)}";
				case "clear":
					CommandHost.ClearObstacles();
					return "obstacles cleared";
				case "build":
					return BuildObstacle(a);
				default:
					return $"obstacles: {string.Join(",", CommandHost.Obstacles)}";
			}
		}

		/// <summary>Finishes a building on the host alone: BuildingDef.Build does not go through Constructable, so no packet leaves.</summary>
		private static string BuildObstacle(string[] a)
		{
			if (a.Length < 6)
				return "usage: commands obstacle build PREFAB CELL ELEMENT";
			var def = Assets.GetBuildingDef(a[3]);
			if (def == null)
				return $"unknown def {a[3]}";
			int cell = ParseCell(a[4]);
			if (!Grid.IsValidCell(cell))
				return $"invalid cell {a[4]}";
			var elements = new List<Tag> { TagManager.Create(a[5]) };
			Vector3 pos = Grid.CellToPosCBC(cell, Grid.SceneLayer.Building);
			if (!def.IsValidPlaceLocation(null, cell, Orientation.Neutral, false, out string fail))
				return $"cannot place {def.PrefabID} at {cell}: {fail}";
			GameObject built;
			using (CommandGuards.Apply())
				built = def.Build(cell, Orientation.Neutral, null, elements, def.Temperature, "DEFAULT_FACADE", playsound: false, GameClock.Instance.GetTime());
			return built != null ? $"host-only {def.PrefabID} at {cell} (pos {pos.x:F0},{pos.y:F0})" : "Build returned null";
		}

		private static string Setting(string[] a)
		{
			if (!MultiplayerSession.IsClient)
				return "setting: client only";
			if (a.Length < 5)
				return "usage: commands setting CELL CONFIG VALUE [NETID]";
			int cell = ParseCell(a[2]);
			string config = a[3];
			bool number = float.TryParse(a[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float value);
			int netId = 0;
			if (a.Length > 5 && !int.TryParse(a[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out netId))
				return $"bad NetId {a[5]}";
			if (netId == 0 && Grid.IsValidCell(cell))
			{
				var go = Grid.Objects[cell, (int)ObjectLayer.Building];
				var identity = go != null ? go.GetExistingNetIdentity() : null;
				netId = identity != null ? identity.NetId : 0;
			}
			var packet = new BuildingConfigPacket
			{
				NetId = netId,
				Cell = cell,
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32(config),
				Value = number ? value : 0f,
				ConfigType = number ? BuildingConfigType.Float : BuildingConfigType.String,
				StringValue = number ? string.Empty : a[4],
			};
			PacketSender.SendToHost(packet);
			return $"setting {config}={a[4]} cell={cell} netId={netId} routed={SettingCommandHandler.Routed}";
		}

		private static string Tool(string[] a)
		{
			if (a.Length < 4)
				return "usage: commands tool mop|dig|prioritize|harvest|menudecon|menucancel CELL [ARG]";
			int cell = ParseCell(a[3]);
			if (!Grid.IsValidCell(cell))
				return $"invalid cell {a[3]}";
			string arg = a.Length > 4 ? a[4].ToLowerInvariant() : string.Empty;
			var building = Grid.Objects[cell, (int)ObjectLayer.Building];
			switch (a[2].ToLowerInvariant())
			{
				case "mop":
					MopTool.Instance.OnDragTool(cell, 0);
					return $"mop {cell}: marker={(Grid.Objects[cell, (int)ObjectLayer.MopPlacer] != null)}";
				case "dig":
				{
					// The dig tool's own drag (uproot the cell's plants when that layer is on, then dig), unlike the
					// TestHarness "dig" (DigTool.PlaceDig only). ARG "nouproot" turns the uproot layer off for the call.
					var tool = DigTool.Instance;
					if (tool == null)
						return "no dig tool";
					var layers = ToolScopes.ActiveFilters(tool);
					if (arg == "nouproot")
						layers.Remove(ToolParameterMenu.FILTERLAYERS.UPROOTPLANTS);
					using (arg == "nouproot" ? ToolScopes.Filters(tool, layers) : ToolScopes.None)
						tool.OnDragTool(cell, 0);
					var plant = Grid.Objects[cell, (int)ObjectLayer.Plants];
					var uprootable = plant != null ? plant.GetComponent<Uprootable>() : null;
					return $"dig drag {cell}: layers={string.Join("+", layers)} marker={(Grid.Objects[cell, (int)ObjectLayer.DigPlacer] != null)} plant={(plant != null ? plant.PrefabID().ToString() : "none")} uproot={(uprootable != null && uprootable.IsMarkedForUproot)}";
				}
				case "prioritize":
				{
					int value = arg.Length > 0 ? int.Parse(arg, CultureInfo.InvariantCulture) : 9;
					using (ToolScopes.ToolPriority(new PrioritySetting(PriorityScreen.PriorityClass.basic, value)))
						PrioritizeTool.Instance.OnDragTool(cell, 0);
					return $"prioritize {cell} -> {value}";
				}
				case "harvest":
				{
					bool on = arg != "off";
					var options = HarvestTool.Instance.options;
					var saved = new ToolParameterMenu.ToggleState[options.Length];
					for (int i = 0; i < options.Length; i++)
					{
						saved[i] = options[i].state;
						bool active = options[i].name == HarvestCommandHandler.HarvestWhenReady ? on : options[i].name == HarvestCommandHandler.DoNotHarvest && !on;
						options[i].state = active ? ToolParameterMenu.ToggleState.On : ToolParameterMenu.ToggleState.Off;
					}
					try
					{
						HarvestTool.Instance.OnDragTool(cell, 0);
					}
					finally
					{
						for (int i = 0; i < options.Length; i++)
							options[i].state = saved[i];
					}
					return $"harvest {cell} -> {(on ? "when ready" : "do not harvest")}";
				}
				case "menudecon":
				{
					var deconstructable = building != null ? building.GetComponent<Deconstructable>() : null;
					if (deconstructable == null)
						return "no deconstructable building at cell";
					deconstructable.QueueDeconstruction(userTriggered: true);
					return $"menu deconstruct {building.name} marked={deconstructable.IsMarkedForDeconstruction()}";
				}
				case "menucancel":
				{
					if (building == null)
						return "no building at cell";
					if (building.GetComponent<Constructable>() != null)
					{
						building.Trigger((int)GameHashes.Cancel);
						return $"menu cancel construction {building.name}";
					}
					var deconstructable = building.GetComponent<Deconstructable>();
					if (deconstructable == null || !deconstructable.IsMarkedForDeconstruction())
						return "nothing to cancel at cell";
					deconstructable.CancelDeconstruction();
					return $"menu cancel deconstruction {building.name}";
				}
				default:
					return $"unknown tool {a[2]}";
			}
		}

		private static int ParseCell(string s)
		{
			if (s.Contains(","))
			{
				var xy = s.Split(',');
				return Grid.XYToCell(int.Parse(xy[0], CultureInfo.InvariantCulture), int.Parse(xy[1], CultureInfo.InvariantCulture));
			}
			return int.Parse(s, CultureInfo.InvariantCulture);
		}
	}
}
