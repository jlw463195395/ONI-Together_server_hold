using HarmonyLib;
using Klei;
using ONI_Together;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc;
using ONI_Together.Misc.World;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.States;
using ONI_Together.Networking.Transport.Steamworks;
using Steamworks;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;
using UnityEngine;

public static class SaveHelper
{
	public static bool IsLoadingMultiplayerSave { get; private set; }

	private static string _pendingLoadError;

	public static void ClearMultiplayerSaveLoad() => IsLoadingMultiplayerSave = false;

	public static void QueueLoadError(string message) => _pendingLoadError = message;

	public static bool TryConsumeLoadError(out string message)
	{
		message = _pendingLoadError;
		_pendingLoadError = null;
		return !string.IsNullOrEmpty(message);
	}

	public static int SAVEFILE_CHUNKSIZE_KB
	{
		get
		{
			int minChunkKB = NetworkConfig.IsLanConfig() ? 1 : 64;
			return Math.Max(minChunkKB, Configuration.GetHostProperty<int>("SaveFileTransferChunkKB"));
		}
	}
	public static void RequestWorldLoad(WorldSave world)
	{
		using var _ = Profiler.Scope();

		NetworkingComponent.scheduler.Run(() => LoadWorldSave(Path.GetFileNameWithoutExtension(world.Name), world.Data));
	}

	private static void LoadWorldSave(string name, byte[] data)
	{
		using var _ = Profiler.Scope();

		var savePath = SaveLoader.GetCloudSavesDefault() ? SaveLoader.GetCloudSavePrefix() : SaveLoader.GetSavePrefixAndCreateFolder();

		var baseName = Path.GetFileNameWithoutExtension(name);
		var path = SecurePath.Combine(savePath, baseName, $"{baseName}.sav");

		Directory.CreateDirectory(Path.GetDirectoryName(path));

		try
		{
			string cloudPrefix = SaveLoader.GetCloudSavePrefix();
			if (!string.IsNullOrEmpty(cloudPrefix))
			{
				string cloudDir = Path.Combine(cloudPrefix, baseName);
				if (!Directory.Exists(cloudDir))
					Directory.CreateDirectory(cloudDir);
			}
			string localPrefix = SaveLoader.GetSavePrefixAndCreateFolder();
			if (!string.IsNullOrEmpty(localPrefix))
			{
				string localDir = Path.Combine(localPrefix, baseName);
				if (!Directory.Exists(localDir))
					Directory.CreateDirectory(localDir);
			}
		}
		catch { }

		File.WriteAllBytes(path, data);

		try
		{
			string pngPath = Path.ChangeExtension(path, ".png");
			if (!File.Exists(pngPath))
				File.WriteAllBytes(pngPath, new byte[0]);
		}
		catch { }

		if (!SavegameDlcListValid(data, out string errorMsg))
		{
			ShowMessageAndReturnToMainMenu(errorMsg);
			return;
		}

		// Notify host before disconnecting so it can suppress leave/join messages
		ReadyManager.SendReadyStatusPacket(ClientReadyState.Loading);

		GameClient.SetState(ClientState.LoadingWorld);
		SaveChunkAssembler.IsExpectingTransfer = false;
		GameClient.CacheCurrentServer();
		GameClient.Disconnect();
		PacketHandler.readyToProcess = false;
		NetworkIdentityRegistry.Clear();
		MultiplayerSession.PlayerCursors.Clear();
		MultiplayerOverlay.ShowTransferStatus(global::STRINGS.UI.FRONTEND.LOADING);

		CloseWorldUiBeforeReload();
		IsLoadingMultiplayerSave = true;
		try
		{
			LoadScreen.DoLoad(path);
		}
		catch
		{
			IsLoadingMultiplayerSave = false;
			throw;
		}
	}

