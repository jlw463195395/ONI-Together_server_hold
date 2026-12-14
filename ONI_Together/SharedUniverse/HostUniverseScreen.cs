using System.Collections.Generic;
using System.Globalization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using PeterHan.PLib.UI;
using ProcGen;
using Shared.Helpers;
using Shared.SharedUniverse;
using UnityEngine;
using HOST = ONI_Together.STRINGS.UI.SHARED_UNIVERSE.HOST;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// "Host shared universe" (Multiplayer menu on the main screen): colony name, seed, number of homes (the cluster
	/// variant), story traits, per-world or shared printing, play as host or dedicated server, Steam or LAN. Create runs
	/// the same <see cref="NewUniverseFlow"/> as the TestHarness (interactive unless dedicated) and hosts after the first
	/// save. Choices that are settings go to config.json (<see cref="SharedUniverseSettings.Store"/>); the environment
	/// variables still decide for this process and lock their rows. PLib dialog rebuilt on every change, like the home
	/// picker; the TestHarness <c>hostui</c> command presses the same buttons and types into the same fields.
	/// </summary>
	internal static class HostUniverseScreen
	{
		private const float DialogSortKey = 100f;

		private static HostUniverseOptions _options;
		private static Shared.Networking.DetectedHostAddress _detectedAddr;
		private static bool _friendsOnly;
		private static string _note;
		private static GameObject _dialog;
		private static PDialog _spec;
		private static System.Action _onCancel;
		private static readonly Dictionary<string, GameObject> Buttons = new Dictionary<string, GameObject>();
		private static readonly Dictionary<string, GameObject> Fields = new Dictionary<string, GameObject>();

		public static bool IsOpen => _dialog != null;

		/// <summary>Opens the dialog on the main menu; <paramref name="onCancel"/> runs when the player cancels (back to the menu it came from).</summary>
		public static string Open(string why, System.Action onCancel = null)
		{
			if (MainMenu.Instance == null || Utils.IsInGame())
			{
				ShowMessage(HOST.NOT_ON_MAIN_MENU);
				return "not on the main menu";
			}
			// Runs from the Multiplayer screen's button: an exception here would show ONI's crash screen.
			try
			{
				_onCancel = onCancel;
				var saved = SharedUniverseSettings.Saved();
				var lan = Configuration.Instance.Host.LanSettings;
				_detectedAddr = HostAddressHelper.Detect();
				string initialIp = string.IsNullOrWhiteSpace(lan.Ip) || lan.Ip.Trim() == "127.0.0.1"
					? _detectedAddr.Ip
					: lan.Ip.Trim();
				int initialPort = lan.Port > 0 && lan.Port <= 65535 ? lan.Port : 8090;
				_options = HostUniverseOptions.From(saved, initialIp, initialPort, steamAvailable: false);
				_options.UsePreset = true;
				_options.Transport = HostTransport.Lan;
				ApplyOverrides();
				_friendsOnly = Configuration.Instance.Host.Lobby.IsPrivate;
				_note = NewUniverseFlow.Running ? (string)HOST.BUSY : null;
				Build();
				DebugConsole.Log($"[SharedUniverse] Host dialog opened ({why}): {_options.Describe()} detected={_detectedAddr.Ip}({_detectedAddr.Kind})");
				return "opened";
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Host dialog could not open ({why}): {ex}");
				ShowMessage(ex.Message);
				return "failed: " + ex.Message;
			}
		}

		public static string Close(string why)
		{
			SyncFields();
			DestroyDialog();
			DebugConsole.Log($"[SharedUniverse] Host dialog closed ({why}).");
			return "closed";
		}

		/// <summary>Rows a variable decides show the variable's value and cannot be changed.</summary>
		private static ServerModeOverride ApplyOverrides()
		{
			var effective = SharedUniverseSettings.Effective(out var overridden);
			if ((overridden & ServerModeOverride.Server) != 0) _options.Dedicated = effective.DedicatedServer;
			if ((overridden & ServerModeOverride.StoryTraits) != 0) _options.StoryTraits = effective.StoryTraits;
			if ((overridden & ServerModeOverride.PerWorldImmigration) != 0) _options.PerWorldImmigration = effective.PerWorldImmigration;
			return overridden;
		}

		// ---- building ------------------------------------------------------------------------------

		private static void Build()
		{
			DestroyDialog();
			SharedUniverseSettings.Effective(out var overridden);
			// Direct LiteNetLib hosting UI (Steam tabs stay hidden; underlying Steam code remains intact).
			_options.Transport = HostTransport.Lan;
			_options.UsePreset = true;

			var dialog = new PDialog("OniTogetherHostUniverse")
			{
				Title = HOST.TITLE,
				SortKey = DialogSortKey,
				DialogClosed = OnDialogClosed,
			};
			var body = dialog.Body;
			body.Direction = PanelDirection.Vertical;
			body.Alignment = TextAnchor.UpperLeft;
			body.Spacing = 6;
			body.AddChild(Label("Intro", HOST.INTRO, PUITuning.Fonts.TextLightStyle));

			string portPreview = HostUniverseOptions.TryParsePort(_options.PortText, out int pNum) ? pNum.ToString(CultureInfo.InvariantCulture) : "8090";
			body.AddChild(Label("DetectedAddr",
				string.Format(HOST.DETECTED_ADDR, $"{_detectedAddr.Ip}:{portPreview}", HostAddressHelper.KindLabel(_detectedAddr.Kind)),
				PUITuning.Fonts.UILightStyle));

			var grid = new PGridPanel("Options") { Margin = new RectOffset(0, 0, 2, 2) };
			grid.AddColumn(new GridColumnSpec()).AddColumn(new GridColumnSpec(0f, 1f));
			int row = 0;
			void Row(string key, string label, IUIComponent control)
			{
				grid.AddRow(new GridRowSpec());
				var cell = new RectOffset(4, 10, 2, 2);
				grid.AddChild(Label("Label_" + key, label, PUITuning.Fonts.UILightStyle), new GridComponentSpec(row, 0) { Alignment = TextAnchor.MiddleLeft, Margin = cell });
				grid.AddChild(control, new GridComponentSpec(row, 1) { Alignment = TextAnchor.MiddleLeft, Margin = cell });
				row++;
			}

			Row("colony", HOST.COLONY, Field("colony", _options.ColonyName, HOST.COLONY_HINT, NewUniverseRequest.MaxColonyNameLength, text => _options.ColonyName = text));
			Row("seed", HOST.SEED, Field("seed", _options.SeedText, HOST.SEED_HINT, 10, text => _options.SeedText = text));

			bool presetAvailable = PresetAvailable(_options.Scale, _options.StartStyle, out string missing);
			Row("scale", HOST.SCALE, Cycle("scale", ScaleLabel(_options.Scale), null, true,
				() => _options.Scale = HostUniverseOptions.NextScale(_options.Scale)));
			Row("style", HOST.STYLE, Cycle("style", StyleLabel(_options.StartStyle), null, true,
				() => _options.StartStyle = HostUniverseOptions.NextStartStyle(_options.StartStyle)));

			bool roleLocked = (overridden & ServerModeOverride.Server) != 0;
			Row("role", HOST.ROLE, Cycle("role", _options.Dedicated ? HOST.ROLE_DEDICATED : HOST.ROLE_PLAY, Locked(roleLocked, ServerModeSettings.ServerEnv), !roleLocked,
				() => _options.Dedicated = !_options.Dedicated));

			bool printLocked = (overridden & ServerModeOverride.PerWorldImmigration) != 0;
			Row("printing", HOST.PRINTING, Cycle("printing", _options.PerWorldImmigration ? HOST.PRINTING_PER_WORLD : HOST.PRINTING_SHARED,
				Locked(printLocked, ServerModeSettings.PerWorldImmigrationEnv), !printLocked, () => _options.PerWorldImmigration = !_options.PerWorldImmigration));

			Row("research", HOST.RESEARCH, Cycle("research", _options.PerPlayerResearch ? HOST.RESEARCH_PER_PLAYER : HOST.RESEARCH_GLOBAL, null, true,
				() => _options.PerPlayerResearch = !_options.PerPlayerResearch));

			Row("schedules", HOST.SCHEDULES, Cycle("schedules", _options.PerPlayerSchedules ? HOST.SCHEDULES_PER_PLAYER : HOST.SCHEDULES_SHARED, null, true,
				() => _options.PerPlayerSchedules = !_options.PerPlayerSchedules));

			Row("mail", HOST.MAIL, Cycle("mail", MailLabel(_options.PodMail, _options.PodMailTransitCycles), null, true,
				() => HostUniverseOptions.CyclePodMail(ref _options.PodMail, ref _options.PodMailTransitCycles)));

			bool storyLocked = (overridden & ServerModeOverride.StoryTraits) != 0;
			Row("stories", HOST.STORIES, Cycle("stories", StoryLabel(_options.StoryTraits), Locked(storyLocked, ServerModeSettings.StoryTraitsEnv), !storyLocked,
				() => _options.StoryTraits = HostUniverseOptions.NextStoryTraits(_options.StoryTraits)));

			int suggested = HostUniverseOptions.SuggestedLobbySize(_options.EffectiveHomeCount, _options.Dedicated, NetworkConfig.LOBBY_SIZE_MIN, NetworkConfig.LOBBY_SIZE_MAX);
			Row("lobby", HOST.LOBBY, Field("lobby", _options.LobbySizeText, string.Format(HOST.LOBBY_HINT, suggested), 2, text => _options.LobbySizeText = text));
			Row("ip", HOST.IP, Field("ip", _options.Ip, _detectedAddr.Ip, HostUniverseOptions.MaxIpLength, text => _options.Ip = text));
			Row("port", HOST.PORT, Field("port", _options.PortText, "8090", 5, text => _options.PortText = text));

			if (Screen.height < 840)
			{
				float scrollHeight = Mathf.Clamp(Screen.height - 230f, 220f, 440f);
				var scroll = new PScrollPane("OptionsScroll")
				{
					Child = grid,
					ScrollHorizontal = false,
					ScrollVertical = true,
					AlwaysShowVertical = true,
					TrackSize = 8f,
					FlexSize = new Vector2(1f, 0f),
				};
				scroll.AddOnRealize(go =>
				{
					var le = go.AddOrGet<UnityEngine.UI.LayoutElement>();
					le.minHeight = 200f;
					le.preferredHeight = scrollHeight;
				});
				body.AddChild(scroll);
			}
			else
			{
				body.AddChild(grid);
			}

			body.AddChild(Label("Next", _options.Dedicated ? HOST.NEXT_STEPS_DEDICATED : HOST.NEXT_STEPS_PLAY, PUITuning.Fonts.TextLightStyle));
			string ramHint = (_options.Scale == UniverseScale.Large && _options.StartStyle == UniverseStartStyle.Classic)
				? (string)HOST.LARGE_CLASSIC_RAM_HINT
				: null;
			string note = _note ?? (presetAvailable ? ramHint : string.Format(HOST.HOMES_UNAVAILABLE, _options.EffectiveHomeCount, missing));
			if (!string.IsNullOrEmpty(note))
				body.AddChild(Label("Note", note, PUITuning.Fonts.UILightStyle));

			var buttons = new PPanel("Buttons")
			{
				Direction = PanelDirection.Horizontal,
				Alignment = TextAnchor.MiddleCenter,
				Spacing = 10,
				FlexSize = new Vector2(1f, 0f),
				Margin = new RectOffset(0, 0, 4, 0),
			};
			buttons.AddChild(Button("create", HOST.BUTTON_CREATE, null, presetAvailable && !NewUniverseFlow.Running, true, Create));
			buttons.AddChild(Button("cancel", HOST.BUTTON_CANCEL, null, true, false, () => Cancel("cancel")));
			body.AddChild(buttons);

			if (dialog.Parent == null)
				dialog.Parent = PDialog.GetParentObject();
			_spec = dialog;
			_dialog = dialog.Build();
			if (_dialog.TryGetComponent(out KScreen screen))
				screen.Activate();
		}

		private static string Locked(bool locked, string env) => locked ? string.Format(HOST.ENV_NOTE, env) : null;

		private static PTextField Field(string key, string text, string placeholder, int maxLength, System.Action<string> onChange)
		{
			var field = new PTextField("Field_" + key)
			{
				Text = text ?? string.Empty,
				PlaceholderText = placeholder ?? string.Empty,
				MaxLength = maxLength,
				MinWidth = 260,
				FlexSize = new Vector2(1f, 0f),
				TextStyle = PUITuning.Fonts.TextDarkStyle,
				OnTextChanged = (_, value) => { onChange(value ?? string.Empty); _note = null; },
			};
			field.OnRealize += go => Fields[key] = go;
			return field;
		}

		/// <summary>A value button: each press moves to the next value and rebuilds the dialog.</summary>
		private static PButton Cycle(string key, string value, string tooltip, bool enabled, System.Action next)
		{
			return Button(key, value, tooltip, enabled, false, () =>
			{
				SyncFields();
				next();
				_note = null;
				Build();
			}, flexible: true);
		}

		private static PButton Button(string key, string text, string tooltip, bool enabled, bool pink, System.Action onClick, bool flexible = false)
		{
			var button = new PButton("HostUniverse_" + key)
			{
				Text = text,
				ToolTip = tooltip ?? string.Empty,
				Margin = new RectOffset(12, 12, 5, 5),
				TextAlignment = flexible ? TextAnchor.MiddleLeft : TextAnchor.MiddleCenter,
				// A button handler that throws (rebuild, settings write, flow start) would show ONI's crash screen.
				OnClick = _ =>
				{
					try { onClick(); }
					catch (System.Exception ex) { DebugConsole.LogWarning($"[SharedUniverse] Host dialog button '{key}' failed: {ex}"); }
				},
			};
			if (flexible) button.FlexSize = new Vector2(1f, 0f);
			if (pink) button.SetKleiPinkStyle(); else button.SetKleiBlueStyle();
			button.AddOnRealize(go =>
			{
				Buttons[key] = go;
				PButton.SetButtonEnabled(go, enabled);
			});
			return button;
		}

		private static PLabel Label(string name, string text, TextStyleSetting style)
		{
			return new PLabel(name) { Text = text, TextStyle = style, TextAlignment = TextAnchor.MiddleLeft };
		}

		// ---- texts ---------------------------------------------------------------------------------

		private static string ScaleLabel(UniverseScale scale) =>
			scale == UniverseScale.Large ? (string)HOST.SCALE_LARGE
			: scale == UniverseScale.Medium24 ? (string)HOST.SCALE_MEDIUM24
			: (string)HOST.SCALE_STANDARD;

		private static string StyleLabel(UniverseStartStyle style)
		{
			switch (style)
			{
				case UniverseStartStyle.Classic: return HOST.STYLE_CLASSIC;
				case UniverseStartStyle.Mixed: return HOST.STYLE_MIXED;
				default: return HOST.STYLE_MOONLET;
			}
		}

		private static string MailLabel(bool enabled, float transitCycles)
		{
			if (!enabled) return HOST.MAIL_OFF;
			if (transitCycles < 0.05f) return HOST.MAIL_ON_INSTANT;
			if (System.Math.Abs(transitCycles - 0.5f) < 0.05f) return HOST.MAIL_ON_HALF;
			if (System.Math.Abs(transitCycles - 1f) < 0.05f) return HOST.MAIL_ON_ONE;
			return string.Format(HOST.MAIL_ON_CUSTOM, transitCycles.ToString("0.##", CultureInfo.InvariantCulture));
		}

		private static bool PresetAvailable(UniverseScale scale, UniverseStartStyle style, out string missing)
		{
			missing = string.Empty;
			try
			{
				ProcGenGame.WorldGen.WaitForPendingLoadSettings();
				if (SettingsCache.clusterLayouts?.GetClusterData(SharedUniverseLayout.ClusterIdFor(scale, style)) != null)
					return true;
				var off = new List<string>();
				foreach (string dlc in SharedUniverseLayout.RequiredDlcIdsFor(scale, style))
					if (!DlcManager.IsContentSubscribed(dlc))
						off.Add(dlc);
				missing = SharedUniversePatches.Db_Initialize_Patch.DlcNames(off.Count > 0 ? off : SharedUniverseLayout.RequiredDlcIdsFor(scale, style));
				return false;
			}
			catch (System.Exception ex)
			{
				missing = ex.Message;
				return false;
			}
		}

		private static string HomesLabel(int homes)
		{
			var biomes = new List<string>();
			foreach (string world in SharedUniverseLayout.HomeWorldsFor(homes))
				biomes.Add(HomePickerText.Biome(SharedUniverseLayout.FindHomeProfile(world).Biome));
			return string.Format(HOST.HOMES_VALUE, homes, string.Join(", ", biomes));
		}

		internal static string StoryLabel(string storyTraits)
		{
			switch (HostUniverseOptions.StoryMode(storyTraits))
			{
				case StoryTraitMode.Random: return HOST.STORIES_RANDOM;
				case StoryTraitMode.All: return HOST.STORIES_ALL;
				case StoryTraitMode.List: return string.Format(HOST.STORIES_LIST, storyTraits);
				default: return HOST.STORIES_NONE;
			}
		}

		private static string ProblemText(HostProblem problem)
		{
			switch (problem)
			{
				case HostProblem.ColonyName: return HOST.PROBLEMS.COLONYNAME;
				case HostProblem.Seed: return HOST.PROBLEMS.SEED;
				case HostProblem.Homes: return HOST.PROBLEMS.HOMES;
				case HostProblem.StoryTraits: return HOST.PROBLEMS.STORYTRAITS;
				case HostProblem.Ip: return HOST.PROBLEMS.IP;
				case HostProblem.Port: return HOST.PROBLEMS.PORT;
				case HostProblem.LobbySize: return string.Format(HOST.PROBLEMS.LOBBYSIZE, NetworkConfig.LOBBY_SIZE_MIN, NetworkConfig.LOBBY_SIZE_MAX);
				default: return string.Empty;
			}
		}

		/// <summary>
		/// The game lists a cluster only when its DLC are active (<c>ClusterLayouts</c> skips the others), so a variant is
		/// available exactly when the game loaded it; otherwise name the missing packs.
		/// </summary>
		private static bool VariantAvailable(int homes, out string missing)
		{
			missing = string.Empty;
			try
			{
				ProcGenGame.WorldGen.WaitForPendingLoadSettings();
				if (SettingsCache.clusterLayouts?.GetClusterData(SharedUniverseLayout.ClusterIdFor(homes)) != null)
					return true;
				var off = new List<string>();
				foreach (string dlc in SharedUniverseLayout.RequiredDlcIdsFor(homes))
					if (!DlcManager.IsContentSubscribed(dlc))
						off.Add(dlc);
				missing = SharedUniversePatches.Db_Initialize_Patch.DlcNames(off.Count > 0 ? off : SharedUniverseLayout.RequiredDlcIdsFor(homes));
				return false;
			}
			catch (System.Exception ex)
			{
				missing = ex.Message;
				return false;
			}
		}

		// ---- actions (buttons; the TestHarness presses the same buttons) ---------------------------------

		/// <summary>Text typed but not yet confirmed (no end-edit yet) still counts.</summary>
		private static void SyncFields()
		{
			if (_options == null)
				return;
			foreach (var pair in Fields)
			{
				if (pair.Value == null)
					continue;
				string text = PTextField.GetText(pair.Value) ?? string.Empty;
				switch (pair.Key)
				{
					case "colony": _options.ColonyName = text; break;
					case "seed": _options.SeedText = text; break;
					case "ip": _options.Ip = text; break;
					case "port": _options.PortText = text; break;
					case "lobby": _options.LobbySizeText = text; break;
				}
			}
		}

		private static void Create()
		{
			SyncFields();
			if (NewUniverseFlow.Running) { _note = HOST.BUSY; Build(); return; }
			if (MainMenu.Instance == null || Utils.IsInGame()) { _note = HOST.NOT_ON_MAIN_MENU; Build(); return; }
			int min = NetworkConfig.LOBBY_SIZE_MIN, max = NetworkConfig.LOBBY_SIZE_MAX;
			if (!_options.TryValidate(min, max, out var problem, out string detail))
			{
				_note = ProblemText(problem);
				DebugConsole.Log($"[SharedUniverse] Host dialog refused: {detail}");
				Build();
				return;
			}
			if (_options.UsePreset)
			{
				if (!PresetAvailable(_options.Scale, _options.StartStyle, out string missing))
				{
					_note = string.Format(HOST.HOMES_UNAVAILABLE, _options.EffectiveHomeCount, missing);
					Build();
					return;
				}
			}
			else if (!VariantAvailable(_options.Homes, out string missing))
			{
				_note = string.Format(HOST.HOMES_UNAVAILABLE, _options.Homes, missing);
				Build();
				return;
			}

			// Settings first (NewUniverseFlow reads the story traits, the claim service the dedicated flag, the printing pods
			// their mode when the new save is first used); values a variable decides stay as saved.
			var saved = SharedUniverseSettings.Saved();
			SharedUniverseSettings.Effective(out var overridden);
			SharedUniverseSettings.Store(ServerModeSettings.KeepOverridden(_options.ApplyTo(saved), saved, overridden));
			var config = Configuration.Instance;
			if (_options.Transport == HostTransport.Steam)
			{
				config.Host.Lobby.IsPrivate = _friendsOnly;
			}
			else
			{
				config.Host.LanSettings.Ip = _options.Ip.Trim();
				if (HostUniverseOptions.TryParsePort(_options.PortText, out int port))
					config.Host.LanSettings.Port = port;
			}
			config.Save();

			var request = _options.ToRequest(UnityEngine.Random.Range(0, int.MaxValue), min, max);
			DestroyDialog();
			DebugConsole.Log($"[SharedUniverse] Host dialog: creating {request} ({_options.Describe()})");
			NewUniverseFlow.Start(request, OnFlowReport);
		}

		private static void Cancel(string why)
		{
			Close(why);
			var back = _onCancel;
			_onCancel = null;
			back?.Invoke();
		}

		/// <summary>The title bar's close button or Escape: same as Cancel.</summary>
		private static void OnDialogClosed(string option)
		{
			_spec = null;
			_dialog = null;
			Buttons.Clear();
			Fields.Clear();
			DebugConsole.Log($"[SharedUniverse] Host dialog dismissed ({option}).");
			var back = _onCancel;
			_onCancel = null;
			try { back?.Invoke(); } // PLib's close callback (Escape / title bar)
			catch (System.Exception ex) { DebugConsole.LogWarning($"[SharedUniverse] Reopening the previous screen failed: {ex}"); }
		}

		private static void DestroyDialog()
		{
			Buttons.Clear();
			Fields.Clear();
			var spec = _spec;
			var dialog = _dialog;
			_spec = null;
			_dialog = null;
			if (spec != null)
				spec.DialogClosed = null; // a rebuild or a close from code is not the player dismissing it
			if (dialog == null)
				return;
			if (dialog.TryGetComponent(out KScreen screen) && screen.IsActive())
				screen.Deactivate();
			else
				Object.Destroy(dialog);
		}

		/// <summary>NewUniverseFlow's progress: the log always, a message when it stops, a chat line when hosting.</summary>
		private static void OnFlowReport(string line)
		{
			DebugConsole.Log("[SharedUniverse] " + line);
			if (TestHarness.Enabled)
				TestHarness.Result(line);
			const string failed = "auto new FAILED at ";
			if (line.StartsWith(failed))
				ShowMessage(string.Format(HOST.FAILED, line.Substring(failed.Length)));
			else if (line.StartsWith("auto new: hosting "))
			{
				int port = Configuration.Instance.Host.LanSettings.Port;
				string where = NetworkConfig.IsSteamConfig() ? (string)HOST.HOSTING_STEAM
					: HostAddressHelper.ShareableEndpoint(Configuration.Instance.Host.LanSettings.Ip, port, out var det) + $" ({HostAddressHelper.KindLabel(det.Kind)})";
				try { OxySyncChat.AddSystemMessage(string.Format(HOST.HOSTING_CHAT, where)); }
				catch (System.Exception ex) { DebugConsole.LogWarning($"[SharedUniverse] Hosting chat line: {ex.Message}"); }
			}
		}

		private static void ShowMessage(string text)
		{
			try
			{
				if (MainMenu.Instance != null && !Utils.IsInGame())
					DialogUtil.CreateConfirmDialogFrontend(HOST.FAILED_TITLE, text);
				else
					DialogUtil.CreateConfirmDialog(HOST.FAILED_TITLE, text);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Could not show '{text}': {ex.Message}");
			}
		}

		// ---- TestHarness ---------------------------------------------------------------------------

		private static string Describe()
		{
			string flow = $"flowRunning={NewUniverseFlow.Running} flowLast='{NewUniverseFlow.LastReport}'";
			if (!IsOpen || _options == null)
				return $"open=False {flow}";
			var buttons = new List<string>();
			foreach (var pair in Buttons)
				buttons.Add(pair.Key + (Enabled(pair.Value) ? string.Empty : "(disabled)"));
			return $"open=True {_options.Describe()} friendsOnly={_friendsOnly} note='{_note}' buttons=[{string.Join(",", buttons)}] {flow}";
		}

		private static object Snapshot()
		{
			return new Dictionary<string, object>
			{
				["open"] = IsOpen,
				["colony"] = _options?.ColonyName,
				["seed"] = _options?.SeedText,
				["homes"] = _options?.EffectiveHomeCount,
				["scale"] = _options?.Scale.ToString(),
				["style"] = _options?.StartStyle.ToString(),
				["cluster"] = _options?.EffectiveClusterId,
				["stories"] = _options?.StoryTraits,
				["perWorld"] = _options?.PerWorldImmigration,
				["research"] = _options?.PerPlayerResearch,
				["schedules"] = _options?.PerPlayerSchedules,
				["mail"] = _options?.PodMail,
				["mailTransit"] = _options?.PodMailTransitCycles,
				["dedicated"] = _options?.Dedicated,
				["transport"] = _options?.Transport.ToString(),
				["ip"] = _options?.Ip,
				["detectedIp"] = _detectedAddr.Ip,
				["detectedKind"] = _detectedAddr.Kind.ToString(),
				["port"] = _options?.PortText,
				["lobby"] = _options?.LobbySizeText,
				["friendsOnly"] = _friendsOnly,
				["note"] = _note,
				["buttons"] = new List<string>(Buttons.Keys),
				["flowRunning"] = NewUniverseFlow.Running,
				["flowLast"] = NewUniverseFlow.LastReport,
				["saved"] = SharedUniverseSettings.Saved().ToString(),
			};
		}

		private static Dictionary<string, object> RectInfo(GameObject go)
		{
			if (go == null)
				return null;
			var rt = go.GetComponent<RectTransform>();
			if (rt == null)
				return null;
			var corners = new Vector3[4];
			rt.GetWorldCorners(corners);
			float xMin = Mathf.Min(corners[0].x, corners[1].x, corners[2].x, corners[3].x);
			float xMax = Mathf.Max(corners[0].x, corners[1].x, corners[2].x, corners[3].x);
			float yMin = Mathf.Min(corners[0].y, corners[1].y, corners[2].y, corners[3].y);
			float yMax = Mathf.Max(corners[0].y, corners[1].y, corners[2].y, corners[3].y);
			bool inScreen = xMin >= -2f && yMin >= -2f && xMax <= Screen.width + 2f && yMax <= Screen.height + 2f && (xMax - xMin) > 1f && (yMax - yMin) > 1f;
			return new Dictionary<string, object>
			{
				["xMin"] = Mathf.RoundToInt(xMin),
				["yMin"] = Mathf.RoundToInt(yMin),
				["xMax"] = Mathf.RoundToInt(xMax),
				["yMax"] = Mathf.RoundToInt(yMax),
				["width"] = Mathf.RoundToInt(xMax - xMin),
				["height"] = Mathf.RoundToInt(yMax - yMin),
				["inScreen"] = inScreen,
			};
		}

		private static object LayoutSnapshot()
		{
			var dialogTexts = new List<string>();
			bool scrollActive = false;
			if (_dialog != null)
			{
				Canvas.ForceUpdateCanvases();
				foreach (var t in _dialog.GetComponentsInChildren<TMPro.TMP_Text>(false))
				{
					if (t != null && t.gameObject.activeInHierarchy && !string.IsNullOrWhiteSpace(t.text))
						dialogTexts.Add(t.text.Trim());
				}
				foreach (var sr in _dialog.GetComponentsInChildren<UnityEngine.UI.ScrollRect>(false))
				{
					if (sr != null && sr.gameObject.activeInHierarchy)
						scrollActive = true;
				}
			}
			Buttons.TryGetValue("create", out var createGo);
			Buttons.TryGetValue("cancel", out var cancelGo);
			return new Dictionary<string, object>
			{
				["screenW"] = Screen.width,
				["screenH"] = Screen.height,
				["multiplayer"] = ONI_Together.UI.UnityMultiplayerScreen.LayoutSnapshot(),
				["dialogOpen"] = IsOpen,
				["scrollActive"] = scrollActive,
				["dialogRect"] = RectInfo(_dialog),
				["createRect"] = RectInfo(createGo),
				["cancelRect"] = RectInfo(cancelGo),
				["dialogTexts"] = dialogTexts,
			};
		}

		private static bool Enabled(GameObject go)
		{
			var button = go != null ? go.GetComponent<KButton>() : null;
			return button != null && button.isInteractable;
		}

		/// <summary>
		/// hostui [state NAME|open|menu|close|set FIELD TEXT..|press KEY|esc|embark|welcome]: FIELD = colony, seed, ip, port, lobby
		/// (typed into the field and confirmed like Enter); KEY = homes, stories, printing, role, transport, friends, create, cancel;
		/// embark / welcome press the duplicant screen's Embark and close the welcome message during an interactive creation.
		/// </summary>
		public static string Command(string[] a, System.Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : string.Empty;
			string result;
			switch (sub)
			{
				case "":
					return Describe();
				case "state":
					if (a.Length < 3) return "usage: hostui state NAME";
					return writeJson("hostui_" + a[2], Snapshot()) + " " + Describe();
				case "open":
					result = Open("harness", onCancel: ONI_Together.UI.UnityMultiplayerScreen.OpenFromMainMenu);
					break;
				case "menu":
					if (MainMenu.Instance == null || Utils.IsInGame()) return "menu: not on the main menu";
					ONI_Together.UI.UnityMultiplayerScreen.OpenFromMainMenu();
					result = "menu: " + ONI_Together.UI.UnityMultiplayerScreen.PressSharedUniverseButton();
					break;
				case "openmenu":
					if (MainMenu.Instance == null || Utils.IsInGame()) return "openmenu: not on the main menu";
					ONI_Together.UI.UnityMultiplayerScreen.OpenFromMainMenu();
					result = "openmenu: opened";
					break;
				case "layout":
				{
					if (a.Length < 3) return "usage: hostui layout NAME";
					return writeJson("hostui_layout_" + a[2], LayoutSnapshot()) + " " + Describe();
				}
				case "shot":
				{
					string shotName = a.Length > 2 ? a[2] : "hostui";
					string dir = TestHarness.Dir;
					if (string.IsNullOrEmpty(dir)) return "shot: no test dir";
					string file = System.IO.Path.Combine(dir, "shot_" + shotName + ".png");
					var scType = System.Type.GetType("UnityEngine.ScreenCapture, UnityEngine.ScreenCaptureModule");
					if (scType == null)
						foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
							if ((scType = asm.GetType("UnityEngine.ScreenCapture")) != null)
								break;
					var capMethod = scType?.GetMethod("CaptureScreenshot", new[] { typeof(string) });
					if (capMethod == null) return "shot: UnityEngine.ScreenCapture not available";
					capMethod.Invoke(null, new object[] { file });
					result = $"shot: {file} ({Screen.width}x{Screen.height})";
					break;
				}
				case "close":
					result = Close("harness");
					break;
				case "set":
				{
					if (a.Length < 3) return "usage: hostui set colony|seed|ip|port|lobby [TEXT..]";
					string field = a[2].ToLowerInvariant();
					string text = a.Length > 3 ? string.Join(" ", a, 3, a.Length - 3) : string.Empty;
					if (!Fields.TryGetValue(field, out var go) || go == null) return $"set: no field '{field}' (open={IsOpen})";
					var input = go.GetComponentInChildren<TMPro.TMP_InputField>(true);
					if (input == null) return $"set: '{field}' has no input field";
					input.text = text;
					input.onEndEdit.Invoke(text);
					result = $"set {field}='{text}'";
					break;
				}
				case "press":
				{
					if (a.Length < 3) return "usage: hostui press KEY";
					string key = a[2].ToLowerInvariant();
					Buttons.TryGetValue(key, out var go);
					var button = go != null ? go.GetComponent<KButton>() : null;
					if (button == null) return $"press: no button '{key}' (open={IsOpen})";
					if (!button.isInteractable) return $"press: '{key}' is disabled";
					button.SignalClick(KKeyCode.Mouse0);
					result = $"pressed {key}";
					break;
				}
				case "embark":
				{
					// The duplicant screen's Embark button, as a player presses it after choosing the crew.
					var minions = Object.FindFirstObjectByType<MinionSelectScreen>();
					if (minions == null) return "embark: no duplicant screen";
					minions.OnProceed();
					result = $"embark: pressed (colony '{SaveGame.Instance?.BaseName}')";
					break;
				}
				case "welcome":
				{
					// Closes the welcome message (Escape does the same) once the initial save has started.
					var wattson = Object.FindFirstObjectByType<WattsonMessage>(FindObjectsInactive.Include);
					if (wattson == null || !wattson.IsActive()) return "welcome: no welcome message";
					if (!wattson.initialSaveStarted) return "welcome: the initial save has not started yet";
					wattson.Deactivate();
					result = "welcome: closed";
					break;
				}
				case "esc":
				{
					var manager = KScreenManager.Instance;
					if (!IsOpen || manager == null) return "esc: not open";
					var down = new KButtonEvent(null, InputEventType.KeyDown, global::Action.Escape);
					manager.OnKeyDown(down);
					string by = down.Consumed && manager.lastConsumedEventScreen != null ? manager.lastConsumedEventScreen.GetType().Name : "-";
					manager.OnKeyUp(new KButtonEvent(null, InputEventType.KeyUp, global::Action.Escape));
					result = $"esc: consumed={down.Consumed} by={by} open={IsOpen}";
					break;
				}
				default:
					return "usage: hostui [state NAME|open|menu|close|set FIELD TEXT|press KEY|esc|embark|welcome]";
			}
			return result + " | " + Describe();
		}
	}
}
