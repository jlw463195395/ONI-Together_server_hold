using System.Collections.Generic;
using System.IO;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Dig: header = the dig tool's active filters (tiles / natural back wall), entry data = animation delay + priority,
	/// core = one byte, 1 when a dig marker (Diggable on ObjectLayer.DigPlacer) is in the cell.
	/// The legacy DiggablePacket carried no filters, so the host dug with the host player's own filter settings.
	/// </summary>
	internal sealed class DigCommandHandler : CellCommandHandler
	{
		public override PlayerCommandKind Kind => PlayerCommandKind.Dig;

		public static byte[] Header()
		{
			return Blob.Of(w => ToolScopes.WriteStrings(w, ToolScopes.ActiveFilters(DigTool.Instance)));
		}

		private static bool _inLocalDrag;
		private static bool _localUproot;

		/// <summary>True inside the local player's DigTool.OnDragTool (see DigToolCommandScopePatch).</summary>
		public static bool InLocalDrag => _inLocalDrag;

		public static void BeginLocalDrag(bool uproot)
		{
			_inLocalDrag = true;
			_localUproot = uproot;
		}

		public static void EndLocalDrag()
		{
			_inLocalDrag = false;
			_localUproot = false;
		}

		/// <summary>
		/// Entry data. <c>uproot</c>: the cell came from the dig tool with its "uproot plants" layer on, so the host also
		/// marks the plants there (the client's own UprootPlant settings of that drag are not sent).
		/// </summary>
		public static byte[] Data(int animationDelay, PrioritySetting priority)
		{
			bool uproot = _inLocalDrag && _localUproot;
			return Blob.Of(w =>
			{
				w.Write(animationDelay);
				ToolScopes.WritePriority(w, priority);
				w.Write(uproot);
			});
		}

		public static byte[] Core(int cell)
		{
			var marker = Marker(cell);
			if (marker == null)
				return new byte[] { 0 };
			int flags = marker.TryGetComponent<Diggable>(out var dig) && dig.digTypeFlags != 0 ? dig.digTypeFlags : 1;
			return new byte[] { (byte)(flags & 0xFF) };
		}

		private static GameObject Marker(int cell)
		{
			var go = Grid.Objects[cell, (int)ObjectLayer.DigPlacer];
			return go != null && go.GetComponent<Diggable>() != null ? go : null;
		}

		private static List<string> Filters(byte[] header)
		{
			if (header == null || header.Length == 0)
				return null;
			using var reader = new BinaryReader(new MemoryStream(header));
			return ToolScopes.ReadStrings(reader);
		}

		private static void ReadData(byte[] data, out int animationDelay, out PrioritySetting priority)
		{
			ReadData(data, out animationDelay, out priority, out _);
		}

		private static void ReadData(byte[] data, out int animationDelay, out PrioritySetting priority, out bool uproot)
		{
			using var reader = new BinaryReader(new MemoryStream(data));
			animationDelay = reader.ReadInt32();
			priority = ToolScopes.ReadPriority(reader);
			uproot = reader.BaseStream.Position < reader.BaseStream.Length && reader.ReadBoolean();
		}

		protected override System.IDisposable BeginHost(byte[] header) => ToolScopes.Filters(DigTool.Instance, Filters(header));

		protected override EntryApply Apply(int cell, byte[] header, byte[] data)
		{
			ReadData(data, out int delay, out var priority, out bool uproot);
			if (uproot)
				InterfaceTool.ActiveConfig?.DigAction?.Uproot(cell);
			var go = DigTool.PlaceDig(cell, delay);
			if (go == null)
				return Refusal(cell);
			go.GetComponent<Prioritizable>()?.SetMasterPriority(priority);
			return EntryApply.Ok(go);
		}

		private static EntryApply Refusal(int cell)
		{
			if (Grid.Foundation[cell])
				return EntryApply.Refused(CommandReason.Blocked, "a building is in the way");
			for (int layer = 0; layer < (int)ObjectLayer.NumLayers; layer++)
			{
				var go = Grid.Objects[cell, layer];
				if (go != null && go.GetComponent<Constructable>() != null)
					return EntryApply.Refused(CommandReason.Blocked, "a construction site is in the way");
			}
			if (!Grid.Solid[cell])
				return EntryApply.Refused(CommandReason.HostState, "nothing solid to dig");
			return EntryApply.Refused(CommandReason.HostState, "cannot dig here");
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data) => Core(cell);

		protected override int ReadNetId(int cell, byte[] header, byte[] data) => CommandHost.NetIdOf(Marker(cell));

		protected override CellResult Classify(byte[] predicted, byte[] host)
		{
			return CellStates.ClassifyMask(Flag(predicted), Flag(host), intentSetsBits: true);
		}

		public override GameObject FindLocal(int cell, byte[] header, byte[] data) => Marker(cell);

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			int wantFlags = (int)Flag(state);
			bool want = wantFlags != 0;
			var marker = Marker(cell);
			if (want && marker != null)
			{
				if (marker.TryGetComponent<Diggable>(out var existingDig) && existingDig.digTypeFlags != wantFlags)
					existingDig.SetDigTypeFlags(wantFlags, resetChore: true);
				return;
			}
			if (!want && marker == null)
				return;
			if (!want)
			{
				marker.DeleteObject();
				return;
			}
			using (ToolScopes.Filters(DigTool.Instance, Filters(header)))
			{
				bool uproot = false;
				PrioritySetting priority = default;
				bool hasData = data != null && data.Length > 0;
				if (hasData)
					ReadData(data, out _, out priority, out uproot);
				if (uproot)
					InterfaceTool.ActiveConfig?.DigAction?.Uproot(cell);
				var go = DigTool.PlaceDig(cell, 0);
				if (go != null && hasData)
					go.GetComponent<Prioritizable>()?.SetMasterPriority(priority);
			}
		}

		internal static ulong Flag(byte[] blob) => blob != null && blob.Length > 0 ? blob[0] : 0UL;
	}

	/// <summary>
	/// Mop: header = priority, no entry data, core = one byte, 1 when a mop marker (ObjectLayer.MopPlacer) is in the cell.
	/// The host runs the vanilla MopTool for the cell, so its conditions (liquid, floor, at most 150 kg) decide.
	/// </summary>
	internal sealed class MopCommandHandler : CellCommandHandler
	{
		private static readonly Tag MopPlacerTag = new Tag("MopPlacer");

		public override PlayerCommandKind Kind => PlayerCommandKind.Mop;

		public static byte[] Header(PrioritySetting priority) => Blob.Of(w => ToolScopes.WritePriority(w, priority));

		public static byte[] Core(int cell) => new byte[] { (byte)(Marker(cell) != null ? 1 : 0) };

		private static GameObject Marker(int cell) => Grid.Objects[cell, (int)ObjectLayer.MopPlacer];

		private static PrioritySetting Priority(byte[] header)
		{
			if (header == null || header.Length == 0)
				return new PrioritySetting(PriorityScreen.PriorityClass.basic, 5);
			using var reader = new BinaryReader(new MemoryStream(header));
			return ToolScopes.ReadPriority(reader);
		}

		protected override System.IDisposable BeginHost(byte[] header) => ToolScopes.ToolPriority(Priority(header));

		protected override EntryApply Apply(int cell, byte[] header, byte[] data)
		{
			if (MopTool.Instance == null)
				return EntryApply.Refused(CommandReason.Failed, "no mop tool");
			MopTool.Instance.OnDragTool(cell, 0);
			var marker = Marker(cell);
			if (marker != null)
				return EntryApply.Ok(marker);
			if (Grid.Solid[cell] || !Grid.Element[cell].IsLiquid)
				return EntryApply.Refused(CommandReason.HostState, "no liquid to mop");
			if (Grid.Mass[cell] > MopTool.maxMopAmt)
				return EntryApply.Refused(CommandReason.HostState, "too much liquid");
			return EntryApply.Refused(CommandReason.InvalidLocation, "not on a floor");
		}

		public override byte[] ReadCore(int cell, byte[] header, byte[] data) => Core(cell);

		protected override int ReadNetId(int cell, byte[] header, byte[] data) => CommandHost.NetIdOf(Marker(cell));

		protected override CellResult Classify(byte[] predicted, byte[] host)
		{
			return CellStates.ClassifyMask(DigCommandHandler.Flag(predicted), DigCommandHandler.Flag(host), intentSetsBits: true);
		}

		public override GameObject FindLocal(int cell, byte[] header, byte[] data) => Marker(cell);

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			bool want = DigCommandHandler.Flag(state) != 0;
			var marker = Marker(cell);
			if (want == (marker != null))
				return;
			if (!want)
			{
				marker.DeleteObject();
				return;
			}
			var prefab = Assets.GetPrefab(MopPlacerTag);
			if (prefab == null || MopTool.Instance == null)
				return;
			var placer = Util.KInstantiate(prefab);
			Grid.Objects[cell, (int)ObjectLayer.MopPlacer] = placer;
			Vector3 position = Grid.CellToPosCBC(cell, MopTool.Instance.visualizerLayer);
			position.z -= 0.15f;
			placer.transform.SetPosition(position);
			placer.SetActive(true);
			placer.GetComponent<Prioritizable>()?.SetMasterPriority(Priority(header));
		}
	}
}
