using System.Collections.Generic;
using System.Text;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using Shared.Commands;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Client side of the command pipeline. The tool patches still let the vanilla tool act locally (the player sees the
	/// result at once) and hand the cell and the data the host needs to <see cref="Capture"/>. Entries of one kind and
	/// header are batched for 100 ms and sent as one command with the next sequence number, at least a frame after the
	/// last of them, when the client's resulting state of each cell is read as its prediction (sites of rotatable
	/// buildings claim their cells in OnSpawn, removals are deferred destroys). The pending table keeps the command until
	/// the host's result arrives. Rejected and diverged cells are brought to the host's state, unless a newer command of
	/// this client still waits for the same cell.
	/// </summary>
	internal static class CommandClient
	{
		private sealed class Sent
		{
			public CommandEnvelope Envelope;
			public CellCommandPayload Payload;
			public int Part;
		}

		private sealed class Link
		{
			public CellCommandHandler Handler;
			public int Cell;
			public byte[] Header;
			public byte[] Data;
			public int NetId;
			public byte[] HostState;
			public int Frame;
			public int Tries;
		}

		public const double BatchSeconds = 0.025;
		public const int MaxBatchEntries = 256;
		public const double ResendSeconds = 3.0;
		public const int MaxSends = 3;
		public const double TimeoutSeconds = 15.0;

		private static readonly PendingCommandTable _table = new PendingCommandTable(maxPending: 4096, keepRejections: 16);
		private static readonly List<Link> _links = new List<Link>();
		private static readonly System.Random _random = new System.Random();
		private sealed class Outbox
		{
			public CommandBatch Batch;
			public int LastCaptureFrame;
		}

		private static Outbox _open;
		private static readonly Queue<Outbox> _closed = new Queue<Outbox>();
		private static bool _wasClient;
		private static double _nextCheck;

		public static long Converged, ConvergeSkipped, ConvergeFailed, Replicated, ReplicaSkipped, Linked, Relinked, LinkMisses, TimedOutCommands;

		/// <summary>Set by the host (<see cref="PlayerCommandModePacket"/>); until then the legacy packets are used.</summary>
		public static bool Enabled { get; private set; }

		/// <summary>True when a tool patch should hand its action to the pipeline instead of sending a legacy packet.</summary>
		public static bool Routes => Enabled && MultiplayerSession.IsClient && !CommandGuards.Applying;

		public static PendingCommandTable Table => _table;

		/// <summary>
		/// The host's choice. <paramref name="newSession"/>: the client just (re)entered the game (join, reconnect after a
		/// reload), so sequences restart and what was still pending belongs to the old world. A live switch keeps the
		/// session: commands in flight are still answered.
		/// </summary>
		public static void OnMode(bool enabled, bool newSession)
		{
			CommandRunner.Ensure();
			if (newSession)
			{
				// Captured in the world before the reload: their cells and predictions mean nothing now.
				_open = null;
				_closed.Clear();
			}
			Flush();
			Enabled = enabled;
			if (newSession || _table.Session == 0)
			{
				uint session = (uint)_random.Next(1, int.MaxValue) ^ ((uint)_random.Next() << 1);
				if (session == 0)
					session = 1;
				_table.Reset(session);
				_links.Clear();
			}
			DebugConsole.Log($"[Commands] Host says: command pipeline {(enabled ? "on" : "off")}; session {_table.Session:x8}");
		}

		/// <summary>Adds one cell to the open batch (a new batch when the kind or header differs).</summary>
		public static void Capture(PlayerCommandKind kind, byte[] header, int cell, byte[] data)
		{
			CommandRunner.Ensure();
			if (_open != null && !_open.Batch.Accepts(kind, header))
				Flush();
			if (_open == null)
				_open = new Outbox { Batch = new CommandBatch(kind, header, MonotonicClock.Seconds) };
			_open.Batch.Add(cell, null, data);
			_open.LastCaptureFrame = Time.frameCount;
			if (_open.Batch.Count >= MaxBatchEntries)
				Flush();
		}

		/// <summary>
		/// All cells of one action as one command (a wire path: its cells must be built together), past the usual batch
		/// size up to <see cref="CellCommandPayload.MaxEntries"/>.
		/// </summary>
		public static void CaptureAll(PlayerCommandKind kind, byte[] header, IList<int> cells)
		{
			CommandRunner.Ensure();
			Flush();
			var outbox = new Outbox { Batch = new CommandBatch(kind, header, MonotonicClock.Seconds), LastCaptureFrame = Time.frameCount };
			for (int i = 0; i < cells.Count && i < CellCommandPayload.MaxEntries; i++)
				outbox.Batch.Add(cells[i], null, System.Array.Empty<byte>());
			if (outbox.Batch.Count > 0)
				_closed.Enqueue(outbox);
		}

		/// <summary>A command of its own: closed at once (behind the open batch, to keep the player's order), sent next frame.</summary>
		public static void SendNow(PlayerCommandKind kind, byte[] header, int cell, byte[] data)
		{
			Flush();
			Capture(kind, header, cell, data);
			Flush();
		}

		/// <summary>Closes the open batch; closed batches leave in order once a frame has passed since their last cell.</summary>
		public static void Flush()
		{
			if (_open != null && _open.Batch.Count > 0)
				_closed.Enqueue(_open);
			_open = null;
		}

		private static void Send(CommandBatch batch)
		{
			if (!CommandHandlers.TryGet(batch.Kind, out var handler))
				return;
			foreach (var entry in batch.Payload.Entries)
			{
				try
				{
					entry.Predicted = Grid.IsValidCell(entry.Cell) ? handler.ReadCore(entry.Cell, batch.Payload.Header, entry.Data) : System.Array.Empty<byte>();
				}
				catch (System.Exception ex)
				{
					entry.Predicted = System.Array.Empty<byte>();
					DebugConsole.LogWarning($"[Commands] Reading the predicted state of cell {entry.Cell} ({batch.Kind}) failed: {ex.Message}");
				}
			}
			uint sequence = _table.Allocate();
			var envelope = new CommandEnvelope
			{
				PlayerId = MultiplayerSession.LocalUserID,
				Session = _table.Session,
				Sequence = sequence,
				Kind = batch.Kind,
				Payload = batch.Payload.ToBytes(),
			};
			// A setting command holds one setting: which one, so a newer change of another setting does not hold its result back.
			int part = batch.Kind == PlayerCommandKind.Setting && batch.Payload.Entries.Count == 1 ? SettingCommandHandler.PartOf(batch.Payload.Entries[0].Data) : 0;
			_table.Add(sequence, batch.Kind, batch.Payload.DistinctCells(), MonotonicClock.Seconds, new Sent { Envelope = envelope, Payload = batch.Payload, Part = part }, part);
			PacketSender.SendToHost(new PlayerCommandPacket { Envelope = envelope });
		}

		public static void ResetOnLevelLoad()
		{
			_open = null;
			_closed.Clear();
			_links.Clear();
			_table.Reset(_table.Session + 1);
		}

		public static void Tick()
		{
			if (!MultiplayerSession.IsClient)
			{
				if (_wasClient)
				{
					_open = null;
					_closed.Clear();
					_links.Clear();
					_table.Reset(_table.Session + 1);
					Enabled = false;
					_wasClient = false;
				}
				return;
			}
			_wasClient = true;
			double now = MonotonicClock.Seconds;
			// Flush single-entry commands on the next frame (<= 16 ms) while keeping drag-paint batches coalescing up to BatchSeconds (25 ms).
			if (_open != null && (_open.Batch.IsDue(now, BatchSeconds, MaxBatchEntries)
				|| (_open.Batch.Count == 1 && _open.LastCaptureFrame < Time.frameCount)))
				Flush();
			while (_closed.Count > 0 && _closed.Peek().LastCaptureFrame < Time.frameCount)
				Send(_closed.Dequeue().Batch);
			if (_links.Count > 0)
				ProcessLinks();
			if (now < _nextCheck || _table.Count == 0)
				return;
			_nextCheck = now + 0.25;

			foreach (var entry in _table.DueForResend(now, ResendSeconds, MaxSends))
			{
				if (entry.Tag is Sent sent)
				{
					DebugConsole.LogWarning($"[Commands] No answer to {sent.Envelope} after {now - entry.SentAt:F1}s; sending it again (attempt {entry.Attempts})");
					PacketSender.SendToHost(new PlayerCommandPacket { Envelope = sent.Envelope });
				}
			}
			foreach (var entry in _table.Expire(now, TimeoutSeconds))
			{
				TimedOutCommands++;
				var sent = entry.Tag as Sent;
				DebugConsole.LogWarning($"[Commands] Gave up on {sent?.Envelope?.ToString() ?? entry.Sequence.ToString()} ({entry.Cells.Length} cells): no answer in {TimeoutSeconds:F0}s");
				if (entry.Cells.Length > 0)
					CommandFeedback.Show(entry.Cells[0], "No answer from the host");
			}
		}

		public static void OnResult(CommandResult result)
		{
			if (!_table.TryComplete(result, MonotonicClock.Seconds, out var entry))
			{
				DebugConsole.Log($"[Commands] Result for {result.Kind}#{result.Sequence} ignored (not pending in session {_table.Session:x8})");
				return;
			}
			var sent = entry.Tag as Sent;
			if (result.Status != CommandStatus.Accepted || result.DivergedCount > 0)
				DebugConsole.Log($"[Commands] {sent?.Envelope?.ToString() ?? result.Sequence.ToString()} {result.Describe()} tick={result.ServerTick}");
			if (sent == null || !CommandHandlers.TryGet(result.Kind, out var handler))
				return;

			var cellHandler = handler as CellCommandHandler;
			var batchHandler = handler as IBatchConverge;
			var batch = batchHandler != null ? new List<ConvergeItem>() : null;
			var entries = sent.Payload.Entries;
			int shownCell = -1;
			using (CommandGuards.Apply())
			{
				foreach (var outcome in result.Cells)
				{
					if (outcome.Index < 0 || outcome.Index >= entries.Count)
						continue;
					var own = entries[outcome.Index];
					if (outcome.Result == CellResult.Rejected && shownCell < 0)
						shownCell = outcome.Cell;
					if (outcome.Result == CellResult.Matched)
					{
						if (outcome.NetId != 0 && cellHandler != null)
							QueueLink(cellHandler, outcome.Cell, sent.Payload.Header, own.Data, outcome.NetId, own.Predicted);
						continue;
					}
					if (_table.HasNewerTouching(outcome.Cell, result.Sequence, result.Kind, sent.Part))
					{
						ConvergeSkipped++;
						continue;
					}
					if (batch != null)
					{
						batch.Add(new ConvergeItem { Cell = outcome.Cell, Data = own.Data, State = outcome.State, Extra = outcome.Extra, NetId = outcome.NetId });
						if (outcome.NetId != 0 && cellHandler != null)
							QueueLink(cellHandler, outcome.Cell, sent.Payload.Header, own.Data, outcome.NetId, outcome.State);
						continue;
					}
					try
					{
						handler.Converge(outcome.Cell, sent.Payload.Header, own.Data, outcome.State, outcome.Extra, outcome.NetId);
						Converged++;
						if (outcome.NetId != 0 && cellHandler != null)
							QueueLink(cellHandler, outcome.Cell, sent.Payload.Header, own.Data, outcome.NetId, outcome.State);
					}
					catch (System.Exception ex)
					{
						ConvergeFailed++;
						DebugConsole.LogWarning($"[Commands] Correcting cell {outcome.Cell} after {result.Kind}#{result.Sequence} failed: {ex}");
					}
				}
				if (batch != null && batch.Count > 0)
					RunBatch(batchHandler, sent.Payload.Header, batch, $"{result.Kind}#{result.Sequence}");
			}
			if (result.Status != CommandStatus.Accepted)
			{
				if (shownCell < 0 && entries.Count > 0)
					shownCell = entries[0].Cell;
				string why = CommandText.Describe(result.Reason);
				if (!string.IsNullOrEmpty(result.ReasonText))
					why = result.ReasonText;
				string prefix = result.Status == CommandStatus.Partial ? $"{result.RejectedCount}/{result.EntryCount} refused: " : "Refused: ";
				CommandFeedback.Show(shownCell, prefix + why);
			}
		}

		/// <summary>Another player's command as the host applied it: bring those cells to the host's state.</summary>
		public static void OnApplied(PlayerCommandAppliedPacket packet)
		{
			if (!CommandHandlers.TryGet(packet.Kind, out var handler))
				return;
			var cellHandler = handler as CellCommandHandler;
			var batchHandler = handler as IBatchConverge;
			var batch = batchHandler != null ? new List<ConvergeItem>() : null;
			using (CommandGuards.Apply())
			{
				foreach (var entry in packet.Entries)
				{
					if (!Grid.IsValidCell(entry.Cell))
						continue;
					// One of this client's own commands for the cell is still in flight; its result settles the cell.
					if (_table.HasNewerTouching(entry.Cell, 0, packet.Kind))
					{
						ReplicaSkipped++;
						continue;
					}
					if (batch != null)
					{
						batch.Add(new ConvergeItem { Cell = entry.Cell, Data = entry.Data, State = entry.State, Extra = entry.Extra, NetId = entry.NetId });
						if (entry.NetId != 0 && cellHandler != null)
							QueueLink(cellHandler, entry.Cell, packet.Header, entry.Data, entry.NetId, entry.State);
						continue;
					}
					try
					{
						handler.Converge(entry.Cell, packet.Header, entry.Data, entry.State, entry.Extra, entry.NetId);
						Replicated++;
						if (entry.NetId != 0 && cellHandler != null)
							QueueLink(cellHandler, entry.Cell, packet.Header, entry.Data, entry.NetId, entry.State);
					}
					catch (System.Exception ex)
					{
						ConvergeFailed++;
						DebugConsole.LogWarning($"[Commands] Replicating {packet.Kind} of {packet.OriginId} at {entry.Cell} failed: {ex}");
					}
				}
				if (batch != null && batch.Count > 0)
				{
					RunBatch(batchHandler, packet.Header, batch, $"{packet.Kind} of {packet.OriginId}");
					Replicated += batch.Count;
				}
			}
		}

		private static void RunBatch(IBatchConverge handler, byte[] header, List<ConvergeItem> items, string what)
		{
			try
			{
				handler.ConvergeBatch(header, items);
				Converged += items.Count;
			}
			catch (System.Exception ex)
			{
				ConvergeFailed += items.Count;
				DebugConsole.LogWarning($"[Commands] Correcting {items.Count} cells of {what} failed: {ex}");
			}
		}

		private static void QueueLink(CellCommandHandler handler, int cell, byte[] header, byte[] data, int netId, byte[] hostState)
		{
			_links.Add(new Link { Handler = handler, Cell = cell, Header = header, Data = data, NetId = netId, HostState = hostState, Frame = Time.frameCount });
		}

		public static long LinkKindMismatches, LinkRefused;

		private const int LinkTries = 10;
		private const double LinkResyncSeconds = 10.0;
		private static readonly Dictionary<int, double> _linkResyncAsked = new Dictionary<int, double>();

		/// <summary>
		/// Gives each local object of an applied entry the host object's NetId. Objects created this frame register
		/// their own (deterministic) NetId when they spawn, so this waits a frame and retries a few times.
		/// <see cref="CommandLinkRules"/> decides: the NetId only goes to the object the request identified, never onto
		/// a NetId another live object holds, and onto a cell guess only when it is that object's own NetId.
		/// </summary>
		private static void ProcessLinks()
		{
			for (int i = 0; i < _links.Count; i++)
			{
				var link = _links[i];
				if (link.Frame >= Time.frameCount)
					continue;
				bool done;
				try
				{
					done = ProcessLink(link);
				}
				catch (System.Exception ex)
				{
					// One bad link must not hold back the ones behind it every frame.
					done = true;
					LinkMisses++;
					DebugConsole.LogWarning($"[Commands] Linking at {link.Cell} to host NetId {link.NetId} failed and was dropped: {ex.Message}");
				}
				if (done)
					_links.RemoveAt(i--);
			}
		}

		/// <summary>True when the link is settled (linked, already linked or given up).</summary>
		private static bool ProcessLink(Link link)
		{
			var go = link.Handler.FindLocal(link.Cell, link.Header, link.Data, out var source);
			var identity = go != null ? go.GetExistingNetIdentity() : null;
			bool spawned = identity != null && identity.isSpawned && identity.NetId != 0;
			if (!spawned)
			{
				if (++link.Tries < LinkTries)
					return false;
				LinkMisses++;
				return true;
			}

			bool differs = identity.NetId != link.NetId;
			// The host's NetId is of the kind it has in the cell (site or finished building); giving it to the other
			// kind here misdirected the host's construction work and orphaned the real building (BuildLinkRules).
			bool kindMatches = !differs || link.Handler.CanLink(go, link.HostState);
			bool heldByOther = differs && NetworkIdentityRegistry.TryGetOtherLiveHolder(link.NetId, identity, out _);
			int ownNetId = differs && source == LinkTargetSource.CellGuess ? NetIdHelper.GetDeterministicBuildingId(go) : 0;
			var decision = CommandLinkRules.Decide(source, identity.NetId, link.NetId, ownNetId, heldByOther, kindMatches);
			switch (decision)
			{
				case LinkDecision.AlreadyLinked:
					Linked++;
					return true;
				case LinkDecision.Link:
					DebugConsole.Log($"[Commands] Linking {go.name} at {link.Cell}: NetId {identity.NetId} -> host {link.NetId}");
					identity.OverrideNetId(link.NetId);
					Relinked++;
					Linked++;
					return true;
			}

			// The right object may still spawn, or the other holder may be on its way out: look again for a few frames.
			if (++link.Tries < LinkTries)
				return false;
			if (decision == LinkDecision.KindMismatch)
			{
				LinkKindMismatches++;
				DebugConsole.Log($"[Commands] Not linking {go.name} at {link.Cell} to host NetId {link.NetId}: {CommandLinkRules.Describe(decision)}");
				return true;
			}
			LinkRefused++;
			DebugConsole.LogWarning($"[Commands] Not linking {go.name} (NetId {identity.NetId}, found by {source}) at {link.Cell} to host NetId {link.NetId}: {CommandLinkRules.Describe(decision)}");
			RequestLinkResync(link.Cell);
			return true;
		}

		/// <summary>
		/// A refused link means this client and the host disagree about what is in the cell: ask the host for the
		/// cell's chunk (the entity reconciler's own request, at most once per chunk in <see cref="LinkResyncSeconds"/>).
		/// </summary>
		private static void RequestLinkResync(int cell)
		{
			try
			{
				if (!MultiplayerSession.IsClient || !Grid.IsValidCell(cell) || Grid.WidthInCells <= 0)
					return;
				int chunk = Shared.Sync.EntityDigest.ChunkOf(cell, Grid.WidthInCells);
				double now = MonotonicClock.Seconds;
				if (_linkResyncAsked.TryGetValue(chunk, out double asked) && now - asked < LinkResyncSeconds)
					return;
				if (_linkResyncAsked.Count >= 256)
					_linkResyncAsked.Clear();
				_linkResyncAsked[chunk] = now;
				PacketSender.SendToHost(new ONI_Together.Networking.Packets.World.EntityResyncRequestPacket
				{
					RequesterId = MultiplayerSession.LocalUserID,
					Chunks = new List<int> { chunk },
				});
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[Commands] Asking the host to resync cell {cell} failed: {ex.Message}");
			}
		}

		public static string Describe()
		{
			var sb = new StringBuilder();
			sb.Append($"client enabled={Enabled} ").Append(_table.Describe(MonotonicClock.Seconds));
			sb.Append($" batch={(_open != null ? _open.Batch.Count : 0)} closed={_closed.Count} converged={Converged} convergeSkipped={ConvergeSkipped} convergeFailed={ConvergeFailed}");
			sb.Append($" replicated={Replicated} replicaSkipped={ReplicaSkipped} linked={Linked} relinked={Relinked} linkMisses={LinkMisses} linkKindMismatches={LinkKindMismatches} linkRefused={LinkRefused} teardownDropped={TeardownGuard.Suppressed} pendingLinks={_links.Count}");
			if (_table.Rejections.Count > 0)
			{
				sb.Append(" | last rejections:");
				foreach (var r in _table.Rejections)
					sb.Append($" {CommandText.Describe(r.Kind)}#{r.Sequence} {r.Status} {r.RejectedCells}/{r.Entries} {CommandText.Describe(r.Reason)}{(r.Text.Length > 0 ? " (" + r.Text + ")" : string.Empty)} cell={r.FirstCell};");
			}
			return sb.ToString();
		}

		public static Dictionary<string, object> Snapshot()
		{
			double now = MonotonicClock.Seconds;
			var rejections = new List<object>();
			foreach (var r in _table.Rejections)
			{
				rejections.Add(new Dictionary<string, object>
				{
					["seq"] = r.Sequence,
					["kind"] = CommandText.Describe(r.Kind),
					["status"] = r.Status.ToString(),
					["reason"] = r.Reason.ToString(),
					["text"] = r.Text,
					["rejectedCells"] = r.RejectedCells,
					["entries"] = r.Entries,
					["cell"] = r.FirstCell,
					["ageSeconds"] = System.Math.Round(r.Age, 3),
				});
			}
			return new Dictionary<string, object>
			{
				["enabled"] = Enabled,
				["session"] = _table.Session.ToString("x8"),
				["sent"] = _table.Sent,
				["pending"] = _table.Count,
				["accepted"] = _table.Accepted,
				["partial"] = _table.Partial,
				["rejected"] = _table.Rejected,
				["timedOut"] = _table.TimedOut,
				["resent"] = _table.Resent,
				["abandoned"] = _table.Abandoned,
				["dropped"] = _table.Dropped,
				["unknownResults"] = _table.UnknownResults,
				["rejectedCells"] = _table.RejectedCells,
				["correctedCells"] = _table.CorrectedCells,
				["lost"] = _table.Sent - _table.Accounted,
				["oldestPendingSeconds"] = System.Math.Round(_table.OldestAge(now), 3),
				["lastRttMs"] = System.Math.Round(_table.LastRoundTrip * 1000, 1),
				["maxRttMs"] = System.Math.Round(_table.MaxRoundTrip * 1000, 1),
				["converged"] = Converged,
				["convergeSkipped"] = ConvergeSkipped,
				["convergeFailed"] = ConvergeFailed,
				["replicated"] = Replicated,
				["replicaSkipped"] = ReplicaSkipped,
				["linked"] = Linked,
				["relinked"] = Relinked,
				["linkMisses"] = LinkMisses,
				["linkKindMismatches"] = LinkKindMismatches,
				["linkRefused"] = LinkRefused,
				["teardownDropped"] = TeardownGuard.Suppressed,
				["lastRejections"] = rejections,
			};
		}
	}

	/// <summary>The short pop-up over a cell the host refused.</summary>
	internal static class CommandFeedback
	{
		private static double _lastShown = double.NegativeInfinity;

		public static void Show(int cell, string text)
		{
			DebugConsole.Log($"[Commands] {text} (cell {cell})");
			if (PopFXManager.Instance == null || !Grid.IsValidCell(cell))
				return;
			double now = MonotonicClock.Seconds;
			if (now - _lastShown < 0.25)
				return;
			_lastShown = now;
			PopFXManager.Instance.SpawnFX(PopFXManager.Instance.sprite_Negative, text, null, Grid.CellToPosCBC(cell, Grid.SceneLayer.Front));
		}
	}

	/// <summary>Per-frame driver of the pipeline (created on first use, survives scene changes).</summary>
	internal sealed class CommandRunner : MonoBehaviour
	{
		private static CommandRunner _instance;

		public static void Ensure()
		{
			if (_instance != null)
				return;
			var go = new GameObject("OniTogether_Commands");
			DontDestroyOnLoad(go);
			_instance = go.AddComponent<CommandRunner>();
		}

		private void Update()
		{
			try
			{
				CommandGuards.Recover();
				CommandHost.Tick();
				CommandClient.Tick();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[Commands] Tick failed: {ex}");
			}
		}
	}
}
