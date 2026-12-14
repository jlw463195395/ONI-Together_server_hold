using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Newtonsoft.Json;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Events;
using ONI_Together.Networking.States;
using ONI_Together.ServerMode;
using Shared.Diagnostics;
using Shared.ServerMode;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.DebugTools.SyncSnapshot
{
	internal static partial class SyncSnapshotService
	{
		/// <summary>
		/// The host's run of one snapshot: Settling (pause, let it reach the clients) -> Preparing (ordered "prepare",
		/// wait for every "ready" with its cell digests) -> Capturing (pick each client's differing chunks, everyone dumps)
		/// -> Uploading (the pause ends unless "hold"; paced chunks arrive) -> Reporting (diff on a worker thread) -> Done.
		/// Every phase has a timeout; a client that misses one is left out and named in the report.
		/// </summary>
		private sealed class HostSession
		{
			private const double PrepareTimeout = 20, CaptureTimeout = 30, UploadStallSeconds = 60, ReportTimeout = 180, MaxSessionSeconds = 900;

			public readonly SyncSnapshotSessionModel Model;
			private readonly string _dir;
			private readonly int _rate;
			private readonly bool _hold;
			private readonly int _startFrame = Time.frameCount;
			private bool _holdAcquired, _wasPaused;
			private CellDigestBuilder _digest;
			private List<CellDigestEntry> _rows;
			private SyncSnapshotCapture _capture;
			private string _hostText;
			private Task _hostWrite;
			private Task<List<string>> _report;
			private double _lastProgress;
			private string _cancel;

			public bool Finished { get; private set; }
			public string Result { get; private set; } = "";
			public string Tag => Model.Tag;

			private HostSession(string tag, string dir, int rate, bool hold)
			{
				Model = new SyncSnapshotSessionModel(tag, UnityEngine.Random.Range(1, int.MaxValue), Shared.Time.MonotonicClock.Seconds);
				_dir = dir;
				_rate = rate;
				_hold = hold;
			}

			public static HostSession Create(string tag, int rate, bool hold)
			{
				string dir = SyncSnapshotFiles.NewTagDir(tag, out string finalTag);
				SyncSnapshotFiles.Prune(SyncSnapshotFiles.KeepHostTags);
				var s = new HostSession(finalTag, dir, rate, hold);
				foreach (var player in MultiplayerSession.ConnectedPlayers.Values.ToList())
				{
					if (player == null || player.PlayerId == MultiplayerSession.HostUserID || player.Connection == null || !player.ProtocolVerified) continue;
					if (player.readyState != ClientReadyState.Ready || JoinReplayManager.IsHotJoinActiveFor(player.PlayerId, player.PlayerName)) continue;
					s.Model.Add(player.PlayerId, player.PlayerName);
				}
				var screen = SpeedControlScreen.Instance;
				s._wasPaused = screen != null && screen.IsPaused;
				MultiplayerPauseHold.Acquire(PauseHoldReason.SyncSnapshot, "sync snapshot " + finalTag);
				s._holdAcquired = true;
				DebugConsole.Log($"[SyncSnapshot] '{finalTag}' started: {s.Model.Peers.Count} client(s), budget {rate / 1024} KB/s, hold={hold}, dir={dir}");
				s.WriteStatus();
				return s;
			}

			public string Describe() =>
				$"snapshot '{Tag}' phase={Model.Phase} clients={Model.Peers.Count} ready={Model.Peers.Values.Count(p => p.Ready)} captured={Model.Peers.Values.Count(p => p.Captured)} uploaded={Model.Peers.Values.Count(p => p.Uploaded)} failed={Model.Peers.Values.Count(p => p.Failed != null)} dir={_dir}";

			public void Cancel(string reason)
			{
				if (Model.IsTerminal || _cancel != null) return;
				_cancel = reason ?? "cancelled";
			}

			public void Fail(string reason) => Cancel("failed: " + reason);

			private void Send(SnapshotPeer peer, byte op, int[] chunks = null, string note = "")
			{
				PacketSender.SendToPlayer(peer.Id, new SyncSnapshotControlPacket
				{
					Session = Model.Id, Tag = Tag, Op = op, RateBytesPerSecond = _rate, DetailChunks = chunks ?? Array.Empty<int>(), Note = note ?? "",
				}, PacketSendMode.Reliable);
			}

			private IEnumerable<SnapshotPeer> Active => Model.Peers.Values.Where(p => p.Failed == null).ToList();

			private void ReleasePause()
			{
				if (!_holdAcquired) return;
				_holdAcquired = false;
				if ((MultiplayerPauseHold.Reasons & PauseHoldReason.SyncSnapshot) != 0)
					MultiplayerPauseHold.Release(PauseHoldReason.SyncSnapshot, "sync snapshot " + Tag + " released");
			}

			public void ForceCancelNow(string reason)
			{
				Cancel(reason);
				ReleasePause();
				Finished = true;
				Result = "cancelled: " + (_cancel ?? "cancelled");
				if (MultiplayerSession.InActiveSession)
				{
					foreach (var p in Active)
					{
						try { Send(p, SyncSnapshotControlPacket.Cancel, note: _cancel); }
						catch (Exception ex) { DebugConsole.LogWarning($"[SyncSnapshot] cancel notify failed for peer {p.Id}: {ex.Message}"); }
					}
				}
				if (!Model.IsTerminal)
					Enter(SnapshotPhase.Cancelled, Shared.Time.MonotonicClock.Seconds);
			}

			private void Enter(SnapshotPhase phase, double now)
			{
				Model.Enter(phase, now);
				WriteStatus();
			}

			public void Tick(double now)
			{
				if (Model.IsTerminal) { Finished = true; return; }
				if (_cancel == null && now - Model.Started > MaxSessionSeconds) _cancel = "took longer than " + MaxSessionSeconds + " s";
				if (_cancel != null)
				{
					// Release pause & mark terminal BEFORE network notifications so a Send failure can never trap the server paused.
					ReleasePause();
					Finished = true;
					Result = "cancelled: " + _cancel;
					if (MultiplayerSession.InActiveSession)
					{
						foreach (var p in Active)
						{
							try { Send(p, SyncSnapshotControlPacket.Cancel, note: _cancel); }
							catch (Exception ex) { DebugConsole.LogWarning($"[SyncSnapshot] cancel notify failed for peer {p.Id}: {ex.Message}"); }
						}
					}
					DebugConsole.LogWarning($"[SyncSnapshot] '{Tag}' {Result}");
					Enter(SnapshotPhase.Cancelled, now);
					return;
				}
				foreach (var p in Active)
					if (!MultiplayerSession.ConnectedPlayers.ContainsKey(p.Id)) p.Failed = "disconnected";

				switch (Model.Phase)
				{
					case SnapshotPhase.Settling:
					{
						bool paused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
						if (Time.frameCount - _startFrame < 10 || (!paused && !Model.Expired(now, PauseWaitSeconds))) return;
						// Everything sent before this point is in the ordered lane ahead of "prepare".
						PacketSender.DispatchPendingBulkPackets();
						foreach (var p in Active) Send(p, SyncSnapshotControlPacket.Prepare);
						_digest = new CellDigestBuilder();
						Enter(SnapshotPhase.Preparing, now);
						return;
					}
					case SnapshotPhase.Preparing:
					{
						if (_digest != null && _digest.Step()) { _rows = _digest.Rows; _digest = null; }
						if (_rows == null) return;
						if (!Model.AllSettled)
						{
							if (!Model.Expired(now, PrepareTimeout)) return;
							Model.FailPending("no ready reply within " + PrepareTimeout + " s");
						}
						var union = new List<int>();
						foreach (var p in Active)
						{
							p.DetailChunks = p.Digest != null ? SnapshotDetailChunks.Select(_rows, p.Digest) : new List<int>();
							p.Digest = null;
							foreach (int key in p.DetailChunks)
								if (union.Count < SnapshotDetailChunks.MaxTotal && !union.Contains(key)) union.Add(key);
							Send(p, SyncSnapshotControlPacket.Capture, p.DetailChunks.ToArray());
						}
						var header = BaseHeader(Tag, Model.Id, "host", "host");
						header["wasPaused"] = _wasPaused ? 1 : 0;
						header["clients"] = string.Join(",", Model.Peers.Values.Select(p => p.Name + "#" + p.Id + (p.Failed != null ? "(" + p.Failed + ")" : "")));
						_capture = new SyncSnapshotCapture(header, _rows, union);
						// Which chunks each client receives (G records): the report counts what it holds elsewhere apart.
						foreach (var p in Model.Peers.Values)
							_capture.Views[p.Id.ToString(CultureInfo.InvariantCulture)] = ONI_Together.Networking.OxySync.InterestGroupManager.GetGroupsPlayerIsIn(p.Id);
						Enter(SnapshotPhase.Capturing, now);
						return;
					}
					case SnapshotPhase.Capturing:
					{
						if (_capture != null && _capture.Step())
						{
							_hostText = _capture.Text;
							string text = _hostText, path = Path.Combine(_dir, SyncSnapshotFolder.HostFile);
							_hostWrite = Task.Run(() => SyncSnapshotFolder.WriteAtomic(path, SyncSnapshotFormat.Compress(text)));
							DebugConsole.Log($"[SyncSnapshot] '{Tag}' host dump: {_capture.Stats}");
							_capture = null;
						}
						if (_hostText == null) return;
						if (!Model.AllSettled)
						{
							if (!Model.Expired(now, CaptureTimeout)) return;
							Model.FailPending("no capture reply within " + CaptureTimeout + " s");
						}
						if (!_hold) ReleasePause();
						_lastProgress = now;
						Enter(SnapshotPhase.Uploading, now);
						return;
					}
					case SnapshotPhase.Uploading:
						if (!Model.AllSettled)
						{
							if (now - _lastProgress <= UploadStallSeconds) return;
							Model.FailPending("upload stalled for " + UploadStallSeconds + " s");
						}
						ReleasePause();
						StartReport();
						Enter(SnapshotPhase.Reporting, now);
						return;
					case SnapshotPhase.Reporting:
						if (!_report.IsCompleted)
						{
							if (Model.Expired(now, ReportTimeout)) _cancel = "report took longer than " + ReportTimeout + " s";
							return;
						}
						Result = _report.IsFaulted ? "report failed: " + _report.Exception?.GetBaseException().Message : string.Join(" | ", _report.Result);
						foreach (var p in Active) Send(p, SyncSnapshotControlPacket.Done);
						DebugConsole.Log($"[SyncSnapshot] '{Tag}' done: {Result} ({_dir})");
						Enter(SnapshotPhase.Done, now);
						Finished = true;
						return;
				}
			}

			private void StartReport()
			{
				string dir = _dir, text = _hostText, header = "SYNC SNAPSHOT " + Tag + " " + Describe() + " :: " + string.Join(" ", Model.Events);
				var failed = Model.Peers.Values.Where(p => p.Failed != null).Select(p => p.Name + "#" + p.Id + ": " + p.Failed).ToList();
				var write = _hostWrite;
				_hostText = null;
				_report = Task.Run(() =>
				{
					try { write?.Wait(); } catch (AggregateException) { }
					var host = SyncSnapshotFormat.Parse(text ?? "");
					var summary = SyncSnapshotFolder.BuildReport(dir, 60, host, header + (failed.Count > 0 ? "\nLEFT OUT: " + string.Join("; ", failed) : ""));
					summary.AddRange(failed.Select(f => "left out " + f));
					return summary;
				});
			}

			public void OnReply(ulong peerId, SyncSnapshotReplyPacket p)
			{
				if (p.Session != Model.Id || !Model.Peers.TryGetValue(peerId, out var peer) || peer.Failed != null) return;
				switch (p.Op)
				{
					case SyncSnapshotReplyPacket.Ready:
						if (Model.Phase != SnapshotPhase.Preparing) return;
						peer.Ready = true;
						peer.ReadyInfo = p.Info ?? "";
						try { peer.Digest = SnapshotDetailChunks.Decode(p.Digest); }
						catch (Exception ex) when (ex is IOException || ex is InvalidDataException) { peer.Digest = null; }
						break;
					case SyncSnapshotReplyPacket.Captured:
						peer.Captured = true;
						peer.CapturedInfo = p.Info ?? "";
						break;
					case SyncSnapshotReplyPacket.Failed:
						peer.Failed = "client: " + p.Info;
						break;
				}
			}

			public void OnChunk(ulong peerId, SyncSnapshotChunkPacket p)
			{
				if (Model.Phase != SnapshotPhase.Capturing && Model.Phase != SnapshotPhase.Uploading) return;
				if (p.Session != Model.Id || !Model.Peers.TryGetValue(peerId, out var peer) || peer.Failed != null || peer.Uploaded) return;
				bool isNew = false;
				try
				{
					peer.Upload ??= new SnapshotUploadAssembler(p.Total, p.TotalBytes);
					if (!peer.Upload.Accept(p.Index, p.Total, p.TotalBytes, p.Data, out isNew, out string error)) { peer.Failed = "bad upload: " + error; peer.Upload = null; return; }
				}
				catch (ArgumentOutOfRangeException) { peer.Failed = "bad upload size"; peer.Upload = null; return; }
				if (isNew) _lastProgress = Shared.Time.MonotonicClock.Seconds;
				if (!peer.Upload.IsComplete) return;
				string name = SnapshotTag.Sanitize(peer.Name);
				peer.File = (name.Length > 0 ? name : "client") + "-" + peer.Id.ToString(CultureInfo.InvariantCulture) + SyncSnapshotFolder.Extension;
				byte[] bytes;
				try
				{
					bytes = peer.Upload.Assemble();
				}
				catch (Exception ex) when (ex is InvalidDataException || ex is InvalidOperationException)
				{
					peer.Failed = "bad upload assembly: " + ex.Message;
					peer.Upload = null;
					return;
				}
				finally
				{
					peer.Upload = null;
				}
				try { SyncSnapshotFolder.WriteAtomic(Path.Combine(_dir, peer.File), bytes); }
				catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException) { peer.Failed = "could not write " + peer.File + ": " + ex.Message; return; }
				peer.Uploaded = true;
				DebugConsole.Log($"[SyncSnapshot] '{Tag}' received {peer.Name}: {bytes.Length} bytes");
			}

			private void WriteStatus()
			{
				try
				{
					var status = new
					{
						tag = Tag,
						session = Model.Id,
						phase = Model.Phase.ToString(),
						dir = _dir,
						hold = _hold,
						rateKBps = _rate / 1024,
						result = Result,
						events = Model.Events,
						updatedUtc = System.DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture),
						clients = Model.Peers.Values.Select(p => new { id = p.Id.ToString(CultureInfo.InvariantCulture), name = p.Name, ready = p.Ready, captured = p.Captured, uploaded = p.Uploaded, failed = p.Failed, readyInfo = p.ReadyInfo, capturedInfo = p.CapturedInfo, file = p.File, detailChunks = p.DetailChunks.Count }).ToList(),
					};
					SyncSnapshotFolder.WriteAtomic(Path.Combine(_dir, SyncSnapshotFiles.StatusFile), JsonConvert.SerializeObject(status, Formatting.Indented));
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[SyncSnapshot] status write failed: {ex.Message}"); }
			}

			/// <summary>"snapshot diff TAG": rebuild report.txt from the files of an earlier snapshot (worker thread).</summary>
			public static string Rediff(string tag)
			{
				string safe = SnapshotTag.Sanitize(tag);
				string dir = Path.Combine(SyncSnapshotFiles.Root, safe);
				if (safe.Length == 0 || !File.Exists(Path.Combine(dir, SyncSnapshotFolder.HostFile))) return "no host dump for '" + safe + "' in " + SyncSnapshotFiles.Root;
				Task.Run(() =>
				{
					try { SyncSnapshotFolder.BuildReport(dir); }
					catch (Exception ex) { LastResult = safe + ": rediff failed: " + ex.Message; }
				});
				return "rebuilding " + Path.Combine(dir, SyncSnapshotFolder.ReportFile) + " in the background";
			}
		}
	}
}
