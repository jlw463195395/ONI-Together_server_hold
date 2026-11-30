using System;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.SharedUniverse;
using ONI_Together.UI.lib;
using Shared.SharedUniverse;
using UI.lib.UI.FUI;
using UI.lib.UIcmp;
using UnityEngine;
using UnityEngine.EventSystems;
using HOST = ONI_Together.STRINGS.UI.SHARED_UNIVERSE.HOST;
using SERVER_MODE_TITLES = ONI_Together.STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE;
using SERVER_MODE_TIPS = ONI_Together.STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE;

namespace ONI_Together.UI
{
	/// <summary>
	/// M6 additions to the multiplayer screen, kept out of the upstream file (one call each in <c>Init</c> and
	/// <c>ShowLobbySettings</c>): the "Host shared universe" button under "Host Game" on the main-menu page, and the
	/// server-mode / shared-universe settings in the additional host settings. Values go to config.json (Host.Server);
	/// a setting an environment variable decides for this process is shown greyed out with the variable in its tooltip.
	/// </summary>
	internal partial class UnityMultiplayerScreen
	{
		FButton HostSharedUniverse;

		/// <summary>The cloned button (TestHarness <c>hostui menu</c> presses it).</summary>
		internal static FButton SharedUniverseButton => Instance != null ? Instance.HostSharedUniverse : null;

		void InitSharedUniverse()
		{
			try
			{
				if (!HostFlowSwitch.On)
				{
					DebugConsole.Log($"[SharedUniverse] Host flow off (Host.Server.HostFlow / {HostFlowSwitch.Env}): no Host shared universe button.");
					return;
				}
				var template = transform.Find("MainMenu/HostGameButton");
				if (template == null)
				{
					DebugConsole.LogWarning("[SharedUniverse] No MainMenu/HostGameButton to clone; the Host shared universe button is missing.");
					return;
				}
				var go = Instantiate(template.gameObject, template.parent);
				go.name = "HostSharedUniverseButton";
				// Put "新建共享宇宙" first, right above "继续已有的服" (HostGameButton).
				go.transform.SetSiblingIndex(template.GetSiblingIndex());
				foreach (var text in go.GetComponentsInChildren<LocText>(true))
				{
					text.key = string.Empty; // the prefab's key would put "Host Game" back on spawn
					text.SetText(HOST.MENU_BUTTON);
					break;
				}
				HostSharedUniverse = go.AddOrGet<FButton>();
				HostSharedUniverse.ClearOnClick();
				HostSharedUniverse.OnClick += OpenHostSharedUniverse;
				UIUtils.AddSimpleTooltipToObject(go.transform, HOST.INTRO, alignCenter: true, onBottom: true);

				// Hide Steam / Custom / Lobby tabs in the simplified direct-connect UI without deleting upstream code.
				transform.Find("MainMenu/JoinViaButtons")?.gameObject.SetActive(false);
				transform.Find("HostMenu/HostViaButtons")?.gameObject.SetActive(false);
				SteamTab?.SetActive(false);
				JoinCustomTab?.SetActive(false);
				HostSteamTab?.SetActive(false);
				HostCustomTab?.SetActive(false);
				RefreshDetectedHostAddress();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Adding the Host shared universe button failed: {ex}");
			}
		}

		internal void RefreshDetectedHostAddress()
		{
			try
			{
				var detected = ONI_Together.Networking.HostAddressHelper.Detect();
				if (HostIPInput != null && (string.IsNullOrWhiteSpace(HostIPInput.Text) || HostIPInput.Text.Trim() == "127.0.0.1"))
					HostIPInput.SetTextFromData(detected.Ip);
				if (HostPortInput != null && (string.IsNullOrWhiteSpace(HostPortInput.Text) || HostPortInput.Text.Trim() == "8080"))
					HostPortInput.SetTextFromData("8090");
				if (JoinPortInput != null && (string.IsNullOrWhiteSpace(JoinPortInput.Text) || JoinPortInput.Text.Trim() == "8080"))
					JoinPortInput.SetTextFromData("8090");
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Refreshing detected host address failed: {ex.Message}");
			}
		}

		void OpenHostSharedUniverse()
		{
			Show(false);
			HostUniverseScreen.Open("multiplayer menu", onCancel: OpenFromMainMenu);
		}