	/// <summary>
	/// DoLoad shuts the sim down at once but swaps the scene a frame later. In that frame a
	/// selected duplicant's vitals panel or an open overlay reads freed Grid arrays and throws.
	/// </summary>
	internal static void CloseWorldUiBeforeReload()
	{
		try
		{
			if (SelectTool.Instance != null)
				SelectTool.Instance.Select(null, true);

			var overlay = OverlayScreen.Instance;
			if (overlay != null && overlay.mode != OverlayModes.None.ID)
				overlay.ToggleOverlay(OverlayModes.None.ID, false);

			ONI_Together.ServerMode.QuickCheckpointScreen.OnSessionEnded();
			ONI_Together.SharedUniverse.WorldTimelineUi.DestroyUi();
			DisarmReportErrorDialogsBeforeReload();
		}
		catch (System.Exception ex)
		{
			DebugConsole.LogWarning($"[SaveHelper] Could not close the world UI before reload: {ex.Message}");
		}
	}

	/// <summary>
	/// ReportErrorDialog.OnDestroy() calls App.QuitCode(1) whenever KCrashReporter.terminateOnError is true.
	/// If a recoverable error spawned a ReportErrorDialog before an automatic multiplayer fallback reload,
	/// disarm and destroy it synchronously here so LoadScreen.DoLoad unloading the old scene does not kill the game.
	/// </summary>
	private static void DisarmReportErrorDialogsBeforeReload()
	{
		bool prevTerminate = KCrashReporter.terminateOnError;
		try
		{
			var dialogs = UnityEngine.Object.FindObjectsByType<ReportErrorDialog>(FindObjectsInactive.Include, FindObjectsSortMode.None);
			var reporters = UnityEngine.Object.FindObjectsByType<KCrashReporter>(FindObjectsInactive.Include, FindObjectsSortMode.None);
			var errorScreenField = AccessTools.Field(typeof(KCrashReporter), "errorScreen");

			bool any = (dialogs != null && dialogs.Length > 0);
			if (!any && reporters != null && errorScreenField != null)
			{
				for (int i = 0; i < reporters.Length; i++)
				{
					if (reporters[i] != null && errorScreenField.GetValue(reporters[i]) is GameObject es && es != null)
					{
						any = true;
						break;
					}
				}
			}
			if (!any)
				return;

			KCrashReporter.terminateOnError = false;
			if (dialogs != null)
			{
				for (int i = 0; i < dialogs.Length; i++)
				{
					var d = dialogs[i];
					if (d != null && d.gameObject != null && d.gameObject.scene.IsValid())
						UnityEngine.Object.DestroyImmediate(d.gameObject);
				}
			}
			if (reporters != null && errorScreenField != null)
			{
				for (int i = 0; i < reporters.Length; i++)
				{
					var r = reporters[i];
					if (r == null)
						continue;
					if (errorScreenField.GetValue(r) is GameObject es && es != null && es.scene.IsValid())
						UnityEngine.Object.DestroyImmediate(es);
					errorScreenField.SetValue(r, null);
				}
			}
			KCrashReporter.hasCrash = false;
			DebugConsole.Log("[SaveHelper] Disarmed active ReportErrorDialog before multiplayer save reload.");
		}
		catch (System.Exception ex)
		{
			DebugConsole.LogWarning($"[SaveHelper] DisarmReportErrorDialogsBeforeReload warning: {ex.Message}");
		}
		finally
		{
			KCrashReporter.terminateOnError = prevTerminate;
		}
	}

	public static void ShowMessageAndReturnToMainMenu(string msg)
	{
		using var _ = Profiler.Scope();

		CoroutineRunner.RunOne(ShowMessageAndReturnToTitle(msg));
	}

	private static IEnumerator ShowMessageAndReturnToTitle(string msg = null)
	{
		using var _ = Profiler.Scope();

		// This is stupid
		try
		{
			if (msg == null)
			{
				msg = ONI_Together.STRINGS.UI.MP_OVERLAY.CLIENT.MENU_LOST_CONNECTION;
			}

			MultiplayerOverlay.Show(msg);
		}
		catch (Exception e)
		{
			// Something went wrong
			MultiplayerOverlay.Close();
			App.LoadScene("frontend");
		}

		yield return new WaitForSecondsRealtime(5);

		try
		{
			MultiplayerOverlay.Close();
			NetworkIdentityRegistry.Clear();
			NetworkConfig.Stop();

			App.LoadScene("frontend");
		}
		catch (Exception e)
		{
			MultiplayerOverlay.Close();
			// Something else went wrong
			App.LoadScene("frontend");
		}
	}


