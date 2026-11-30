using System.Collections.Generic;
using ONI_Together.DebugTools;
using Shared.Commands;

namespace ONI_Together.Commands
{
	/// <summary>What the host collects while it applies one command.</summary>
	internal sealed class HostApplyContext
	{
		public CommandEnvelope Envelope;
		public CellCommandPayload Payload;
		public CommandResultBuilder Builder;

		/// <summary>The entries other clients bring their cells to (everything the host did not refuse).</summary>
		public readonly List<AppliedEntry> Forward = new List<AppliedEntry>();

		/// <summary>Objects created by the command whose NetId is read once they spawned (next frame).</summary>
		public readonly List<PendingNetId> Spawned = new List<PendingNetId>();

		public bool IsObstacle(int cell) => CommandHost.IsObstacle(cell);
	}

	/// <summary>An entry whose host object was created this frame; its NetId is filled in before the result leaves.</summary>
	internal sealed class PendingNetId
	{
		public CellOutcome Outcome;
		public AppliedEntry Forwarded;
		public UnityEngine.GameObject Object;
	}

	/// <summary>One command kind: how the host applies it and how a client brings a cell to the host's state.</summary>
	internal interface IPlayerCommandHandler
	{
		PlayerCommandKind Kind { get; }

		void ApplyOnHost(HostApplyContext context);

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
	/// For every entry the host applies it, reads the cell's core state, compares it with the client's prediction and
	/// reports the cells the client has to revert or correct; other clients receive the host's new state of every cell
	/// the entry changed.
	/// </summary>
	internal abstract class CellCommandHandler : IPlayerCommandHandler
	{
		public abstract PlayerCommandKind Kind { get; }

		/// <summary>Host: scopes around the whole command (the player's filters, priority, options).</summary>
		protected virtual System.IDisposable BeginHost(byte[] header) => ToolScopes.None;

		protected abstract EntryApply Apply(int cell, byte[] header, byte[] data);

		/// <summary>The cell's state as far as this kind is concerned (same encoding on host and clients).</summary>
		public abstract byte[] ReadCore(int cell, byte[] header, byte[] data);

		/// <summary>Detail a client needs to recreate the host's state (construction sites); empty by default.</summary>
		protected virtual byte[] ReadExtra(int cell, byte[] header, byte[] data, byte[] core) => System.Array.Empty<byte>();

		/// <summary>The host object a client's object at this entry must be linked to; 0 when the kind has none.</summary>
		protected virtual int ReadNetId(int cell, byte[] header, byte[] data) => 0;

		/// <summary>Classifies a mismatch (never called with equal states).</summary>
		protected abstract CellResult Classify(byte[] predicted, byte[] host);

		public abstract void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId);

		public byte[] ReadExtraOf(int cell, byte[] header, byte[] data, byte[] core) => ReadExtra(cell, header, data, core);

		/// <summary>The client's object for this entry, to link to the host's NetId (null when the kind creates none).</summary>
		public virtual UnityEngine.GameObject FindLocal(int cell, byte[] header, byte[] data) => null;

		public virtual void ApplyOnHost(HostApplyContext context)
		{
			var payload = context.Payload;
			using (BeginHost(payload.Header))
			{
				for (int i = 0; i < payload.Entries.Count; i++)
				{
					var entry = payload.Entries[i];
					int cell = entry.Cell;
					if (!Grid.IsValidCell(cell))
					{
						context.Builder.Rejected(i, cell, CommandReason.InvalidLocation, "invalid cell", null);
						continue;
					}

					byte[] before = ReadCore(cell, payload.Header, entry.Data);
					EntryApply applied;
					if (context.IsObstacle(cell))
					{
						applied = EntryApply.Refused(CommandReason.Obstacle);
					}
					else
					{
						try
						{
							applied = Apply(cell, payload.Header, entry.Data);
						}
						catch (System.Exception ex)
						{
							DebugConsole.LogWarning($"[Commands] {Kind} at {cell} threw on the host: {ex}");
							applied = EntryApply.Refused(CommandReason.Failed, ex.GetType().Name);
						}
					}

					byte[] core = ReadCore(cell, payload.Header, entry.Data);
					int netId = applied.Created != null ? 0 : ReadNetId(cell, payload.Header, entry.Data);
					bool equal = Blob.Equal(entry.Predicted, core);
					CellResult kind = equal ? CellResult.Matched : Classify(entry.Predicted, core);
					if (applied.Reason == CommandReason.Obstacle && kind != CellResult.Rejected)
						kind = CellResult.Rejected; // an obstacle refuses the entry even when the cell already looked right
					byte[] extra = kind == CellResult.Matched ? null : ReadExtra(cell, payload.Header, entry.Data, core);

					bool created = applied.Created != null;
					CellOutcome outcome;
					switch (kind)
					{
						case CellResult.Matched:
							outcome = context.Builder.Matched(i, cell, netId, list: created);
							break;
						case CellResult.Rejected:
							CommandReason reason = applied.Reason != CommandReason.None ? applied.Reason : CommandReason.HostState;
							outcome = context.Builder.Rejected(i, cell, reason, applied.Text, core, extra, netId);
							break;
						default:
							outcome = context.Builder.Diverged(i, cell, core, extra, netId);
							break;
					}

					// Other clients only need the cells this entry changed on the host.
					AppliedEntry forwarded = null;
					if (!Blob.Equal(before, core))
					{
						forwarded = new AppliedEntry { Cell = cell, Data = entry.Data, State = core, Extra = extra ?? ReadExtra(cell, payload.Header, entry.Data, core), NetId = netId };
						context.Forward.Add(forwarded);
					}
					if (created)
						context.Spawned.Add(new PendingNetId { Outcome = outcome, Forwarded = forwarded, Object = applied.Created });
				}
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
