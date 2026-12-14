using System;
using System.Collections.Generic;
using System.Text;
using ONI_Together.Commands;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync;
using ONI_Together.Networking.Synchronization;
using Shared.OxySync;
using Shared.Sync;
using UnityEngine;
using HUD = ONI_Together.STRINGS.UI.SYNC_HUD;

namespace ONI_Together.DebugTools
{
	/// <summary>
	/// In-game sync HUD, like Minecraft's F3: Shift+F3 toggles it (Shift+F1 is the network statistics window,
	/// Shift+F2 the debug menu; plain F3 stays ONI's temperature overlay). Host and client show the configured
	/// server tick rate (and on the host the measured ticks/s), game speed, RTT, traffic in/out, position updates,
	/// cell-sync tiers, the command pipeline (client) and the host clock offset. Read once per second from
	/// NetStats, HighTickSettings, CellDeltaSyncer, DupeWorldInterest, CommandClient and EntitySyncCounters;
	/// drawing is one IMGUI label, nothing runs while hidden except that one-second sample.
	/// </summary>
	public class SyncHud : MonoBehaviour
	{
		private static SyncHud _instance;

		private bool _visible;
		private float _nextSample;
		private string _text = string.Empty;
		private GUIStyle _style;
		private Rect _rect = new Rect(0, 0, 420, 10);
		private readonly StringBuilder _sb = new StringBuilder(1024);

		private bool _hasLast;
		private float _lastTime;
		private long _lastTicks, _lastSentMsgs, _lastSentBytes, _lastRecvMsgs, _lastRecvBytes;
		private long _lastSamples, _lastBufferSum, _lastBufferFrames, _lastFullRate, _lastSnapshots;

		private struct MinuteSample
		{
			public float Time;
			public long Snaps, Resyncs, Holds, Overrides;
		}
		private readonly Queue<MinuteSample> _minute = new Queue<MinuteSample>();

		public static void Init()
		{
			if (_instance != null) return;
			var go = new GameObject("ONI_Together_SyncHud");
			DontDestroyOnLoad(go);
			_instance = go.AddComponent<SyncHud>();
		}

		/// <summary>TestHarness <c>hud on|off|toggle</c>: the same switch as Shift+F3.</summary>
		public static string SetVisible(string mode)
		{
			if (_instance == null) return "hud: not created";
			bool on = mode == "on" || (mode == "toggle" && !_instance._visible);
			if (mode != "on" && mode != "off" && mode != "toggle") return "usage: hud [on|off|toggle]";
			_instance.Show(on);
			return "hud visible=" + _instance._visible;
		}

		/// <summary>TestHarness <c>hud</c>: visibility and the text drawn now (lines joined by " | ").</summary>
		public static string Describe()
		{
			if (_instance == null) return "hud: not created";
			return $"hud visible={_instance._visible} text={_instance._text.TrimEnd('\n').Replace("\r", "").Replace("\n", " | ")}";
		}

		private void Show(bool on)
		{
			_visible = on;
			_nextSample = 0f;
		}

		private void Update()
		{
			if (Input.GetKeyDown(KeyCode.F3) && (Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift)))
				Show(!_visible);

			float now = Time.unscaledTime;
			TickMotionStats(now);
			if (now < _nextSample) return;
			_nextSample = now + 1f;
			try
			{
				Sample(now);
			}
			catch (Exception ex)
			{
				_text = "Sync HUD: " + ex.Message;
			}
		}

		private const float MotionWindowSeconds = 30f;
		private float _motionWindowStart = -1f;
		private readonly StringBuilder _motionSb = new StringBuilder(1024);

		/// <summary>
		/// Every frame in a session: the client frame time, and every 30 s one <c>[MotionStats]</c> line in Player.log
		/// (MotionStats, perf audit A-F13). Leaving the session resets the counters.
		/// </summary>
		private void TickMotionStats(float now)
		{
			try
			{
				if (!MultiplayerSession.InActiveSession)
				{
					if (_motionWindowStart >= 0f)
					{
						MotionStats.ResetSession();
						_motionWindowStart = -1f;
					}
					return;
				}
				if (_motionWindowStart < 0f)
				{
					MotionStats.ResetSession();
					_motionWindowStart = now;
					return;
				}
				MotionStats.RecordFrame(Time.unscaledDeltaTime * 1000.0);
				if (now - _motionWindowStart < MotionWindowSeconds) return;
				string line = MotionStats.CloseWindow(_motionSb, now - _motionWindowStart, MultiplayerSession.IsHost);
				_motionWindowStart = now;
				DebugConsole.Log("[MotionStats] " + line);
			}
			catch (Exception ex)
			{
				if (++_motionErrors <= 3)
					DebugConsole.LogWarning("[MotionStats] window failed: " + ex.Message);
			}
		}

