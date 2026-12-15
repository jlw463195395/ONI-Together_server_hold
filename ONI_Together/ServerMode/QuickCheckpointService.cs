using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Core;
using Shared.ServerMode;
using Shared.Time;
using UnityEngine;
using UnityEngine.EventSystems;
using SM = ONI_Together.STRINGS.UI.SERVER_MODE;

namespace ONI_Together.ServerMode
{
	/// <summary>
	/// Host-side Quick SL (checkpoint save/load) service.
	/// Saves full .sav snapshots into &lt;colony_dir&gt;/oni_together_checkpoints/ without touching
	/// SaveLoader's active save pointer or taking timelapse screenshots, prunes old checkpoints
	/// by kind, and coordinates full host+client rollback reloads.
	/// </summary>
	public static class QuickCheckpointService
	{
		public static bool IsReloading { get; private set; }

		private static readonly QuickCheckpointScheduler Scheduler = new QuickCheckpointScheduler();

		public static QuickCheckpointInterval CurrentInterval
		{
			get => Configuration.Instance?.Host?.Server?.QuickCheckpointInterval ?? QuickCheckpointInterval.CycleFull;
			set
			{
				var cfg = Configuration.Instance;
				if (cfg?.Host?.Server == null)
					return;
				cfg.Host.Server.QuickCheckpointInterval = value;
				cfg.Save();
				DebugConsole.Log($"[QuickSL] Auto-checkpoint interval set to {value}");
			}
		}

		public static int MaxAutoCount =>
			Mathf.Clamp(Configuration.Instance?.Host?.Server?.QuickCheckpointMaxCount ?? QuickCheckpointRules.DefaultMaxAuto, 2, 20);

		public static void OnWorldSpawned()
		{
			IsReloading = false;
			_reusable = null;
			float gameTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f;
			Scheduler.Reset(gameTime);
		}

		public static void OnSessionEnded()
		{
			_reusable = null;
			Scheduler.Clear();
		}

		public static string GetCheckpointDir()
		{
			string active = SaveLoader.GetActiveSaveFilePath();
			if (string.IsNullOrEmpty(active))
				return null;
			string dir = Path.GetDirectoryName(active);
			if (string.IsNullOrEmpty(dir))
				return null;
			return Path.Combine(dir, QuickCheckpointRules.SubFolderName);
		}

