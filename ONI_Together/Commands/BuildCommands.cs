using System.Collections.Generic;
using System.IO;
using System.Linq;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Tools.Build;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>What is needed to place one construction site: building, rotation, materials, facade, priority.</summary>
	internal sealed class SiteOrder
	{
		public string PrefabId = string.Empty;
		public Orientation Orientation;
		public List<string> Materials = new List<string>();
		public string Facade = "DEFAULT_FACADE";
		public PrioritySetting Priority = new PrioritySetting(PriorityScreen.PriorityClass.basic, 5);
		public bool Instant;

		public void Write(BinaryWriter writer)
		{
			writer.Write(PrefabId ?? string.Empty);
			writer.Write((int)Orientation);
			ToolScopes.WriteStrings(writer, Materials);
			writer.Write(string.IsNullOrEmpty(Facade) ? "DEFAULT_FACADE" : Facade);
			ToolScopes.WritePriority(writer, Priority);
			writer.Write(Instant);
		}

		public static SiteOrder Read(BinaryReader reader)
		{
			return new SiteOrder
			{
				PrefabId = reader.ReadString(),
				Orientation = (Orientation)reader.ReadInt32(),
				Materials = ToolScopes.ReadStrings(reader),
				Facade = reader.ReadString(),
				Priority = ToolScopes.ReadPriority(reader),
				Instant = reader.ReadBoolean(),
			};
		}

		public byte[] ToBytes() => Blob.Of(Write);

		public static SiteOrder FromBytes(byte[] data)
		{
			using var reader = new BinaryReader(new MemoryStream(data ?? System.Array.Empty<byte>()));
			return Read(reader);
		}

		public List<Tag> Tags() => Materials.Select(t => TagManager.Create(t)).ToList();

		/// <summary>The order of an existing construction site (to recreate it elsewhere).</summary>
		public static SiteOrder Of(Constructable site)
		{
			var building = site.GetComponent<Building>();
			var rotatable = site.GetComponent<Rotatable>();
			var prioritizable = site.GetComponent<Prioritizable>();
			string facade = site.GetComponent<BuildingFacade>()?.CurrentFacade;
			return new SiteOrder
			{
				PrefabId = building != null && building.Def != null ? building.Def.PrefabID : string.Empty,
				Orientation = rotatable != null ? rotatable.GetOrientation() : Orientation.Neutral,
				Materials = site.SelectedElementsTags?.Where(t => t.IsValid).Select(t => t.ToString()).ToList() ?? new List<string>(),
				Facade = string.IsNullOrEmpty(facade) ? "DEFAULT_FACADE" : facade,
				Priority = prioritizable != null ? prioritizable.GetMasterPriority() : new PrioritySetting(PriorityScreen.PriorityClass.basic, 5),
			};
		}
	}

	/// <summary>
	/// Places construction sites the way the build tool does, without the tool. Unlike BuildPacket (which passes the
	/// 5-argument BuildingDef.TryPlace, i.e. restrictToActiveWorld) it never refuses a cell because the local player is
	/// looking at another asteroid, it applies the facade, and it destroys the preview object it validated with.
	/// </summary>
	internal static class SitePlacer
	{
		private static readonly Dictionary<(int Cell, string Prefab), GameObject> _placedThisFrame = new Dictionary<(int Cell, string Prefab), GameObject>();
		private static int _placedFrame = -1;

		private static readonly System.Reflection.FieldInfo BuildingRotatableField =
			HarmonyLib.AccessTools.Field(typeof(Building), "rotatable");
		private static readonly System.Reflection.FieldInfo RotatableOrientationField =
			HarmonyLib.AccessTools.Field(typeof(Rotatable), "orientation");

		private static readonly Orientation[] BridgeOrientations =
		{
			Orientation.Neutral,
			Orientation.R90,
			Orientation.R180,
			Orientation.R270,
			Orientation.FlipH,
			Orientation.FlipV,
		};

		/// <summary>
		/// BuildingPreview prefabs are instantiated inactive (Awake has not wired [MyCmpGet] Building.rotatable yet).
		/// Wire rotatable and set its orientation before IsValidPlaceLocation/TryPlace so bridge validators
		/// (IsValidWireBridgeLocation / IsValidHighWattBridgeLocation) read the true rotated link cells instead of Neutral.
		/// </summary>
		internal static void PreparePreview(GameObject preview, Orientation orientation)
		{
			if (preview == null)
				return;
			var rot = preview.GetComponent<Rotatable>();
			if (rot == null)
				return;
			var building = preview.GetComponent<Building>();
			if (building != null && BuildingRotatableField != null)
				BuildingRotatableField.SetValue(building, rot);
			if (preview.GetComponent<KBatchedAnimController>() != null)
				rot.SetOrientation(orientation);
			else if (RotatableOrientationField != null)
				RotatableOrientationField.SetValue(rot, orientation);
		}

		public static GameObject Place(BuildingDef def, int cell, SiteOrder order, out CommandReason reason, out string text)
		{
			reason = CommandReason.None;
			text = null;
			if (_placedFrame != Time.frameCount)
			{
				_placedThisFrame.Clear();
				_placedFrame = Time.frameCount;
			}
			// A rotatable site claims its grid cells only in OnSpawn (next frame): the same placement twice in one frame
			// would pass the location checks again and leave a second site.
			if (!order.Instant && _placedThisFrame.TryGetValue((cell, def.PrefabID), out var earlier) && earlier != null)
				return earlier;
			var elements = order.Tags();
			if (elements.Count == 0)
				elements.AddRange(def.DefaultElements());
			Vector3 pos = Grid.CellToPosCBC(cell, Grid.SceneLayer.Building);
			using (ToolScopes.ActiveWorldOf(cell))
			{
				GameObject preview = Util.KInstantiate(def.BuildingPreview, pos);
				PreparePreview(preview, order.Orientation);
				try
				{
					GameObject placed = order.Instant
						? BuildNow(def, cell, pos, order.Orientation, elements, order.Facade, preview)
						: def.TryPlace(preview, pos, order.Orientation, elements, order.Facade, false);
					if (placed == null && def.ReplacementLayer != ObjectLayer.NumLayers)
						placed = Replace(def, cell, pos, order, elements, preview);
					if (placed == null)
					{
						bool blocked = !def.IsValidPlaceLocation(preview, cell, order.Orientation, false, out string fail);
						reason = blocked ? CommandReason.InvalidLocation : CommandReason.HostState;
						text = blocked ? fail : "already there";
					}
					else if (!order.Instant)
					{
						placed.GetComponent<Prioritizable>()?.SetMasterPriority(order.Priority);
						_placedThisFrame[(cell, def.PrefabID)] = placed;
					}
					return placed;
				}
				finally
				{
					if (preview != null)
						Object.Destroy(preview);
				}
			}
		}

		private static GameObject BuildNow(BuildingDef def, int cell, Vector3 pos, Orientation orientation, List<Tag> elements, string facade, GameObject preview)
		{
			using var mirrorScope = ONI_Together.Networking.Synchronization.ClientSimWriteFilter.Enter(Shared.Sync.MirrorWriteScope.HostCells); // Slice 4a: the backwall dig of a placed build
			if (!def.IsValidBuildLocation(preview, pos, orientation) || !def.IsValidPlaceLocation(preview, pos, orientation, out _))
				return null;
			if (def.ObjectLayer == ObjectLayer.Building)
			{
				def.RunOnArea(cell, orientation, offsetCell =>
				{
					if (Uprootable.CanUproot(Grid.Objects[offsetCell, (int)def.ObjectLayer], out var uprootable))
						uprootable.CompleteWork(null);
				});
			}
			else if (def.ObjectLayer == ObjectLayer.Backwall)
			{
				def.RunOnArea(cell, orientation, offsetCell =>
				{
					if (BackwallManager.HasBackwall(offsetCell))
						SimMessages.Dig(offsetCell, -1, skipEvent: true, backwall: true);
				});
			}
			float temperature = Mathf.Min(def.Temperature, ElementLoader.GetMinMeltingPointAmongElements(elements) - 10f);
			return def.Build(cell, orientation, null, elements, temperature, facade, playsound: false, GameClock.Instance.GetTime());
		}

		private static GameObject Replace(BuildingDef def, int cell, Vector3 pos, SiteOrder order, List<Tag> elements, GameObject preview)
		{
			GameObject candidate = def.GetReplacementCandidate(cell);
			if (candidate == null || def.IsReplacementLayerOccupied(cell))
				return null;
			var complete = candidate.GetComponent<BuildingComplete>();
			if (complete == null || !complete.Def.Replaceable || !def.CanReplace(candidate))
				return null;
			Tag tag = candidate.GetComponent<PrimaryElement>().Element.tag;
			if (tag.GetHash() == (int)SimHashes.StableSnow)
				tag = SimHashes.Snow.CreateTag();
			string existingFacade = candidate.TryGetComponent<BuildingFacade>(out var bf) && !string.IsNullOrEmpty(bf.CurrentFacade)
				? bf.CurrentFacade
				: "DEFAULT_FACADE";
			string targetFacade = string.IsNullOrEmpty(order.Facade) ? "DEFAULT_FACADE" : order.Facade;
			if (complete.Def == def && elements[0] == tag && string.Equals(existingFacade, targetFacade, System.StringComparison.Ordinal))
				return null;
			if (order.Instant)
			{
				if (!def.IsValidBuildLocation(preview, pos, order.Orientation, replace_tile: true)
					|| !def.IsValidPlaceLocation(preview, pos, order.Orientation, replace_tile: true, out _))
					return null;
				DestroyReplacementCandidates(def, cell, order.Orientation, candidate);
				float temperature = Mathf.Min(def.Temperature, ElementLoader.GetMinMeltingPointAmongElements(elements) - 10f);
				return def.Build(cell, order.Orientation, null, elements, temperature, targetFacade, playsound: false, GameClock.Instance.GetTime());
			}
			GameObject site = def.TryReplaceTile(preview, pos, order.Orientation, elements, targetFacade);
			if (site != null)
				Grid.Objects[cell, (int)def.ReplacementLayer] = site;
			return site;
		}

		/// <summary>
		/// Cleans up existing tile(s) and their SimCellOccupier before an instant replacement build,
		/// mirroring U60 BuildTool.InstantBuildReplace without leaking duplicate tiles or wiping
		/// the replacement tile's Grid.Foundation / Grid.Objects entries on end-of-frame destroy.
		/// </summary>
		internal static void DestroyReplacementCandidates(BuildingDef def, int cell, Orientation orientation, GameObject primaryCandidate)
		{
			if (def != null && def.PlacementOffsets != null && def.PlacementOffsets.Length > 1)
			{
				def.RunOnArea(cell, orientation, offsetCell =>
				{
					if (offsetCell == cell)
						return;
					var neighbor = def.GetReplacementCandidate(offsetCell);
					if (neighbor != null && neighbor != primaryCandidate)
						DestroySingleReplacementCandidate(neighbor, def);
				});
			}

			if (primaryCandidate != null)
				DestroySingleReplacementCandidate(primaryCandidate, def);
		}

		private static void DestroySingleReplacementCandidate(GameObject candidate, BuildingDef replacementDef)
		{
			if (candidate == null)
				return;

			var complete = candidate.GetComponent<BuildingComplete>();
			if (complete != null && replacementDef != null)
			{
				// Marks WasReplaced() true so BuildingComplete.OnCleanUp skips clearing Grid.Foundation/ObjectLayer
				// for the replacement tile that is synchronously built right after this call.
				complete.replacingTileLayer = replacementDef.TileLayer != ObjectLayer.NumLayers
					? replacementDef.TileLayer
					: replacementDef.ObjectLayer;
			}

			var sco = candidate.GetComponent<SimCellOccupier>();
			if (sco != null)
				sco.DestroySelf(null);

			Object.Destroy(candidate);
		}

		/// <summary>
		/// 0 nothing of this building, 1 its construction site, 2 the finished building, on its layers in the cell. A
		/// replacement site (a tile replacing a tile of the same building in another material) counts before the tile
		/// it replaces, so a refused replacement is told apart from the tile that was already there.
		/// </summary>
		public static byte State(BuildingDef def, int cell, ObjectLayer layer, out GameObject found)
			=> State(def, cell, layer, null, out found);

		public static byte State(BuildingDef def, int cell, ObjectLayer layer, Orientation? orientation, out GameObject found)
		{
			found = null;
			if (def == null || !Grid.IsValidCell(cell))
				return 0;
			if (def.ReplacementLayer != ObjectLayer.NumLayers)
			{
				var replacement = Grid.Objects[cell, (int)def.ReplacementLayer];
				if (IsOf(replacement, def) && replacement.GetComponent<Constructable>() != null)
				{
					found = replacement;
					return 1;
				}
			}
			var go = Grid.Objects[cell, (int)layer];
			if (IsOf(go, def))
			{
				found = go;
				return (byte)(go.GetComponent<Constructable>() != null ? 1 : 2);
			}
			if (IsBridgeRule(def.BuildLocationRule))
			{
				var bridge = FindBridgeAtCell(def, cell, layer, orientation);
				if (bridge != null)
				{
					found = bridge;
					return (byte)(bridge.GetComponent<Constructable>() != null ? 1 : 2);
				}
			}
			return 0;
		}

		/// <summary>Core byte 0 is 1 for a construction site, 2 for a finished building (<see cref="Shared.Sync.BuildLinkRules"/>).</summary>
		internal static bool CanLinkKind(GameObject local, byte[] hostState)
		{
			if (local == null || hostState == null || hostState.Length == 0)
				return true;
			return Shared.Sync.BuildLinkRules.KindMatches(hostState[0], local.GetComponent<Constructable>() != null);
		}

		internal static bool IsBridgeRule(BuildLocationRule rule) =>
			rule == BuildLocationRule.WireBridge
			|| rule == BuildLocationRule.HighWattBridgeTile
			|| rule == BuildLocationRule.Conduit
			|| rule == BuildLocationRule.LogicBridge;

		private static GameObject FindBridgeAtCell(BuildingDef def, int cell, ObjectLayer layer, Orientation? orientation)
		{
			if (orientation.HasValue)
			{
				var hit = ProbeBridgeOrientation(def, cell, layer, orientation.Value);
				if (hit != null)
					return hit;
			}
			for (int i = 0; i < BridgeOrientations.Length; i++)
			{
				var cand = BridgeOrientations[i];
				if (orientation.HasValue && cand == orientation.Value)
					continue;
				var hit = ProbeBridgeOrientation(def, cell, layer, cand);
				if (hit != null)
					return hit;
			}
			return null;
		}

		private static GameObject ProbeBridgeOrientation(BuildingDef def, int cell, ObjectLayer layer, Orientation orientation)
		{
			var rule = def.BuildLocationRule;
			if (rule == BuildLocationRule.WireBridge || rule == BuildLocationRule.HighWattBridgeTile)
			{
				var link = def.BuildingComplete != null ? def.BuildingComplete.GetComponent<UtilityNetworkLink>() : null;
				if (link != null)
				{
					link.GetCells(cell, orientation, out int c1, out int c2);
					var hit = MatchBridge(c1, ObjectLayer.WireConnectors, def, cell)
						?? MatchBridge(c2, ObjectLayer.WireConnectors, def, cell);
					if (hit != null)
						return hit;
				}
			}
			if (rule == BuildLocationRule.Conduit)
			{
				if (def.InputConduitType != ConduitType.None)
				{
					int cIn = Grid.OffsetCell(cell, Rotatable.GetRotatedCellOffset(def.UtilityInputOffset, orientation));
					var hit = MatchBridge(cIn, Grid.GetObjectLayerForConduitType(def.InputConduitType), def, cell);
					if (hit != null)
						return hit;
				}
				if (def.OutputConduitType != ConduitType.None)
				{
					int cOut = Grid.OffsetCell(cell, Rotatable.GetRotatedCellOffset(def.UtilityOutputOffset, orientation));
					var hit = MatchBridge(cOut, Grid.GetObjectLayerForConduitType(def.OutputConduitType), def, cell);
					if (hit != null)
						return hit;
				}
			}
			if (rule == BuildLocationRule.LogicBridge)
			{
				var ports = def.BuildingComplete != null ? def.BuildingComplete.GetComponent<LogicPorts>() : null;
				if (ports?.inputPortInfo != null)
				{
					for (int i = 0; i < ports.inputPortInfo.Length; i++)
					{
						int cPort = Grid.OffsetCell(cell, Rotatable.GetRotatedCellOffset(ports.inputPortInfo[i].cellOffset, orientation));
						var hit = MatchBridge(cPort, layer, def, cell);
						if (hit != null)
							return hit;
					}
				}
				if (ports?.outputPortInfo != null)
				{
					for (int i = 0; i < ports.outputPortInfo.Length; i++)
					{
						int cPort = Grid.OffsetCell(cell, Rotatable.GetRotatedCellOffset(ports.outputPortInfo[i].cellOffset, orientation));
						var hit = MatchBridge(cPort, layer, def, cell);
						if (hit != null)
							return hit;
					}
				}
			}
			return null;
		}

		private static GameObject MatchBridge(int probeCell, ObjectLayer probeLayer, BuildingDef def, int expectedOriginCell)
		{
			if (!Grid.IsValidCell(probeCell))
				return null;
			var go = Grid.Objects[probeCell, (int)probeLayer];
			if (IsOf(go, def) && Grid.PosToCell(go) == expectedOriginCell)
				return go;
			return null;
		}

		private static bool IsOf(GameObject go, BuildingDef def)
		{
			if (go == null)
				return false;
			var building = go.GetComponent<Building>();
			return building != null && building.Def == def;
		}

		/// <summary>Removes a construction site the way the cancel tool does (its materials drop, ports and visualizers go).</summary>
		public static void CancelSite(GameObject site)
		{
			if (site != null && site.GetComponent<Constructable>() != null)
				site.Trigger((int)GameHashes.Cancel);
		}
	}

	/// <summary>
	/// Build (BuildTool.TryBuild): entry data = <see cref="SiteOrder"/>, core = one byte (0 none, 1 construction site,
	/// 2 finished building of that building at the cell). The host links the client's site to its own by NetId.
	/// </summary>
	internal sealed class BuildCommandHandler : CellCommandHandler
	{
		public override PlayerCommandKind Kind => PlayerCommandKind.Build;

		public static byte[] Core(BuildingDef def, int cell, Orientation? orientation = null)
		{
			byte state = SitePlacer.State(def, cell, def.ObjectLayer, orientation, out var found);
			if (state != 2 || found == null)
				return new byte[] { state };

			// Include completed building's primary element & facade hash so same-prefab instant replacements
			// (e.g. Sandstone Tile -> Granite Tile or facade swap) produce a distinct Core and forward to 3rd clients.
			var pe = found.GetComponent<PrimaryElement>();
			int elemHash = pe != null && pe.Element != null
				? Shared.Helpers.DeterministicHash.Hash32(pe.Element.tag.Name ?? string.Empty)
				: 0;
			string facade = found.TryGetComponent<BuildingFacade>(out var bf) && !string.IsNullOrEmpty(bf.CurrentFacade)
				? bf.CurrentFacade
				: "DEFAULT_FACADE";
			int facadeHash = Shared.Helpers.DeterministicHash.Hash32(facade);
			return Blob.Of(w =>
			{
				w.Write(state);
				w.Write(elemHash);
				w.Write(facadeHash);
			});
		}

		private static bool TryOrder(byte[] data, out SiteOrder order, out BuildingDef def)
		{
			order = null;
			def = null;
			if (data == null || data.Length == 0)
				return false;
			order = SiteOrder.FromBytes(data);
			def = Assets.GetBuildingDef(order.PrefabId);
			return def != null;
		}

		protected override EntryApply Apply(int cell, byte[] header, byte[] data)
		{
			if (!TryOrder(data, out var order, out var def))
				return EntryApply.Refused(CommandReason.Malformed, "unknown building");
			var placed = SitePlacer.Place(def, cell, order, out var reason, out var text);
			if (placed == null)
			{
				SitePlacer.State(def, cell, def.ObjectLayer, order.Orientation, out var existing);
				return existing != null ? EntryApply.Ok(existing) : EntryApply.Refused(reason, text);
			}
			return EntryApply.Ok(placed);
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data)
		{
			return TryOrder(data, out var order, out var def) ? Core(def, cell, order.Orientation) : new byte[] { 0 };
		}

		protected override int ReadNetId(int cell, byte[] header, byte[] data) => CommandHost.NetIdOf(FindLocal(cell, header, data));

		protected override CellResult Classify(byte[] predicted, byte[] host)
		{
			byte p = predicted != null && predicted.Length > 0 ? predicted[0] : (byte)0;
			byte h = host != null && host.Length > 0 ? host[0] : (byte)0;
			return p != 0 && h == 0 ? CellResult.Rejected : CellResult.Diverged;
		}

		public override GameObject FindLocal(int cell, byte[] header, byte[] data)
		{
			if (!TryOrder(data, out var order, out var def))
				return null;
			SitePlacer.State(def, cell, def.ObjectLayer, order.Orientation, out var found);
			return found;
		}

		public override bool CanLink(GameObject local, byte[] hostState) => SitePlacer.CanLinkKind(local, hostState);

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			if (!TryOrder(data, out var order, out var def))
				return;
			byte want = state != null && state.Length > 0 ? state[0] : (byte)0;
			byte[] haveCore = Core(def, cell, order.Orientation);
			if (Blob.Equal(haveCore, state))
				return;
			byte have = SitePlacer.State(def, cell, def.ObjectLayer, order.Orientation, out var found);
			switch (want)
			{
				case 0:
					if (have == 1)
						SitePlacer.CancelSite(found);
					else if (found != null)
						found.DeleteObject(); // an instant build the host refused
					break;
				case 1:
					// have == 2: the host's site replaces the finished building (another material); place it here too.
					if (have == 0 || (have == 2 && def.ReplacementLayer != ObjectLayer.NumLayers))
					{
						order.Instant = false;
						SitePlacer.Place(def, cell, order, out _, out _);
					}
					break;
				case 2:
					if (have == 1)
						SitePlacer.CancelSite(found);
					if (order.Instant && (have != 2 || !Blob.Equal(haveCore, state)))
						SitePlacer.Place(def, cell, order, out _, out _);
					break;
			}
		}
	}

	/// <summary>
	/// Wires and pipes (BaseUtilityBuildTool.BuildPath): header = the UtilityBuildPacket of the path (building, facade,
	/// materials, priority), one entry per path cell in the player's order, the whole path in one command; core as for
	/// buildings on the building's tile layer. The host rebuilds the path from the entries (BuildingUtils' encoder used
	/// to return nothing for a single cell, so a one-cell wire never reached the host before) and replays it inside
	/// <see cref="ToolScopes.ActiveWorldOf"/>. Clients place the cells only the host has by replaying those cells as
	/// one path, so the segments connect.
	/// </summary>
	internal sealed class UtilityBuildCommandHandler : CellCommandHandler, IBatchConverge
	{
		public static long Unresolved;

		public override PlayerCommandKind Kind => PlayerCommandKind.UtilityBuild;

		public static byte[] Header(UtilityBuildPacket packet) => Blob.Of(packet.Serialize);

		public static byte[] Core(BuildingDef def, int cell)
		{
			byte state = SitePlacer.State(def, cell, def.TileLayer, out _);
			byte conn = ConnectionMask(def, cell);
			return new byte[] { state, conn };
		}

		private static IUtilityNetworkMgr NetworkMgrOf(BuildingDef def)
		{
			if (def?.BuildingComplete == null)
				return null;
			return def.BuildingComplete.GetComponent<IHaveUtilityNetworkMgr>()?.GetNetworkManager();
		}

		private static byte ConnectionMask(BuildingDef def, int cell)
		{
			if (!Grid.IsValidCell(cell))
				return 0;
			var mgr = NetworkMgrOf(def);
			return mgr != null ? (byte)mgr.GetConnections(cell, is_physical_building: false) : (byte)0;
		}

		private static UtilityBuildPacket Packet(byte[] header)
		{
			var packet = new UtilityBuildPacket();
			using var reader = new BinaryReader(new MemoryStream(header ?? System.Array.Empty<byte>()));
			packet.Deserialize(reader);
			return packet;
		}

		private static BuildingDef Def(byte[] header)
		{
			if (header == null || header.Length == 0)
				return null;
			return Assets.GetBuildingDef(Packet(header).PrefabID);
		}

		private sealed class PathApply
		{
			public BuildingDef Def;
			public HashSet<int> Obstacles;
		}

		public override void ApplyOnHost(HostApplyContext context)
		{
			var payload = context.Payload;
			var packet = Packet(payload.Header);
			var def = Assets.GetBuildingDef(packet.PrefabID);
			if (def == null || payload.Entries.Count == 0)
			{
				context.Builder.Fail(CommandReason.Malformed, "unknown building or empty path");
				return;
			}

			var obstacles = new HashSet<int>();
			var nodes = new List<BaseUtilityBuildTool.PathNode>(payload.Entries.Count);
			bool hasAnyValidNode = false;
			int scopeCell = payload.Entries[0].Cell;
			for (int i = 0; i < payload.Entries.Count; i++)
			{
				if (Grid.IsValidCell(payload.Entries[i].Cell))
				{
					scopeCell = payload.Entries[i].Cell;
					break;
				}
			}

			context.Before = new byte[payload.Entries.Count][];
			for (int i = 0; i < payload.Entries.Count; i++)
				context.Before[i] = Grid.IsValidCell(payload.Entries[i].Cell) ? Core(def, payload.Entries[i].Cell) : new byte[] { 0 };
			context.Custom = new PathApply { Def = def, Obstacles = obstacles };

			using (ToolScopes.ActiveWorldOf(scopeCell))
			{
				foreach (var entry in payload.Entries)
				{
					if (!Grid.IsValidCell(entry.Cell))
						continue;
					if (context.IsObstacle(entry.Cell))
					{
						obstacles.Add(entry.Cell);
						continue;
					}
					bool valid = UtilityBuildPacket.IsValidUtilityPathCell(def, entry.Cell);
					if (valid)
						hasAnyValidNode = true;
					nodes.Add(new BaseUtilityBuildTool.PathNode { cell = entry.Cell, valid = valid });
				}

				packet.PathChunks = hasAnyValidNode
					? (BuildingUtils.EncodeUtilityPathWithValidity(nodes) ?? System.Array.Empty<ulong>())
					: System.Array.Empty<ulong>();

				if (packet.PathChunks.Length > 0)
					packet.OnDispatched();
			}
		}

		public override void EvaluateOnHost(HostApplyContext context)
		{
			if (!(context.Custom is PathApply path))
				return;
			var payload = context.Payload;
			for (int i = 0; i < payload.Entries.Count; i++)
			{
				var entry = payload.Entries[i];
				int cell = entry.Cell;
				byte[] core = Grid.IsValidCell(cell) ? Core(path.Def, cell) : new byte[] { 0 };
				SitePlacer.State(path.Def, cell, path.Def.TileLayer, out var found);
				int netId = CommandHost.NetIdOf(found);
				if (path.Obstacles.Contains(cell))
					context.Builder.Rejected(i, cell, CommandReason.Obstacle, null, core, null, netId);
				else if (Blob.Equal(entry.Predicted, core))
					context.Builder.Matched(i, cell, netId);
				else if (Classify(entry.Predicted, core) == CellResult.Rejected)
					context.Builder.Rejected(i, cell, CommandReason.InvalidLocation, null, core, null, netId);
				else
					context.Builder.Diverged(i, cell, core, null, netId);
				if (!Blob.Equal(context.Before[i], core))
					context.Forward.Add(new AppliedEntry { Cell = cell, Data = entry.Data, State = core, NetId = netId });
			}
		}

		/// <summary>Encodes cells, in order, as path chunks (a single cell included).</summary>
		internal static ulong[] EncodePath(IList<int> cells)
		{
			if (cells == null || cells.Count == 0)
				return System.Array.Empty<ulong>();
			var path = new List<BaseUtilityBuildTool.PathNode>(cells.Count);
			foreach (int cell in cells)
				path.Add(new BaseUtilityBuildTool.PathNode { cell = cell, valid = true });
			return BuildingUtils.EncodeUtilityPathWithValidity(path) ?? System.Array.Empty<ulong>();
		}

		protected override EntryApply Apply(int cell, byte[] header, byte[] data) => EntryApply.Refused(CommandReason.Unsupported);

		public override byte[] ReadCore(int cell, byte[] header, byte[] data)
		{
			var def = Def(header);
			return def != null ? Core(def, cell) : new byte[] { 0 };
		}

		protected override CellResult Classify(byte[] predicted, byte[] host)
		{
			byte p = predicted != null && predicted.Length > 0 ? predicted[0] : (byte)0;
			byte h = host != null && host.Length > 0 ? host[0] : (byte)0;
			return p != 0 && h == 0 ? CellResult.Rejected : CellResult.Diverged;
		}

		public override GameObject FindLocal(int cell, byte[] header, byte[] data)
		{
			var def = Def(header);
			if (def == null)
				return null;
			SitePlacer.State(def, cell, def.TileLayer, out var found);
			return found;
		}

		public override bool CanLink(GameObject local, byte[] hostState) => SitePlacer.CanLinkKind(local, hostState);

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			ConvergeBatch(header, new List<ConvergeItem> { new ConvergeItem { Cell = cell, Data = data, State = state, Extra = extra, NetId = netId } });
		}

		/// <summary>
		/// Cancels the sites the host does not have and places the ones only the host has by replaying the player's path
		/// restricted to those cells (one BuildPath, so the segments connect).
		/// </summary>
		public void ConvergeBatch(byte[] header, List<ConvergeItem> items)
		{
			var def = Def(header);
			if (def == null || items == null || items.Count == 0)
				return;

			var replay = new List<int>(items.Count);
			bool needsReplay = false;
			foreach (var item in items)
			{
				if (!Grid.IsValidCell(item.Cell))
					continue;
				byte want = item.State != null && item.State.Length > 0 ? item.State[0] : (byte)0;
				byte wantConn = item.State != null && item.State.Length > 1 ? item.State[1] : (byte)0;
				byte have = SitePlacer.State(def, item.Cell, def.TileLayer, out var found);
				byte haveConn = ConnectionMask(def, item.Cell);

				if (have == 1 && want == 0)
				{
					SitePlacer.CancelSite(found);
					continue;
				}

				if (want != 0)
				{
					// Preserve non-consecutive return edges (e.g. Blueprints star paths [A, B, A, C, A])
					// while avoiding consecutive duplicate cells.
					if (replay.Count == 0 || replay[replay.Count - 1] != item.Cell)
						replay.Add(item.Cell);

					// want 1 / have 2: the host has a replacement site over the finished conduit this client still shows.
					if ((want == 1 && have == 0) || (want == 1 && have == 2 && def.ReplacementLayer != ObjectLayer.NumLayers)
						|| (want == 2 && have == 0) || (item.State.Length > 1 && wantConn != haveConn))
						needsReplay = true;
				}
			}

			if (needsReplay && replay.Count > 0)
			{
				var packet = Packet(header);
				packet.PathChunks = EncodePath(replay);
				if (packet.PathChunks.Length == 0)
				{
					Unresolved += replay.Count;
				}
				else
				{
					using (ToolScopes.ActiveWorldOf(replay[0]))
						packet.OnDispatched();
				}
			}

			// Reconcile exact connection bitmasks for any cell whose connections still differ from host Core
			// (e.g., pure connection edits or edge removal).
			var mgr = NetworkMgrOf(def);
			if (mgr != null)
			{
				foreach (var item in items)
				{
					if (!Grid.IsValidCell(item.Cell) || item.State == null || item.State.Length < 2 || item.State[0] == 0)
						continue;
					byte wantConn = item.State[1];
					byte haveConn = (byte)mgr.GetConnections(item.Cell, is_physical_building: false);
					if (wantConn == haveConn)
						continue;
					// The host has a site or a building here and this client has nothing (the replay could not place
					// it): connection bits on an empty cell are orphans that also leak into the neighbours' visual
					// grid (the "no landing" tube above an entrance, bug #1). The object brings its connections when
					// it arrives (BuildCompletePacket / entity resync).
					var go = Grid.Objects[item.Cell, (int)def.TileLayer];
					if (go == null || !go.TryGetComponent<KAnimGraphTileVisualizer>(out var vis) || vis == null)
						continue;
					// As BaseUtilityBuildTool.BuildPath does for a finished segment: UpdateConnections writes the visual
					// grid, and for a physical building the physical grid masked to the neighbours that are built
					// (UtilityNetworkManager.SetConnections: connections & GetNeighboursAsConnections(physicalNodes)), so a
					// connection towards a blueprint or an empty cell never becomes physical. Skipping it for finished
					// segments left this client's circuit / pipe network different from the host's whenever the host
					// joined or did not join two built segments (the edge could neither be added nor removed here).
					vis.UpdateConnections((UtilityConnections)wantConn);
					// Refresh() reads the grid back into the visualizer, so no ghost bit stays in its saved connections.
					vis.Refresh();
				}
			}
		}
	}
}
