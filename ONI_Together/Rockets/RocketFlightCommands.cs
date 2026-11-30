using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ONI_Together.Networking;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>TestHarness "rocketfly" (slice 2: flight, fog, POIs, cargo, crew) and the slice-2 fields of "rockets".</summary>
	internal static class RocketFlightCommands
	{
		private const string Usage = "usage: rocketfly [list [NAME]] | fuel C | cargo C ITEM KG | dest C Q R|world:W | pad C PAD|world:W | launch C [force] | cancel C | repeat C on|off"
			+ " | board C request|release | crew C DUPE|all in|out | ff C [HEXES] | reveal W1 W2 | dupes [WORLD] | worlds   (C = craft NetId or first)";

		public static string Fly(string[] a, System.Func<string, object, string> writeJson)
		{
			if (ClusterManager.Instance == null || ClusterGrid.Instance == null)
				return "not in a game";
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "list";
			if (sub == "list")
				return List(a.Length > 2 ? a[2] : null, writeJson);
			if (sub == "dupes")
				return Dupes(a.Length > 2 ? ParseInt(a[2], -1) : -1);
			if (sub == "worlds")
				return Worlds();
			if (sub == "reveal")
				return MultiplayerSession.IsClient ? "host only" : (a.Length < 4 ? Usage : RevealCorridor(a[2], a[3]));
			if (a.Length < 3)
				return Usage;
			var craft = ResolveCraft(a[2]);
			if (craft == null || craft.ModuleInterface == null)
				return $"no craft '{a[2]}'";
			int netId = RocketAssemblySync.NetIdOf(craft.gameObject);
			var modules = craft.ModuleInterface;
			var selector = modules.GetClusterDestinationSelector();
			bool client = MultiplayerSession.IsClient;
			switch (sub)
			{
				case "fuel":
					return client ? "host only" : Fuel(craft);
				case "cargo":
					return client ? "host only" : (a.Length < 5 ? Usage : Cargo(craft, a[3], ParseFloat(a[4], 0f)));
				case "ff":
					return client ? "host only" : FastForward(craft, a.Length > 3 ? ParseInt(a[3], 64) : 64);
				case "dest":
				{
					if (a.Length < 4)
						return Usage;
					AxialI hex;
					if (a[3].StartsWith("world:"))
					{
						var world = ClusterManager.Instance.GetWorld(ParseInt(a[3].Substring(6), -1));
						if (world == null)
							return $"no world {a[3]}";
						hex = world.GetComponent<ClusterGridEntity>().Location;
					}
					else
					{
						if (a.Length < 5)
							return Usage;
						hex = new AxialI(ParseInt(a[4], 0), ParseInt(a[3], 0));
					}
					return Run(craft, () => selector.SetDestination(hex), new RocketFlightOp { Kind = FlightOpKind.SetDestination, Q = hex.Q, R = hex.R });
				}
				case "pad":
				{
					if (a.Length < 4)
						return Usage;
					var pad = ResolvePad(a[3]);
					if (pad == null)
						return $"no launch pad '{a[3]}'";
					return Run(craft, () => selector.SetDestinationPad(pad), new RocketFlightOp { Kind = FlightOpKind.SetDestinationPad, PadNetId = RocketAssemblySync.NetIdOf(pad.gameObject), PadCell = Grid.PosToCell(pad) });
				}
				case "launch":
				{
					bool force = a.Length > 3 && a[3] == "force";
					if (client && force)
					{
						RocketFlightOps.Request(FlightOpKind.Launch, craft, op => op.Flag = true);
						return $"requested Launch force of c{netId}";
					}
					return Run(craft, () => modules.TriggerLaunch(), new RocketFlightOp { Kind = FlightOpKind.Launch, Flag = force });
				}
				case "cancel":
					return Run(craft, () => modules.CancelLaunch(), new RocketFlightOp { Kind = FlightOpKind.CancelLaunch });
				case "repeat":
				{
					bool on = a.Length > 3 && a[3] == "on";
					return Run(craft, () => selector.Repeat = on, new RocketFlightOp { Kind = FlightOpKind.SetRepeat, Flag = on });
				}
				case "board":
				{
					int value = a.Length > 3 && a[3] == "release" ? 0 : 1;
					if (client)
					{
						RocketFlightOps.Request(FlightOpKind.RequestCrew, craft, op => op.Value = value);
						return $"requested RequestCrew {value} of c{netId}";
					}
					return Run(craft, null, new RocketFlightOp { Kind = FlightOpKind.RequestCrew, Value = value });
				}
				case "crew":
					return a.Length < 5 ? Usage : Crew(craft, a[3], a[4] == "in");
				default:
					return Usage;
			}
		}

		/// <summary>Client: the game's own call (the redirect prefixes make it a request). Host: what serving a request runs.</summary>
		private static string Run(Clustercraft craft, System.Action clientCall, RocketFlightOp op)
		{
			int netId = RocketAssemblySync.NetIdOf(craft.gameObject);
			if (MultiplayerSession.IsClient)
			{
				int before = RocketFlightOps.RequestsSent;
				clientCall?.Invoke();
				return RocketFlightOps.RequestsSent > before ? $"requested {op.Kind} of c{netId} (see rocketfly)" : $"{op.Kind}: no request was sent";
			}
			op.CraftNetId = netId;
			string reason = RocketFlightOps.Execute(op, craft);
			RocketFlightSync.SendSoon(craft);
			return reason == null ? $"done {op.Describe()} -> {RocketFlightSync.StateOf(craft).Describe()}" : $"refused {op.Kind}: {reason}";
		}

		private static string Crew(Clustercraft craft, string who, bool allowed)
		{
			var passenger = craft.ModuleInterface.GetPassengerModule();
			var group = passenger != null ? passenger.GetComponent<AssignmentGroupController>() : null;
			if (group == null)
				return "no passenger module";
			var targets = new List<MinionIdentity>();
			if (who == "all")
			{
				int home = passenger.GetMyWorldId();
				targets.AddRange(global::Components.LiveMinionIdentities.Items.Where(m => m != null && m.GetMyWorldId() == home));
			}
			else if (NetworkIdentityRegistry.TryGetGameObject(ParseInt(who, 0), out var go) && go != null && go.GetComponent<MinionIdentity>() != null)
				targets.Add(go.GetComponent<MinionIdentity>());
			if (targets.Count == 0)
				return $"no duplicant '{who}'";
			int done = 0;
			foreach (var minion in targets)
			{
				var proxy = minion.assignableProxy != null ? minion.assignableProxy.Get() : null;
				if (proxy == null)
					continue;
				if (MultiplayerSession.IsClient)
					group.SetMember(proxy, allowed); // becomes a request
				else
				{
					var op = new RocketFlightOp { Kind = FlightOpKind.SetCrewMember, CraftNetId = RocketAssemblySync.NetIdOf(craft.gameObject), Value = RocketAssemblySync.NetIdOf(minion.gameObject), Flag = allowed };
					if (RocketFlightOps.Execute(op, craft) != null)
						continue;
				}
				done++;
			}
			RocketFlightSync.SendSoon(craft);
			return $"{(MultiplayerSession.IsClient ? "requested" : "done")} crew {(allowed ? "in" : "out")} x{done}: {string.Join(",", targets.Select(m => RocketAssemblySync.NetIdOf(m.gameObject)))}";
		}

		/// <summary>Host / offline: every fuel and oxidizer tank of the craft full (the game's own debug fill).</summary>
		private static string Fuel(Clustercraft craft)
		{
			var notes = new List<string>();
			foreach (var module in Modules(craft))
			{
				try
				{
					var fuel = module.GetComponent<IFuelTank>();
					if (fuel != null)
					{
						fuel.DEBUG_FillTank();
						notes.Add($"{module.PrefabID().Name}:fuel");
					}
					var oxidizer = module.GetComponent<OxidizerTank>();
					if (oxidizer != null)
					{
						if (oxidizer.GetComponent<FlatTagFilterable>() != null)
							oxidizer.DEBUG_FillTank(SimHashes.OxyRock);
						else
							oxidizer.storage.AddLiquid(SimHashes.LiquidOxygen, oxidizer.targetFillMass - oxidizer.storage.MassStored(), 75f, byte.MaxValue, 0);
						notes.Add($"{module.PrefabID().Name}:oxidizer={oxidizer.storage.MassStored():0.#}");
					}
				}
				catch (System.Exception ex)
				{
					notes.Add($"{module.PrefabID().Name}:error={ex.GetType().Name}");
				}
			}
			return notes.Count > 0 ? "fueled " + string.Join(" ", notes) + " -> " + CargoOf(craft) : "no fuel or oxidizer tank";
		}

		/// <summary>Host / offline: ITEM (element or prefab) into the first cargo bay that holds it.</summary>
		private static string Cargo(Clustercraft craft, string item, float kg)
		{
			if (kg <= 0f)
				return "mass must be > 0";
			var element = ElementLoader.FindElementByName(item);
			foreach (var bay in craft.GetAllCargoBays())
			{
				if (bay == null || bay.storage == null)
					continue;
				var storage = bay.storage;
				if (element != null)
				{
					var wanted = element.IsSolid ? CargoBay.CargoType.Solids : element.IsLiquid ? CargoBay.CargoType.Liquids : CargoBay.CargoType.Gasses;
					if (bay.storageType != wanted)
						continue;
					if (element.IsSolid)
						storage.Store(element.substance.SpawnResource(bay.transform.GetPosition(), kg, element.defaultValues.temperature, byte.MaxValue, 0));
					else if (element.IsLiquid)
						storage.AddLiquid(element.id, kg, element.defaultValues.temperature, byte.MaxValue, 0);
					else
						storage.AddGasChunk(element.id, kg, element.defaultValues.temperature, byte.MaxValue, 0, false);
				}
				else
				{
					var prefab = Assets.TryGetPrefab(new Tag(item));
					if (prefab == null || bay.storageType != CargoBay.CargoType.Solids)
						continue;
					var go = GameUtil.KInstantiate(prefab, bay.transform.GetPosition(), Grid.SceneLayer.Ore);
					go.SetActive(true);
					storage.Store(go);
				}
				return $"stored {item} {kg:0.#} kg in {bay.PrefabID().Name}#{RocketAssemblySync.NetIdOf(bay.gameObject)} -> {CargoOf(craft)}";
			}
			return $"no cargo bay takes {item}";
		}

		/// <summary>Host / offline: the flight hex by hex with ClusterTraveler.AdvancePathOneStep and the craft's fuel burn.</summary>
		private static string FastForward(Clustercraft craft, int hexes)
		{
			var traveler = craft.GetComponent<ClusterTraveler>();
			if (traveler == null)
				return "no traveler";
			if (craft.Status != Clustercraft.CraftStatus.InFlight)
				return $"not in flight ({craft.Status})";
			int steps = 0;
			string stop = "arrived";
			while (steps < hexes)
			{
				if (!traveler.IsTraveling() || craft.Status != Clustercraft.CraftStatus.InFlight)
					break;
				var path = traveler.CurrentPath;
				if (path == null || path.Count == 0)
				{
					stop = "no path";
					break;
				}
				if (!traveler.AdvancePathOneStep())
				{
					stop = "the next hex refused the craft (no landing pad?)";
					break;
				}
				traveler.onTravelCB?.Invoke();
				steps++;
			}
			if (steps >= hexes)
				stop = "step limit";
			traveler.m_movePotential = 0f;
			RocketFlightSync.SendSoon(craft);
			return $"ff steps={steps} stop={stop} -> {RocketFlightSync.StateOf(craft).Describe()}";
		}

		private static string List(string name, System.Func<string, object, string> writeJson)
		{
			var crafts = new List<object>();
			var line = new StringBuilder();
			foreach (var craft in global::Components.Clustercrafts.Items.Where(c => c != null).OrderBy(c => RocketAssemblySync.NetIdOf(c.gameObject)))
			{
				var entry = new Dictionary<string, object> { ["netId"] = RocketAssemblySync.NetIdOf(craft.gameObject) };
				AddCraftFields(entry, craft);
				crafts.Add(entry);
				line.Append(" | ").Append(entry["flight"]);
				if (entry.TryGetValue("hostFlight", out var host))
					line.Append(" host: ").Append(host);
				line.Append(" cargo=").Append(entry["cargo"]);
			}
			string summary = $"{SpaceStateSync.FogSummary(out _, out _)} space={SpaceStateSync.SpaceSnapshot().Fingerprint():x}{line} | {RocketFlightSync.Describe()} | {RocketFlightOps.Describe()} | {SpaceStateSync.Describe()} {RocketSyncSwitch.Describe()}";
			if (string.IsNullOrEmpty(name))
				return summary;
			var top = new Dictionary<string, object> { ["host"] = MultiplayerSession.IsHost, ["crafts"] = crafts };
			AddTopFields(top);
			return writeJson("rocketfly_" + name, top) + " " + summary;
		}

		/// <summary>The slice-2 fields of one craft in "rockets" / "rocketfly" JSON.</summary>
		internal static void AddCraftFields(Dictionary<string, object> entry, Clustercraft craft)
		{
			var state = RocketFlightSync.StateOf(craft);
			entry["flight"] = state.Describe();
			entry["flightKey"] = $"{CraftFlightState.StatusName(state.Status)}@{state.Q},{state.R}>{state.DestQ},{state.DestR} pad={state.PadNetId} crewReq={state.CrewRequest} crew={string.Join("+", state.Crew)} pads={string.Join("+", state.Pads.Select(p => p.WorldId + ":" + p.PadNetId))} rt={(state.Repeat ? 1 : 0)}";
			entry["progress"] = state.MovePotential;
			entry["cargo"] = CargoOf(craft);
			var host = MultiplayerSession.IsClient ? RocketFlightSync.HostStateOf(state.NetId) : null;
			if (host != null)
				entry["hostFlight"] = host.Describe();
		}

		internal static void AddTopFields(Dictionary<string, object> top)
		{
			top["fog"] = SpaceStateSync.FogSummary(out int revealed, out long digest);
			top["fogRevealed"] = revealed;
			top["fogDigest"] = digest.ToString("x");
			var space = SpaceStateSync.SpaceSnapshot();
			top["space"] = space.Fingerprint().ToString("x");
			top["pois"] = space.Pois.Select(p => $"{p.Kind}@{p.Q},{p.R}={p.Value.ToString("0.###", CultureInfo.InvariantCulture)}/{p.Harvests}/{p.Artifact}").ToList();
			top["hexInventories"] = space.Inventories.Select(i => $"{i.Q},{i.R}:" + string.Join(",", i.Items.Select(x => $"{x.Id}={x.Mass.ToString("0.#", CultureInfo.InvariantCulture)}"))).ToList();
			top["flightCounters"] = $"{RocketFlightSync.Describe()} | {RocketFlightOps.Describe()} | {SpaceStateSync.Describe()}";
			top["rocketSync"] = RocketSyncSwitch.On;
		}

		/// <summary>"Prefab#NetId:Tag=kg,Tag=kg;..." for every module with a storage (cargo bays, fuel and oxidizer tanks).</summary>
		internal static string CargoOf(Clustercraft craft)
		{
			var parts = new List<string>();
			foreach (var module in Modules(craft).OrderBy(m => RocketAssemblySync.NetIdOf(m.gameObject)))
			{
				var storages = module.GetComponents<Storage>();
				if (storages == null || storages.Length == 0)
					continue;
				var items = new SortedDictionary<string, float>(System.StringComparer.Ordinal);
				foreach (var storage in storages)
					foreach (var item in storage.items)
					{
						if (item == null)
							continue;
						var element = item.GetComponent<PrimaryElement>();
						string tag = item.PrefabID().Name;
						items.TryGetValue(tag, out float mass);
						items[tag] = mass + (element != null ? element.Mass : 0f);
					}
				parts.Add($"{module.PrefabID().Name}#{RocketAssemblySync.NetIdOf(module.gameObject)}:" + string.Join(",", items.Select(e => e.Key + "=" + e.Value.ToString("0.0", CultureInfo.InvariantCulture))));
			}
			return string.Join(";", parts);
		}

		private static string Dupes(int world)
		{
			var lines = new List<string>();
			foreach (var minion in global::Components.LiveMinionIdentities.Items.Where(m => m != null).OrderBy(m => RocketAssemblySync.NetIdOf(m.gameObject)))
			{
				int id = minion.GetMyWorldId();
				if (world >= 0 && id != world)
					continue;
				int cell = Grid.PosToCell(minion);
				lines.Add($"{RocketAssemblySync.NetIdOf(minion.gameObject)}:{minion.GetProperName()}@w{id}/{cell}");
			}
			return $"dupes={lines.Count} " + string.Join(" ", lines);
		}

		private static string RevealCorridor(string tokenA, string tokenB)
		{
			var fog = SaveGame.Instance != null ? SaveGame.Instance.GetSMI<ClusterFogOfWarManager.Instance>() : null;
			if (fog == null)
				return "no ClusterFogOfWarManager";
			int idA = ParseInt(tokenA.StartsWith("world:") ? tokenA.Substring(6) : tokenA, -1);
			int idB = ParseInt(tokenB.StartsWith("world:") ? tokenB.Substring(6) : tokenB, -1);
			var worldA = ClusterManager.Instance.GetWorld(idA);
			var worldB = ClusterManager.Instance.GetWorld(idB);
			var entA = worldA != null ? worldA.GetComponent<ClusterGridEntity>() : null;
			var entB = worldB != null ? worldB.GetComponent<ClusterGridEntity>() : null;
			if (entA == null || entB == null)
				return $"unknown worlds {tokenA} / {tokenB}";
			AxialI a = entA.Location;
			AxialI b = entB.Location;
			int dq = b.Q - a.Q;
			int dr = b.R - a.R;
			int steps = System.Math.Max(1, System.Math.Max(System.Math.Abs(dq), System.Math.Max(System.Math.Abs(dr), System.Math.Abs(dq + dr))));
			int calls = 0;
			for (int i = 0; i <= steps; i++)
			{
				float t = i / (float)steps;
				int q = Mathf.RoundToInt(a.Q + dq * t);
				int r = Mathf.RoundToInt(a.R + dr * t);
				var hex = new AxialI(r, q);
				if (ClusterGrid.Instance.IsValidCell(hex))
				{
					fog.RevealLocation(hex, radius: 1, peekRadius: 2);
					calls++;
				}
			}
			return $"revealed w{idA}@{a.Q},{a.R}->w{idB}@{b.Q},{b.R} steps={steps} calls={calls} {SpaceStateSync.FogSummary(out _, out _)}";
		}

		private static string Worlds()
		{
			var lines = new List<string>();
			foreach (var world in ClusterManager.Instance.WorldContainers.Where(w => w != null).OrderBy(w => w.id))
			{
				var entity = world.GetComponent<ClusterGridEntity>();
				string hex = entity != null ? $"{entity.Location.Q},{entity.Location.R}" : "-";
				var pads = global::Components.LaunchPads.Items.Where(p => p != null && p.GetMyWorldId() == world.id)
					.Select(p => $"{RocketAssemblySync.NetIdOf(p.gameObject)}@{Grid.PosToCell(p)}");
				lines.Add($"w{world.id}:{world.worldName}@{hex}{(world.IsDiscovered ? "+" : "-")}{(world.IsModuleInterior ? "i" : string.Empty)}[{string.Join(",", pads)}]");
			}
			return string.Join(" ", lines);
		}

		private static IEnumerable<RocketModuleCluster> Modules(Clustercraft craft) =>
			craft.ModuleInterface.ClusterModules.Select(r => r != null ? r.Get() : null).Where(m => m != null);

		private static Clustercraft ResolveCraft(string token)
		{
			var crafts = global::Components.Clustercrafts.Items.Where(c => c != null).OrderBy(c => RocketAssemblySync.NetIdOf(c.gameObject)).ToList();
			if (token == "first")
				return crafts.FirstOrDefault();
			int netId = ParseInt(token, 0);
			return crafts.FirstOrDefault(c => RocketAssemblySync.NetIdOf(c.gameObject) == netId);
		}

		private static LaunchPad ResolvePad(string token)
		{
			if (token.StartsWith("world:"))
			{
				int world = ParseInt(token.Substring(6), -1);
				return global::Components.LaunchPads.Items.Where(p => p != null && p.GetMyWorldId() == world && !p.HasRocket()).OrderBy(p => Grid.PosToCell(p)).FirstOrDefault();
			}
			if (token.StartsWith("cell:"))
				return RocketFlightSync.ResolvePad(0, ParseInt(token.Substring(5), -1));
			return RocketFlightSync.ResolvePad(ParseInt(token, 0), -1);
		}

		private static int ParseInt(string text, int fallback) =>
			int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : fallback;

		private static float ParseFloat(string text, float fallback) =>
			float.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out float value) ? value : fallback;
	}
}
