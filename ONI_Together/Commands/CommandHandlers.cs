using System.Collections.Generic;
using ONI_Together.DebugTools;
using Shared.Commands;

namespace ONI_Together.Commands
{
	/// <summary>
	/// What the host keeps between applying a command (frame N) and judging it (frame N+1). Construction sites of
	/// rotatable buildings claim their grid cells in OnSpawn and every removal goes through a deferred Object.Destroy,
	/// so a cell's state is only read once the frame that changed it is over - on the client (prediction) as on the host.
	/// </summary>
	internal sealed class HostApplyContext
	{
		public CommandEnvelope Envelope;
		public CellCommandPayload Payload;
		public CommandResultBuilder Builder;

		/// <summary>Per entry: the cell's state before the command, and what applying it did.</summary>
		public byte[][] Before;
		public EntryApply[] Applied;

		/// <summary>Kind-specific state between the two phases.</summary>
		public object Custom;

		/// <summary>The entries other clients bring their cells to (the cells the command changed on the host).</summary>
		public readonly List<AppliedEntry> Forward = new List<AppliedEntry>();

		public bool IsObstacle(int cell) => CommandHost.IsObstacle(cell);
	}

	/// <summary>One command kind: how the host applies and judges it, and how a client brings a cell to the host's state.</summary>
	internal interface IPlayerCommandHandler
	{
		PlayerCommandKind Kind { get; }

		/// <summary>Frame N: applies the command (the payload parsed, the builder ready).</summary>
		void ApplyOnHost(HostApplyContext context);

		/// <summary>Frame N+1: compares the host's state with the client's predictions and fills the builder and forwards.</summary>
		void EvaluateOnHost(HostApplyContext context);

		/// <summary>The cell's state as far as this kind is concerned (same encoding on host and clients).</summary>
		byte[] ReadCore(int cell, byte[] header, byte[] data);

