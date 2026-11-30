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
		public static GameObject Place(BuildingDef def, int cell, SiteOrder order, out CommandReason reason, out string text)
		{
			reason = CommandReason.None;
			text = null;
			var elements = order.Tags();
			if (elements.Count == 0)
				elements.AddRange(def.DefaultElements());
			Vector3 pos = Grid.CellToPosCBC(cell, Grid.SceneLayer.Building);
			using (ToolScopes.ActiveWorldOf(cell))
			{
				GameObject preview = Util.KInstantiate(def.BuildingPreview, pos);
				try
				{
					GameObject placed = order.Instant
						? BuildNow(def, cell, pos, order.Orientation, elements, order.Facade, preview)
						: def.TryPlace(preview, pos, order.Orientation, elements, order.Facade, false);
					if (placed == null && !order.Instant && def.ReplacementLayer != ObjectLayer.NumLayers)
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
			if (complete.Def == def && elements[0] == tag)
				return null;
			GameObject site = def.TryReplaceTile(preview, pos, order.Orientation, elements, order.Facade);
			if (site != null)
				Grid.Objects[cell, (int)def.ReplacementLayer] = site;
			return site;
		}

		/// <summary>
		/// 0 nothing of this building, 1 its construction site, 2 the finished building, on its layers in the cell. A
		/// replacement site (a tile replacing a tile of the same building in another material) counts before the tile
		/// it replaces, so a refused replacement is told apart from the tile that was already there.
		/// </summary>
		public static byte State(BuildingDef def, int cell, ObjectLayer layer, out GameObject found)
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
			return 0;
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

		public static byte[] Core(BuildingDef def, int cell) => new byte[] { SitePlacer.State(def, cell, def.ObjectLayer, out _) };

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
				SitePlacer.State(def, cell, def.ObjectLayer, out var existing);
				return existing != null ? EntryApply.Ok(existing) : EntryApply.Refused(reason, text);
			}
			return EntryApply.Ok(placed);
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data)
		{
			return TryOrder(data, out _, out var def) ? Core(def, cell) : new byte[] { 0 };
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
			if (!TryOrder(data, out _, out var def))
				return null;
			SitePlacer.State(def, cell, def.ObjectLayer, out var found);
			return found;
		}

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			if (!TryOrder(data, out var order, out var def))
				return;
			byte want = state != null && state.Length > 0 ? state[0] : (byte)0;
			byte have = SitePlacer.State(def, cell, def.ObjectLayer, out var found);
			if (want == have)
				return;
			switch (want)
			{
				case 0:
					if (have == 1)
						SitePlacer.CancelSite(found);
					else if (found != null)
						found.DeleteObject(); // an instant build the host refused
					break;
				case 1:
					if (have == 0)
					{
						order.Instant = false;
						SitePlacer.Place(def, cell, order, out _, out _);
					}
					break;
				case 2:
					// Finished on the host: BuildCompletePacket and the entity reconciliation bring the building.
					if (have == 1)
						SitePlacer.CancelSite(found);
					break;
			}
		}
	}

	/// <summary>
	/// Wires and pipes (BaseUtilityBuildTool.BuildPath): header = the UtilityBuildPacket of the whole path (the host
	/// replays it, inside <see cref="ToolScopes.ActiveWorldOf"/>), one entry per path cell, core as for buildings on the
	/// building's tile layer. Cells the host refused lose their site; a site only the host has is left to later updates.
	/// </summary>
	internal sealed class UtilityBuildCommandHandler : CellCommandHandler, IBatchConverge
	{
		public static long Unresolved;

		public override PlayerCommandKind Kind => PlayerCommandKind.UtilityBuild;

		public static byte[] Header(UtilityBuildPacket packet) => Blob.Of(packet.Serialize);

		public static byte[] Core(BuildingDef def, int cell) => new byte[] { SitePlacer.State(def, cell, def.TileLayer, out _) };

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
			if (def == null || packet.PathChunks == null || payload.Entries.Count == 0)
			{
				context.Builder.Fail(CommandReason.Malformed, "unknown building or empty path");
				return;
			}

			var obstacles = new HashSet<int>();
			foreach (var entry in payload.Entries)
			{
				if (context.IsObstacle(entry.Cell))
					obstacles.Add(entry.Cell);
			}
			if (obstacles.Count > 0)
				packet.PathChunks = WithoutCells(packet.PathChunks, obstacles);

			context.Before = new byte[payload.Entries.Count][];
			for (int i = 0; i < payload.Entries.Count; i++)
				context.Before[i] = Grid.IsValidCell(payload.Entries[i].Cell) ? Core(def, payload.Entries[i].Cell) : new byte[] { 0 };
			context.Custom = new PathApply { Def = def, Obstacles = obstacles };

			if (packet.PathChunks.Length > 0)
			{
				using (ToolScopes.ActiveWorldOf(payload.Entries[0].Cell))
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

		private static ulong[] WithoutCells(ulong[] chunks, HashSet<int> cells) => Filter(chunks, cell => !cells.Contains(cell));

		/// <summary>The path's nodes that pass <paramref name="keep"/>, in the player's order, re-encoded.</summary>
		private static ulong[] Filter(ulong[] chunks, System.Func<int, bool> keep)
		{
			var path = new List<BaseUtilityBuildTool.PathNode>();
			foreach (ulong chunk in chunks)
			{
				int[] chunkCells = BuildingUtils.DecodeUtilityPathChunk((uint)(chunk & 0xFFFFFFFF));
				if (chunkCells == null)
					continue;
				uint validity = (uint)(chunk >> 32);
				for (int j = 0; j < chunkCells.Length; j++)
				{
					if (keep(chunkCells[j]))
						path.Add(new BaseUtilityBuildTool.PathNode { cell = chunkCells[j], valid = (validity & (1u << j)) != 0 });
				}
			}
			return path.Count == 0 ? System.Array.Empty<ulong>() : BuildingUtils.EncodeUtilityPathWithValidity(path);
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
			if (def == null)
				return;
			var add = new HashSet<int>();
			foreach (var item in items)
			{
				if (!Grid.IsValidCell(item.Cell))
					continue;
				byte want = item.State != null && item.State.Length > 0 ? item.State[0] : (byte)0;
				byte have = SitePlacer.State(def, item.Cell, def.TileLayer, out var found);
				if (want == have)
					continue;
				if (have == 1 && want != 1)
					SitePlacer.CancelSite(found);
				else if (want == 1 && have == 0)
					add.Add(item.Cell);
			}
			if (add.Count == 0)
				return;
			var packet = Packet(header);
			if (packet.PathChunks == null)
				return;
			packet.PathChunks = Filter(packet.PathChunks, add.Contains);
			if (packet.PathChunks.Length == 0)
			{
				Unresolved += add.Count;
				return;
			}
			int first = -1;
			foreach (int cell in add)
			{
				first = cell;
				break;
			}
			using (ToolScopes.ActiveWorldOf(first))
				packet.OnDispatched();
		}
	}
}
