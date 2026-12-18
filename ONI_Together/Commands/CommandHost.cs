using System.Collections.Generic;
using System.Text;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.ServerMode;
using Shared.Commands;
using Shared.ServerMode;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Host side of the command pipeline: orders each player's commands (<see cref="CommandSequencer{TCommand,TResult}"/>),
	/// applies them once, answers the issuing client with a <see cref="CommandResult"/> and sends every other client the
	/// host's resulting state of the cells. A command is applied in one frame and judged in the next (spawns and
	/// destroys of the frame are settled, new objects have their NetId), and a player's next command waits for that,
	/// so each result describes exactly the state after its own command.
	/// </summary>
	internal static class CommandHost
	{
		private sealed class Outgoing
		{
			public CommandEnvelope Envelope;
			public HostApplyContext Context;
			public IPlayerCommandHandler Handler;
			public bool Applied;
			public long Tick;
			public int Frame;
		}

		private sealed class PlayerQueue
		{
			public readonly Queue<CommandEnvelope> Ready = new Queue<CommandEnvelope>();
			public Outgoing Judging;
		}

		private static readonly CommandSequencer<CommandEnvelope, CommandResult> _sequencer =
			new CommandSequencer<CommandEnvelope, CommandResult>(maxBuffered: 64, maxCachedResults: 128, gapTimeoutSeconds: 3.0);
		private static readonly Dictionary<ulong, PlayerQueue> _queues = new Dictionary<ulong, PlayerQueue>();

		/// <summary>Commands refused without being applied (lost, overflow): a resend gets the same answer and is never applied later.</summary>
		private static readonly Dictionary<(ulong Player, uint Session, uint Sequence), CommandResult> _refused = new Dictionary<(ulong Player, uint Session, uint Sequence), CommandResult>();
		private static readonly Queue<(ulong Player, uint Session, uint Sequence)> _refusedOrder = new Queue<(ulong Player, uint Session, uint Sequence)>();
		private static readonly HashSet<int> _obstacles = new HashSet<int>();
		private static readonly List<string> _lastRefusals = new List<string>();
		private static readonly Dictionary<PlayerCommandKind, long> _byKind = new Dictionary<PlayerCommandKind, long>();
		private static bool? _enabledOverride;
		private static bool _wasHost;
		private static double _nextGapCheck;
		private static readonly List<CommandEnvelope> _released = new List<CommandEnvelope>();
		private static readonly List<(ulong Player, uint First, uint Last)> _lost = new List<(ulong Player, uint First, uint Last)>();
		private static readonly DiagnosticLogRateLimiter<(ulong Player, PlayerCommandKind Kind, CommandReason Reason)> _refusalLogLimiter =
			new DiagnosticLogRateLimiter<(ulong, PlayerCommandKind, CommandReason)>(256);
		private static readonly DiagnosticLogRateLimiter<ulong> _staleLogLimiter = new DiagnosticLogRateLimiter<ulong>(64);

		public static long Received, Results, Accepted, Partial, Rejected, Duplicates, Reanswered, Stale, Overflows, LostAnswered, Malformed, ForwardedCells, RefusedCells;

		public const string PipelineEnv = "ONI_TOGETHER_COMMAND_PIPELINE";

		/// <summary>
		/// The TestHarness override, else ONI_TOGETHER_COMMAND_PIPELINE = 1/true/on or 0/false/off, else the host setting
		/// (Configuration Host.Server.CommandPipeline).
		/// </summary>
		public static bool Enabled => _enabledOverride ?? FromEnvironment() ?? (Configuration.Instance?.Host?.Server?.CommandPipeline ?? true);

		private static bool? FromEnvironment()
		{
			string env = System.Environment.GetEnvironmentVariable(PipelineEnv)?.Trim().ToLowerInvariant();
			if (env == "1" || env == "true" || env == "on")
				return true;
			if (env == "0" || env == "false" || env == "off")
				return false;
			return null;
		}

		/// <summary>Simulation tick: 200 ms steps of game time since the colony began (GameClock), the same on every machine.</summary>
		public static long ServerTick => GameClock.Instance != null ? (long)(GameClock.Instance.GetTime() * 5f) : 0;

		public static bool IsObstacle(int cell) => _obstacles.Count > 0 && _obstacles.Contains(cell);
		public static IReadOnlyCollection<int> Obstacles => _obstacles;
		public static void AddObstacle(int cell) => _obstacles.Add(cell);
		public static void ClearObstacles() => _obstacles.Clear();

		/// <summary>HOST: a client reported Ready; tell it which path to use.</summary>
		public static void OnClientReady(ulong connectionId)
		{
			if (!MultiplayerSession.IsHost)
				return;
			PacketSender.SendToPlayer(connectionId, new PlayerCommandModePacket { Enabled = Enabled, NewSession = true });
			DebugConsole.Log($"[Commands] Told {connectionId}: command pipeline {(Enabled ? "on" : "off (legacy packets)")}");
		}

		/// <summary>HOST (TestHarness): switch the pipeline for every client at once; null returns to the setting.</summary>
		public static void SetEnabled(bool? enabled)
		{
			_enabledOverride = enabled;
			if (MultiplayerSession.IsHost)
				PacketSender.SendToAllClients(new PlayerCommandModePacket { Enabled = Enabled });
		}

		public static void OnCommand(CommandEnvelope envelope)
		{
			CommandRunner.Ensure();
			Received++;
			if (_refused.TryGetValue((envelope.PlayerId, envelope.Session, envelope.Sequence), out var refusal))
			{
				Duplicates++;
				Reanswered++;
				Send(envelope, refusal);
				return;
			}
			var ready = new List<CommandEnvelope>();
			var verdict = _sequencer.Offer(envelope.PlayerId, envelope.Session, envelope.Sequence, envelope, MonotonicClock.Seconds, ready);
			switch (verdict)
			{
				case SequenceVerdict.Waiting:
					Duplicates++; // a resend of a command buffered behind a gap: answered once it is applied
					break;
				case SequenceVerdict.Duplicate:
					Duplicates++;
					if (IsQueued(envelope))
						break; // its result leaves this frame
					if (_sequencer.TryGetResult(envelope.PlayerId, envelope.Session, envelope.Sequence, out var cached))
					{
						Reanswered++;
						Send(envelope, cached);
					}
					else
					{
						// Skipped as lost (or answered long ago): never applied out of order. Tell the client the host's state.
						LostAnswered++;
						Refuse(envelope, CommandReason.Lost);
					}
					break;
				case SequenceVerdict.Stale:
					Stale++;
					if (_staleLogLimiter.ShouldEmit(envelope.PlayerId, MonotonicClock.Seconds, 5.0, out int suppressed))
					{
						string actor = DedicatedDiagnostics.FormatActor(envelope.PlayerId);
						DebugConsole.LogWarning($"[Commands] Rejected actor={actor} cmd={envelope} reason=stale_session{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
					}
					break;
				case SequenceVerdict.Overflow:
					Overflows++;
					Refuse(envelope, CommandReason.Overflow);
					break;
			}
			foreach (var command in ready)
				Enqueue(command);
		}

		public static void ForgetPlayer(ulong playerId)
		{
			_sequencer.Forget(playerId);
			_queues.Remove(playerId);
		}

		public static void ResetOnLevelLoad()
		{
			_sequencer.Clear();
			_queues.Clear();
			_refused.Clear();
			_refusedOrder.Clear();
			_obstacles.Clear();
			_refusalLogLimiter.Clear();
			_staleLogLimiter.Clear();
		}

		private static void Enqueue(CommandEnvelope command)
		{
			if (!_queues.TryGetValue(command.PlayerId, out var queue))
				_queues[command.PlayerId] = queue = new PlayerQueue();
			queue.Ready.Enqueue(command);
		}

		public static void Tick()
		{
			bool isHost = MultiplayerSession.IsHost;
			if (!isHost)
			{
				if (_wasHost)
				{
					_sequencer.Clear();
					_queues.Clear();
					_refused.Clear();
					_refusedOrder.Clear();
					_refusalLogLimiter.Clear();
					_staleLogLimiter.Clear();
					_wasHost = false;
				}
				return;
			}
			_wasHost = true;

			double now = MonotonicClock.Seconds;
			if (now >= _nextGapCheck)
			{
				_nextGapCheck = now + 0.25;
				_released.Clear();
				_lost.Clear();
				if (_sequencer.ExpireGaps(now, _released, _lost) > 0 || _lost.Count > 0)
				{
					foreach (var gap in _lost)
						DebugConsole.LogWarning($"[Commands] Rejected actor={DedicatedDiagnostics.FormatActor(gap.Player)} cmds=#{gap.First}..#{gap.Last} reason=gap_timeout");
					foreach (var command in _released)
						Enqueue(command);
				}
			}

			foreach (var queue in _queues.Values)
			{
				if (queue.Judging != null && queue.Judging.Frame < Time.frameCount)
				{
					var judged = queue.Judging;
					queue.Judging = null;
					Judge(judged);
				}
				if (queue.Judging == null && queue.Ready.Count > 0)
					queue.Judging = Apply(queue.Ready.Dequeue());
			}
		}

		private static Outgoing Apply(CommandEnvelope envelope)
		{
			var context = new HostApplyContext
			{
				Envelope = envelope,
				Builder = new CommandResultBuilder(envelope.Session, envelope.Sequence, envelope.Kind),
			};
			_byKind.TryGetValue(envelope.Kind, out long count);
			_byKind[envelope.Kind] = count + 1;

			var outgoing = new Outgoing { Envelope = envelope, Context = context, Tick = ServerTick, Frame = Time.frameCount };
			if (!CommandHandlers.TryGet(envelope.Kind, out var handler))
			{
				context.Builder.Fail(CommandReason.UnknownKind, envelope.Kind.ToString());
			}
			else
			{
				outgoing.Handler = handler;
				try
				{
					context.Payload = CellCommandPayload.FromBytes(envelope.Payload);
				}
				catch (System.Exception ex)
				{
					Malformed++;
					context.Builder.Fail(CommandReason.Malformed, ex.Message);
				}
				if (context.Payload != null)
				{
					using (CommandGuards.Apply())
					{
						try
						{
							handler.ApplyOnHost(context);
							outgoing.Applied = true;
						}
						catch (System.Exception ex)
						{
							DebugConsole.LogError($"[Commands] Applying {envelope} from {envelope.PlayerId} failed: {ex}");
							context.Builder.Fail(CommandReason.Failed, ex.GetType().Name);
						}
					}
				}
			}
			return outgoing;
		}

		/// <summary>A frame after <see cref="Apply"/>: compare, answer, forward.</summary>
		private static void Judge(Outgoing outgoing)
		{
			var context = outgoing.Context;
			if (outgoing.Handler != null && outgoing.Applied && !context.Builder.Failed)
			{
				using (CommandGuards.Apply())
				{
					try
					{
						outgoing.Handler.EvaluateOnHost(context);
					}
					catch (System.Exception ex)
					{
						DebugConsole.LogError($"[Commands] Judging {outgoing.Envelope} failed: {ex}");
						if (context.Builder.Entries == 0)
							context.Builder.Fail(CommandReason.Failed, ex.GetType().Name);
					}
				}
			}
			// A command refused as a whole still lists its cells with the host's state, so the client reverts them.
			if (context.Builder.Failed && context.Builder.Entries == 0 && context.Payload != null && outgoing.Handler != null)
				ListRefusals(outgoing.Handler, context.Payload, context.Builder, context.Builder.Reason);
			Finish(outgoing);
		}

		private static void ListRefusals(IPlayerCommandHandler handler, CellCommandPayload payload, CommandResultBuilder builder, CommandReason reason)
		{
			var cells = handler as CellCommandHandler;
			for (int i = 0; i < payload.Entries.Count; i++)
			{
				var entry = payload.Entries[i];
				if (!Grid.IsValidCell(entry.Cell))
					continue;
				byte[] core = null, extra = null;
				try
				{
					core = handler.ReadCore(entry.Cell, payload.Header, entry.Data);
					extra = cells?.ReadExtraOf(entry.Cell, payload.Header, entry.Data, core);
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[Commands] Reading cell {entry.Cell} for a refusal failed: {ex.Message}");
				}
				builder.Rejected(i, entry.Cell, reason, null, core, extra);
			}
		}

		/// <summary>Answers a command that is not applied: rejected, with the host's current state of every cell it lists.</summary>
		private static void Refuse(CommandEnvelope envelope, CommandReason reason)
		{
			var builder = new CommandResultBuilder(envelope.Session, envelope.Sequence, envelope.Kind);
			CellCommandPayload payload = null;
			try { payload = CellCommandPayload.FromBytes(envelope.Payload); }
			catch (System.Exception) { }
			if (payload != null && CommandHandlers.TryGet(envelope.Kind, out var handler))
				ListRefusals(handler, payload, builder, reason);
			if (builder.Entries == 0)
				builder.Fail(reason, null);
			var result = builder.Build(ServerTick);
			var key = (envelope.PlayerId, envelope.Session, envelope.Sequence);
			if (!_refused.ContainsKey(key))
				_refusedOrder.Enqueue(key);
			_refused[key] = result;
			while (_refusedOrder.Count > 256)
				_refused.Remove(_refusedOrder.Dequeue());
			Send(envelope, result);
			NoteRefusal(envelope, result);
		}

		private static void Finish(Outgoing outgoing)
		{
			var envelope = outgoing.Envelope;
			var context = outgoing.Context;

			var result = context.Builder.Build(outgoing.Tick);
			_sequencer.StoreResult(envelope.PlayerId, envelope.Session, envelope.Sequence, result);
			Send(envelope, result);
			switch (result.Status)
			{
				case CommandStatus.Accepted: Accepted++; break;
				case CommandStatus.Partial: Partial++; break;
				default: Rejected++; break;
			}
			RefusedCells += result.RejectedCount;
			if (result.Status != CommandStatus.Accepted)
				NoteRefusal(envelope, result);
			// Slice 3a: the cells an accepted dig / build / deconstruct / mop touches (and their ring) are hot for 10 steps.
			if (result.Status != CommandStatus.Rejected && context.Forward.Count > 0 && Networking.Synchronization.HotCells.Enabled
				&& ChangesCells(envelope.Kind))
			{
				for (int i = 0; i < context.Forward.Count; i++)
					Networking.Synchronization.HotCells.Promote(context.Forward[i].Cell, 1, Shared.Sync.HotClass.Hot,
						Shared.Sync.HotCellThresholds.HotSteps, Shared.Sync.HotSource.Command);
			}

			if (context.Forward.Count > 0 && context.Payload != null)
			{
				ForwardedCells += context.Forward.Count;
				var applied = new PlayerCommandAppliedPacket
				{
					OriginId = envelope.PlayerId,
					Sequence = envelope.Sequence,
					Kind = envelope.Kind,
					ServerTick = outgoing.Tick,
					Header = context.Payload.Header,
					Entries = context.Forward,
				};
				PacketSender.SendToAllExcluding(applied, new HashSet<ulong> { MultiplayerSession.HostUserID, envelope.PlayerId });
			}
		}

		/// <summary>Slice 3a: command kinds whose targets change cells (dig, mop, build, utility build, deconstruct, building actions).</summary>
		private static bool ChangesCells(PlayerCommandKind kind) =>
			kind == PlayerCommandKind.Dig || kind == PlayerCommandKind.Mop || kind == PlayerCommandKind.Build
			|| kind == PlayerCommandKind.UtilityBuild || kind == PlayerCommandKind.Deconstruct || kind == PlayerCommandKind.BuildingAction;

		private static void Send(CommandEnvelope envelope, CommandResult result)
		{
			Results++;
			PacketSender.SendToPlayer(envelope.PlayerId, new PlayerCommandResultPacket { Result = result });
		}

		/// <summary>Accepted by the sequencer but not answered yet (waiting, or being judged).</summary>
		private static bool IsQueued(CommandEnvelope envelope)
		{
			if (!_queues.TryGetValue(envelope.PlayerId, out var queue))
				return false;
			if (Same(queue.Judging?.Envelope, envelope))
				return true;
			foreach (var waiting in queue.Ready)
			{
				if (Same(waiting, envelope))
					return true;
			}
			return false;
		}

		private static bool Same(CommandEnvelope a, CommandEnvelope b)
		{
			return a != null && a.PlayerId == b.PlayerId && a.Session == b.Session && a.Sequence == b.Sequence;
		}

		private static int Waiting()
		{
			int count = 0;
			foreach (var queue in _queues.Values)
				count += queue.Ready.Count + (queue.Judging != null ? 1 : 0);
			return count;
		}

		internal static int NetIdOf(GameObject go)
		{
			if (go == null)
				return 0;
			var identity = go.GetExistingNetIdentity();
			if (identity != null && identity.NetId != 0)
				return identity.NetId;
			return go.GetComponent<Building>() != null ? NetIdHelper.GetDeterministicBuildingId(go) : 0;
		}

		private static void NoteRefusal(CommandEnvelope envelope, CommandResult result)
		{
			string actor = DedicatedDiagnostics.FormatActor(envelope.PlayerId);
			string reasonDesc = result.Describe();
			string line = $"{System.DateTime.UtcNow:HH:mm:ss} {actor} {envelope} {reasonDesc}";
			_lastRefusals.Add(line);
			if (_lastRefusals.Count > 12)
				_lastRefusals.RemoveAt(0);
			if (_refusalLogLimiter.ShouldEmit((envelope.PlayerId, envelope.Kind, result.Reason), MonotonicClock.Seconds, 2.0, out int suppressed))
			{
				DebugConsole.Log($"[Commands] Rejected actor={actor} cmd={envelope} status={result.Status} reason={reasonDesc} rejectedCells={result.RejectedCount}/{result.EntryCount}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
			}
		}

		public static string Describe()
		{
			var totals = _sequencer.Totals();
			var sb = new StringBuilder();
			sb.Append($"host enabled={Enabled} players={_sequencer.PlayerCount} received={Received} applied={totals.Applied} results={Results}");
			sb.Append($" accepted={Accepted} partial={Partial} rejected={Rejected} refusedCells={RefusedCells} forwardedCells={ForwardedCells}");
			sb.Append($" duplicates={Duplicates} reanswered={Reanswered} lostAnswered={LostAnswered} lostSeq={totals.Lost} stale={Stale} overflow={Overflows} malformed={Malformed}");
			sb.Append($" queued={Waiting()} obstacles={_obstacles.Count}");
			foreach (var player in _sequencer.Players)
				sb.Append($" p{player}:next={_sequencer.NextExpected(player)},buffered={_sequencer.BufferedCount(player)}");
			if (_byKind.Count > 0)
			{
				sb.Append(" kinds=");
				foreach (var pair in _byKind)
					sb.Append(CommandText.Describe(pair.Key)).Append(':').Append(pair.Value).Append(' ');
			}
			if (_lastRefusals.Count > 0)
				sb.Append(" | last refusals: ").Append(string.Join(" ; ", _lastRefusals));
			return sb.ToString();
		}

		public static Dictionary<string, object> Snapshot()
		{
			var totals = _sequencer.Totals();
			var kinds = new Dictionary<string, long>();
			foreach (var pair in _byKind)
				kinds[CommandText.Describe(pair.Key)] = pair.Value;
			return new Dictionary<string, object>
			{
				["enabled"] = Enabled,
				["players"] = _sequencer.PlayerCount,
				["received"] = Received,
				["applied"] = totals.Applied,
				["results"] = Results,
				["accepted"] = Accepted,
				["partial"] = Partial,
				["rejected"] = Rejected,
				["refusedCells"] = RefusedCells,
				["forwardedCells"] = ForwardedCells,
				["duplicates"] = Duplicates,
				["reanswered"] = Reanswered,
				["lostAnswered"] = LostAnswered,
				["lostSequences"] = totals.Lost,
				["stale"] = Stale,
				["overflow"] = Overflows,
				["malformed"] = Malformed,
				["queued"] = Waiting(),
				["obstacles"] = new List<int>(_obstacles),
				["kinds"] = kinds,
				["lastRefusals"] = new List<string>(_lastRefusals),
			};
		}
	}
}
