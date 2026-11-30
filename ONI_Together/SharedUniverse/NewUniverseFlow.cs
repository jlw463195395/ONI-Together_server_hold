using System.Collections;
using System.Collections.Generic;
using System.IO;
using Klei.CustomSettings;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ProcGen;
using ProcGenGame;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Unattended new game (TestHarness <c>ONI_TOGETHER_AUTO=new|seed|ip|port[|colony[|cluster]]</c>; reusable by a later
	/// server-mode setting). Every step is the call the new-game screens make (U60-764961, read-only decompilation):
	/// <list type="number">
	/// <item>MainMenu.NewGame: <c>WorldGen.WaitForPendingLoadSettings</c>; ModeSelectScreen: <c>CustomGameSettings.LoadClusters</c>,
	/// <c>SetSurvivalDefaults</c>; ClusterCategorySelectionScreen: <c>DestinationSelectPanel.ChosenClusterCategorySetting</c>;
	/// ColonyDestinationSelectScreen: <c>SetQualitySetting(ClusterLayout / WorldgenSeed)</c>, stories, <c>RemoveInvalidMixingSettings</c>.</item>
	/// <item>MainMenu.OnSpawn's own auto-worldgen path: <c>Util.KInstantiateUI(ScreenPrefabs.Instance.WorldGenScreen)</c>; WorldGenScreen
	/// clears the active save and runs OfflineWorldGen (reads the cluster and seed from CustomGameSettings), which loads "backend".</item>
	/// <item>MinionSelectScreen (default starters rolled by SetDefaultMinionsRoutine) -&gt; <c>OnProceed</c> (the Embark button),
	/// BaseNaming for the colony name; NewBaseScreen prints the crew on the start world's pod.</item>
	/// <item>WattsonMessage starts the initial save itself (StartInitialSave -&gt; SaveLoader.InitialSave); then it is dismissed
	/// (<c>Deactivate</c>, as Escape does) and the LAN server starts (<c>NetworkConfig.StartServer</c>).</item>
	/// </list>
	/// Story traits follow the server setting (<see cref="SharedUniverseSettings.StoryTraits"/>, default off; the destination
	/// screen would pick five at random) and are chosen from the seed of each attempt, so a seed and the setting always give
	/// the same universe; the result line carries the settings coordinate that reproduces it in the game's own UI.
	/// A seed whose worldgen fails (the game's "not all seeds germinate" dialog) is confirmed like a player would, and the
	/// next seed is tried (with its own story traits), up to <see cref="MaxSeedAttempts"/> seeds (not for clusters with a
	/// fixed coordinate). A listen-server host then owns the start world.
	/// Every step that is unavailable or times out reports "auto new FAILED at &lt;step&gt;" and stops; the instance stays up.
	/// </summary>
	/// <remarks>
	/// M6: the host dialog (<see cref="HostUniverseScreen"/>) runs the same flow with <see cref="NewUniverseRequest.Interactive"/>
	/// (the player picks the crew, embarks and closes the welcome message; a player who leaves for the main menu cancels it)
	/// and may host on Steam (<see cref="NewUniverseRequest.Transport"/>). The TestHarness path is unchanged.
	/// </remarks>
	internal static class NewUniverseFlow
	{
		public static bool Running { get; private set; }

		/// <summary>The last report line (TestHarness <c>hostui</c>, the host dialog).</summary>
		public static string LastReport { get; private set; } = string.Empty;

		private const float WorldGenTimeoutSeconds = 1800f;
		private const float StepTimeoutSeconds = 180f;
		/// <summary>Loading the generated worlds into the game scene can take minutes on a slow machine.</summary>
		private const float LoadTimeoutSeconds = 600f;
		/// <summary>
		/// Seeds tried in a row (seed, seed + 1, ...) when worldgen fails ("not all seeds germinate": a guaranteed template
		/// found no room, e.g. seed 424242 on dlc4 PrehistoricSpacedOutAsteroid), as a player would retry in the game's UI.
		/// </summary>
		public const int MaxSeedAttempts = 10;

		public static void Start(NewUniverseRequest request, System.Action<string> report)
		{
			if (Running)
			{
				report("auto new FAILED at start: a new universe is already being created");
				return;
			}
			Running = true;
			System.Action<string> tracked = line => { LastReport = line; report(line); };
			SharedUniverseRunner.Ensure().StartCoroutine(Run(request, tracked));
		}

		/// <summary>The player went back to the main menu (an interactive flow waits for them, so it stops quietly).</summary>
		private static bool LeftForMainMenu() => MainMenu.Instance != null && !Utils.IsInGame();

		private static IEnumerator Run(NewUniverseRequest request, System.Action<string> report)
		{
			float started = Time.realtimeSinceStartup;
			string step;
			string error;
			float deadline;
			int seed = request.Seed;
			int attempt = 1;
			while (true)
			{
				step = "settings";
				bool fixedSeed = false;
				error = Guard(() => ApplySettings(request, seed, report, out fixedSeed));
				if (error != null) { Fail(report, step, error); yield break; }

				step = "worldgen";
				float attemptStarted = Time.realtimeSinceStartup;
				error = Guard(() => StartWorldGen());
				if (error != null) { Fail(report, step, error); yield break; }

				deadline = Time.realtimeSinceStartup + WorldGenTimeoutSeconds;
				float nextProgress = Time.realtimeSinceStartup + 30f;
				string genError = null;
				while (!Utils.IsInGame())
				{
					genError = Guard(() => WorldGenErrors());
					if (genError != null) break;
					if (Time.realtimeSinceStartup > deadline) { Fail(report, step, $"no game scene after {WorldGenTimeoutSeconds:F0} s"); yield break; }
					if (Time.realtimeSinceStartup > nextProgress)
					{
						nextProgress = Time.realtimeSinceStartup + 30f;
						report($"auto new: worldgen {WorldGenProgress()} after {Time.realtimeSinceStartup - started:F0} s");
					}
					yield return new WaitForSecondsRealtime(0.5f);
				}
				if (genError == null)
					break;
				if (fixedSeed || attempt >= MaxSeedAttempts) { Fail(report, step, $"{genError} (seed {seed}, attempt {attempt}/{MaxSeedAttempts})"); yield break; }
				report($"auto new: worldgen failed for seed {seed} after {Time.realtimeSinceStartup - attemptStarted:F0} s; retrying with seed {NewUniverseRequest.NextSeed(seed)} (attempt {attempt + 1}/{MaxSeedAttempts}): {genError}");

				// Back to the main menu the way the error dialog's OK does (OfflineWorldGen.OnConfirmExit loads the frontend).
				step = "worldgen retry";
				MainMenu oldMenu = MainMenu.Instance;
				bool confirmed = false;
				float confirmAfter = Time.realtimeSinceStartup + 3f; // a moment for the worldgen thread to wind down, as a player would take
				float confirmBy = confirmAfter + 10f;
				deadline = Time.realtimeSinceStartup + StepTimeoutSeconds;
				while (!confirmed || MainMenu.Instance == null || MainMenu.Instance == oldMenu || WorldGenScreen.Instance != null)
				{
					if (!confirmed && Time.realtimeSinceStartup > confirmAfter)
					{
						var dialog = UnityEngine.Object.FindFirstObjectByType<ConfirmDialogScreen>();
						if (dialog != null) { error = Guard(() => { dialog.OnSelect_OK(); return null; }); confirmed = true; }
						else if (Time.realtimeSinceStartup > confirmBy) { error = Guard(() => { App.LoadScene("frontend"); return null; }); confirmed = true; }
						if (error != null) { Fail(report, step, "leaving the failed worldgen: " + error); yield break; }
					}
					if (Time.realtimeSinceStartup > deadline) { Fail(report, step, "no main menu after the failed worldgen"); yield break; }
					yield return new WaitForSecondsRealtime(0.5f);
				}
				yield return new WaitForSecondsRealtime(2f); // as at boot: MainMenu.OnSpawn has finished
				seed = NewUniverseRequest.NextSeed(seed);
				attempt++;
			}
			report($"auto new: worldgen done after {Time.realtimeSinceStartup - started:F0} s (seed {seed}, attempt {attempt}), loading the game");

			step = "starting duplicants";
			MinionSelectScreen screen = null;
			deadline = Time.realtimeSinceStartup + LoadTimeoutSeconds;
			while (true)
			{
				if (SaveLoader.Instance != null && SaveLoader.Instance.loadedFromSave) { Fail(report, step, "the game loaded a save instead of the generated world"); yield break; }
				screen = UnityEngine.Object.FindFirstObjectByType<MinionSelectScreen>();
				if (screen != null && CrewReady(screen))
					break;
				if (Time.realtimeSinceStartup > deadline) { Fail(report, step, screen == null ? "no MinionSelectScreen" : "the starting duplicants were never rolled"); yield break; }
				yield return new WaitForSecondsRealtime(0.5f);
			}
			string crew = null;
			if (request.Interactive)
			{
				// Host dialog: name the colony right away (the player may embark at any moment), then the player rolls the crew
				// and presses Embark themselves. A name the game refuses is not fatal: the player can still name it on the screen.
				error = Guard(() => screen != null && !(Game.Instance != null && Game.Instance.baseAlreadyCreated) ? NameColony(screen, request) : null);
				if (error != null) report($"auto new: colony name not applied ({error}); the player names the colony");
				report($"auto new: waiting for the player to choose the starting crew and embark (colony '{SaveGame.Instance?.BaseName}')");
				while (Game.Instance == null || !Game.Instance.baseAlreadyCreated)
				{
					if (LeftForMainMenu()) { Cancel(report, "the player left the duplicant screen"); yield break; }
					yield return new WaitForSecondsRealtime(0.5f);
				}
				crew = $"{(global::Components.LiveMinionIdentities.Count)} duplicants chosen by the player";
			}
			else
			{
				yield return new WaitForSecondsRealtime(2f); // as long as a player would look at the cards
				error = Guard(() => screen != null ? Embark(screen, request, out crew) : "the duplicant screen closed");
				if (error != null) { Fail(report, step, error); yield break; }
			}
			report($"auto new: embarked with {crew}, colony '{SaveGame.Instance?.BaseName}', save {SaveLoader.GetActiveSaveFilePath()}");

			step = "new base";
			deadline = Time.realtimeSinceStartup + StepTimeoutSeconds;
			while (Game.Instance == null || !Game.Instance.baseAlreadyCreated)
			{
				if (Time.realtimeSinceStartup > deadline) { Fail(report, step, "NewBaseScreen never created the base"); yield break; }
				yield return new WaitForSecondsRealtime(0.5f);
			}

			step = "initial save";
			WattsonMessage wattson = null;
			deadline = Time.realtimeSinceStartup + StepTimeoutSeconds;
			while (true)
			{
				wattson = UnityEngine.Object.FindFirstObjectByType<WattsonMessage>(FindObjectsInactive.Include);
				if (wattson != null && wattson.initialSaveStarted)
					break;
				if (Time.realtimeSinceStartup > deadline) { Fail(report, step, wattson == null ? "no WattsonMessage" : "the welcome message never started the initial save"); yield break; }
				yield return new WaitForSecondsRealtime(0.5f);
			}
			string savePath = SaveLoader.GetActiveSaveFilePath();
			deadline = Time.realtimeSinceStartup + StepTimeoutSeconds;
			while (string.IsNullOrEmpty(savePath) || !File.Exists(savePath))
			{
				if (Time.realtimeSinceStartup > deadline) { Fail(report, step, $"initial save '{savePath}' was not written"); yield break; }
				yield return new WaitForSecondsRealtime(0.5f);
				savePath = SaveLoader.GetActiveSaveFilePath();
			}
			if (request.Interactive)
			{
				// The player closes the welcome message (it pauses the game and resumes it on close; hosting before that
				// would stack the mod's server-start pause under the message's own).
				report($"auto new: initial save {savePath}; waiting for the player to close the welcome message");
				while (wattson != null && wattson.IsActive())
				{
					if (LeftForMainMenu()) { Cancel(report, "the player left the game"); yield break; }
					yield return new WaitForSecondsRealtime(0.5f);
				}
			}
			else
			{
				error = Guard(() => { if (wattson.IsActive()) wattson.Deactivate(); return null; });
				if (error != null) { Fail(report, step, "dismissing the welcome message: " + error); yield break; }
			}
			report($"auto new: initial save {savePath} ({new FileInfo(savePath).Length / 1024} KB)");

			// The host's player key follows the transport (steam:<id> while Steam is the transport, guid:<...> on LAN,
			// LocalPlayerKey), so switch to the LAN transport before the start world is claimed for the host: 188, first
			// listen-mode run of the merge, the start world went to steam:<id> and the host then hosted as guid:<...>,
			// homeless (its own "claim first" printed a second colony).
			step = "transport";
			error = Guard(() => request.Transport == HostTransport.Steam ? UseSteamTransport(request) : UseLanTransport(request));
			if (error != null) { Fail(report, step, error); yield break; }

			step = "host home";
			string home = null;
			error = Guard(() => { home = HomeClaimService.EnsureListenHostHome("new universe"); return null; });
			if (error != null) { Fail(report, step, error); yield break; }
			report($"auto new: host home {home ?? (SharedUniverseSettings.IsDedicatedServer ? "none (dedicated server)" : "unchanged")}");

			step = "host";
			error = Guard(() => { NetworkConfig.StartServer(); return null; });
			if (error != null) { Fail(report, step, error); yield break; }
			deadline = Time.realtimeSinceStartup + 60f;
			while (!(MultiplayerSession.InActiveSession && MultiplayerSession.IsHost))
			{
				if (Time.realtimeSinceStartup > deadline) { Fail(report, step, $"the server did not start on {Where(request)}"); yield break; }
				yield return new WaitForSecondsRealtime(0.5f);
			}

			string summary = null;
			Guard(() => { summary = Summary(); return null; });
			report($"auto new: hosting {Where(request)} after {Time.realtimeSinceStartup - started:F0} s; seedAttempts={attempt} save={savePath} {summary}");
			Running = false;
		}

		private static string Where(NewUniverseRequest request) => request.Transport == HostTransport.Steam ? "a Steam lobby" : $"{request.Ip}:{request.Port}";

		/// <summary>
		/// The vanilla new-game screens with a shared-universe cluster while the mod's Host button asked to host after loading
		/// (<c>ShouldHostAfterLoad</c>): that path would open the server at <c>LoadFromWorldGen</c>, before the player chose a
		/// crew and before the first save, so a joining player could load a universe without the first landing and the
		/// listen host's start-world claim could print a second crew. Host the way <see cref="Run"/> does instead: after the
		/// embark, the initial save and the welcome message, on the transport the Host screen already selected.
		/// </summary>
		public static void HostAfterVanillaEmbark()
		{
			if (Running)
				return;
			Running = true;
			SharedUniverseRunner.Ensure().StartCoroutine(RunHostAfterEmbark(line => { LastReport = line; DebugConsole.Log("[SharedUniverse] " + line); }));
		}

		private static IEnumerator RunHostAfterEmbark(System.Action<string> report)
		{
			report("vanilla new game: shared universe; hosting after the embark, the initial save and the welcome message");
			// Loading the generated worlds, then the player picks the crew: no time limit, but leaving the game cancels.
			while (Game.Instance == null || !Game.Instance.baseAlreadyCreated)
			{
				if (LeftForMainMenu()) { Cancel(report, "the player left before embarking"); yield break; }
				yield return new WaitForSecondsRealtime(0.5f);
			}
			WattsonMessage wattson = null;
			while (wattson == null || !wattson.initialSaveStarted || string.IsNullOrEmpty(SaveLoader.GetActiveSaveFilePath()) || !File.Exists(SaveLoader.GetActiveSaveFilePath()) || wattson.IsActive())
			{
				if (LeftForMainMenu()) { Cancel(report, "the player left before the first save"); yield break; }
				if (wattson == null)
					wattson = UnityEngine.Object.FindFirstObjectByType<WattsonMessage>(FindObjectsInactive.Include);
				yield return new WaitForSecondsRealtime(0.5f);
			}
			string home = null;
			string error = Guard(() => { home = HomeClaimService.EnsureListenHostHome("vanilla new game"); return null; });
			if (error != null) { Fail(report, "host home", error); yield break; }
			error = Guard(() => { NetworkConfig.StartServer(); return null; });
			if (error != null) { Fail(report, "host", error); yield break; }
			report($"vanilla new game: hosting on {(NetworkConfig.IsSteamConfig() ? "Steam" : "LAN")}; host home {home ?? (SharedUniverseSettings.IsDedicatedServer ? "none (dedicated server)" : "unchanged")}; save {SaveLoader.GetActiveSaveFilePath()}");
			Running = false;
		}

		private static string ApplySettings(NewUniverseRequest request, int requestedSeed, System.Action<string> report, out bool fixedSeed)
		{
			fixedSeed = false;
			if (MainMenu.Instance == null) return "not on the main menu";
			var settings = CustomGameSettings.Instance;
			if (settings == null) return "no CustomGameSettings";
			if (ScreenPrefabs.Instance == null || ScreenPrefabs.Instance.WorldGenScreen == null) return "no WorldGenScreen prefab";

			WorldGen.WaitForPendingLoadSettings(); // Global starts the load asynchronously at boot
			settings.LoadClusters();
			ClusterLayout layout = SettingsCache.clusterLayouts.GetClusterData(request.ClusterId);
			if (layout == null)
			{
				// Same fallback as SaveLoaderPatch: load the worldgen settings synchronously once.
				WorldGen.LoadSettings();
				settings.LoadClusters();
				layout = SettingsCache.clusterLayouts.GetClusterData(request.ClusterId);
			}
			if (layout == null)
				return $"cluster '{request.ClusterId}' is not loaded (requires {string.Join(", ", RequiredDlcStatus(request.ClusterId))})";

			settings.SetSurvivalDefaults();
			DestinationSelectPanel.ChosenClusterCategorySetting = (int)layout.clusterCategory;
			settings.SetQualitySetting(CustomGameSettingConfigs.ClusterLayout, request.ClusterId);
			fixedSeed = layout.fixedCoordinate != -1;
			int seed = fixedSeed ? layout.fixedCoordinate : requestedSeed;
			settings.SetQualitySetting(CustomGameSettingConfigs.WorldgenSeed, seed.ToString(System.Globalization.CultureInfo.InvariantCulture));
			// Saves must stay in the (redirected) local save folder, not Steam cloud.
			settings.SetQualitySetting(CustomGameSettingConfigs.SaveToCloud, "Disabled");
			string stories = ApplyStoryTraits(settings, seed, out string storyError);
			if (storyError != null) return storyError;
			settings.RemoveInvalidMixingSettings();

			string cluster = settings.GetCurrentQualitySetting(CustomGameSettingConfigs.ClusterLayout)?.id;
			if (cluster != request.ClusterId) return $"cluster setting is '{cluster}' after selecting '{request.ClusterId}'";
			int actualSeed = settings.GetCurrentWorldgenSeed();
			if (actualSeed != seed) return $"seed setting is {actualSeed} after selecting {seed}";
			report($"auto new: settings cluster={cluster} seed={actualSeed} coordinate={settings.GetSettingsCoordinate()} stories={stories} worlds={layout.worldPlacements?.Count} {SharedUniverseSettings.Describe()}");
			return null;
		}

		/// <summary>
		/// Server setting <see cref="SharedUniverseSettings.StoryTraits"/> (default none): every story off, then the chosen ones
		/// "Guaranteed", as StoryContentPanel.SetStoryState does; read back with GetCurrentStories (what OfflineWorldGen uses).
		/// </summary>
		private static string ApplyStoryTraits(CustomGameSettings settings, int seed, out string error)
		{
			error = null;
			string raw = SharedUniverseSettings.StoryTraits;
			if (!StoryTraitSelection.TryParse(raw, out var spec, out string parseError))
			{
				error = $"story traits '{raw}': {parseError}";
				return null;
			}
			settings.DisableAllStories();
			var available = new List<string>();
			foreach (var story in Db.Get().Stories.resources)
				if (story != null && settings.StorySettings.ContainsKey(story.Id))
					available.Add(story.Id);
			var chosen = StoryTraitSelection.Choose(spec, available, seed, out var unknown);
			if (unknown.Count > 0)
			{
				error = $"story traits '{raw}': unknown {string.Join(",", unknown)} (known: {string.Join(",", available)})";
				return null;
			}
			foreach (string id in chosen)
				settings.SetStorySetting(settings.StorySettings[id], true);
			var actual = settings.GetCurrentStories();
			if (actual.Count != chosen.Count || !chosen.TrueForAll(actual.Contains))
			{
				error = $"stories are {StoryTraitSelection.Describe(actual)} after choosing {StoryTraitSelection.Describe(chosen)}";
				return null;
			}
			return $"{chosen.Count}[{spec}:{StoryTraitSelection.Describe(chosen)}]";
		}

		private static string StartWorldGen()
		{
			// MainMenu.OnSpawn does exactly this for its own unattended worldgen (GenericGameSettings.devAutoWorldGen),
			// without the dev flag that would reveal the whole map afterwards.
			Util.KInstantiateUI(ScreenPrefabs.Instance.WorldGenScreen.gameObject, MainMenu.Instance.gameObject, force_active: true);
			return WorldGenScreen.Instance == null ? "WorldGenScreen did not spawn" : null;
		}

		private static string WorldGenErrors()
		{
			var screen = WorldGenScreen.Instance;
			var worldGen = screen != null ? screen.GetComponent<OfflineWorldGen>() : null;
			if (worldGen == null || worldGen.errors == null || worldGen.errors.Count == 0)
				return null;
			var texts = new List<string>();
			foreach (var e in worldGen.errors.ToArray())
				texts.Add(e.errorDesc + (e.exception != null ? $" ({e.exception.GetType().Name}: {e.exception.Message})" : string.Empty));
			return "worldgen error: " + string.Join(" | ", texts);
		}

		private static string WorldGenProgress()
		{
			var screen = WorldGenScreen.Instance;
			var worldGen = screen != null ? screen.GetComponent<OfflineWorldGen>() : null;
			return worldGen != null ? $"{worldGen.currentPercent * 100f:F0}%" : "?";
		}

		private static bool CrewReady(MinionSelectScreen screen)
		{
			var containers = screen.containers;
			if (containers == null || containers.Count == 0)
				return false;
			foreach (var container in containers)
				if (container is CharacterContainer character && character.Stats == null)
					return false;
			return true;
		}

		private static string Embark(MinionSelectScreen screen, NewUniverseRequest request, out string crew)
		{
			crew = null;
			string error = NameColony(screen, request);
			if (error != null) return error;
			var names = new List<string>();
			foreach (var container in screen.containers)
				if (container is CharacterContainer character && character.Stats != null)
					names.Add(character.Stats.Name);
			crew = string.Join(", ", names);
			screen.OnProceed(); // the Embark button
			return null;
		}

		/// <summary>The requested colony name; without one ONI's rolled name, or "Shared Universe &lt;seed&gt;" when that folder exists.</summary>
		private static string NameColony(MinionSelectScreen screen, NewUniverseRequest request)
		{
			// BaseNaming rolls a name on spawn but leaves the save path unset when that name's folder exists.
			string colonyName = request.ColonyName;
			if (string.IsNullOrEmpty(colonyName) && string.IsNullOrEmpty(SaveLoader.GetActiveSaveFilePath()))
				colonyName = "Shared Universe " + request.Seed.ToString(System.Globalization.CultureInfo.InvariantCulture);
			return string.IsNullOrEmpty(colonyName) ? null : ApplyColonyName(screen, colonyName);
		}

		/// <summary>BaseNaming.OnEndEdit sets the base name and the save path; a name whose folder exists is refused, so add a suffix.</summary>
		private static string ApplyColonyName(MinionSelectScreen screen, string colonyName)
		{
			var naming = screen.GetComponent<BaseNaming>();
			if (naming == null) return "no BaseNaming on the duplicant screen";
			for (int attempt = 0; attempt < 10; attempt++)
			{
				string name = attempt == 0 ? colonyName : $"{colonyName} {attempt + 1}";
				naming.inputField.text = name;
				naming.OnEndEdit(name);
				string path = SaveLoader.GetActiveSaveFilePath();
				if (SaveGame.Instance != null && SaveGame.Instance.BaseName == name && !string.IsNullOrEmpty(path) && System.IO.Path.GetFileNameWithoutExtension(path) == name)
					return null;
			}
			return $"could not use colony name '{colonyName}' (save folders taken?)";
		}

		private static string UseLanTransport(NewUniverseRequest request)
		{
			Configuration.Instance.Host.LanSettings.Ip = request.Ip;
			Configuration.Instance.Host.LanSettings.Port = request.Port;
			Configuration.Instance.Host.LanSettings.Transport = LanTransportType.LiteNetLib;
			ApplyLobbySize(request);
			NetworkConfig.UpdateLanTransport();
			return NetworkConfig.IsSteamConfig() ? "still on the Steam transport after selecting LiteNetLib" : null;
		}

		/// <summary>Host dialog on Steam: the lobby uses the saved lobby settings (friends only, password) like the Host screen.</summary>
		private static string UseSteamTransport(NewUniverseRequest request)
		{
			if (!SteamManager.Initialized)
				return "Steam is not running or not logged in (start the game from Steam, or host on LAN)";
			ApplyLobbySize(request);
			NetworkConfig.UpdateTransport(NetworkConfig.NetworkTransport.STEAMWORKS);
			return NetworkConfig.IsSteamConfig() ? null : "the Steam transport could not be selected";
		}

		private static void ApplyLobbySize(NewUniverseRequest request)
		{
			if (request.LobbySize <= 0 || Configuration.Instance.Host.MaxLobbySize == request.LobbySize)
				return;
			Configuration.Instance.Host.MaxLobbySize = request.LobbySize;
			Configuration.Instance.Save();
		}

		private static string Summary()
		{
			var info = HomeClaimService.BuildInfo();
			int worlds = ClusterManager.Instance != null ? ClusterManager.Instance.WorldContainers.Count : 0;
			return $"seed={CustomGameSettings.Instance?.GetCurrentWorldgenSeed()} coordinate={CustomGameSettings.Instance?.GetSettingsCoordinate()} grid={Grid.WidthInCells}x{Grid.HeightInCells} worlds={worlds} dupes={(global::Components.LiveMinionIdentities.Count)} universe: {info.Describe()}";
		}

		private static IEnumerable<string> RequiredDlcStatus(string clusterId)
		{
			if (!SharedUniverseLayout.IsSharedUniverseCluster(clusterId))
				yield return "its DLC";
			else
				foreach (string dlc in SharedUniverseLayout.RequiredDlcIdsFor(SharedUniverseLayout.HomeCountOf(clusterId)))
					yield return $"{dlc}={(DlcManager.IsContentSubscribed(dlc) ? "on" : "OFF")}";
		}

		private static void Fail(System.Action<string> report, string step, string error)
		{
			Running = false;
			report($"auto new FAILED at {step}: {error}");
		}

		/// <summary>Stopped by the player (interactive flows only); not an error.</summary>
		private static void Cancel(System.Action<string> report, string why)
		{
			Running = false;
			report($"auto new cancelled: {why}");
		}

		private static string Guard(System.Func<string> body)
		{
			try
			{
				return body();
			}
			catch (System.Exception ex)
			{
				return ex.GetType().Name + ": " + ex.Message;
			}
		}
	}
}