		private int _motionErrors;

		private void Sample(float now)
		{
			if (!MultiplayerSession.InActiveSession)
			{
				_hasLast = false;
				_minute.Clear();
				_text = (string)HUD.TITLE + System.Environment.NewLine + (string)HUD.NOT_IN_SESSION;
				return;
			}

			bool host = MultiplayerSession.IsHost;
			int ping = -1;
			if (!host)
			{
				try { ping = NetworkConfig.TransportClient?.GetPing() ?? -1; } catch { ping = -1; }
				// Feeds the skew-free position age (NetworkTransform) as an estimate of the fastest one-way trip.
				EntitySyncCounters.RttHalfMs = ping > 0 ? ping / 2.0 : 0.0;
			}

			NetStats.ReadTotals(out long sentMsgs, out long sentBytes, out long recvMsgs, out long recvBytes);
			long ticks = NetStats.ServerTicks;
			long samples = EntitySyncCounters.Samples;
			long bufferSum = EntitySyncCounters.BufferMsSum, bufferFrames = EntitySyncCounters.BufferFrames;
			long fullRate = DupeWorldInterest.FullRateSends, snapshots = DupeWorldInterest.SnapshotSends;

			_minute.Enqueue(new MinuteSample
			{
				Time = now,
				Snaps = EntitySyncCounters.Snaps,
				Resyncs = EntitySyncCounters.ResyncApplied,
				Holds = EntitySyncCounters.Holds,
				Overrides = AnimSyncCounters.ReconcileOverrides,
			});
			while (_minute.Count > 1 && now - _minute.Peek().Time > 60f)
				_minute.Dequeue();

			if (!_visible)
			{
				Remember(now, ticks, sentMsgs, sentBytes, recvMsgs, recvBytes, samples, bufferSum, bufferFrames, fullRate, snapshots);
				return;
			}

			float dt = _hasLast ? Mathf.Max(0.001f, now - _lastTime) : 0f;
			double Rate(long current, long last) => dt > 0f ? Math.Max(0, current - last) / dt : 0.0;

			var sb = _sb;
			sb.Length = 0;
			sb.Append((string)HUD.TITLE).Append(" - ").Append(host ? (string)HUD.ROLE_HOST : (string)HUD.ROLE_CLIENT).Append('\n');

			int tps = GameServer.TickInterval > 0f ? Mathf.RoundToInt(1f / GameServer.TickInterval) : 0;
			if (host)
				sb.AppendFormat(HUD.TICK, tps, Rate(ticks, _lastTicks)).Append('\n');
			else
				sb.AppendFormat(HUD.TICK_CLIENT, tps).Append('\n');

			var speed = SpeedControlScreen.Instance;
			string speedText = speed == null ? "?" : speed.IsPaused ? (string)HUD.PAUSED : "x" + (speed.GetSpeed() + 1);
			sb.AppendFormat(HUD.SPEED, speedText).Append('\n');

			sb.AppendFormat(HUD.RTT, host ? HostRtt() : (ping >= 0 ? ping + " ms" : "?")).Append('\n');
			sb.AppendFormat(HUD.TRAFFIC_IN, Rate(recvBytes, _lastRecvBytes) / 1024.0, Rate(recvMsgs, _lastRecvMsgs)).Append('\n');
			sb.AppendFormat(HUD.TRAFFIC_OUT, Rate(sentBytes, _lastSentBytes) / 1024.0, Rate(sentMsgs, _lastSentMsgs)).Append('\n');

			if (host)
			{
				sb.AppendFormat(HUD.POSITIONS_HOST, Rate(fullRate, _lastFullRate), Rate(snapshots, _lastSnapshots)).Append('\n');
			}
			else
			{
				long frames = bufferFrames - _lastBufferFrames;
				double delay = frames > 0 ? (double)(bufferSum - _lastBufferSum) / frames : 0.0;
				sb.AppendFormat(HUD.POSITIONS, Rate(samples, _lastSamples), delay).Append('\n');
				var first = _minute.Peek();
				var last = new MinuteSample
				{
					Snaps = EntitySyncCounters.Snaps,
					Resyncs = EntitySyncCounters.ResyncApplied,
					Holds = EntitySyncCounters.Holds,
					Overrides = AnimSyncCounters.ReconcileOverrides,
				};
				sb.AppendFormat(HUD.ENTITY_EVENTS, last.Snaps - first.Snaps, last.Resyncs - first.Resyncs, last.Holds - first.Holds, last.Overrides - first.Overrides).Append('\n');
				MotionStats.FormatHud(sb);
			}

			AppendCellSync(sb, host);

			if (!host)
			{
				if (CommandClient.Enabled)
				{
					var table = CommandClient.Table;
					sb.AppendFormat(HUD.COMMANDS, table.Count, table.Rejected, table.Sent - table.Accounted).Append('\n');
				}
				else
				{
					sb.Append((string)HUD.COMMANDS_OFF).Append('\n');
				}

				if (EntitySyncCounters.HasClockOffset)
				{
					// offset = local Stopwatch - host UTC at the fastest arrival; host - local wall clock follows
					// from the local UTC - Stopwatch difference and the fastest one-way trip (~RTT/2).
					double localUtcMinusStopwatch = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - NetworkTransform.LocalTimeMs;
					double hostMinusLocal = -EntitySyncCounters.LastClockOffsetMs - localUtcMinusStopwatch + EntitySyncCounters.RttHalfMs;
					sb.AppendFormat(HUD.CLOCK, hostMinusLocal).Append('\n');
				}
				else
				{
					sb.Append((string)HUD.CLOCK_UNKNOWN).Append('\n');
				}
			}

			_text = sb.ToString();
			Remember(now, ticks, sentMsgs, sentBytes, recvMsgs, recvBytes, samples, bufferSum, bufferFrames, fullRate, snapshots);
		}