	[HarmonyPatch(typeof(KMod.Manager), nameof(KMod.Manager.Install))]
	public class Manager_Install_Patch
	{
		public static void Postfix(KMod.Mod mod)
		{
			using var _ = Profiler.Scope();

			if (mod.label.distribution_platform != KMod.Label.DistributionPlatform.Steam
			|| !ulong.TryParse(mod.label.id, out var localId))
				return;

			// Only installs a host mod sync is waiting for: an ordinary Workshop update at boot
			// otherwise restarted the game once per updated mod (two updates = two new instances).
			if (!MissingModIds.Contains(localId))
				return;

			RefreshMissingModList();
		}
	}

	static void RefreshMissingModList()
	{
		using var _ = Profiler.Scope();

		var mng = Global.Instance.modManager;
		foreach (var mod in Global.Instance.modManager.mods)
		{
			if (mod.label.distribution_platform != KMod.Label.DistributionPlatform.Steam
			|| !ulong.TryParse(mod.label.id, out var localId))
				continue;
			if (MissingModIds.Contains(localId) && mod.status == KMod.Mod.Status.Installed)
			{
				MissingModIds.Remove(localId);
				DebugConsole.Log("enabling freshly installed mod " + mod.title + ", remaining missing mods: " + MissingModIds.Count);
				mod.SetEnabledForActiveDlc(true);
			}
		}
		mng.Save();
		if (!MissingModIds.Any())
		{
			App.instance.Restart();
		}
	}

	static HashSet<ulong> MissingModIds = [];
	internal static void SyncModsAndRestart(HashSet<ulong> notEnabled, HashSet<ulong> notDisabled, HashSet<ulong> missingMods)
	{
		using var _ = Profiler.Scope();

		var mng = Global.Instance.modManager;
		// Prefer Steam copy when both Steam and Local copies of the same numeric Workshop ID exist,
		// so enabling a missing Workshop mod never enables two duplicate copies simultaneously.
		var enabledOnce = new HashSet<ulong>();
		foreach (var pass in new[] { KMod.Label.DistributionPlatform.Steam, KMod.Label.DistributionPlatform.Local })
		{
			foreach (var mod in Global.Instance.modManager.mods)
			{
				if (mod.label.distribution_platform != pass)
					continue;
				if (!Shared.ServerMode.WorkshopModSyncRules.TryExtractWorkshopId(true, mod.label.id, out var localId))
					continue;
				if (notDisabled.Contains(localId))
					mod.SetEnabledForActiveDlc(false);
				else if (notEnabled.Contains(localId) && enabledOnce.Add(localId))
					mod.SetEnabledForActiveDlc(true);
			}
		}
		MissingModIds = missingMods;
		mng.Save();
		if (!MissingModIds.Any())
			App.instance.Restart();
		else
			SubToAllMissing();
	}
	public static void SubToAllMissing()
	{
		using var _ = Profiler.Scope();

		Global.Instance.StartCoroutine(DelayedSubscription());
	}

	static void SubToMissing(ulong steamID)
	{
		using var _ = Profiler.Scope();

		SteamUGC.SubscribeItem(new PublishedFileId_t(steamID));
	}
	static IEnumerator DelayedSubscription()
	{
		using var _ = Profiler.Scope();

		float modsToSub = MissingModIds.Count;
		float waitingDelay = Mathf.Clamp(15f / modsToSub, 0.05f, 0.5f);

		foreach (ulong id in MissingModIds)
		{
			SubToMissing(id);
			yield return new WaitForSeconds(waitingDelay);
		}
	}


