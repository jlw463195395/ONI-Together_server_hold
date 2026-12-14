using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Tools;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>Object-layer masks of a cell, shared by deconstruct and cancel.</summary>
	internal static class CellMasks
	{
		public const int Layers = (int)ObjectLayer.NumLayers;

		/// <summary>Layers whose object is marked for deconstruction.</summary>
		public static ulong Deconstruct(int cell)
		{
			ulong mask = 0;
			for (int layer = 0; layer < Layers; layer++)
			{
				var go = Grid.Objects[cell, layer];
				if (go == null)
					continue;
				var deconstructable = go.GetComponent<Deconstructable>();
				if (deconstructable != null && deconstructable.IsMarkedForDeconstruction())
					mask |= 1UL << layer;
			}
			return mask;
		}

		/// <summary>Layers whose object is a construction site.</summary>
		public static ulong Sites(int cell)
		{
			ulong mask = 0;
			for (int layer = 0; layer < Layers; layer++)
			{
				var go = Grid.Objects[cell, layer];
				if (go != null && go.GetComponent<Constructable>() != null)
					mask |= 1UL << layer;
			}
			return mask;
		}

		/// <summary>Bit 0: a dig marker, bit 1: a mop marker.</summary>
		public static ulong Markers(int cell)
		{
			ulong mask = 0;
			var dig = Grid.Objects[cell, (int)ObjectLayer.DigPlacer];
			if (dig != null && dig.GetComponent<Diggable>() != null)
				mask |= 1;
			if (Grid.Objects[cell, (int)ObjectLayer.MopPlacer] != null)
				mask |= 2;
			return mask;
		}

		/// <summary>Marks or unmarks the objects of the layers that differ, without the patches sending anything (inside CommandGuards.Apply).</summary>
		public static void ConvergeDeconstruct(int cell, ulong want, PrioritySetting? priority)
		{
			ulong have = Deconstruct(cell);
			ulong diff = want ^ have;
			for (int layer = 0; layer < Layers && diff != 0; layer++)
			{
				ulong bit = 1UL << layer;
				if ((diff & bit) == 0)
					continue;
				var go = Grid.Objects[cell, layer];
				var deconstructable = go != null ? go.GetComponent<Deconstructable>() : null;
				if (deconstructable == null)
					continue;
				if ((want & bit) != 0)
				{
					deconstructable.QueueDeconstruction(userTriggered: false);
					if (priority.HasValue)
						go.GetComponent<Prioritizable>()?.SetMasterPriority(priority.Value);
				}
				else
				{
					deconstructable.CancelDeconstruction();
				}
			}
		}

		public static List<string> Filters(byte[] header, out PrioritySetting priority)
		{
			priority = new PrioritySetting(PriorityScreen.PriorityClass.basic, 5);
			if (header == null || header.Length == 0)
				return null;
			using var reader = new BinaryReader(new MemoryStream(header));
			var filters = ToolScopes.ReadStrings(reader);
			if (reader.BaseStream.Position < reader.BaseStream.Length)
				priority = ToolScopes.ReadPriority(reader);
			return filters;
		}

		public static byte[] Header(FilteredDragTool tool, PrioritySetting? priority)
		{
			return Blob.Of(w =>
			{
				ToolScopes.WriteStrings(w, ToolScopes.ActiveFilters(tool));
				if (priority.HasValue)
					ToolScopes.WritePriority(w, priority.Value);
			});
		}
	}

	/// <summary>Deconstruct tool: header = filters + priority, core = mask of layers marked for deconstruction.</summary>
	internal sealed class DeconstructCommandHandler : CellCommandHandler
	{
		public override PlayerCommandKind Kind => PlayerCommandKind.Deconstruct;

		public static byte[] Header() => CellMasks.Header(DeconstructTool.Instance, ToolScopes.CurrentToolPriority());

		public static byte[] Core(int cell) => CellStates.Mask(CellMasks.Deconstruct(cell));

		private sealed class HostScope : System.IDisposable
		{
			private readonly System.IDisposable _filters, _priority;

			public HostScope(byte[] header)
			{
				var filters = CellMasks.Filters(header, out var priority);
				_filters = ToolScopes.Filters(DeconstructTool.Instance, filters);
				_priority = ToolScopes.ToolPriority(priority);
			}

			public void Dispose()
			{
				_priority.Dispose();
				_filters.Dispose();
			}
		}

		protected override System.IDisposable BeginHost(byte[] header) => new HostScope(header);

		protected override EntryApply Apply(int cell, byte[] header, byte[] data)
		{
			if (DeconstructTool.Instance == null)
				return EntryApply.Refused(CommandReason.Failed, "no deconstruct tool");
			DeconstructTool.Instance.DeconstructCell(cell);
			return EntryApply.Ok();
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data) => Core(cell);

		protected override CellResult Classify(byte[] predicted, byte[] host)
		{
			return CellStates.ClassifyMask(CellStates.Mask(predicted), CellStates.Mask(host), intentSetsBits: true);
		}

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			CellMasks.Filters(header, out var priority);
			CellMasks.ConvergeDeconstruct(cell, CellStates.Mask(state), priority);
		}
	}

	/// <summary>
	/// Cancel tool: header = filters, core = construction-site mask, deconstruct mask and marker bits (24 bytes);
	/// extra = the orders of the host's construction sites in the cell, so a client that cancelled a site the host
	/// kept gets it back.
	/// </summary>
	internal sealed class CancelCommandHandler : CellCommandHandler
	{
		public override PlayerCommandKind Kind => PlayerCommandKind.Cancel;

		public static byte[] Header() => CellMasks.Header(CancelTool.Instance, null);

		public static byte[] Core(int cell)
		{
			return Blob.Of(w =>
			{
				w.Write(CellMasks.Sites(cell));
				w.Write(CellMasks.Deconstruct(cell));
				w.Write(CellMasks.Markers(cell));
			});
		}

		private static void Split(byte[] core, out ulong sites, out ulong deconstruct, out ulong markers)
		{
			sites = CellStates.Mask(core, 0);
			deconstruct = CellStates.Mask(core, 8);
			markers = CellStates.Mask(core, 16);
		}

		protected override System.IDisposable BeginHost(byte[] header) => ToolScopes.Filters(CancelTool.Instance, CellMasks.Filters(header, out _));

		protected override EntryApply Apply(int cell, byte[] header, byte[] data)
		{
			if (CancelTool.Instance == null)
				return EntryApply.Refused(CommandReason.Failed, "no cancel tool");
			CancelTool.Instance.OnDragTool(cell, 0);
			return EntryApply.Ok();
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data) => Core(cell);

		protected override byte[] ReadExtra(int cell, byte[] header, byte[] data, byte[] core)
		{
			Split(core, out ulong sites, out _, out _);
			if (sites == 0)
				return System.Array.Empty<byte>();
			var orders = new List<(int Layer, int Origin, SiteOrder Order)>();
			for (int layer = 0; layer < CellMasks.Layers; layer++)
			{
				if ((sites & (1UL << layer)) == 0)
					continue;
				var site = Grid.Objects[cell, layer]?.GetComponent<Constructable>();
				if (site != null)
					orders.Add((layer, Grid.PosToCell(site), SiteOrder.Of(site)));
			}
			return Blob.Of(w =>
			{
				w.Write(orders.Count);
				foreach (var (layer, origin, order) in orders)
				{
					w.Write(layer);
					w.Write(origin);
					order.Write(w);
				}
			});
		}

		protected override CellResult Classify(byte[] predicted, byte[] host)
		{
			Split(predicted, out ulong ps, out ulong pd, out ulong pm);
			Split(host, out ulong hs, out ulong hd, out ulong hm);
			bool refused = CellStates.ClassifyMask(ps, hs, false) == CellResult.Rejected
				|| CellStates.ClassifyMask(pd, hd, false) == CellResult.Rejected
				|| CellStates.ClassifyMask(pm, hm, false) == CellResult.Rejected;
			return refused ? CellResult.Rejected : CellResult.Diverged;
		}

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			Split(state, out ulong sites, out ulong deconstruct, out ulong markers);

			// Construction sites: cancel the ones the host does not have, recreate the ones it kept.
			ulong haveSites = CellMasks.Sites(cell);
			for (int layer = 0; layer < CellMasks.Layers; layer++)
			{
				ulong bit = 1UL << layer;
				if ((haveSites & bit) != 0 && (sites & bit) == 0)
					SitePlacer.CancelSite(Grid.Objects[cell, layer]);
			}
			if ((sites & ~CellMasks.Sites(cell)) != 0 && extra != null && extra.Length > 0)
			{
				using var reader = new BinaryReader(new MemoryStream(extra));
				int count = reader.ReadInt32();
				for (int i = 0; i < count && i < CellMasks.Layers; i++)
				{
					int layer = reader.ReadInt32();
					int origin = reader.ReadInt32();
					var order = SiteOrder.Read(reader);
					if (Grid.Objects[cell, layer] != null)
						continue;
					var def = Assets.GetBuildingDef(order.PrefabId);
					// One site can be listed for several layers or cells; SitePlacer also refuses a second placement this frame.
					if (def != null && Grid.IsValidCell(origin))
					{
						bool isReplacement = def.ReplacementLayer != ObjectLayer.NumLayers && layer == (int)def.ReplacementLayer;
						bool canRestore = isReplacement
							? Grid.Objects[origin, (int)def.ReplacementLayer] == null
							: SitePlacer.State(def, origin, def.ObjectLayer, order.Orientation, out _) == 0;
						if (canRestore)
							SitePlacer.Place(def, origin, order, out _, out _);
					}
				}
			}

			CellMasks.ConvergeDeconstruct(cell, deconstruct, null);

			ulong haveMarkers = CellMasks.Markers(cell);
			if ((markers & 1) != (haveMarkers & 1))
				new DigCommandHandler().Converge(cell, DigCommandHandler.Header(), null, new[] { (byte)(markers & 1) }, null, 0);
			if ((markers & 2) != (haveMarkers & 2))
				new MopCommandHandler().Converge(cell, MopCommandHandler.Header(ToolScopes.CurrentToolPriority()), null, new[] { (byte)((markers >> 1) & 1) }, null, 0);
		}
	}

	/// <summary>
	/// Menu and single-click actions on one object (Deconstructable.QueueDeconstruction / CancelDeconstruction,
	/// Constructable.OnCancel): entry cell = the object's cell, data = NetId + action, core = exists + marked.
	/// The host finds the object by NetId, else by cell, and the client links to the host's NetId.
	/// </summary>
	internal sealed class BuildingActionCommandHandler : CellCommandHandler
	{
		public static long Unresolved;

		public override PlayerCommandKind Kind => PlayerCommandKind.BuildingAction;

		/// <summary>Client: a menu or single-click action on one object becomes a command of its own.</summary>
		public static void Send(GameObject go, int netId, BuildingActionKind action)
		{
			if (go == null)
				return;
			// Called from the teardown of the object itself (an OnCleanUp that cancels its own order): not a player's action.
			if (TeardownGuard.IsTearingDown(go))
				return;
			int cell = Grid.PosToCell(go);
			var building = go.GetComponent<Building>();
			var layer = building != null && building.Def != null ? building.Def.ObjectLayer : ObjectLayer.Building;
			if (Grid.IsValidCell(cell) && building != null && building.Def != null)
			{
				var def = building.Def;
				if (def.ReplacementLayer != ObjectLayer.NumLayers && Grid.Objects[cell, (int)def.ReplacementLayer] == go)
				{
					layer = def.ReplacementLayer;
				}
				else if (Grid.Objects[cell, (int)layer] != go)
				{
					for (int l = 0; l < CellMasks.Layers; l++)
					{
						if (Grid.Objects[cell, l] == go)
						{
							layer = (ObjectLayer)l;
							break;
						}
					}
					if (Grid.Objects[cell, (int)layer] != go && SitePlacer.IsBridgeRule(def.BuildLocationRule))
					{
						if (def.BuildLocationRule == BuildLocationRule.WireBridge || def.BuildLocationRule == BuildLocationRule.HighWattBridgeTile)
							layer = ObjectLayer.WireConnectors;
						else if (def.BuildLocationRule == BuildLocationRule.Conduit && def.InputConduitType != ConduitType.None)
							layer = Grid.GetObjectLayerForConduitType(def.InputConduitType);
					}
				}
			}
			CommandClient.SendNow(PlayerCommandKind.BuildingAction, System.Array.Empty<byte>(), cell, Data(netId, action, layer));
		}

		public static byte[] Data(int netId, BuildingActionKind action, ObjectLayer layer)
		{
			return Blob.Of(w =>
			{
				w.Write(netId);
				w.Write((byte)action);
				w.Write((int)layer);
			});
		}

		private static void ReadData(byte[] data, out int netId, out BuildingActionKind action, out int layer)
		{
			using var reader = new BinaryReader(new MemoryStream(data ?? System.Array.Empty<byte>()));
			netId = reader.ReadInt32();
			action = (BuildingActionKind)reader.ReadByte();
			layer = reader.ReadInt32();
		}

		/// <summary>The object by NetId, else whatever sits on its layer at the cell (with 4-neighbor fallback for bridges).</summary>
		private static GameObject Find(int cell, byte[] data) => Find(cell, data, out _);

		/// <summary>
		/// The same with how it was found: by the request's NetId it is the object the player acted on; on the layer it
		/// is whatever sits there now (the object may have been removed and another built since), a guess for linking.
		/// </summary>
		private static GameObject Find(int cell, byte[] data, out LinkTargetSource source)
		{
			source = LinkTargetSource.None;
			ReadData(data, out int netId, out _, out int layer);
			if (netId != 0 && NetworkIdentityRegistry.TryGetGameObject(netId, out var go) && go != null)
			{
				source = LinkTargetSource.Identified;
				return go;
			}
			var guess = FindOnLayer(cell, layer);
			if (guess != null)
				source = LinkTargetSource.CellGuess;
			return guess;
		}

		private static GameObject FindOnLayer(int cell, int layer)
		{
			if (!Grid.IsValidCell(cell) || layer < 0 || layer >= CellMasks.Layers)
				return null;
			var direct = Grid.Objects[cell, layer];
			if (direct != null)
				return direct;
			// 3x1 bridges do not occupy their middle origin cell; probe the 4 cardinal port cells matching this origin.
			int[] neighbors = { Grid.CellLeft(cell), Grid.CellRight(cell), Grid.CellAbove(cell), Grid.CellBelow(cell) };
			for (int i = 0; i < neighbors.Length; i++)
			{
				int n = neighbors[i];
				if (!Grid.IsValidCell(n))
					continue;
				var cand = Grid.Objects[n, layer];
				if (cand != null && Grid.PosToCell(cand) == cell)
					return cand;
			}
			return null;
		}

		public static byte[] Core(GameObject go)
		{
			bool exists = go != null;
			var deconstructable = exists ? go.GetComponent<Deconstructable>() : null;
			bool marked = deconstructable != null && deconstructable.IsMarkedForDeconstruction();
			return new[] { (byte)(exists ? 1 : 0), (byte)(marked ? 1 : 0) };
		}

		protected override EntryApply Apply(int cell, byte[] header, byte[] data)
		{
			ReadData(data, out _, out var action, out _);
			var go = Find(cell, data);
			if (go == null)
				return EntryApply.Refused(CommandReason.TargetMissing);
			switch (action)
			{
				case BuildingActionKind.QueueDeconstruct:
					var queue = go.GetComponent<Deconstructable>();
					if (queue == null)
						return EntryApply.Refused(CommandReason.HostState, "cannot be deconstructed");
					queue.QueueDeconstruction(userTriggered: true);
					break;
				case BuildingActionKind.CancelDeconstruct:
					go.GetComponent<Deconstructable>()?.CancelDeconstruction();
					break;
				case BuildingActionKind.CancelConstruct:
					if (go.GetComponent<Constructable>() == null)
						return EntryApply.Refused(CommandReason.HostState, "not a construction site");
					go.Trigger((int)GameHashes.Cancel);
					break;
				default:
					return EntryApply.Refused(CommandReason.Unsupported);
			}
			return EntryApply.Ok();
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data) => Core(Find(cell, data));

		protected override int ReadNetId(int cell, byte[] header, byte[] data) => CommandHost.NetIdOf(Find(cell, data));

		protected override CellResult Classify(byte[] predicted, byte[] host) => Classify(predicted, host, null);

		/// <summary>
		/// By the action's intent (<see cref="CellStates.ClassifyObjectAction"/>): a menu deconstruct the host carried out
		/// is no refusal when a cancel of the same frame already shows in the prediction (188, first commands run).
		/// </summary>
		protected override CellResult Classify(byte[] predicted, byte[] host, byte[] data)
		{
			bool pExists = predicted != null && predicted.Length > 1 && predicted[0] != 0;
			bool pMarked = predicted != null && predicted.Length > 1 && predicted[1] != 0;
			bool hExists = host != null && host.Length > 1 && host[0] != 0;
			bool hMarked = host != null && host.Length > 1 && host[1] != 0;
			var action = BuildingActionKind.QueueDeconstruct;
			if (data != null && data.Length > 4)
				ReadData(data, out _, out action, out _);
			return CellStates.ClassifyObjectAction(pExists, pMarked, hExists, hMarked, intentMarks: action == BuildingActionKind.QueueDeconstruct);
		}

		public override GameObject FindLocal(int cell, byte[] header, byte[] data) => Find(cell, data);

		public override GameObject FindLocal(int cell, byte[] header, byte[] data, out LinkTargetSource source) => Find(cell, data, out source);

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			bool hExists = state != null && state.Length > 1 && state[0] != 0;
			bool hMarked = state != null && state.Length > 1 && state[1] != 0;
			var go = Find(cell, data);
			if (go == null)
			{
				if (hExists)
				{
					Unresolved++;
					DebugConsole.Log($"[Commands] Object at {cell} exists only on the host; left to later updates");
				}
				return;
			}
			if (!hExists)
			{
				SitePlacer.CancelSite(go);
				return;
			}
			var deconstructable = go.GetComponent<Deconstructable>();
			if (deconstructable == null || deconstructable.IsMarkedForDeconstruction() == hMarked)
				return;
			if (hMarked)
				deconstructable.QueueDeconstruction(userTriggered: false);
			else
				deconstructable.CancelDeconstruction();
		}
	}
}