		/// <summary>
		/// Brings the cell to the host's state: <paramref name="state"/> / <paramref name="extra"/> as the host reported
		/// them, <paramref name="data"/> the entry's own data (to recreate what the host has), <paramref name="netId"/> the
		/// host object to link to. Runs inside <see cref="CommandGuards.Apply"/>.
		/// </summary>
		void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId);
	}

	internal struct ConvergeItem
	{
		public int Cell;
		public byte[] Data;
		public byte[] State;
		public byte[] Extra;
		public int NetId;
	}

	/// <summary>Kinds whose cells must be corrected together (a wire path is placed in one go so its connections join).</summary>
	internal interface IBatchConverge
	{
		void ConvergeBatch(byte[] header, List<ConvergeItem> items);
	}

	/// <summary>The result of applying one entry on the host.</summary>
	internal struct EntryApply
	{
		public CommandReason Reason;
		public string Text;
		public UnityEngine.GameObject Created;

		public static EntryApply Ok(UnityEngine.GameObject created = null) => new EntryApply { Created = created };
		public static EntryApply Refused(CommandReason reason, string text = null) => new EntryApply { Reason = reason, Text = text };
	}

	/// <summary>
	/// Commands made of independent cells (dig, mop, build, deconstruct, cancel, prioritize, harvest, building actions).
	/// The host applies every entry, and a frame later reads each cell's core state, compares it with the client's
	/// prediction and reports the cells the client has to revert or correct; other clients receive the host's new state
	/// of every cell the command changed.
	/// </summary>
	internal abstract class CellCommandHandler : IPlayerCommandHandler
	{
		public abstract PlayerCommandKind Kind { get; }

		/// <summary>Host: scopes around the whole command (the player's filters, priority, options).</summary>
		protected virtual System.IDisposable BeginHost(byte[] header) => ToolScopes.None;

		protected abstract EntryApply Apply(int cell, byte[] header, byte[] data);

		public abstract byte[] ReadCore(int cell, byte[] header, byte[] data);

		/// <summary>Detail a client needs to recreate the host's state (construction sites); empty by default.</summary>
		protected virtual byte[] ReadExtra(int cell, byte[] header, byte[] data, byte[] core) => System.Array.Empty<byte>();

		/// <summary>The host object a client's object at this entry must be linked to; 0 when the kind has none.</summary>
		protected virtual int ReadNetId(int cell, byte[] header, byte[] data) => 0;

		/// <summary>Classifies a mismatch (never called with equal states).</summary>
		protected abstract CellResult Classify(byte[] predicted, byte[] host);

		/// <summary>The same with the entry's data, for kinds whose intent is in the entry (building actions).</summary>
		protected virtual CellResult Classify(byte[] predicted, byte[] host, byte[] data) => Classify(predicted, host);

		public abstract void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId);

		public byte[] ReadExtraOf(int cell, byte[] header, byte[] data, byte[] core) => ReadExtra(cell, header, data, core);

		/// <summary>The client's object for this entry, to link to the host's NetId (null when the kind creates none).</summary>
		public virtual UnityEngine.GameObject FindLocal(int cell, byte[] header, byte[] data) => null;

		/// <summary>
		/// The same for linking, with how the object was found (<see cref="CommandLinkRules"/>). The default suits the
		/// kinds whose <see cref="FindLocal(int, byte[], byte[])"/> is a typed lookup (the entry's building on its layer,
		/// a dig or mop marker); a kind that can fall back to "whatever is in the cell" must report
		/// <see cref="LinkTargetSource.CellGuess"/> for it, or it re-keys unrelated objects (bug #6 of 2026-12-15).
		/// </summary>
		public virtual UnityEngine.GameObject FindLocal(int cell, byte[] header, byte[] data, out LinkTargetSource source)
		{
			var go = FindLocal(cell, header, data);
			source = go != null ? LinkTargetSource.Identified : LinkTargetSource.None;
			return go;
		}

		/// <summary>Whether <paramref name="local"/> is the same kind of object as the host's in <paramref name="hostState"/> (core blob).</summary>
		public virtual bool CanLink(UnityEngine.GameObject local, byte[] hostState) => true;

		public virtual void ApplyOnHost(HostApplyContext context)
		{
			var payload = context.Payload;
			int count = payload.Entries.Count;
			context.Before = new byte[count][];
			context.Applied = new EntryApply[count];
			using (BeginHost(payload.Header))
			{
				for (int i = 0; i < count; i++)
				{
					var entry = payload.Entries[i];
					int cell = entry.Cell;
					if (!Grid.IsValidCell(cell))
					{
						context.Applied[i] = EntryApply.Refused(CommandReason.InvalidLocation, "invalid cell");
						continue;
					}
					context.Before[i] = ReadCore(cell, payload.Header, entry.Data);
					if (context.IsObstacle(cell))
					{
						context.Applied[i] = EntryApply.Refused(CommandReason.Obstacle);
						continue;
					}
					try
					{
						context.Applied[i] = Apply(cell, payload.Header, entry.Data);
					}
					catch (System.Exception ex)
					{
						DebugConsole.LogWarning($"[Commands] {Kind} at {cell} threw on the host: {ex}");
						context.Applied[i] = EntryApply.Refused(CommandReason.Failed, ex.GetType().Name);
					}
				}
			}
		}

		public virtual void EvaluateOnHost(HostApplyContext context)
		{
			var payload = context.Payload;
			for (int i = 0; i < payload.Entries.Count; i++)
			{
				var entry = payload.Entries[i];
				int cell = entry.Cell;
				var applied = context.Applied[i];
				if (!Grid.IsValidCell(cell))
				{
					context.Builder.Rejected(i, cell, applied.Reason, applied.Text, null);
					continue;
				}

				byte[] core = ReadCore(cell, payload.Header, entry.Data);
				int netId = applied.Created != null ? CommandHost.NetIdOf(applied.Created) : ReadNetId(cell, payload.Header, entry.Data);
				CellResult kind = Blob.Equal(entry.Predicted, core) ? CellResult.Matched : Classify(entry.Predicted, core, entry.Data);
				if (applied.Reason == CommandReason.Obstacle)
					kind = CellResult.Rejected; // an obstacle refuses the entry even when the cell already looked right
				byte[] extra = kind == CellResult.Matched ? null : ReadExtra(cell, payload.Header, entry.Data, core);

				switch (kind)
				{
					case CellResult.Matched:
						context.Builder.Matched(i, cell, netId);
						break;
					case CellResult.Rejected:
						CommandReason reason = applied.Reason != CommandReason.None ? applied.Reason : CommandReason.HostState;
						context.Builder.Rejected(i, cell, reason, applied.Text, core, extra, netId);
						break;
					default:
						context.Builder.Diverged(i, cell, core, extra, netId);
						break;
				}

				// Other clients only need the cells the command changed on the host.
				if (!Blob.Equal(context.Before[i], core))
					context.Forward.Add(new AppliedEntry { Cell = cell, Data = entry.Data, State = core, Extra = extra ?? ReadExtra(cell, payload.Header, entry.Data, core), NetId = netId });
			}
		}
	}

	internal static class CommandHandlers
	{
		private static readonly Dictionary<PlayerCommandKind, IPlayerCommandHandler> _handlers = new Dictionary<PlayerCommandKind, IPlayerCommandHandler>();

		static CommandHandlers()
		{
			Register(new DigCommandHandler());
			Register(new MopCommandHandler());
			Register(new BuildCommandHandler());
			Register(new UtilityBuildCommandHandler());
			Register(new DeconstructCommandHandler());
			Register(new CancelCommandHandler());
			Register(new PrioritizeCommandHandler());
			Register(new HarvestCommandHandler());
			Register(new BuildingActionCommandHandler());
			Register(new SettingCommandHandler());
		}

		private static void Register(IPlayerCommandHandler handler)
		{
			_handlers[handler.Kind] = handler;
		}

		public static bool TryGet(PlayerCommandKind kind, out IPlayerCommandHandler handler)
		{
			return _handlers.TryGetValue(kind, out handler);
		}
	}
}