	static StringBuilder sb = new();
	public static bool SteamModListSynced(List<ulong> steamMods, out HashSet<ulong> toEnable, out HashSet<ulong> toDisable, out HashSet<ulong> missingMods)
	{
		using var _ = Profiler.Scope();

		sb.Clear();

		var mods = Global.Instance.modManager.mods;
		var localSnapshots = new List<Shared.ServerMode.ModEntrySnapshot>(mods.Count);
		var titlesById = new Dictionary<ulong, string>();
		foreach (var mod in mods)
		{
			bool isSteamOrLocal = mod.label.distribution_platform == KMod.Label.DistributionPlatform.Steam
				|| mod.label.distribution_platform == KMod.Label.DistributionPlatform.Local;
			localSnapshots.Add(new Shared.ServerMode.ModEntrySnapshot(isSteamOrLocal, mod.label.id, mod.IsEnabledForActiveDlc()));
			if (Shared.ServerMode.WorkshopModSyncRules.TryExtractWorkshopId(isSteamOrLocal, mod.label.id, out var localId) && !titlesById.ContainsKey(localId))
				titlesById[localId] = mod.title;
		}

		bool synced = Shared.ServerMode.WorkshopModSyncRules.EvaluateModListSync(
			steamMods,
			localSnapshots,
			out toEnable,
			out toDisable,
			out missingMods);

		if (!synced)
		{
			foreach (ulong id in toEnable)
				DebugConsole.Log($"mod {(titlesById.TryGetValue(id, out var t) ? t : id.ToString())} is different from host, it should be: enabled");
			foreach (ulong id in toDisable)
				DebugConsole.Log($"mod {(titlesById.TryGetValue(id, out var t) ? t : id.ToString())} is different from host, it should be: disabled");
			foreach (ulong id in missingMods)
				DebugConsole.Log($"mod {id} is missing locally compared to host");
		}

		return synced;
	}


	public static bool SavegameDlcListValid(IEnumerable<string> dlcIds, out string errorMsg)
	{
		using var _ = Profiler.Scope();

		errorMsg = string.Empty;
		HashSet<string> missingDLCs = new HashSet<string>();

		bool spacedOutSave = dlcIds.Contains(DlcManager.EXPANSION1_ID);

		foreach (var dlcId in dlcIds)
		{
			if (!DlcManager.IsContentSubscribed(dlcId))
			{
				DebugConsole.LogWarning($"[SaveHelper] Missing DLC required by savegame: {dlcId}");
				missingDLCs.Add(dlcId);
			}
		}
		if (spacedOutSave != DlcManager.IsExpansion1Active())
		{
			errorMsg = spacedOutSave
				? ONI_Together.STRINGS.UI.MP_OVERLAY.SYNC.DLCSYNC.WRONGDLC_BASEGAME
				: ONI_Together.STRINGS.UI.MP_OVERLAY.SYNC.DLCSYNC.WRONGDLC_SPACEDOUT;
			return false;
		}


		if (missingDLCs.Any())
		{
			errorMsg = ONI_Together.STRINGS.UI.MP_OVERLAY.SYNC.DLCSYNC.WRONGDLC_LISTHEADER + "\n" + string.Join(", ", missingDLCs.Select(id => DlcManager.GetDlcTitleNoFormatting(id)));
			return false;
		}
		return true;
	}

	public static bool SavegameDlcListValid(byte[] saveBytes, out string errorMsg)
	{
		using var _ = Profiler.Scope();

		errorMsg = null;
		IReader reader = new FastReader(saveBytes);
		//read the gameInfo to advance the filereader
		SaveGame.GameInfo gameInfo = SaveGame.GetHeader(reader, out SaveGame.Header header, "MP-Mod-Server-Save");
		///check if all dlcs of the savegame are currently active


		return SavegameDlcListValid(gameInfo.dlcIds, out errorMsg);

		///this is for later use if we want game mod syncing
		KSerialization.Manager.DeserializeDirectory(reader);
		if (header.IsCompressed)
		{
			int length = saveBytes.Length - reader.Position;
			byte[] compressedBytes = new byte[length];
			Array.Copy((Array)saveBytes, reader.Position, compressedBytes, 0, length);
			byte[] uncompressedBytes = SaveLoader.DecompressContents(compressedBytes);
			reader = new FastReader(uncompressedBytes);
		}

		Debug.Assert(reader.ReadKleiString() == "world");
		KSerialization.Deserializer deserializer = new KSerialization.Deserializer(reader);
		SaveFileRoot saveFileRoot = new();
		deserializer.Deserialize(saveFileRoot);
		if ((gameInfo.saveMajorVersion == 7 || gameInfo.saveMinorVersion < 8) && saveFileRoot.requiredMods != null)
		{
			saveFileRoot.active_mods = new List<KMod.Label>();
			foreach (ModInfo requiredMod in saveFileRoot.requiredMods)
				saveFileRoot.active_mods.Add(new KMod.Label()
				{
					id = requiredMod.assetID,
					version = (long)requiredMod.lastModifiedTime,
					distribution_platform = KMod.Label.DistributionPlatform.Steam,
					title = requiredMod.description
				});
			saveFileRoot.requiredMods.Clear();
		}

		var activeSaveMods = saveFileRoot.active_mods;

		KMod.Manager modManager = Global.Instance.modManager;
		_differenceCount = 0;
		HashSet<string> activeModsInSave = activeSaveMods.Select(mod => mod.defaultStaticID).ToHashSet(); //change to "id" if the check should be platform agnostic
		_activeModListIdOrder = new(activeModsInSave);
		ActiveModlistModIds = new(activeModsInSave);

		foreach (var mod in modManager.mods)
		{
			bool isCurrentlyActive = mod.IsEnabledForActiveDlc();
			if (activeModsInSave.Contains(mod.label.defaultStaticID))
			{
				if (!isCurrentlyActive)
					++_differenceCount;
				activeModsInSave.Remove(mod.label.defaultStaticID);
			}
			else
			{
				if (isCurrentlyActive)
					++_differenceCount;
			}
		}
		_missingMods = [.. activeModsInSave];
	}
	static int _differenceCount = 0;
	static HashSet<string> _missingMods = [];
	static List<string> _activeModListIdOrder = [];
	static HashSet<string> ActiveModlistModIds = [];

