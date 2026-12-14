using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Patches;
using Shared.ServerMode;

namespace ONI_Together.ServerMode
{
	/// <summary>
	/// Host side of <see cref="PauseHold"/>: the only place where the mod pauses the simulation for its
	/// own reasons (server start, save transfer to a joining player, hard sync, empty server) and resumes
	/// it once every player is ready. The patches below report players' toggles and the moment the game
	/// runs again, and make a single unpause enough however many pauses ONI has counted.
	/// </summary>
	public static class MultiplayerPauseHold
	{
		/// <summary>ONI_TOGETHER_SERVER=1 forces the server behaviour (resume when ready, pause while empty), for tests.</summary>
		public static readonly bool ServerOverride = System.Environment.GetEnvironmentVariable("ONI_TOGETHER_SERVER") == "1";

		private static readonly PauseHold Hold = new PauseHold();
		private static readonly AccessTools.FieldRef<SpeedControlScreen, int> PauseCountRef = CreatePauseCountRef();

		// The screen the hold's state belongs to; a new world brings a new screen and a fresh counter.
		private static SpeedControlScreen _screen;
		private static bool _stackedTransientPauseOnDedicated;
		private static bool _wasRunningBeforeSnapshotCapture;
		private static bool _snapshotSkippedExtraPause;

		public static bool ResumeWhenAllReady => Configuration.Instance?.Host?.Server?.ResumeWhenAllReady ?? false;

		public static bool PauseWhileEmpty => ServerOverride || (Configuration.Instance?.Host?.Server?.PauseWhileEmpty ?? false);

		public static PauseHoldReason Reasons => Hold.Reasons;

		public static bool OwnsPause => Hold.OwnsPause;

		public static bool PlayerPaused => Hold.PlayerPaused;

		/// <summary>
		/// True when Dedicated Server + Per-World Pause is active: WorldTimelineService owns idle/all-frozen
		/// global pause and adaptive FPS, while MultiplayerPauseHold only owns transient operational locks
		/// (Joining in non-hot-join fallback, HardSync, SnapshotCapture).
		/// </summary>
		public static bool IsDedicatedPerWorldPauseActive =>
			MultiplayerSession.IsDedicatedServer
			&& ONI_Together.SharedUniverse.WorldTimelineState.Instance != null
			&& ONI_Together.SharedUniverse.WorldTimelineState.Instance.IsEnabled;

		public static bool HasTransientOperationalHold => DedicatedTimelinePolicy.HasTransientOperationalHold(Hold.Reasons);

		/// <summary>Active reasons without spaces, e.g. "Starting+Empty" or "None".</summary>
		public static string DescribeReasons() => Hold.Reasons.ToString().Replace(", ", "+");

		/// <summary>ONI's pause counter (pauses still to be removed before the game runs), or -1 if it cannot be read.</summary>
		public static int PauseCount(SpeedControlScreen screen)
		{
			if (screen == null || PauseCountRef == null)
				return -1;
			try { return PauseCountRef(screen); }
			catch { return -1; }
		}

		/// <summary>The server is up (LAN or Steam lobby): hold the world until the first player has joined.</summary>
		public static void OnServerStarted()
		{
			if (!TryGetHostScreen(out var screen))
				return;

			Hold.Reset();
			_stackedTransientPauseOnDedicated = false;
			_wasRunningBeforeSnapshotCapture = false;
			_snapshotSkippedExtraPause = false;
			if (IsDedicatedPerWorldPauseActive)
			{
				// WorldTimelineService owns idle/all-frozen global pause on Dedicated Server + Per-World Pause;
				// do not double-stack Starting or Empty pauseCount on top of it.
				ONI_Together.SharedUniverse.WorldTimelineService.OnDedicatedServerStarted();
				return;
			}

			Apply(screen, Hold.Acquire(PauseHoldReason.Starting), "server started");
			if (PauseWhileEmpty)
				Apply(screen, Hold.Set(PauseHoldReason.Empty, true, ResumeWhenAllReady), "server empty");
		}