		/// <summary>TestHarness: presses the button the way a left click does (falls back to its action when the window has no focus).</summary>
		internal static string PressSharedUniverseButton()
		{
			if (Instance == null || !Instance.isActiveAndEnabled || SharedUniverseButton == null)
				return "no Host shared universe button (open the Multiplayer screen first)";
			bool wasOpen = HostUniverseScreen.IsOpen;
			var data = new PointerEventData(UnityEngine.EventSystems.EventSystem.current) { button = PointerEventData.InputButton.Left };
			SharedUniverseButton.OnPointerUp(data);
			if (!wasOpen && HostUniverseScreen.IsOpen)
				return "pressed";
			Instance.OpenHostSharedUniverse();
			return $"pressed (window without focus: ran the button's action; focused={KInputManager.isFocused})";
		}

		internal static Dictionary<string, object> LayoutSnapshot()
		{
			bool open = Instance != null && Instance.isActiveAndEnabled;
			bool steamHidden = true;
			var texts = new List<string>();
			if (open)
			{
				GameObject[] hiddenTargets =
				{
					Instance.SteamTab,
					Instance.JoinCustomTab,
					Instance.HostSteamTab,
					Instance.HostCustomTab,
					Instance.transform.Find("MainMenu/JoinViaButtons")?.gameObject,
					Instance.transform.Find("HostMenu/HostViaButtons")?.gameObject,
				};
				foreach (var go in hiddenTargets)
				{
					if (go != null && go.activeInHierarchy)
						steamHidden = false;
				}
				foreach (var t in Instance.GetComponentsInChildren<TMPro.TMP_Text>(false))
				{
					if (t != null && t.gameObject.activeInHierarchy && !string.IsNullOrWhiteSpace(t.text))
						texts.Add(t.text.Trim());
				}
			}
			return new Dictionary<string, object>
			{
				["open"] = open,
				["steamTabsHidden"] = steamHidden,
				["texts"] = texts,
			};
		}

		void ShowSharedUniverseSettings()
		{
			// Runs inside the button that opens the additional host settings: a throw would be a crash screen.
			try
			{
				ShowSharedUniverseSettingsRows();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Adding the server settings rows failed: {ex}");
			}
		}

