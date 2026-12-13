using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.States;
using System.Collections;
using System.Collections.Generic;
using Shared.Profiling;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking
{
	public static class GameServerHardSync
	{
		public static bool hardSyncDoneThisCycle = false;
		private static bool hardSyncInProgress = false;
		private static int numberOfClientsAtTimeOfSync = 0;
		private static int cyclesSinceLastHardSync = 0;

		public static bool IsHardSyncInProgress
		{

			get
			{
				return hardSyncInProgress;
			}
			set
			{
				hardSyncInProgress = value;
			}
		}

		public static void Reset()
		{
			_generation++;
			hardSyncInProgress = false;
			hardSyncDoneThisCycle = false;
			numberOfClientsAtTimeOfSync = 0;
			cyclesSinceLastHardSync = 0;
			_unreadySince.Clear();
		}

		public static void ResetCycleCounter()
		{
			cyclesSinceLastHardSync = 0;
		}

		public static void NotifyCycleStarted()
		{
			int interval = Configuration.Instance.Host.Server.GetHardSyncCycleInterval();

			if (interval <= 0)
			{
				ResetCycleCounter();
				return;
			}

			cyclesSinceLastHardSync++;
			if (cyclesSinceLastHardSync < interval)
				return;

			ResetCycleCounter();
			DebugConsole.Log($"[HardSync] Automatic hard sync due after {interval} cycle(s).");
			CoroutineRunner.RunOne(DelayedHardSync());
		}

		private static IEnumerator DelayedHardSync()
		{
			using var _ = Profiler.Scope();

			int gen = _generation;
			yield return new WaitForSecondsRealtime(5f); // wait to ensure ONI's autosave completes (generous wait time)
			if (gen != _generation || !MultiplayerSession.IsHostInSession)
				yield break;
			PerformHardSync(false);
		}

		public static void PerformHardSync(bool consumeDailyUse = false)
		{
			using var _ = Profiler.Scope();

			if (hardSyncInProgress)
			{
				DebugConsole.Log("[HardSync] A hard sync is already in progress.");
				return;
			}

			int remoteClientCount = 0;
			foreach (var player in MultiplayerSession.ConnectedPlayers)
			{
				if (player.Key != MultiplayerSession.HostUserID)
					remoteClientCount++;
			}

			if (remoteClientCount <= 0)
			{
				DebugConsole.Log("[HardSync] No remote clients connected; skipping hard sync.");
				return;
			}

			ResetCycleCounter();

			ONI_Together.ServerMode.JoinReplayManager.InvalidateAll("world-transition");
			ONI_Together.ServerMode.MultiplayerPauseHold.Acquire(Shared.ServerMode.PauseHoldReason.HardSync, "hard sync"); // Pause the game
			MultiplayerOverlay.Show(STRINGS.UI.MP_OVERLAY.SYNC.HARDSYNC_INPROGRESS);

            numberOfClientsAtTimeOfSync = remoteClientCount;
			var packet = new HardSyncPacket();
			PacketSender.SendToAllClients(packet);

			// Hide other player cursors as they are in hard sync and it'll reappear when they start sending packets again
			foreach (PlayerCursor cursor in MultiplayerSession.PlayerCursors.Values)
			{
				cursor.SetVisibility(false);
			}

			DebugConsole.Log($"[HardSync] Starting hard sync for {numberOfClientsAtTimeOfSync} client(s)...");
			int generation = ++_generation;
			_unreadySince.Clear();
			CoroutineRunner.RunOne(HardSyncCoroutine(generation, consumeDailyUse));
			CoroutineRunner.RunOne(ReadyWatchdog(generation));
		}

		/// <summary>How long a client may stay unready after a hard sync before the host stops waiting for it.</summary>
		public const double ReadyTimeoutSeconds = 120.0;

		// Bumped by every hard sync; the watchdog of an older sync stops when it sees a newer one.
		private static int _generation;

		// Keyed by the player object, not the id: ids are reused after a reconnect.
		private static readonly Dictionary<MultiplayerPlayer, double> _unreadySince = new();

		/// <summary>
		/// Marks a client ready once it has been unready for ReadyTimeoutSeconds, so one stuck client
		/// no longer keeps the host on the ready screen. Runs until the next hard sync.
		/// </summary>
		private static IEnumerator ReadyWatchdog(int generation)
		{
			while (true)
			{
				yield return new WaitForSecondsRealtime(2f);
				if (_generation != generation || !MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
					yield break;

				double now = MonotonicClock.Seconds;
				bool released = false;
				foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
				{
					if (player.PlayerId == MultiplayerSession.HostUserID) continue;
					if (player.readyState == ClientReadyState.Ready)
					{
						_unreadySince.Remove(player);
						continue;
					}
					if (!_unreadySince.TryGetValue(player, out double since))
					{
						_unreadySince[player] = now;
						continue;
					}
					if (now - since < ReadyTimeoutSeconds) continue;

					DebugConsole.LogWarning($"[HardSync] {player.PlayerName} ({player.PlayerId}) did not report ready within {ReadyTimeoutSeconds:F0} s; continuing without them");
					ReadyManager.SetPlayerReadyState(player, ClientReadyState.Ready);
					_unreadySince.Remove(player);
					released = true;
				}

				if (released)
					ReadyManager.RefreshReadyState();
			}
		}

		private static IEnumerator HardSyncCoroutine(int generation, bool consumeDailyUse = false)
		{
			using var _ = Profiler.Scope();

			hardSyncInProgress = true;

			int fileSize = 0;
			try
			{
				ReadyManager.MarkAllAsUnready();
				fileSize = SaveFileRequestPacket.SendSaveFileToAll();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[HardSync] Failed to send save file for hard sync: {ex}");
				fileSize = 0;
			}

			if (fileSize <= 0)
			{
				DebugConsole.LogWarning("[HardSync] Hard sync aborted (0 remote clients or save failed); releasing HardSync pause hold and overlay.");
				_generation++;
				hardSyncInProgress = false;
				_unreadySince.Clear();
				ONI_Together.ServerMode.MultiplayerPauseHold.Release(Shared.ServerMode.PauseHoldReason.HardSync, "hard sync aborted");
				MultiplayerOverlay.Close();
				ReadyManager.RefreshReadyState();
				yield break;
			}

			ReadyManager.RefreshScreen(); // Bring up ready screen for host

			int chunkSize = SaveHelper.SAVEFILE_CHUNKSIZE_KB * 1024;
			int chunkCount = Mathf.CeilToInt(fileSize / (float)chunkSize);
			float estimatedTransferDuration = chunkCount * SaveFileRequestPacket.SAVE_DATA_SEND_DELAY;
			yield return new WaitForSecondsRealtime(estimatedTransferDuration * numberOfClientsAtTimeOfSync);

			if (generation != _generation)
				yield break;

			hardSyncDoneThisCycle = consumeDailyUse;
            hardSyncInProgress = false;
			// With the ready state I do not think this is needed anymore
			//SpeedControlScreen.Instance?.Unpause(false);
			//MultiplayerOverlay.Close();
		}
	}
}