		private const PauseHoldReason SnapshotLikeReasons = PauseHoldReason.SnapshotCapture | PauseHoldReason.SyncSnapshot;

		/// <summary>A reason starts now (save requested by a joining player, hard sync, sync snapshot).</summary>
		public static void Acquire(PauseHoldReason reason, string why)
		{
			if (!TryGetHostScreen(out var screen))
				return;

			bool acquiringSnapshotCapture = (reason & SnapshotLikeReasons) != PauseHoldReason.None
				&& (Hold.Reasons & SnapshotLikeReasons) == PauseHoldReason.None;
			if (acquiringSnapshotCapture)
			{
				_wasRunningBeforeSnapshotCapture = !screen.IsPaused
					&& !Hold.OwnsPause
					&& !ONI_Together.SharedUniverse.WorldTimelineService.AutoGlobalPauseFromAllWorlds
					&& !ONI_Together.SharedUniverse.WorldTimelineService.IsManualGlobalPauseByOp;
				_snapshotSkippedExtraPause = false;
			}

			if (IsDedicatedPerWorldPauseActive)
			{
				var action = Hold.Acquire(reason);
				if (action == PauseHoldAction.Pause)
				{
					if (!screen.IsPaused)
					{
						Apply(screen, action, why);
						_stackedTransientPauseOnDedicated = true;
					}
					else
					{
						// Already paused by WorldTimelineService (allFrozen) or OP pause: do not double-stack pauseCount!
						DebugConsole.Log($"[PauseHold] {why}: held while already paused (pauses={PauseCount(screen)}, reasons={DescribeReasons()})");
					}
				}
				if (DedicatedTimelinePolicy.HasTransientOperationalHold(reason))
					ONI_Together.SharedUniverse.WorldTimelineService.WakeDedicatedForOperationalHold();
				return;
			}

			if ((reason & SnapshotLikeReasons) != PauseHoldReason.None && (reason & ~SnapshotLikeReasons) == PauseHoldReason.None && screen.IsPaused && !Hold.OwnsPause)
			{
				// Already paused (cold boot / player / OP pause): track hold without double-stacking pauseCount
				// and never unpause on Release(SnapshotCapture/SyncSnapshot).
				Hold.Acquire(reason);
				_snapshotSkippedExtraPause = true;
				DebugConsole.Log($"[PauseHold] {why}: {reason} held while already paused (pauses={PauseCount(screen)}, reasons={DescribeReasons()})");
				return;
			}

			Apply(screen, Hold.Acquire(reason), why);
		}

		/// <summary>Releases a previously acquired pause hold reason (e.g. aborted reload, hard sync, or sync snapshot).</summary>
		public static void Release(PauseHoldReason reason, string why = "release")
		{
			bool releasingSnapshotCapture = (reason & SnapshotLikeReasons) != PauseHoldReason.None
				&& ((Hold.Reasons & ~reason) & SnapshotLikeReasons) == PauseHoldReason.None;
			bool wasRunningBeforeSnapshot = _wasRunningBeforeSnapshotCapture;
			bool skippedExtraSnapshotPause = _snapshotSkippedExtraPause;
			if (releasingSnapshotCapture)
			{
				_wasRunningBeforeSnapshotCapture = false;
				_snapshotSkippedExtraPause = false;
			}

			if (!TryGetHostScreen(out var screen))
			{
				Hold.Release(reason, false);
				_stackedTransientPauseOnDedicated = false;
				return;
			}

			if (IsDedicatedPerWorldPauseActive)
			{
				Apply(screen, Hold.Release(reason, false), why);
				if (!HasTransientOperationalHold)
				{
					if (_stackedTransientPauseOnDedicated)
					{
						_stackedTransientPauseOnDedicated = false;
						if (PauseCount(screen) > 1)
							screen.Unpause(false);
					}
					var state = ONI_Together.SharedUniverse.WorldTimelineState.Instance;
					if (state != null)
						ONI_Together.SharedUniverse.WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
				}
				return;
			}

			bool onlySnapshotLike = (reason & SnapshotLikeReasons) != PauseHoldReason.None && (reason & ~SnapshotLikeReasons) == PauseHoldReason.None;
			if (releasingSnapshotCapture && skippedExtraSnapshotPause && onlySnapshotLike)
			{
				Hold.Release(reason, false);
				DebugConsole.Log($"[PauseHold] {why}: {reason} released without resuming already-paused server (pauses={PauseCount(screen)}, reasons={DescribeReasons()})");
				return;
			}

			// P0-3 (b): Never force-unpause an already-paused, player-paused, empty dedicated, or cold-booted server on Release(SnapshotCapture/SyncSnapshot).
			bool resumeSnapshot = releasingSnapshotCapture
				&& DedicatedTimelinePolicy.ShouldResumeAfterSnapshotCapture(
					wasRunningBeforeSnapshot,
					isAllFrozen: ONI_Together.SharedUniverse.WorldTimelineService.AutoGlobalPauseFromAllWorlds,
					isManualGlobalPauseByOp: ONI_Together.SharedUniverse.WorldTimelineService.IsManualGlobalPauseByOp,
					isEmptyDedicatedServer: MultiplayerSession.IsDedicatedServer && !HasRemotePlayers(),
					isPlayerPaused: Hold.PlayerPaused);
			bool resume = onlySnapshotLike
				? resumeSnapshot
				: (ResumeWhenAllReady || resumeSnapshot);
			Apply(screen, Hold.Release(reason, resume), why);
		}