	public static string WorldName
	{
		get
		{
			var activePath = SaveLoader.GetActiveSaveFilePath();
			return Path.GetFileNameWithoutExtension(activePath);
		}
	}

	public static byte[] GetWorldSave(ulong forPlayer = 0, string playerKey = null)
	{
		using var _ = Profiler.Scope();

		var path = SaveLoader.GetActiveSaveFilePath();
		SaveLoader.Instance.Save(path); // Saves current state to that file
		ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnTransferSaveTaken(forPlayer, playerKey); // M5: the joiner's cell baseline
		return File.ReadAllBytes(path);
	}

	/// <summary>
	/// Captures an isolated save file into bytes via a temporary file without overwriting the active colony .sav.
	/// </summary>
	public static byte[] CaptureIsolatedSaveBytes(ulong forPlayer = 0, string playerKey = null, System.Action onSerialized = null)
	{
		using var _ = Profiler.Scope();

		string tempPath = Path.Combine(Path.GetTempPath(), $"oni_isolated_snap_{Guid.NewGuid():N}.sav");
		try
		{
			SaveLoader.Instance.Save(tempPath, isAutoSave: false, updateSavePointer: false);
			ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnTransferSaveTaken(forPlayer, playerKey);
			onSerialized?.Invoke();
			return File.ReadAllBytes(tempPath);
		}
		finally
		{
			TryDeleteQuietly(tempPath);
			TryDeleteQuietly(Path.ChangeExtension(tempPath, ".png"));
		}
	}

