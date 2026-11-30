using System.Collections.Generic;
using System.Text;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Host side of the command pipeline: orders each player's commands (<see cref="CommandSequencer{TCommand,TResult}"/>),
	/// applies them once, answers the issuing client with a <see cref="CommandResult"/> and sends every other client the
	/// host's resulting state of the cells. Results leave one frame after the command was applied, so objects the
	/// command created have spawned and registered their NetId.
	/// </summary>
	internal static class CommandHost
	{
		private sealed class Outgoing
		{
			public CommandEnvelope Envelope;
			public HostApplyContext Context;
			public long Tick;
			public int Frame;
		}

		private static readonly CommandSequencer<CommandEnvelope, CommandResult> _sequencer =
			new CommandSequencer<CommandEnvelope, CommandResult>(maxBuffered: 64, maxCachedResults: 128, gapTimeoutSeconds: 3.0);
		private static readonly List<Outgoing> _outgoing = new List<Outgoing>();
		private static readonly HashSet<int> _obstacles = new HashSet<int>();
		private static readonly List<string> _lastRefusals = new List<string>();
		private static readonly Dictionary<PlayerCommandKind, long> _byKind = new Dictionary<PlayerCommandKind, long>();
		private static bool? _enabledOverride;
		private static bool _wasHost;

		public static long Received, Results, Accepted, Partial, Rejected, Duplicates, Reanswered, Stale, Overflows, LostAnswered, Malformed, ForwardedCells, RefusedCells;

		/// <summary>The host setting (Configuration Host.Server.CommandPipeline), or the TestHarness override.</summary>
		public static bool Enabled => _enabledOverride ?? (Configuration.Instance?.Host?.Server?.CommandPipeline ?? true);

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
			var ready = new List<CommandEnvelope>();
			var verdict = _sequencer.Offer(envelope.PlayerId, envelope.Session, envelope.Sequence, envelope, Time.unscaledTime, ready);
			switch (verdict)
			{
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
					DebugConsole.LogWarning($"[Commands] Dropped {envelope} from {envelope.PlayerId}: an earlier session");
					break;
				case SequenceVerdict.Overflow:
					Overflows++;
					Refuse(envelope, CommandReason.Overflow);
					break;
			}
			foreach (var command in ready)
				Apply(command);
		}

		public static void Tick()
		{
			bool isHost = MultiplayerSession.IsHost;
			if (!isHost)
			{
				if (_wasHost)
				{
					_sequencer.Clear();
					_outgoing.Clear();
					_wasHost = false;
				}
				return;
			}
			_wasHost = true;

			var ready = new List<CommandEnvelope>();
			var lost = new List<(ulong Player, uint First, uint Last)>();
			if (_sequencer.ExpireGaps(Time.unscaledTime, ready, lost) > 0 || lost.Count > 0)
			{
				foreach (var gap in lost)
					DebugConsole.LogWarning($"[Commands] Player {gap.Player}: commands #{gap.First}..#{gap.Last} never arrived; moving on");
				foreach (var command in ready)
					Apply(command);
			}

			for (int i = 0; i < _outgoing.Count; i++)
			{
				var outgoing = _outgoing[i];
				if (outgoing.Frame >= Time.frameCount)
					continue;
				_outgoing.RemoveAt(i--);
				Finish(outgoing);
			}
		}

		private static void Apply(CommandEnvelope envelope)
		{
			var context = new HostApplyContext
			{
				Envelope = envelope,
				Builder = new CommandResultBuilder(envelope.Session, envelope.Sequence, envelope.Kind),
			};
			_byKind.TryGetValue(envelope.Kind, out long count);
			_byKind[envelope.Kind] = count + 1;

			if (!CommandHandlers.TryGet(envelope.Kind, out var handler))
			{
				context.Builder.Fail(CommandReason.UnknownKind, envelope.Kind.ToString());
			}
			else
			{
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
						}
						catch (System.Exception ex)
						{
							DebugConsole.LogError($"[Commands] Applying {envelope} from {envelope.PlayerId} failed: {ex}");
							if (context.Builder.Entries == 0)
								context.Builder.Fail(CommandReason.Failed, ex.GetType().Name);
						}
					}
				}
			}
			_outgoing.Add(new Outgoing { Envelope = envelope, Context = context, Tick = ServerTick, Frame = Time.frameCount });
		}

		/// <summary>Answers a command that is not applied: rejected, with the host's current state of every cell it lists.</summary>
		private static void Refuse(CommandEnvelope envelope, CommandReason reason)
		{
			var builder = new CommandResultBuilder(envelope.Session, envelope.Sequence, envelope.Kind);
			CellCommandPayload payload = null;
			try { payload = CellCommandPayload.FromBytes(envelope.Payload); }
			catch (System.Exception) { }
			if (payload != null && CommandHandlers.TryGet(envelope.Kind, out var handler) && handler is CellCommandHandler cells)
			{
				for (int i = 0; i < payload.Entries.Count; i++)
				{
					var entry = payload.Entries[i];
					if (!Grid.IsValidCell(entry.Cell))
						continue;
					byte[] core = cells.ReadCore(entry.Cell, payload.Header, entry.Data);
					builder.Rejected(i, entry.Cell, reason, null, core, cells.ReadExtraOf(entry.Cell, payload.Header, entry.Data, core));
				}
			}
			if (builder.Entries == 0)
				builder.Fail(reason, null);
			var result = builder.Build(ServerTick);
			Send(envelope, result);
			NoteRefusal(envelope, result);
		}

		private static void Finish(Outgoing outgoing)
		{
			var envelope = outgoing.Envelope;
			var context = outgoing.Context;
			foreach (var spawned in context.Spawned)
			{
				int netId = NetIdOf(spawned.Object);
				if (spawned.Outcome != null && spawned.Outcome.NetId == 0)
					spawned.Outcome.NetId = netId;
				if (spawned.Forwarded != null && spawned.Forwarded.NetId == 0)
					spawned.Forwarded.NetId = netId;
			}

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

		private static void Send(CommandEnvelope envelope, CommandResult result)
		{
			Results++;
			PacketSender.SendToPlayer(envelope.PlayerId, new PlayerCommandResultPacket { Result = result });
		}

		private static bool IsQueued(CommandEnvelope envelope)
		{
			foreach (var outgoing in _outgoing)
			{
				var e = outgoing.Envelope;
				if (e.PlayerId == envelope.PlayerId && e.Session == envelope.Session && e.Sequence == envelope.Sequence)
					return true;
			}
			return false;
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
			string line = $"{System.DateTime.UtcNow:HH:mm:ss} p{envelope.PlayerId} {envelope} {result.Describe()}";
			_lastRefusals.Add(line);
			if (_lastRefusals.Count > 12)
				_lastRefusals.RemoveAt(0);
			DebugConsole.Log("[Commands] " + line);
		}

		public static string Describe()
		{
			var totals = _sequencer.Totals();
			var sb = new StringBuilder();
			sb.Append($"host enabled={Enabled} players={_sequencer.PlayerCount} received={Received} applied={totals.Applied} results={Results}");
			sb.Append($" accepted={Accepted} partial={Partial} rejected={Rejected} refusedCells={RefusedCells} forwardedCells={ForwardedCells}");
			sb.Append($" duplicates={Duplicates} reanswered={Reanswered} lostAnswered={LostAnswered} lostSeq={totals.Lost} stale={Stale} overflow={Overflows} malformed={Malformed}");
			sb.Append($" queued={_outgoing.Count} obstacles={_obstacles.Count}");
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
				["queued"] = _outgoing.Count,
				["obstacles"] = new List<int>(_obstacles),
				["kinds"] = kinds,
				["lastRefusals"] = new List<string>(_lastRefusals),
			};
		}
	}
}