		/// <summary>
		/// Called where the host processes "all clients ready": either every connected player is ready,
		/// or nobody is left (ReadyManager.RefreshReadyState). Clients return straight away.
		/// </summary>
		public static void OnAllClientsReady()
		{
			if (!TryGetHostScreen(out var screen))
				return;

			if (IsDedicatedPerWorldPauseActive)
			{
				if (!HasRemotePlayers() || ReadyManager.IsEveryoneReady())
				{
					// Never clear SyncSnapshot from OnAllClientsReady: SyncSnapshotService owns its own hold lifecycle.
					PauseHoldReason clearable = (PauseHoldReason.TransientOperational | PauseHoldReason.Starting | PauseHoldReason.Empty) & ~PauseHoldReason.SyncSnapshot;
					Apply(screen, Hold.Release(clearable, false), "dedicated operational hold cleared");
					if (!HasTransientOperationalHold)
					{
						if (_stackedTransientPauseOnDedicated)
						{
							_stackedTransientPauseOnDedicated = false;
							if (PauseCount(screen) > 1)
								screen.Unpause(false);
						}
						var state = ONI_Together.SharedUniverse.WorldTimelineState.Instance;
						if (state != null)
							ONI_Together.SharedUniverse.WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(state.Model);
					}
				}
				return;
			}

			bool resume = ResumeWhenAllReady;
			if (HasRemotePlayers())
			{
				if (ReadyManager.IsEveryoneReady())
					Apply(screen, Hold.Release(PauseHoldReason.All & ~PauseHoldReason.SyncSnapshot, resume), "all players ready");
				return;
			}

			// Nobody is left to wait for, so a join or hard sync that lost its players is over.
			// Empty goes first: the hold keeps its pause instead of resuming for one call.
			if (PauseWhileEmpty)
				Apply(screen, Hold.Set(PauseHoldReason.Empty, true, resume), "server empty");
			Apply(screen, Hold.Release(PauseHoldReason.Joining | PauseHoldReason.HardSync, resume), "nobody left to sync");
		}

		/// <summary>
		/// A remote player dropped mid-game (not a normal save-load reconnect): pause the simulation immediately
		/// so they do not lose progress, mark the pause sticky until someone manually resumes, and notify chat.
		/// </summary>
		public static void OnPlayerDisconnected(string playerName)
		{
			if (!TryGetHostScreen(out var screen))
				return;

			bool wasPaused = screen.IsPaused;
			if (!wasPaused)
			{
				using (DedicatedPauseGuard.AuthorizedScope())
					screen.TogglePause(false);
				GameSpeedSyncer.Instance?.ApplyHostSpeed(GameSpeedSyncer.SpeedState.Paused);
			}
			Hold.MarkPlayerPaused();

			string who = string.IsNullOrWhiteSpace(playerName) ? "玩家" : playerName.Trim();
			DebugConsole.Log($"[PauseHold] player '{who}' disconnected: auto-paused (wasPaused={wasPaused}, pauses={PauseCount(screen)}, reasons={DescribeReasons()})");
			try
			{
				string msg = string.Format(STRINGS.UI.SERVER_MODE.PLAYER_DISCONNECTED_PAUSED, who);
				OxySyncChat.AddSystemMessage(msg);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[PauseHold] Disconnect chat notice failed: {ex.Message}");
			}
		}