		void ShowSharedUniverseSettingsRows()
		{
			var values = SharedUniverseSettings.Effective(out var overridden);
			bool server = (overridden & ServerModeOverride.Server) != 0;

			AddServerToggle("SU_Dedicated", SERVER_MODE_TITLES.DEDICATED_SERVER, SERVER_MODE_TIPS.DEDICATED_SERVER, values.DedicatedServer, server, ServerModeSettings.ServerEnv,
				on => Change(v => v.DedicatedServer = on));
			AddServerToggle("SU_PauseWhileEmpty", SERVER_MODE_TITLES.PAUSE_WHILE_EMPTY, SERVER_MODE_TIPS.PAUSE_WHILE_EMPTY, values.PauseWhileEmpty, server, ServerModeSettings.ServerEnv,
				on => Change(v => v.PauseWhileEmpty = on));
			AddServerToggle("SU_ResumeWhenAllReady", SERVER_MODE_TITLES.RESUME_WHEN_ALL_READY, SERVER_MODE_TIPS.RESUME_WHEN_ALL_READY, values.ResumeWhenAllReady, server, ServerModeSettings.ServerEnv,
				on => Change(v => v.ResumeWhenAllReady = on));
			AddServerToggle("SU_PerWorldImmigration", SERVER_MODE_TITLES.PER_WORLD_IMMIGRATION, SERVER_MODE_TIPS.PER_WORLD_IMMIGRATION, values.PerWorldImmigration,
				(overridden & ServerModeOverride.PerWorldImmigration) != 0, ServerModeSettings.PerWorldImmigrationEnv,
				on => Change(v => v.PerWorldImmigration = on));
			AddServerToggle("SU_CommandPipeline", SERVER_MODE_TITLES.COMMAND_PIPELINE, SERVER_MODE_TIPS.COMMAND_PIPELINE, values.CommandPipeline,
				(overridden & ServerModeOverride.CommandPipeline) != 0, ServerModeSettings.CommandPipelineEnv,
				on => Change(v => v.CommandPipeline = on));

			// Sync switches (host settings in config.json, read live; the host pushes storage and rocket to its clients,
			// FeatureFlags). TestHarness "synccfg" changes the same values without saving them.
			AddSyncToggle("SU_CellInterestSync", SERVER_MODE_TITLES.CELL_INTEREST_SYNC, SERVER_MODE_TIPS.CELL_INTEREST_SYNC, s => s.CellInterestSync, (s, on) => s.CellInterestSync = on);
			AddSyncToggle("SU_DupeWorldInterest", SERVER_MODE_TITLES.DUPE_WORLD_INTEREST, SERVER_MODE_TIPS.DUPE_WORLD_INTEREST, s => s.DupeWorldInterest, (s, on) => s.DupeWorldInterest = on);
			AddSyncToggle("SU_CellResync", SERVER_MODE_TITLES.CELL_RESYNC, SERVER_MODE_TIPS.CELL_RESYNC, s => s.CellResync, (s, on) => s.CellResync = on);
			AddSyncToggle("SU_StorageReconcile", SERVER_MODE_TITLES.STORAGE_RECONCILE, SERVER_MODE_TIPS.STORAGE_RECONCILE, s => s.StorageReconcile, (s, on) => s.StorageReconcile = on);
			AddSyncToggle("SU_RocketSync", SERVER_MODE_TITLES.ROCKET_SYNC, SERVER_MODE_TIPS.ROCKET_SYNC, s => s.RocketSync, (s, on) => s.RocketSync = on);

			var stories = new List<FCycle.Option>
			{
				new(StoryTraitSelection.NoneText, HostUniverseScreen.StoryLabel(StoryTraitSelection.NoneText), ""),
				new(StoryTraitSelection.RandomText, HostUniverseScreen.StoryLabel(StoryTraitSelection.RandomText), ""),
				new(StoryTraitSelection.AllText, HostUniverseScreen.StoryLabel(StoryTraitSelection.AllText), ""),
			};
			string current = values.StoryTraits;
			if (HostUniverseOptions.StoryMode(current) == StoryTraitMode.List)
				stories.Add(new(current, HostUniverseScreen.StoryLabel(current), ""));
			bool storyLocked = (overridden & ServerModeOverride.StoryTraits) != 0;
			var cycle = AddOrGetLobbySettingsEntry_Cycle("SU_StoryTraits", stories, option => Change(v => v.StoryTraits = option.id),
				SERVER_MODE_TITLES.STORY_TRAITS, Tooltip(SERVER_MODE_TIPS.STORY_TRAITS, storyLocked, ServerModeSettings.StoryTraitsEnv));
			cycle.Options = stories;
			cycle.SetValueById(HostUniverseOptions.StoryMode(current) == StoryTraitMode.List ? current : HostUniverseOptions.StoryMode(current) switch
			{
				StoryTraitMode.Random => StoryTraitSelection.RandomText,
				StoryTraitMode.All => StoryTraitSelection.AllText,
				_ => StoryTraitSelection.NoneText,
			});
			cycle.SetInteractable(!storyLocked);
		}

		void AddServerToggle(string id, string label, string tooltip, bool value, bool locked, string env, System.Action<bool> onChange)
		{
			var toggle = AddOrGetLobbySettingsEntry_Toggle(id, onChange, label, Tooltip(tooltip, locked, env));
			toggle.SetOnFromCode(value);
			toggle.SetInteractable(!locked);
		}

		void AddSyncToggle(string id, string label, string tooltip, System.Func<ServerSettings, bool> get, System.Action<ServerSettings, bool> set)
		{
			var server = Configuration.Instance?.Host?.Server;
			if (server == null) return;
			var toggle = AddOrGetLobbySettingsEntry_Toggle(id, on =>
			{
				var current = Configuration.Instance?.Host?.Server;
				if (current == null) return;
				set(current, on);
				Configuration.Instance.Save();
				Networking.Synchronization.FeatureFlags.ApplyLocal();
				Networking.Synchronization.FeatureFlags.BroadcastIfChanged();
				DebugConsole.Log($"[SharedUniverse] Sync setting {id} = {on}");
			}, label, tooltip);
			toggle.SetOnFromCode(get(server));
			toggle.SetInteractable(true);
		}

		static string Tooltip(string tooltip, bool locked, string env)
		{
			return locked ? tooltip + "\n\n" + string.Format(HOST.ENV_NOTE, env) : tooltip;
		}

		/// <summary>Changes one saved value (the screen only offers values no variable overrides).</summary>
		static void Change(System.Action<ServerModeValues> edit)
		{
			var values = SharedUniverseSettings.Saved();
			edit(values);
			SharedUniverseSettings.Store(values);
			DebugConsole.Log($"[SharedUniverse] Server settings: {values}");
		}
	}
}
