using System.Collections.Generic;
using System.IO;
using ONI_Together.Networking;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Prioritize tool: header = filters + priority, core = <see cref="KeyedState"/> of every prioritizable object in the
	/// cell the tool could touch (key = object layer, or 2^40 + NetId for items on the pickupable layer; value =
	/// class * 100 + value).
	/// </summary>
	internal sealed class PrioritizeCommandHandler : CellCommandHandler
	{
		private const long ItemKey = 1L << 40;

		public override PlayerCommandKind Kind => PlayerCommandKind.Prioritize;

		public static byte[] Header() => CellMasks.Header(PrioritizeTool.Instance, ToolScopes.CurrentToolPriority());

		public static byte[] Core(int cell) => Read(cell).ToBytes();

		private static int Encode(PrioritySetting priority) => (int)priority.priority_class * 100 + priority.priority_value;

		private static PrioritySetting Decode(int value) => new PrioritySetting((PriorityScreen.PriorityClass)(value / 100), value % 100);

		private static bool Counts(Prioritizable prioritizable) => prioritizable != null && prioritizable.showIcon && prioritizable.IsPrioritizable();

		private static KeyedState Read(int cell)
		{
			var state = new KeyedState();
			Visit(cell, (key, prioritizable) => state.Set(key, Encode(prioritizable.GetMasterPriority())));
			return state;
		}

		/// <summary>Every prioritizable object of the cell with its key (the objects the vanilla tool iterates).</summary>
		private static void Visit(int cell, System.Action<long, Prioritizable> visit)
		{
			for (int layer = 0; layer < CellMasks.Layers; layer++)
			{
				var go = Grid.Objects[cell, layer];
				if (go == null)
					continue;
				var pickupable = go.GetComponent<Pickupable>();
				if (pickupable != null)
				{
					var item = pickupable.objectLayerListItem;
					int guard = 0;
					while (item != null && guard++ < 4096)
					{
						var itemObject = item.gameObject;
						item = item.nextItem;
						if (itemObject == null || itemObject.GetComponent<MinionIdentity>() != null)
							continue;
						var identity = itemObject.GetExistingNetIdentity();
						var itemPrioritizable = itemObject.GetComponent<Prioritizable>();
						if (identity != null && identity.NetId != 0 && Counts(itemPrioritizable))
							visit(ItemKey + (uint)identity.NetId, itemPrioritizable);
					}
					continue;
				}
				var prioritizable = go.GetComponent<Prioritizable>();
				if (Counts(prioritizable))
					visit(layer, prioritizable);
			}
		}

		private sealed class HostScope : System.IDisposable
		{
			private readonly System.IDisposable _filters, _priority;

			public HostScope(byte[] header)
			{
				var filters = CellMasks.Filters(header, out var priority);
				_filters = ToolScopes.Filters(PrioritizeTool.Instance, filters);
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
			if (PrioritizeTool.Instance == null)
				return EntryApply.Refused(CommandReason.Failed, "no prioritize tool");
			PrioritizeTool.Instance.OnDragTool(cell, 0);
			return EntryApply.Ok();
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data) => Core(cell);

		protected override CellResult Classify(byte[] predicted, byte[] host)
		{
			return KeyedState.Classify(KeyedState.FromBytes(predicted), KeyedState.FromBytes(host));
		}

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			var host = KeyedState.FromBytes(state);
			List<GameObject> stalePhantoms = null;
			Visit(cell, (key, prioritizable) =>
			{
				if (host.TryGet(key, out int value))
				{
					if (value != Encode(prioritizable.GetMasterPriority()))
						prioritizable.SetMasterPriority(Decode(value));
				}
				else if (key >= 0 && key < CellMasks.Layers)
				{
					// Clean up client-only phantom markers/construction sites that no longer exist on the host
					// so repeated Prioritize drags on the same cell converge instead of rejecting indefinitely.
					var go = prioritizable.gameObject;
					if (go != null && (go.GetComponent<Constructable>() != null
						|| go.GetComponent<Diggable>() != null
						|| go.GetComponent<Moppable>() != null))
					{
						stalePhantoms ??= new List<GameObject>();
						if (!stalePhantoms.Contains(go))
							stalePhantoms.Add(go);
					}
				}
			});
			if (stalePhantoms != null)
			{
				for (int i = 0; i < stalePhantoms.Count; i++)
				{
					var phantom = stalePhantoms[i];
					if (phantom == null)
						continue;
					if (phantom.GetComponent<Constructable>() != null)
						SitePlacer.CancelSite(phantom);
					else
						phantom.Trigger((int)GameHashes.Cancel);
				}
			}
		}
	}

	/// <summary>
	/// Harvest tool: header = priority + the tool option (harvest when ready / do not harvest), core =
	/// <see cref="KeyedState"/> of every harvestable plant at the cell (key = base cell * 2^32 + prefab hash, value =
	/// harvest when ready). The legacy HarvestToolPacket carried no option: the host used the host player's own.
	/// </summary>
	internal sealed class HarvestCommandHandler : CellCommandHandler
	{
		public const string HarvestWhenReady = "HARVEST_WHEN_READY";
		public const string DoNotHarvest = "DO_NOT_HARVEST";

		public override PlayerCommandKind Kind => PlayerCommandKind.Harvest;

		/// <summary>True when the local harvest tool is set to "harvest when ready".</summary>
		public static bool LocalOption()
		{
			var options = HarvestTool.Instance != null ? HarvestTool.Instance.options : null;
			if (options == null)
				return true;
			foreach (var option in options)
			{
				if (option.name == HarvestWhenReady)
					return option.state == ToolParameterMenu.ToggleState.On;
			}
			return true;
		}

		public static byte[] Header()
		{
			return Blob.Of(w =>
			{
				ToolScopes.WritePriority(w, ToolScopes.CurrentToolPriority());
				w.Write(LocalOption());
			});
		}

		private static void ReadHeader(byte[] header, out PrioritySetting priority, out bool harvest)
		{
			priority = new PrioritySetting(PriorityScreen.PriorityClass.basic, 5);
			harvest = true;
			if (header == null || header.Length == 0)
				return;
			using var reader = new BinaryReader(new MemoryStream(header));
			priority = ToolScopes.ReadPriority(reader);
			harvest = reader.ReadBoolean();
		}

		public static byte[] Core(int cell)
		{
			var state = new KeyedState();
			foreach (var plant in At(cell))
				state.Set(Key(plant), plant.HarvestWhenReady ? 1 : 0);
			return state.ToBytes();
		}

		private static long Key(HarvestDesignatable plant)
		{
			return ((long)Grid.PosToCell(plant) << 32) | (uint)plant.gameObject.PrefabID().GetHashCode();
		}

		private static readonly Dictionary<int, List<HarvestDesignatable>> _byCell = new Dictionary<int, List<HarvestDesignatable>>();
		private static readonly List<HarvestDesignatable> _none = new List<HarvestDesignatable>();
		private static int _indexFrame = -1;

		/// <summary>
		/// The plants the vanilla tool would touch for this cell (their base cell or a cell of their area), from an index
		/// built once per frame: the vanilla tool scans every plant for every cell, and a 256-cell command read that way
		/// before, after and on the client costs millions of checks in one frame.
		/// </summary>
		private static List<HarvestDesignatable> At(int cell)
		{
			if (_indexFrame != Time.frameCount)
			{
				_indexFrame = Time.frameCount;
				_byCell.Clear();
				foreach (var plant in global::Components.HarvestDesignatables.Items)
				{
					if (plant == null)
						continue;
					Index(Grid.PosToCell(plant), plant);
					var area = plant.area;
					if (area == null)
						continue;
					int origin = Grid.PosToCell(area);
					Index(origin, plant);
					var offsets = area.OccupiedCellsOffsets;
					if (offsets == null)
						continue;
					foreach (var offset in offsets)
						Index(Grid.OffsetCell(origin, offset), plant);
				}
			}
			return _byCell.TryGetValue(cell, out var plants) ? plants : _none;
		}

		private static void Index(int cell, HarvestDesignatable plant)
		{
			if (!Grid.IsValidCell(cell))
				return;
			if (!_byCell.TryGetValue(cell, out var list))
				_byCell[cell] = list = new List<HarvestDesignatable>(1);
			if (!list.Contains(plant))
				list.Add(plant);
		}

		private sealed class HostScope : System.IDisposable
		{
			private readonly System.IDisposable _priority;
			private readonly ToolParameterMenu.ToggleState[] _saved;
			private readonly ToolParameterMenu.ToggleData[] _options;

			public HostScope(byte[] header)
			{
				ReadHeader(header, out var priority, out bool harvest);
				_priority = ToolScopes.ToolPriority(priority);
				_options = HarvestTool.Instance != null ? HarvestTool.Instance.options : null;
				if (_options == null)
					return;
				_saved = new ToolParameterMenu.ToggleState[_options.Length];
				for (int i = 0; i < _options.Length; i++)
				{
					_saved[i] = _options[i].state;
					bool on = _options[i].name == HarvestWhenReady ? harvest : (_options[i].name == DoNotHarvest && !harvest);
					_options[i].state = on ? ToolParameterMenu.ToggleState.On : ToolParameterMenu.ToggleState.Off;
				}
			}

			public void Dispose()
			{
				if (_options != null && _saved != null)
				{
					for (int i = 0; i < _options.Length && i < _saved.Length; i++)
						_options[i].state = _saved[i];
				}
				_priority.Dispose();
			}
		}

		protected override System.IDisposable BeginHost(byte[] header) => new HostScope(header);

		protected override EntryApply Apply(int cell, byte[] header, byte[] data)
		{
			if (HarvestTool.Instance == null)
				return EntryApply.Refused(CommandReason.Failed, "no harvest tool");
			HarvestTool.Instance.OnDragTool(cell, 0);
			return EntryApply.Ok();
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data) => Core(cell);

		protected override CellResult Classify(byte[] predicted, byte[] host)
		{
			return KeyedState.Classify(KeyedState.FromBytes(predicted), KeyedState.FromBytes(host));
		}

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			ReadHeader(header, out var priority, out _);
			var host = KeyedState.FromBytes(state);
			foreach (var plant in At(cell))
			{
				if (!host.TryGet(Key(plant), out int value) || (value != 0) == plant.HarvestWhenReady)
					continue;
				if (value != 0)
				{
					plant.SetHarvestWhenReady(true);
				}
				else
				{
					plant.GetComponent<Harvestable>()?.Trigger((int)GameHashes.Cancel);
					plant.SetHarvestWhenReady(false);
				}
				plant.GetComponent<Prioritizable>()?.SetMasterPriority(priority);
			}
		}
	}
}