		/// <summary>The session ends (host stops or quits): leave at most one pause behind, then forget the hold.</summary>
		public static void OnSessionEnded()
		{
			var screen = SpeedControlScreen.Instance;
			if (screen != null && ReferenceEquals(screen, _screen) && Hold.OwnsPause && PauseCount(screen) > 1)
			{
				screen.Unpause(false);
				DebugConsole.Log($"[PauseHold] session ended: gave the hold's pause back (pauses now {PauseCount(screen)})");
			}

			Hold.Reset();
			_stackedTransientPauseOnDedicated = false;
			_wasRunningBeforeSnapshotCapture = false;
			_snapshotSkippedExtraPause = false;
			_screen = null;
		}

		internal static void OnToggled(SpeedControlScreen screen, bool wasPaused, bool playSound)
		{
			// Outside multiplayer ONI keeps its own behaviour.
			if (screen == null || !MultiplayerSession.InActiveSession)
				return;

			bool isPaused = screen.IsPaused;
			bool onHost = MultiplayerSession.IsHost && TryGetHostScreen(out var host) && ReferenceEquals(host, screen);
			bool heldBefore = onHost && Hold.OwnsPause;
			var action = onHost ? Hold.OnToggle(wasPaused, isPaused) : PauseHold.ResolveToggle(wasPaused, isPaused);

			if (onHost && !wasPaused && isPaused)
				DebugConsole.Log($"[PauseHold] player paused (pauses={PauseCount(screen)}, reasons={DescribeReasons()})");

			if (action == PauseHoldAction.None)
				return;

			int before = PauseCount(screen);
			PauseHold.Apply(action, new ScreenCounter(screen, playSound));
			DebugConsole.Log($"[PauseHold] one unpause cleared {before} stacked pause(s) (host={onHost}, heldBefore={heldBefore}, reasons={DescribeReasons()}, paused={screen.IsPaused})");
		}

		internal static void OnUnpaused(SpeedControlScreen screen)
		{
			if (screen == null || screen.IsPaused || !ReferenceEquals(screen, _screen))
				return;

			if (Hold.OwnsPause)
				DebugConsole.Log($"[PauseHold] game resumed by a player while holding for {DescribeReasons()}");
			Hold.OnRunning();
		}

		private static bool TryGetHostScreen(out SpeedControlScreen screen)
		{
			screen = SpeedControlScreen.Instance;
			if (screen == null || !MultiplayerSession.IsHost)
				return false;

			if (!ReferenceEquals(screen, _screen))
			{
				Hold.Reset();
				_stackedTransientPauseOnDedicated = false;
				_wasRunningBeforeSnapshotCapture = false;
				_snapshotSkippedExtraPause = false;
				_screen = screen;
			}
			return true;
		}

		private static bool HasRemotePlayers()
		{
			foreach (ulong id in MultiplayerSession.ConnectedPlayers.Keys)
			{
				if (id != MultiplayerSession.HostUserID)
					return true;
			}

			// LAN clients drop their connection while they load the save and come back with a new id.
			return NetworkConfig.TransportServer != null && NetworkConfig.TransportServer.HasPendingLoadingClients();
		}

		private static void Apply(SpeedControlScreen screen, PauseHoldAction action, string why)
		{
			if (action == PauseHoldAction.None)
				return;

			int before = PauseCount(screen);
			PauseHold.Apply(action, new ScreenCounter(screen, false));
			DebugConsole.Log($"[PauseHold] {why}: {action} (pauses {before} -> {PauseCount(screen)}, reasons={DescribeReasons()})");
		}

