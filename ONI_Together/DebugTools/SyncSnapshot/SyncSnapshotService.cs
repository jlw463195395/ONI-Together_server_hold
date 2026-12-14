using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Events;
using Shared.Diagnostics;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.DebugTools.SyncSnapshot
{
	/// <summary>
	/// Synchronized sync snapshot: the host pauses, every client confirms it has applied the host's ordered stream up to
	/// that point, every peer writes the same dump, clients upload theirs within a byte budget, the host diffs them.
	/// Diagnostic only: it reads game state, never changes it, logs warnings at worst (ONI shows any logged error as a
	/// crash screen), and every wait has a timeout. Commands: "snapshot start [TAG] [rate=KB] [hold]", "snapshot cancel",
	/// "snapshot status", "snapshot list", "snapshot report TAG", "snapshot diff TAG" (console, chat, bridge, harness).
	/// </summary>
	internal static partial class SyncSnapshotService
	{
		internal const int DefaultRateKB = 64, MinRateKB = 8, MaxRateKB = 2048;
		internal const double SettleSeconds = 1.5, PauseWaitSeconds = 5, ClientCaptureWaitSeconds = 60;
		internal const int MinSettleFrames = 15;

		private static HostSession _host;
		private static ClientSession _client;
		private static int _pumpGeneration;
		private static bool _pumpActive;
		internal static volatile string LastResult = "";

		internal static void SafeCall(string what, System.Action action)
		{
			try { action(); }
			catch (Exception ex) { DebugConsole.LogWarning($"[SyncSnapshot] {what} failed: {ex.GetType().Name}: {ex.Message}"); }
		}

		internal static string Describe()
		{
			if (_host != null) return _host.Describe();
			if (_client != null) return _client.Describe();
			return "idle" + (string.IsNullOrEmpty(LastResult) ? "" : "; last: " + LastResult);
		}

		/// <summary>"snapshot ..." from the dedicated console/chat/bridge (args without the command name) or the harness.</summary>
		internal static string HandleCommand(string[] args)
		{
			try
			{
				string sub = args != null && args.Length > 0 ? args[0].ToLowerInvariant() : "status";
				switch (sub)
				{
					case "start":
					case "take":
					{
						string tag = "";
						int rateKB = DefaultRateKB;
						bool hold = false;
						foreach (var arg in args.Skip(1))
						{
							if (arg.StartsWith("rate=", StringComparison.OrdinalIgnoreCase) && int.TryParse(arg.Substring(5), NumberStyles.Integer, CultureInfo.InvariantCulture, out int kb)) rateKB = kb;
							else if (arg.StartsWith("tag=", StringComparison.OrdinalIgnoreCase)) tag = arg.Substring(4);
							else if (arg.Equals("hold", StringComparison.OrdinalIgnoreCase)) hold = true;
							else if (tag.Length == 0) tag = arg;
						}
						return Start(tag, rateKB, hold);
					}
					case "cancel":
					case "stop":
						return Cancel("cancelled by command");
					case "status":
						return Describe();
					case "list":
						return SyncSnapshotFiles.ListText();
					case "report":
						return args.Length > 1 ? SyncSnapshotFiles.ReportText(args[1], 4000) : "usage: snapshot report TAG";
					case "diff":
						return args.Length > 1 ? HostSession.Rediff(args[1]) : "usage: snapshot diff TAG";
					default:
						return "usage: snapshot start [TAG|tag=TAG] [rate=KB] [hold] | cancel | status | list | report TAG | diff TAG";
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[SyncSnapshot] HandleCommand failed: {ex.GetType().Name}: {ex.Message}");
				return "snapshot error: " + ex.Message;
			}
		}

		internal static string Start(string rawTag, int rateKB, bool hold)
		{
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession) return "snapshot: only the host of a running session can take one";
			if (!PacketHandler.HasReadyWorld()) return "snapshot: no world loaded";
			if (_host != null) return "snapshot: one is already running (" + _host.Describe() + ")";
			if (GameServerHardSync.IsHardSyncInProgress) return "snapshot: a hard sync is running";
			if (ServerMode.JoinReplayManager.HasActiveSessions || ONI_Together.Networking.Packets.World.SaveFileRequestPacket.IsSnapshotInProgress)
				return "snapshot: a player is joining; try again in a moment";
			string tag = SnapshotTag.Sanitize(rawTag);
			if (tag.Length == 0) tag = "snap-" + System.DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
			int rate = Mathf.Clamp(rateKB, MinRateKB, MaxRateKB) * 1024;
			HostSession created = null;
			try
			{
				created = HostSession.Create(tag, rate, hold);
				_host = created;
				EnsurePump();
				return _host.Describe();
			}
			catch (Exception ex)
			{
				if (created != null)
				{
					created.ForceCancelNow("start failed: " + ex.Message);
					if (ReferenceEquals(_host, created)) _host = null;
				}
				DebugConsole.LogWarning($"[SyncSnapshot] Start failed: {ex.GetType().Name}: {ex.Message}");
				return "snapshot: failed to start (" + ex.Message + ")";
			}
		}

		internal static string Cancel(string reason)
		{
			if (_host != null)
			{
				string tag = _host.Tag;
				_host.Cancel(reason);
				if (!MultiplayerSession.InActiveSession || !TryEnsurePump())
				{
					_host.ForceCancelNow(reason);
					LastResult = tag + ": " + _host.Result;
					_host = null;
				}
				return "snapshot " + tag + ": " + reason;
			}
			if (_client != null) { _client.Abort(reason); _client = null; return "local snapshot upload aborted"; }
			return "no snapshot running";
		}

		internal static void OnSessionEnded()
		{
			_pumpGeneration++;
			_pumpActive = false;
			if (_host != null)
			{
				var h = _host;
				_host = null;
				SafeCall("session-end host cancel", () => h.ForceCancelNow("the session ended"));
				LastResult = h.Tag + ": " + h.Result;
			}
			if (_client != null)
			{
				var c = _client;
				_client = null;
				SafeCall("session-end client abort", () => c.Abort("the session ended"));
			}
		}

		internal static void TickFromHostUpdate()
		{
			if (_host == null && _client == null)
				return;
			if (!_pumpActive)
				SafeCall("host-update tick fallback", Tick);
		}

		// ---- packets ----

		internal static void OnControl(SyncSnapshotControlPacket p)
		{
			switch (p.Op)
			{
				case SyncSnapshotControlPacket.Prepare:
					if (_client != null && _client.Id != p.Session) _client.Abort("a new snapshot started");
					if (_client == null || _client.Id != p.Session) _client = new ClientSession(p.Session, p.Tag, p.RateBytesPerSecond);
					EnsurePump();
					break;
				case SyncSnapshotControlPacket.Capture:
					if (_client != null && _client.Id == p.Session) _client.RequestCapture(p.DetailChunks);
					break;
				case SyncSnapshotControlPacket.Cancel:
				case SyncSnapshotControlPacket.Done:
					if (_client != null && _client.Id == p.Session)
					{
						if (p.Op == SyncSnapshotControlPacket.Cancel || !_client.Uploading) { _client.Abort(p.Op == SyncSnapshotControlPacket.Cancel ? "cancelled by the host: " + p.Note : "done"); _client = null; }
					}
					break;
			}
		}

		internal static void OnReply(ulong peer, SyncSnapshotReplyPacket p) => _host?.OnReply(peer, p);

		internal static void OnChunk(ulong peer, SyncSnapshotChunkPacket p) => _host?.OnChunk(peer, p);

		// ---- frame pump (a coroutine; restarted if a scene change killed it) ----

		private static bool TryEnsurePump()
		{
			try
			{
				EnsurePump();
				return _pumpActive;
			}
			catch (Exception ex)
			{
				_pumpActive = false;
				DebugConsole.LogWarning($"[SyncSnapshot] EnsurePump failed: {ex.GetType().Name}: {ex.Message}");
				return false;
			}
		}

		private static void EnsurePump()
		{
			if (_pumpActive) return;
			int generation = ++_pumpGeneration;
			_pumpActive = true;
			try
			{
				CoroutineRunner.RunOne(Pump(generation));
			}
			catch
			{
				if (generation == _pumpGeneration) _pumpActive = false;
				throw;
			}
		}

		private static IEnumerator Pump(int generation)
		{
			try
			{
				while (generation == _pumpGeneration && (_host != null || _client != null))
				{
					SafeCall("tick", Tick);
					if (_host == null && _client == null)
						break;
					yield return null;
				}
			}
			finally
			{
				if (generation == _pumpGeneration) _pumpActive = false;
			}
		}

		private static void Tick()
		{
			double now = MonotonicClock.Seconds;
			bool inSession = MultiplayerSession.InActiveSession;
			if (_host != null)
			{
				if (!inSession || !MultiplayerSession.IsHost) _host.Cancel("the session ended");
				try { _host.Tick(now); }
				catch (Exception ex) { _host.Fail("tick: " + ex.Message); }
				if (_host.Finished) { LastResult = _host.Tag + ": " + _host.Result; _host = null; }
			}
			if (_client != null)
			{
				if (!inSession || MultiplayerSession.IsHost) { _client.Abort("the session ended"); _client = null; return; }
				try
				{
					if (_client.Tick(now)) _client = null;
				}
				catch (Exception ex)
				{
					_client.Abort("tick: " + ex.Message);
					_client = null;
				}
			}
		}

		internal static Dictionary<string, object> BaseHeader(string tag, int session, string role, string name) => new Dictionary<string, object>
		{
			["tag"] = tag,
			["session"] = session,
			["role"] = role,
			["name"] = name,
			["playerId"] = MultiplayerSession.LocalUserID,
			["dedicated"] = MultiplayerSession.IsDedicatedServer ? 1 : 0,
		};
	}
}