		public static List<QuickCheckpointMeta> ListCheckpoints()
		{
			var result = new List<QuickCheckpointMeta>();
			try
			{
				string dir = GetCheckpointDir();
				if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
					return result;

				foreach (string file in Directory.GetFiles(dir, "cp_*.sav"))
				{
					string name = Path.GetFileName(file);
					if (!QuickCheckpointRules.TryParseFileName(name, out var meta) || meta == null)
						continue;
					meta.FullPath = file;
					try { meta.FileSizeBytes = new FileInfo(file).Length; }
					catch { meta.FileSizeBytes = 0; }
					result.Add(meta);
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Listing checkpoints failed: {ex.Message}");
			}
			return QuickCheckpointRules.SortNewestFirst(result);
		}

		public static QuickCheckpointMeta SaveCheckpoint(QuickCheckpointKind kind, bool silent = false, string protectedPath = null)
		{
			if (!MultiplayerSession.IsHost || !Utils.IsInGame() || SaveLoader.Instance == null)
				return null;
			if (IsReloading && kind != QuickCheckpointKind.PreReload)
				return null;

			try
			{
				string dir = GetCheckpointDir();
				if (string.IsNullOrEmpty(dir))
				{
					DebugConsole.LogWarning("[QuickSL] Cannot save checkpoint: active save path is empty.");
					return null;
				}
				Directory.CreateDirectory(dir);

				int cycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 1;
				int pct = GameClock.Instance != null
					? Mathf.Clamp(Mathf.FloorToInt(GameClock.Instance.GetCurrentCycleAsPercentage() * 100f), 0, 99)
					: 0;
				var now = System.DateTime.Now;
				string fileName = QuickCheckpointRules.FormatFileName(kind, now, cycle, pct);
				string fullPath = Path.Combine(dir, fileName);

				// Handle same-second back-to-back saves cleanly (looping so 3+ saves in 1s never overwrite).
				int bumpGuard = 0;
				while (File.Exists(fullPath) && bumpGuard < 120)
				{
					bumpGuard++;
					now = now.AddSeconds(1);
					fileName = QuickCheckpointRules.FormatFileName(kind, now, cycle, pct);
					fullPath = Path.Combine(dir, fileName);
				}

				double t0 = MonotonicClock.Seconds;
				// isAutoSave=false skips Klei autosave pruning; updateSavePointer=false keeps the real colony save path intact.
				SaveLoader.Instance.Save(fullPath, isAutoSave: false, updateSavePointer: false);
				double elapsedMs = (MonotonicClock.Seconds - t0) * 1000.0;

				if (GameClock.Instance != null)
					Scheduler.Reset(GameClock.Instance.GetTime());

				long bytes = File.Exists(fullPath) ? new FileInfo(fullPath).Length : 0;
				var meta = new QuickCheckpointMeta
				{
					FileName = fileName,
					FullPath = fullPath,
					Kind = kind,
					TimestampLocal = now,
					Cycle = cycle,
					CyclePercent = pct,
					FileSizeBytes = bytes,
				};

				try
				{
					var timelineMeta = ONI_Together.SharedUniverse.SingleWorldRollbackService.BuildTimelineMetaForCurrentState(meta);
					Shared.SharedUniverse.CheckpointTimelineMeta.SaveSidecar(fullPath, timelineMeta);
				}
				catch (System.Exception sideEx)
				{
					DebugConsole.LogWarning($"[QuickSL] Saving timeline sidecar for {fileName} failed: {sideEx.Message}");
				}

				PruneOldCheckpoints(protectedPath);
				DebugConsole.Log($"[QuickSL] Saved {kind} checkpoint {fileName} ({bytes / 1024} KB) in {elapsedMs:F0} ms");

				if (!silent)
				{
					string chatText = kind == QuickCheckpointKind.Manual
						? string.Format(SM.QUICK_SL_SAVED_MANUAL, cycle, pct)
						: string.Format(SM.QUICK_SL_SAVED_AUTO, cycle, pct);
					try { OxySyncChat.AddSystemMessage(chatText); }
					catch (System.Exception ex) { DebugConsole.LogWarning($"[QuickSL] Chat notify failed: {ex.Message}"); }
				}

				return meta;
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] SaveCheckpoint({kind}) failed: {ex}");
				return null;
			}
		}

		private static void PruneOldCheckpoints(string protectedPath = null)
		{
			try
			{
				string normalizedProtected = !string.IsNullOrEmpty(protectedPath) ? Path.GetFullPath(protectedPath) : null;
				var all = ListCheckpoints();
				var toDelete = QuickCheckpointRules.SelectToPrune(
					all,
					maxAuto: MaxAutoCount,
					maxManual: QuickCheckpointRules.DefaultMaxManual,
					maxPreReload: QuickCheckpointRules.DefaultMaxPreReload);
				foreach (var item in toDelete)
				{
					try
					{
						if (string.IsNullOrEmpty(item.FullPath))
							continue;
						if (normalizedProtected != null && string.Equals(Path.GetFullPath(item.FullPath), normalizedProtected, System.StringComparison.OrdinalIgnoreCase))
							continue;
						if (File.Exists(item.FullPath))
							File.Delete(item.FullPath);
						string sidecar = Shared.SharedUniverse.CheckpointTimelineMeta.SidecarPathFor(item.FullPath);
						if (File.Exists(sidecar))
							File.Delete(sidecar);
					}
					catch (System.Exception ex)
					{
						DebugConsole.LogWarning($"[QuickSL] Deleting old checkpoint {item.FileName} failed: {ex.Message}");
					}
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] PruneOldCheckpoints failed: {ex.Message}");
			}
		}