	/// <summary>
	/// Captures an isolated join snapshot WITHOUT overwriting the active colony <c>.sav</c>.
	/// When OniMoono's zero-disk in-memory snapshot ABI is available, serializes into RAM on the main thread
	/// and offloads compression to a background worker thread, delivering the compressed bytes back on the main thread.
	/// </summary>
	public static void CaptureJoinSnapshotAsync(
		ulong forPlayer,
		string playerKey,
		System.Action<string, byte[]> onSuccess,
		System.Action<Exception> onError,
		System.Action onSerialized = null)
	{
		using var _ = Profiler.Scope();

		string fileName = (WorldName ?? "Colony") + ".sav";
		string tempStubPath = Path.Combine(Path.GetTempPath(), $"oni_join_snap_{Guid.NewGuid():N}.sav");

		try
		{
			if (ONI_Together.ServerMode.MoonoDedicatedBridge.SupportsMemorySnapshot)
			{
				byte[] header = null;
				byte[] rawBody = null;
				int rawLength = 0;
				bool gotMemSnapshot = false;

				ONI_Together.ServerMode.MoonoDedicatedBridge.BeginMemorySnapshot();
				try
				{
					SaveLoader.Instance.Save(tempStubPath, isAutoSave: false, updateSavePointer: false);
					ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnTransferSaveTaken(forPlayer, playerKey);
					gotMemSnapshot = ONI_Together.ServerMode.MoonoDedicatedBridge.TryTakeMemorySnapshot(out header, out rawBody, out rawLength);
				}
				finally
				{
					ONI_Together.ServerMode.MoonoDedicatedBridge.EndMemorySnapshot();
					TryDeleteQuietly(tempStubPath);
					TryDeleteQuietly(Path.ChangeExtension(tempStubPath, ".png"));
				}

				if (gotMemSnapshot && header != null && rawBody != null && rawLength > 0)
				{
					onSerialized?.Invoke();
					Task.Run(() =>
					{
						try
						{
							byte[] compressed = ONI_Together.ServerMode.MoonoDedicatedBridge.CompressMemorySnapshot(header, rawBody, rawLength);
							if (compressed == null || compressed.Length == 0)
								throw new InvalidOperationException("Moono CompressMemorySnapshot returned an empty payload.");
							DispatchSnapshotCallback(() => onSuccess(fileName, compressed));
						}
						catch (Exception ex)
						{
							DispatchSnapshotCallback(() => onError(ex));
						}
					});
					return;
				}
			}

			// Fallback when in-memory snapshot is unavailable: isolated temp file (never overwrites active .sav).
			byte[] data;
			try
			{
				SaveLoader.Instance.Save(tempStubPath, isAutoSave: false, updateSavePointer: false);
				ONI_Together.Networking.Synchronization.CellDeltaSyncer.OnTransferSaveTaken(forPlayer, playerKey);
				onSerialized?.Invoke();
				data = File.ReadAllBytes(tempStubPath);
			}
			finally
			{
				TryDeleteQuietly(tempStubPath);
				TryDeleteQuietly(Path.ChangeExtension(tempStubPath, ".png"));
			}

			onSuccess(fileName, data);
		}
		catch (Exception ex)
		{
			onError(ex);
		}
	}

	private static void DispatchSnapshotCallback(System.Action action)
	{
		ONI_Together.ServerMode.MoonoDedicatedBridge.WakeFrameSleep();
		if (MainThreadExecutor.dispatcher != null)
			MainThreadExecutor.dispatcher.QueueEvent(action);
		else
			NetworkingComponent.scheduler.Run(action);
	}

	private static void TryDeleteQuietly(string path)
	{
		try
		{
			if (!string.IsNullOrEmpty(path) && File.Exists(path))
				File.Delete(path);
		}
		catch { }
	}

	/// <summary>
	/// Saves the current world snapshot
	/// </summary>
	public static void CaptureWorldSnapshot()
	{
		using var _ = Profiler.Scope();

		if (Utils.IsInMenu())
		{
			// We are not in game, ignore
			return;
		}

		var path = SaveLoader.GetActiveSaveFilePath();
		SaveLoader.Instance.Save(path); // Saves current state to that file
	}

	public static void LoadDownloadedSave(string fileName)
	{
		using var _ = Profiler.Scope();

		var savePath = SaveLoader.GetCloudSavesDefault()
				? SaveLoader.GetCloudSavePrefix()
				: SaveLoader.GetSavePrefixAndCreateFolder();

		var targetFile = SecurePath.Combine(
				savePath,
				Path.GetFileNameWithoutExtension(fileName),
				$"{Path.GetFileNameWithoutExtension(fileName)}.sav"
		);

		if (!File.Exists(targetFile))
		{
			MultiplayerOverlay.Show(ONI_Together.STRINGS.UI.MP_OVERLAY.CLIENT.MISSING_SAVE_FILE);
			DebugConsole.LogError($"[SaveHelper] Could not find file to load: {targetFile}");
			return;
		}

		// Notify host before disconnecting so it can suppress leave/join messages
		ReadyManager.SendReadyStatusPacket(ClientReadyState.Loading);

		GameClient.SetState(ClientState.LoadingWorld);
		SaveChunkAssembler.IsExpectingTransfer = false;
		GameClient.CacheCurrentServer();
		GameClient.Disconnect();
		PacketHandler.readyToProcess = false;
		MultiplayerOverlay.ShowTransferStatus(global::STRINGS.UI.FRONTEND.LOADING);

		CloseWorldUiBeforeReload();
		IsLoadingMultiplayerSave = true;
		try
		{
			LoadScreen.DoLoad(targetFile); // use the correct variable
		}
		catch
		{
			IsLoadingMultiplayerSave = false;
			throw;
		}
	}

}
