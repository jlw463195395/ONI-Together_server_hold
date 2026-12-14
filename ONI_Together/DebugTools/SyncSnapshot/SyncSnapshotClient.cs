using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Events;
using ONI_Together.Networking.Synchronization;
using Shared.Diagnostics;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.DebugTools.SyncSnapshot
{
	internal static partial class SyncSnapshotService
	{
		/// <summary>
		/// A client's part of one snapshot: settle (paused, the host's earlier packets applied, a few frames for the
		/// per-frame queues), digest the cells and report ready, wait for the capture order, dump, then upload the
		/// gzip-compressed dump in paced chunks. Nothing is kept once the upload has been handed to the transport.
		/// </summary>
		private sealed class ClientSession
		{
			private enum Stage { Settling, Digest, WaitCapture, Capturing, Compressing, Uploading }

			public readonly int Id;
			public readonly string Tag;
			private readonly int _rate;
			private readonly double _prepareAt = Shared.Time.MonotonicClock.Seconds;
			private readonly int _prepareFrame = Time.frameCount;
			private Stage _stage = Stage.Settling;
			private double _pausedAt = double.NaN, _readyAt, _settleMs;
			private CellDigestBuilder _digest;
			private List<CellDigestEntry> _rows;
			private int[] _detail;
			private bool _captureRequested;
			private SyncSnapshotCapture _capture;
			private Task<byte[]> _compress;
			private byte[] _data;
			private int _next, _total;
			private SnapshotUploadPacer _pacer;

			public ClientSession(int id, string tag, int rateBytesPerSecond)
			{
				Id = id;
				Tag = SnapshotTag.Sanitize(tag);
				if (Tag.Length == 0) Tag = "snapshot";
				SyncSnapshotFiles.Prune(SyncSnapshotFiles.KeepClientTags);
				_rate = Mathf.Clamp(rateBytesPerSecond, MinRateKB * 1024, MaxRateKB * 1024);
				DebugConsole.Log($"[SyncSnapshot] host asked for snapshot '{Tag}' (session {id}, upload budget {_rate / 1024} KB/s)");
			}

			public bool Uploading => _stage == Stage.Compressing || _stage == Stage.Uploading;

			public string Describe() => $"client snapshot '{Tag}' stage={_stage}" + (_total > 0 ? $" upload {_next}/{_total}" : "");

			public void RequestCapture(int[] detail)
			{
				_detail = detail ?? Array.Empty<int>();
				_captureRequested = true;
			}

			public void Abort(string reason)
			{
				DebugConsole.Log($"[SyncSnapshot] snapshot '{Tag}' stopped on this client: {reason}");
				_data = null;
				_capture = null;
			}

			private void Reply(byte op, string info, byte[] digest = null) =>
				PacketSender.SendToHost(new SyncSnapshotReplyPacket { Session = Id, Tag = Tag, Op = op, Info = info ?? "", Digest = digest ?? Array.Empty<byte>() }, PacketSendMode.ReliableImmediate);

			private bool Failed(string why)
			{
				Reply(SyncSnapshotReplyPacket.Failed, why);
				Abort(why);
				return true;
			}

			/// <summary>One frame of work; true when this client is finished with the snapshot.</summary>
			public bool Tick(double now)
			{
				bool paused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
				switch (_stage)
				{
					case Stage.Settling:
						if (paused && double.IsNaN(_pausedAt)) _pausedAt = now;
						bool settled = paused && now - _prepareAt >= SettleSeconds && now - _pausedAt >= 0.5 && Time.frameCount - _prepareFrame >= MinSettleFrames;
						if (settled || _captureRequested || now - _prepareAt > PauseWaitSeconds + SettleSeconds)
						{
							_settleMs = (now - _prepareAt) * 1000.0;
							_digest = new CellDigestBuilder();
							_stage = Stage.Digest;
						}
						return false;
					case Stage.Digest:
						if (!_digest.Step()) return false;
						_rows = _digest.Rows;
						_digest = null;
						Reply(SyncSnapshotReplyPacket.Ready, $"paused={(paused ? 1 : 0)} settleMs={_settleMs:0} deferredDrops={DeferredDrops.Count} chunks={_rows.Count}", SnapshotDetailChunks.Encode(_rows));
						_readyAt = now;
						_stage = Stage.WaitCapture;
						return false;
					case Stage.WaitCapture:
						if (!_captureRequested) return now - _readyAt > ClientCaptureWaitSeconds && Failed("no capture order within " + ClientCaptureWaitSeconds + " s");
						var header = BaseHeader(Tag, Id, "client", "client-" + MultiplayerSession.LocalUserID);
						header["ready"] = 1;
						header["settleMs"] = Math.Round(_settleMs);
						header["deferredDrops"] = DeferredDrops.Count;
						header["detailRequested"] = _detail.Length;
						header["clockSync"] = ClientClockSync.Describe();
						header["motionStats"] = Shared.Sync.MotionStats.LastLine; // last 30 s [MotionStats] window (perf audit A-F13)
						header["sleepLocatorsRemoved"] = ONI_Together.Patches.Duplicant.SleepChore_Cancel_LocatorPatch.Destroyed;
						_capture = new SyncSnapshotCapture(header, _rows, _detail);
						_stage = Stage.Capturing;
						return false;
					case Stage.Capturing:
						if (!_capture.Step()) return false;
						Reply(SyncSnapshotReplyPacket.Captured, _capture.Stats);
						string text = _capture.Text;
						_capture = null;
						string localDir = Path.Combine(SyncSnapshotFiles.Root, Tag);
						_compress = Task.Run(() => CompressAndKeep(text, localDir, Id));
						_stage = Stage.Compressing;
						return false;
					case Stage.Compressing:
						if (!_compress.IsCompleted) return false;
						if (_compress.IsFaulted || _compress.Result == null) return Failed("compress failed: " + _compress.Exception?.GetBaseException().Message);
						_data = _compress.Result;
						_compress = null;
						if (_data.Length > SnapshotUploadAssembler.MaxBytes) return Failed($"dump too large ({_data.Length} bytes)");
						_total = SnapshotChunking.ChunkCount(_data.Length);
						_pacer = new SnapshotUploadPacer(_rate, SnapshotChunking.ChunkBytes * 2);
						_stage = Stage.Uploading;
						return false;
					case Stage.Uploading:
						for (int sent = 0; sent < 4 && _next < _total; sent++)
						{
							var slice = SnapshotChunking.Slice(_data, _next);
							if (!_pacer.TryTake(now, slice.Length)) break;
							PacketSender.SendToHost(new SyncSnapshotChunkPacket { Session = Id, Tag = Tag, Index = _next, Total = _total, TotalBytes = _data.Length, Data = slice }, PacketSendMode.Reliable);
							_next++;
						}
						if (_next < _total) return false;
						DebugConsole.Log($"[SyncSnapshot] snapshot '{Tag}' uploaded: {_data.Length} bytes in {_total} chunks");
						_data = null;
						return true;
				}
				return true;
			}

			/// <summary>Background thread: compress the dump and keep a local copy (the newest few tags only).</summary>
			private static byte[] CompressAndKeep(string text, string dir, int session)
			{
				byte[] bytes = SyncSnapshotFormat.Compress(text);
				try
				{
					Directory.CreateDirectory(dir);
					SyncSnapshotFolder.WriteAtomic(Path.Combine(dir, "local-" + session + SyncSnapshotFolder.Extension), bytes);
				}
				catch (Exception) { /* the local copy is a convenience; the upload matters */ }
				return bytes;
			}
		}
	}
}