		// ---- Copying a recent colony save in as the automatic checkpoint (no second save stall) ----

		/// <summary>The newest finished colony save, with the world timeline captured when it finished (main thread).</summary>
		private sealed class ReusableSave
		{
			public string Path;
			public double EndSeconds;
			public System.DateTime TimestampLocal;
			public int Cycle;
			public int CyclePercent;
			public Shared.SharedUniverse.CheckpointTimelineMeta Timeline;
		}

		private sealed class AdoptResult
		{
			public bool Ok;
			public string Source;
			public string FileName;
			public long Bytes;
			public double Ms;
			public int Cycle;
			public int CyclePercent;
			public string Error;
		}

		private static ReusableSave _reusable;
		private static volatile bool _adoptInFlight;
		private static volatile AdoptResult _adoptDone;

		private static void CurrentCycle(out int cycle, out int pct)
		{
			cycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 1;
			pct = GameClock.Instance != null
				? Mathf.Clamp(Mathf.FloorToInt(GameClock.Instance.GetCurrentCycleAsPercentage() * 100f), 0, 99)
				: 0;
		}

		/// <summary>
		/// SaveLoader.Save finished (SaveLoader_Save_Timing_Patch, main thread). A colony save is remembered with the
		/// world timeline as it is now (= the save's content), so a checkpoint coming due within the gap can copy it.
		/// A checkpoint covers everything saved before it.
		/// </summary>
		internal static void OnSaveFinished(string path, bool isAutoSave, double endSeconds, bool failed)
		{
			if (failed || !MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;
			string name = Path.GetFileName(path ?? string.Empty) ?? string.Empty;
			if (name.StartsWith(Shared.Perf.HostSavePolicy.CheckpointFilePrefix, System.StringComparison.OrdinalIgnoreCase))
			{
				_reusable = null;
				return;
			}
			if (CurrentInterval == QuickCheckpointInterval.Off
				|| !Shared.Perf.HostSavePolicy.IsReusableSave(path, isAutoSave, SaveLoader.GetActiveSaveFilePath()))
				return;

			CurrentCycle(out int cycle, out int pct);
			var now = System.DateTime.Now;
			var cp = new QuickCheckpointMeta { Kind = QuickCheckpointKind.Auto, TimestampLocal = now, Cycle = cycle, CyclePercent = pct };
			_reusable = new ReusableSave
			{
				Path = path,
				EndSeconds = endSeconds,
				TimestampLocal = now,
				Cycle = cycle,
				CyclePercent = pct,
				Timeline = ONI_Together.SharedUniverse.SingleWorldRollbackService.BuildTimelineMetaForCurrentState(cp),
			};
		}

		/// <summary>
		/// Main thread: waits for a background save (dedicated server) to finish writing, then copies the file on a
		/// worker thread. False: nothing started (the caller counts this checkpoint as skipped).
		/// </summary>
		private static bool StartAdopt(ReusableSave save)
		{
			_reusable = null; // one attempt per save
			if (save == null || string.IsNullOrEmpty(save.Path))
				return false;
			string dir = GetCheckpointDir();
			if (string.IsNullOrEmpty(dir))
				return false;
			Directory.CreateDirectory(dir);

			try { MoonoDedicatedBridge.WaitAllBackgroundSaves(); }
			catch (System.Exception) { }
			var source = new FileInfo(save.Path);
			if (!source.Exists || source.Length <= 0)
			{
				DebugConsole.LogWarning($"[QuickSL] Recent save {Path.GetFileName(save.Path)} is gone; skipping this auto checkpoint.");
				return false;
			}
			long length = source.Length;
			System.DateTime writeTime = source.LastWriteTimeUtc;

			var stamp = save.TimestampLocal;
			string fileName = QuickCheckpointRules.FormatFileName(QuickCheckpointKind.Auto, stamp, save.Cycle, save.CyclePercent);
			for (int guard = 0; File.Exists(Path.Combine(dir, fileName)) && guard < 120; guard++)
			{
				stamp = stamp.AddSeconds(1);
				fileName = QuickCheckpointRules.FormatFileName(QuickCheckpointKind.Auto, stamp, save.Cycle, save.CyclePercent);
			}
			string finalPath = Path.Combine(dir, fileName);
			var timeline = save.Timeline;
			if (timeline != null)
			{
				timeline.FileName = fileName;
				timeline.FileSizeBytes = length;
				timeline.TimestampLocalTicks = stamp.Ticks;
			}

			_adoptInFlight = true;
			System.Threading.Tasks.Task.Run(() => CopyIn(save, dir, finalPath, fileName, length, writeTime, timeline));
			return true;
		}

		/// <summary>Worker thread: plain file I/O only; the result goes back to the main thread.</summary>
		private static void CopyIn(ReusableSave save, string dir, string finalPath, string fileName, long length,
			System.DateTime writeTime, Shared.SharedUniverse.CheckpointTimelineMeta timeline)
		{
			string part = Path.Combine(dir, "~adopt_" + System.Guid.NewGuid().ToString("N") + ".part");
			var result = new AdoptResult
			{
				Source = Path.GetFileName(save.Path),
				FileName = fileName,
				Bytes = length,
				Cycle = save.Cycle,
				CyclePercent = save.CyclePercent,
			};
			long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
			try
			{
				// Share everything: a save that starts meanwhile must not fail; a rewritten source is detected below.
				using (var src = new FileStream(save.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 20))
				using (var dst = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
					src.CopyTo(dst, 1 << 20);
				var after = new FileInfo(save.Path);
				if (!after.Exists || after.Length != length || after.LastWriteTimeUtc != writeTime || new FileInfo(part).Length != length)
					throw new IOException("the save was rewritten while it was copied");
				if (timeline != null)
					Shared.SharedUniverse.CheckpointTimelineMeta.SaveSidecar(finalPath, timeline);
				File.Move(part, finalPath);
				result.Ok = true;
			}
			catch (System.Exception ex)
			{
				result.Error = ex.Message;
				try { if (File.Exists(part)) File.Delete(part); } catch { }
				try
				{
					string sidecar = Shared.SharedUniverse.CheckpointTimelineMeta.SidecarPathFor(finalPath);
					if (!File.Exists(finalPath) && File.Exists(sidecar))
						File.Delete(sidecar);
				}
				catch { }
			}
			result.Ms = (System.Diagnostics.Stopwatch.GetTimestamp() - t0) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
			_adoptDone = result;
			_adoptInFlight = false;
		}

		/// <summary>Main thread: log, prune and announce a finished copy; a failed copy falls back to a normal save.</summary>
		private static void ConsumeAdoptResult()
		{
			var done = _adoptDone;
			if (done == null)
				return;
			_adoptDone = null;
			if (done.Ok)
			{
				ONI_Together.DebugTools.NetPerf.CheckpointsAdopted++;
				PruneOldCheckpoints();
				DebugConsole.Log($"[QuickSL] Saved Auto checkpoint {done.FileName} by copying the recent save {done.Source} ({done.Bytes / 1024} KB) in {done.Ms:F0} ms off the main thread");
				try { OxySyncChat.AddSystemMessage(string.Format(SM.QUICK_SL_SAVED_AUTO, done.Cycle, done.CyclePercent)); }
				catch (System.Exception ex) { DebugConsole.LogWarning($"[QuickSL] Chat notify failed: {ex.Message}"); }
				return;
			}
			DebugConsole.LogWarning($"[QuickSL] Copying the recent save {done.Source} as a checkpoint failed ({done.Error}); saving a checkpoint instead.");
			if (!IsReloading && !GameServerHardSync.IsHardSyncInProgress)
				SaveCheckpoint(QuickCheckpointKind.Auto);
		}

		/// <summary>Fallback reset when returning to the main menu after an aborted or failed async load.</summary>
		public static void ResetReloadState()
		{
			IsReloading = false;
			MultiplayerPauseHold.Release(PauseHoldReason.HardSync);
		}

		public static bool ReloadCheckpoint(string checkpointPath, out string error)
		{
			error = string.Empty;
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
			{
				error = "not hosting in game";
				return false;
			}
			if (IsReloading || GameServerHardSync.IsHardSyncInProgress)
			{
				error = "a reload or hard sync is already in progress";
				return false;
			}
			if (string.IsNullOrEmpty(checkpointPath) || !File.Exists(checkpointPath))
			{
				error = "checkpoint file not found";
				return false;
			}

			string activeSave = SaveLoader.GetActiveSaveFilePath();
			if (string.IsNullOrEmpty(activeSave))
			{
				error = "active save path is empty";
				return false;
			}

			IsReloading = true;
			QuickCheckpointScreen.Close("reload");
			PauseScreen.Instance?.Show(false);
			CoroutineRunner.RunOne(ReloadHostCoroutine(checkpointPath, activeSave, savePreReloadBackup: true, customLabel: null, deleteSourceAfterCopy: false));
			return true;
		}

		/// <summary>
		/// Executes the battle-tested Quick SL host+client reload for a pre-spliced single-world rollback save.
		/// Caller (<see cref="ONI_Together.SharedUniverse.SingleWorldRollbackService"/>) has already captured the PreReload backup L (T1).
		/// </summary>
		public static bool ReloadSplicedCheckpoint(string splicedPath, string overlayLabel, out string error)
		{
			error = string.Empty;
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
			{
				error = "not hosting in game";
				return false;
			}
			if (IsReloading || GameServerHardSync.IsHardSyncInProgress)
			{
				error = "a reload or hard sync is already in progress";
				return false;
			}
			if (string.IsNullOrEmpty(splicedPath) || !File.Exists(splicedPath))
			{
				error = "spliced checkpoint file not found";
				return false;
			}

			string activeSave = SaveLoader.GetActiveSaveFilePath();
			if (string.IsNullOrEmpty(activeSave))
			{
				error = "active save path is empty";
				return false;
			}

			IsReloading = true;
			QuickCheckpointScreen.Close("single-world-reload");
			PauseScreen.Instance?.Show(false);
			CoroutineRunner.RunOne(ReloadHostCoroutine(splicedPath, activeSave, savePreReloadBackup: false, customLabel: overlayLabel, deleteSourceAfterCopy: true));
			return true;
		}

		private static IEnumerator ReloadHostCoroutine(string checkpointPath, string activeSavePath, bool savePreReloadBackup, string customLabel, bool deleteSourceAfterCopy)
		{
			string fileName = Path.GetFileName(checkpointPath);
			string fullSrc = Path.GetFullPath(checkpointPath);
			string fullDst = Path.GetFullPath(activeSavePath);
			DebugConsole.Log($"[QuickSL] Starting multiplayer rollback reload to {fileName} (preBackup={savePreReloadBackup})...");

			JoinReplayManager.InvalidateAll("world-transition");
			MultiplayerPauseHold.Acquire(PauseHoldReason.HardSync, "quick sl reload");
			try
			{
				if (savePreReloadBackup)
				{
					// Save a pre-reload backup while protecting fullSrc so reloading the oldest PreReload never prunes itself!
					SaveCheckpoint(QuickCheckpointKind.PreReload, silent: true, protectedPath: fullSrc);
				}

				// Validate and copy BEFORE notifying/disconnecting clients so a missing/locked file never kicks players.
				if (!File.Exists(fullSrc))
					throw new FileNotFoundException($"Checkpoint file missing before reload: {fullSrc}", fullSrc);

				if (!string.Equals(fullSrc, fullDst, System.StringComparison.OrdinalIgnoreCase))
				{
					string dstDir = Path.GetDirectoryName(fullDst);
					if (!string.IsNullOrEmpty(dstDir))
						Directory.CreateDirectory(dstDir);
					File.Copy(fullSrc, fullDst, overwrite: true);
					if (deleteSourceAfterCopy)
					{
						try { File.Delete(fullSrc); }
						catch { }
					}
				}

				string label = !string.IsNullOrEmpty(customLabel) ? customLabel : FormatLabel(checkpointPath);
				string clientMsg = string.Format(SM.QUICK_SL_CLIENT_WAITING, label);
				string hostMsg = string.Format(SM.QUICK_SL_HOST_RELOADING, label);

				MultiplayerOverlay.Show(hostMsg);
				PacketSender.SendToAllClients(new HostReloadingPacket(clientMsg));
			}
			catch (System.Exception ex)
			{
				IsReloading = false;
				MultiplayerPauseHold.Release(PauseHoldReason.HardSync);
				MultiplayerOverlay.Close();
				DebugConsole.LogWarning($"[QuickSL] Pre-reload prepare failed: {ex}");
				yield break;
			}

			// Give the transport time to flush HostReloadingPacket to all connected clients.
			yield return new WaitForSecondsRealtime(0.45f);

			try
			{
				ONI_Together.SharedUniverse.WorldTimelineService.MarkHotReloadTransition();
				MultiplayerSession.ShouldHostAfterLoad = true;
				NetworkConfig.Stop();
				NetworkIdentityRegistry.Clear();
				MultiplayerSession.PlayerCursors.Clear();
				SaveHelper.CloseWorldUiBeforeReload();

				DebugConsole.Log($"[QuickSL] Calling LoadScreen.DoLoad({fullDst})");
				LoadScreen.DoLoad(fullDst);
			}
			catch (System.Exception ex)
			{
				ONI_Together.SharedUniverse.WorldTimelineService.ClearHotReloadTransition();
				MultiplayerSession.ShouldHostAfterLoad = false;
				IsReloading = false;
				MultiplayerPauseHold.Release(PauseHoldReason.HardSync);
				MultiplayerOverlay.Close();
				DebugConsole.LogWarning($"[QuickSL] Reload failed: {ex}");
			}
		}

		internal static void TickFromBehaviour()
		{
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;
			if (IsReloading || GameServerHardSync.IsHardSyncInProgress)
				return;

			// Auto-checkpoint cadence check
			var clock = GameClock.Instance;
			var speed = SpeedControlScreen.Instance;
			if (clock != null && speed != null)
			{
				ConsumeAdoptResult();
				if (!_adoptInFlight && Scheduler.ShouldAutoSave(CurrentInterval, clock.GetTime(), Time.unscaledDeltaTime, speed.IsPaused))
				{
					// perf/net M7: another save within the last 5 real minutes already covers the rollback window, so
					// do not stall the host for a second full save. A colony save (Klei autosave, active save) is copied
					// in as this checkpoint; after a checkpoint (or a save that cannot be copied) this one is skipped.
					var recent = _reusable;
					var action = Shared.Perf.HostSavePolicy.DecideAutoCheckpoint(MonotonicClock.Seconds,
						ONI_Together.Patches.GamePatches.SaveLoader_Save_Timing_Patch.LastSaveEndSeconds,
						recent != null, recent?.EndSeconds ?? 0);
					switch (action)
					{
						case Shared.Perf.AutoCheckpointAction.SaveNew:
							SaveCheckpoint(QuickCheckpointKind.Auto);
							break;
						case Shared.Perf.AutoCheckpointAction.WaitForRecent:
							break; // still due next frame
						case Shared.Perf.AutoCheckpointAction.AdoptRecent:
							Scheduler.Reset(clock.GetTime());
							bool started = false;
							try { started = StartAdopt(recent); }
							catch (System.Exception ex) { DebugConsole.LogWarning($"[QuickSL] Starting the checkpoint copy failed: {ex.Message}"); }
							if (!started)
								ONI_Together.DebugTools.NetPerf.CheckpointsSkipped++;
							break;
						default:
							Scheduler.Reset(clock.GetTime());
							ONI_Together.DebugTools.NetPerf.CheckpointsSkipped++;
							break;
					}
				}
			}

			// Host hotkeys: Ctrl+F5 (Quick Save), Ctrl+F9 (Quick Load dialog)
			bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
			if (!ctrl || IsTextInputFocused())
				return;

			if (Input.GetKeyDown(KeyCode.F5))
			{
				SaveCheckpoint(QuickCheckpointKind.Manual);
			}
			else if (Input.GetKeyDown(KeyCode.F9))
			{
				QuickCheckpointScreen.Toggle();
			}
		}

		private static bool IsTextInputFocused()
		{
			return ONI_Together.Misc.Utils.IsAnyTextInputFocused();
		}

		public static string FormatLabel(string path)
		{
			string name = Path.GetFileName(path);
			if (QuickCheckpointRules.TryParseFileName(name, out var meta) && meta != null)
				return FormatLabel(meta);
			return name;
		}

		public static string FormatLabel(QuickCheckpointMeta meta)
		{
			string kind = KindLabel(meta.Kind);
			return string.Format(CultureInfo.InvariantCulture, "[{0}] 第 {1} 周期 {2:D2}% ({3:HH:mm:ss})", kind, meta.Cycle, meta.CyclePercent, meta.TimestampLocal);
		}

		public static string KindLabel(QuickCheckpointKind kind) => kind switch
		{
			QuickCheckpointKind.Manual => SM.QUICK_SL_KIND_MANUAL,
			QuickCheckpointKind.PreReload => SM.QUICK_SL_KIND_PRERELOAD,
			_ => SM.QUICK_SL_KIND_AUTO,
		};

		public static string IntervalLabel(QuickCheckpointInterval interval) => interval switch
		{
			QuickCheckpointInterval.Off => SM.QUICK_SL_INT_OFF,
			QuickCheckpointInterval.CycleQuarter => SM.QUICK_SL_INT_QUARTER,
			QuickCheckpointInterval.CycleHalf => SM.QUICK_SL_INT_HALF,
			QuickCheckpointInterval.CycleFull => SM.QUICK_SL_INT_FULL,
			QuickCheckpointInterval.Real3Min => SM.QUICK_SL_INT_3M,
			QuickCheckpointInterval.Real5Min => SM.QUICK_SL_INT_5M,
			_ => SM.QUICK_SL_INT_HALF,
		};

		// ---- TestHarness: sl [list NAME|save [auto|manual]|load [latest|INDEX]|interval VALUE|open|close] ----
		public static string Command(string[] a, System.Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "list";
			switch (sub)
			{
				case "list":
				{
					var list = ListCheckpoints();
					var rows = new List<object>(list.Count);
					for (int i = 0; i < list.Count; i++)
					{
						var m = list[i];
						rows.Add(new Dictionary<string, object>
						{
							["index"] = i,
							["file"] = m.FileName,
							["kind"] = m.Kind.ToString(),
							["cycle"] = m.Cycle,
							["percent"] = m.CyclePercent,
							["bytes"] = m.FileSizeBytes,
							["time"] = m.TimestampLocal.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
						});
					}
					var payload = new Dictionary<string, object>
					{
						["interval"] = CurrentInterval.ToString(),
						["maxAuto"] = MaxAutoCount,
						["reloading"] = IsReloading,
						["count"] = list.Count,
						["checkpoints"] = rows,
					};
					string name = a.Length > 2 ? a[2] : "list";
					return writeJson("sl_" + name, payload) + $" interval={CurrentInterval} count={list.Count} reloading={IsReloading}";
				}
				case "save":
				{
					var kind = a.Length > 2 && a[2].ToLowerInvariant() == "auto"
						? QuickCheckpointKind.Auto
						: QuickCheckpointKind.Manual;
					var saved = SaveCheckpoint(kind);
					return saved != null
						? $"saved {saved.FileName} cycle={saved.Cycle} pct={saved.CyclePercent} bytes={saved.FileSizeBytes}"
						: "save failed";
				}
				case "load":
				{
					var list = ListCheckpoints();
					if (list.Count == 0) return "load failed: no checkpoints";
					int idx = 0;
					if (a.Length > 2 && a[2].ToLowerInvariant() != "latest")
					{
						if (!int.TryParse(a[2], NumberStyles.None, CultureInfo.InvariantCulture, out idx) || idx < 0 || idx >= list.Count)
							return $"load failed: invalid index '{a[2]}' (count={list.Count})";
					}
					var target = list[idx];
					if (!ReloadCheckpoint(target.FullPath, out string err))
						return $"load failed: {err}";
					return $"reloading {target.FileName} cycle={target.Cycle} pct={target.CyclePercent}";
				}
				case "interval":
				{
					if (a.Length < 3) return $"interval={CurrentInterval}";
					if (!QuickCheckpointRules.TryParseInterval(a[2], out var parsed))
						return $"interval failed: unknown '{a[2]}'";
					CurrentInterval = parsed;
					return $"interval={CurrentInterval}";
				}
				case "world":
				{
					if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int targetWorld))
						return "usage: sl world <worldId> [latest|INDEX|FILENAME]";
					string selector = a.Length > 3 ? a[3] : "latest";
					if (!MultiplayerSession.IsHost)
					{
						PacketSender.SendToHost(new ONI_Together.SharedUniverse.SingleWorldRollbackRequestPacket
						{
							SenderId = MultiplayerSession.LocalUserID,
							WorldId = targetWorld,
							CheckpointFileName = selector,
						});
						return $"requested client single-world rollback w{targetWorld} -> {selector}";
					}

					string targetFile = selector;
					if (selector.Equals("latest", System.StringComparison.OrdinalIgnoreCase)
						|| int.TryParse(selector, NumberStyles.None, CultureInfo.InvariantCulture, out _))
					{
						var list = ListCheckpoints();
						if (list.Count == 0)
							return "world rollback failed: no checkpoints";
						int idx = 0;
						if (!selector.Equals("latest", System.StringComparison.OrdinalIgnoreCase))
							idx = int.Parse(selector, CultureInfo.InvariantCulture);
						if (idx < 0 || idx >= list.Count)
							return $"world rollback failed: invalid index {idx} (count={list.Count})";
						targetFile = list[idx].FileName;
					}

					bool ok = ONI_Together.SharedUniverse.SingleWorldRollbackService.TryRollbackSingleWorld(
						targetWorld,
						targetFile,
						ONI_Together.SharedUniverse.PerPlayerOwnership.LocalKey,
						Utils.GetLocalPlayerName(),
						isHost: true,
						out string msg);
					return ok ? $"splicing w{targetWorld} -> {targetFile}: {msg}" : $"world rollback failed: {msg}";
				}
				case "open":
					QuickCheckpointScreen.Open();
					return $"open={QuickCheckpointScreen.IsOpen}";
				case "close":
					QuickCheckpointScreen.Close("harness");
					return $"open={QuickCheckpointScreen.IsOpen}";
				default:
					return "usage: sl [list NAME|save [auto|manual]|load [latest|INDEX]|world WORLDID [latest|INDEX|FILE]|interval off|quarter|half|full|3m|5m|open|close]";
			}
		}
	}

	internal sealed class QuickCheckpointBehaviour : MonoBehaviour
	{
		private void Update()
		{
			try
			{
				QuickCheckpointService.TickFromBehaviour();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Behaviour update failed: {ex.Message}");
			}
		}
	}
}