		/// <summary>
		/// The host's game just paused (Pause took the counter from 0 to 1). Unpause reaching zero calls
		/// SetSpeed, whose patch broadcasts at once, and so does a toggle; any other pause (the hold, the
		/// ESC menu, ONI's sequences) reached clients only with the 2 s rebroadcast, and at triple speed a
		/// client ran up to 6 s of game time ahead. Clients keep their local pauses to themselves.
		/// </summary>
		internal static void OnPaused(SpeedControlScreen screen)
		{
			if (screen == null || !screen.IsPaused || !MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;

			// GameSpeedSyncer is applying a state itself and broadcasts it.
			if (SpeedControlScreen_SendSpeedPacketPatch.IsSyncing)
				return;

			GameSpeedSyncer.Instance?.ApplyHostSpeed(GameSpeedSyncer.SpeedState.Paused);
		}

		private static AccessTools.FieldRef<SpeedControlScreen, int> CreatePauseCountRef()
		{
			try
			{
				return AccessTools.FieldRefAccess<SpeedControlScreen, int>("pauseCount");
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[PauseHold] SpeedControlScreen.pauseCount is not readable: {ex.Message}");
				return null;
			}
		}

		private readonly struct ScreenCounter : IPauseCounter
		{
			private readonly SpeedControlScreen _screen;
			private readonly bool _playSound;

			public ScreenCounter(SpeedControlScreen screen, bool playSound)
			{
				_screen = screen;
				_playSound = playSound;
			}

			public bool IsPaused => _screen.IsPaused;

			public void Pause()
			{
				using (DedicatedPauseGuard.AuthorizedScope())
					_screen.Pause(_playSound);
			}

			public void Unpause() => _screen.Unpause(_playSound);
		}
	}

	/// <summary>Reports players' toggles to the hold and makes one unpause enough.</summary>
	[HarmonyPatch(typeof(SpeedControlScreen), nameof(SpeedControlScreen.TogglePause))]
	internal static class SpeedControlScreen_TogglePause_PauseHoldPatch
	{
		[HarmonyPrefix]
		private static void Prefix(SpeedControlScreen __instance, out bool __state)
		{
			__state = __instance.IsPaused;
		}

		// Runs before SpeedControlScreen_SendSpeedPacketPatch, so it broadcasts the final state.
		[HarmonyPostfix]
		[HarmonyPriority(Priority.First)]
		private static void Postfix(SpeedControlScreen __instance, bool __state, bool playsound, bool __runOriginal)
		{
			if (!__runOriginal) return;
			try
			{
				MultiplayerPauseHold.OnToggled(__instance, __state, playsound);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[PauseHold] TogglePause postfix failed: {ex}", false);
			}
		}
	}

	/// <summary>Broadcasts every pause on the host right away (see MultiplayerPauseHold.OnPaused).</summary>
	[HarmonyPatch(typeof(SpeedControlScreen), nameof(SpeedControlScreen.Pause))]
	internal static class SpeedControlScreen_Pause_PauseHoldPatch
	{
		[HarmonyPrefix]
		private static void Prefix(SpeedControlScreen __instance, out bool __state)
		{
			__state = __instance.IsPaused;
		}

		[HarmonyPostfix]
		private static void Postfix(SpeedControlScreen __instance, bool __state)
		{
			try
			{
				if (!__state)
					MultiplayerPauseHold.OnPaused(__instance);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[PauseHold] Pause postfix failed: {ex}", false);
			}
		}
	}

	/// <summary>Tells the hold when the game runs again, whoever unpaused it.</summary>
	[HarmonyPatch(typeof(SpeedControlScreen), nameof(SpeedControlScreen.Unpause))]
	internal static class SpeedControlScreen_Unpause_PauseHoldPatch
	{
		[HarmonyPostfix]
		private static void Postfix(SpeedControlScreen __instance)
		{
			try
			{
				MultiplayerPauseHold.OnUnpaused(__instance);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[PauseHold] Unpause postfix failed: {ex}", false);
			}
		}
	}
}