		private void Remember(float now, long ticks, long sentMsgs, long sentBytes, long recvMsgs, long recvBytes,
			long samples, long bufferSum, long bufferFrames, long fullRate, long snapshots)
		{
			_hasLast = true;
			_lastTime = now;
			_lastTicks = ticks;
			_lastSentMsgs = sentMsgs;
			_lastSentBytes = sentBytes;
			_lastRecvMsgs = recvMsgs;
			_lastRecvBytes = recvBytes;
			_lastSamples = samples;
			_lastBufferSum = bufferSum;
			_lastBufferFrames = bufferFrames;
			_lastFullRate = fullRate;
			_lastSnapshots = snapshots;
		}

		private static string HostRtt()
		{
			var parts = new List<string>();
			foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (player.PlayerId == MultiplayerSession.HostUserID) continue;
				int rtt = -1;
				try
				{
					if (player.Connection is LiteNetLib.NetPeer peer)
						rtt = peer.Ping * 2;
				}
				catch { rtt = -1; }
				parts.Add($"{player.PlayerName} {(rtt >= 0 ? rtt + " ms" : "?")}");
			}
			return parts.Count == 0 ? "-" : string.Join(", ", parts.ToArray());
		}

		private static void AppendCellSync(StringBuilder sb, bool host)
		{
			var intervals = HighTickSettings.CellIntervals(new double[3]);
			string mode = HighTickSettings.CellInterestSync ? "interest" : "off";
			sb.AppendFormat(HUD.CELL_SYNC, mode, Math.Round(intervals[0] * 1000), Math.Round(intervals[1] * 1000), Math.Round(intervals[2] * 1000)).Append('\n');
			if (!host) return;
			if (!(CellDeltaSyncer.Describe().TryGetValue("clients", out var clients) && clients is System.Collections.IEnumerable list))
				return;
			foreach (var entry in list)
			{
				if (!(entry is Dictionary<string, object> c)) continue;
				int[] tiers = c.TryGetValue("tierChunks", out var t) && t is int[] arr && arr.Length >= 3 ? arr : new int[3];
				double budget = c.TryGetValue("budgetAvailable", out var b) ? Convert.ToDouble(b) : 0.0;
				sb.AppendFormat(HUD.CELL_TIERS, c.TryGetValue("peer", out var p) ? p : "?", tiers[0], tiers[1], tiers[2], budget).Append('\n');
			}
		}

		private void OnGUI()
		{
			if (!_visible || string.IsNullOrEmpty(_text)) return;
			if (_style == null)
			{
				_style = new GUIStyle(GUI.skin.box)
				{
					alignment = TextAnchor.UpperLeft,
					fontSize = 13,
					wordWrap = false,
					richText = false,
					padding = new RectOffset(8, 8, 6, 6),
				};
				_style.normal.textColor = Color.white;
			}
			var content = new GUIContent(_text);
			Vector2 size = _style.CalcSize(content);
			_rect.width = Mathf.Max(260f, size.x);
			_rect.height = size.y;
			_rect.x = Screen.width - _rect.width - 12f;
			_rect.y = 64f;
			GUI.Box(_rect, content, _style);
		}
	}
}
