using System.Collections.Generic;
using System.Globalization;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc;
using ONI_Together.Networking;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;
using PICKER = ONI_Together.STRINGS.UI.SHARED_UNIVERSE.PICKER;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// The player's home picker in a shared universe (PLib dialog). Opens by itself once after joining when the player has no
	/// home, and from the pause menu ("Home World"). Lists the claimable homes (name, biome and difficulty, owner, duplicants
	/// living there); a home that prints a crew offers ONI's own starting-duplicant cards (<see cref="HomeCrewScreen"/>) or a
	/// crew rolled by the host, a home with a colony (the start world on a dedicated server) is taken over as it is. Confirm
	/// sends the existing claim request (<see cref="HomeClaimClient.RequestClaim(int, bool, List{MinionStartingStats}, bool, bool)"/>;
	/// a listen-server host without a home claims directly). Once the claim is accepted the camera moves to the home.
	/// Rows and button states come from the pure <see cref="HomePicker"/>; the dialog is rebuilt whenever they change.
	/// </summary>
	internal static class HomePickerScreen
	{
		private const float AutoOpenDelaySeconds = 2f;
		private const float DialogSortKey = 50f;

		private static GameObject _dialog;
		private static PDialog _spec;
		private static int _selected = -1;
		private static bool _autoOpened;
		private static float _autoOpenAt = -1f;
		private static string _note;
		private static readonly Dictionary<string, GameObject> Buttons = new Dictionary<string, GameObject>();
		private static readonly Dictionary<int, GameObject> RowButtons = new Dictionary<int, GameObject>();

		public static bool IsOpen => _dialog != null;

		public static string Step => HomeCrewScreen.Instance != null ? "crew" : IsOpen ? "homes" : "closed";

		/// <summary>"Home World" in the pause menu: a client in a shared universe, or a listen-server host of one.</summary>
		public static bool MenuAvailable
		{
			get
			{
				if (!MultiplayerSession.InActiveSession)
					return false;
				if (MultiplayerSession.IsClient)
				{
					var phase = HomeClaimClient.State.Phase;
					return phase != ClaimClientPhase.WaitingForInfo && phase != ClaimClientPhase.NotSharedUniverse;
				}
				return MultiplayerSession.IsHost && HomeClaimService.IsSharedUniverse && !SharedUniverseSettings.IsDedicatedServer;
			}
		}

		public static HomePickerView CurrentView()
		{
			if (MultiplayerSession.IsClient)
				return HomePicker.Build(HomeClaimClient.State, _selected);
			// Listen-server host (or offline): the same rules on the authoritative info.
			var state = new ClaimClientState(LocalPlayerKey.Get());
			state.OnInfo(HomeClaimService.BuildInfo());
			return HomePicker.Build(state, _selected);
		}

		public static string Open(string why)
		{
			if (!CanShow(out string reason))
				return "not opened: " + reason;
			if (HomeCrewScreen.Instance != null)
				return "not opened: the crew cards are up";
			Build();
			DebugConsole.Log($"[SharedUniverse] Home picker opened ({why}): {Describe()}");
			return "opened " + Describe();
		}

		public static string Close(string why)
		{
			bool wasOpen = IsOpen;
			DestroyDialog();
			if (wasOpen)
				DebugConsole.Log($"[SharedUniverse] Home picker closed ({why}).");
			return wasOpen ? "closed" : "not open";
		}

		/// <summary>Session cleared: no dialog, and the next session may open it by itself again.</summary>
		public static void Reset()
		{
			HomeCrewScreen.Close();
			DestroyDialog();
			_selected = -1;
			_autoOpened = false;
			_autoOpenAt = -1f;
			_note = null;
		}

		/// <summary>
		/// The claim state changed (universe info, a result, a timeout). Moves the camera to an accepted home of this player,
		/// brings the picker back after a refusal of its own request, arms the one-time automatic opening and refreshes rows.
		/// </summary>
		public static void OnClaimStateChanged(bool answeredMine, ClaimOutcome? outcome, int worldId, bool fromPicker = false)
		{
			try
			{
				if (answeredMine && outcome.HasValue && ClaimOutcomes.IsAccepted(outcome.Value))
				{
					_note = null;
					HomeCrewScreen.Close();
					Close("claim accepted");
					FocusHome(worldId);
					return;
				}
				if (outcome.HasValue && HomePicker.ShouldReopenAfterResult(answeredMine, outcome.Value, fromPicker))
				{
					_note = null;
					if (HomeCrewScreen.Instance == null)
						Open("claim refused");
					return;
				}
				if (MultiplayerSession.IsClient && HomePicker.ShouldAutoOpen(HomeClaimClient.State.Phase, HomeClaimClient.AutoClaimConfigured, _autoOpened))
				{
					_autoOpened = true;
					_autoOpenAt = Time.realtimeSinceStartup + AutoOpenDelaySeconds;
					SharedUniverseRunner.Ensure();
				}
				if (IsOpen)
					Build();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[SharedUniverse] Home picker update failed: {ex}");
			}
		}

		/// <summary>1 Hz (<see cref="SharedUniverseRunner"/>): the automatic opening waits until the game is on screen.</summary>
		public static void Tick()
		{
			if (_autoOpenAt < 0f || Time.realtimeSinceStartup < _autoOpenAt)
				return;
			if (!CanShow(out _) || MultiplayerOverlay.IsOpen)
				return;
			_autoOpenAt = -1f;
			if (IsOpen || HomeCrewScreen.Instance != null || HomeClaimClient.State.Phase != ClaimClientPhase.Choosing)
				return;
			Open("joined without a home");
		}

		internal static void FocusHome(int worldId)
		{
			try
			{
				var cluster = ClusterManager.Instance;
				var camera = CameraController.Instance;
				if (cluster == null || camera == null || cluster.GetWorld(worldId) == null)
					return;
				GameObject pad = GameUtil.GetTelepad(worldId);
				if (pad != null)
					camera.ActiveWorldStarWipe(worldId, pad.transform.position, 10f);
				else
					camera.ActiveWorldStarWipe(worldId);
				DebugConsole.Log($"[SharedUniverse] Camera to home w{worldId} (pod={(pad != null)}).");
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Could not move the camera to w{worldId}: {ex.Message}");
			}
		}

		private static bool CanShow(out string reason)
		{
			reason = null;
			if (Game.Instance == null || !Utils.IsInGame() || GameScreenManager.Instance == null)
				reason = "not in a game";
			else if (!MultiplayerSession.IsClient && SharedUniverseSettings.IsDedicatedServer)
				reason = "dedicated server (the host does not play)";
			return reason == null;
		}

		// ---- building ------------------------------------------------------------------------------

		private static void Build()
		{
			var view = CurrentView();
			_selected = view.SelectedWorldId;
			DestroyDialog();

			var dialog = new PDialog("OniTogetherHomePicker")
			{
				Title = PICKER.TITLE,
				SortKey = DialogSortKey,
				DialogClosed = OnDialogClosed,
			};
			if (GameScreenManager.Instance != null && GameScreenManager.Instance.ssOverlayCanvas != null)
				dialog.Parent = GameScreenManager.Instance.ssOverlayCanvas;
			var body = dialog.Body;
			body.Direction = PanelDirection.Vertical;
			body.Alignment = TextAnchor.UpperLeft;
			body.Spacing = 8;
			body.AddChild(Label("Intro", PICKER.INTRO, PUITuning.Fonts.TextLightStyle));
			body.AddChild(BuildRows(view));
			string detail = HomePickerText.Detail(view);
			if (detail.Length > 0)
				body.AddChild(Label("Detail", detail, PUITuning.Fonts.TextLightStyle));
			string status = _note ?? HomePickerText.Status(view);
			if (status.Length > 0)
				body.AddChild(Label("Status", status, PUITuning.Fonts.UILightStyle));
			body.AddChild(BuildButtons(view));

			_spec = dialog;
			_dialog = dialog.Build();
			if (_dialog.TryGetComponent(out KScreen screen))
				screen.Activate();
		}

		private static IUIComponent BuildRows(HomePickerView view)
		{
			var grid = new PGridPanel("Homes") { Margin = new RectOffset(0, 0, 4, 4) };
			grid.AddColumn(new GridColumnSpec()).AddColumn(new GridColumnSpec()).AddColumn(new GridColumnSpec(0f, 1f));
			var cell = new RectOffset(4, 10, 2, 2);
			grid.AddRow(new GridRowSpec());
			grid.AddChild(Label("HeaderWorld", PICKER.HEADER_WORLD, PUITuning.Fonts.UILightStyle), new GridComponentSpec(0, 0) { Alignment = TextAnchor.MiddleLeft, Margin = cell });
			grid.AddChild(Label("HeaderBiome", PICKER.HEADER_BIOME, PUITuning.Fonts.UILightStyle), new GridComponentSpec(0, 1) { Alignment = TextAnchor.MiddleLeft, Margin = cell });
			grid.AddChild(Label("HeaderStatus", PICKER.HEADER_STATUS, PUITuning.Fonts.UILightStyle), new GridComponentSpec(0, 2) { Alignment = TextAnchor.MiddleLeft, Margin = cell });

			int r = 0;
			foreach (var row in view.Rows)
			{
				r++;
				grid.AddRow(new GridRowSpec());
				int id = row.WorldId;
				bool selectable = row.Selectable && (view.Block == HomePickerBlock.None || view.Block == HomePickerBlock.NothingSelected);
				var button = new PButton("Home" + id.ToString(CultureInfo.InvariantCulture))
				{
					Text = HomePickerText.RowTitle(row),
					ToolTip = row.WorldName,
					TextAlignment = TextAnchor.MiddleLeft,
					FlexSize = new Vector2(1f, 0f),
					Margin = new RectOffset(8, 8, 3, 3),
					OnClick = _ => Select(id),
				};
				if (row.Selected) button.SetKleiPinkStyle(); else button.SetKleiBlueStyle();
				button.AddOnRealize(go =>
				{
					RowButtons[id] = go;
					PButton.SetButtonEnabled(go, selectable);
				});
				grid.AddChild(button, new GridComponentSpec(r, 0) { Alignment = TextAnchor.MiddleLeft, Margin = cell });
				grid.AddChild(Label("Biome" + id, HomePickerText.RowBiome(row), PUITuning.Fonts.TextLightStyle), new GridComponentSpec(r, 1) { Alignment = TextAnchor.MiddleLeft, Margin = cell });
				grid.AddChild(Label("State" + id, HomePickerText.RowStatus(row), PUITuning.Fonts.TextLightStyle), new GridComponentSpec(r, 2) { Alignment = TextAnchor.MiddleLeft, Margin = cell });
			}
			if (view.Rows.Count <= 6)
				return grid;
			var scroll = new PScrollPane("HomesScroll")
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
				le.preferredHeight = 280f;
			});
			return scroll;
		}

		private static IUIComponent BuildButtons(HomePickerView view)
		{
			var panel = new PPanel("Buttons")
			{
				Direction = PanelDirection.Horizontal,
				Alignment = TextAnchor.MiddleCenter,
				Spacing = 10,
				FlexSize = new Vector2(1f, 0f),
				Margin = new RectOffset(0, 0, 6, 0),
			};
			bool claiming = ShowsClaimButtons(view.Block);
			if (claiming && view.SelectedArrival == HomeArrival.TakeOverColony)
			{
				panel.AddChild(Button("claim", PICKER.BUTTON_MOVE_IN, null, view.CanClaim, true, () => ClaimSelected()));
			}
			else if (claiming)
			{
				panel.AddChild(Button("crew", PICKER.BUTTON_CHOOSE_CREW, PICKER.TOOLTIP_CHOOSE_CREW, view.CanChooseCrew, true, OpenCrew));
				panel.AddChild(Button("claim", PICKER.BUTTON_RANDOM_CREW, PICKER.TOOLTIP_RANDOM_CREW, view.CanClaim, false, () => ClaimSelected()));
			}
			panel.AddChild(Button("later", claiming ? PICKER.BUTTON_LATER : PICKER.BUTTON_CLOSE, PICKER.TOOLTIP_LATER, true, false, () => Close("later")));
			return panel;
		}

		/// <summary>Claim buttons while choosing (also greyed out while a request is on its way); only Close otherwise.</summary>
		private static bool ShowsClaimButtons(HomePickerBlock block)
		{
			return block == HomePickerBlock.None || block == HomePickerBlock.NothingSelected || block == HomePickerBlock.RequestPending;
		}

		private static PButton Button(string key, string text, string tooltip, bool enabled, bool pink, System.Action onClick)
		{
			var button = new PButton("Picker_" + key)
			{
				Text = text,
				ToolTip = tooltip ?? string.Empty,
				Margin = new RectOffset(12, 12, 6, 6),
				OnClick = _ => onClick(),
			};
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

		private static void DestroyDialog()
		{
			Buttons.Clear();
			RowButtons.Clear();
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

		/// <summary>The title bar's close button or Escape.</summary>
		private static void OnDialogClosed(string option)
		{
			_spec = null;
			_dialog = null;
			Buttons.Clear();
			RowButtons.Clear();
			DebugConsole.Log($"[SharedUniverse] Home picker dismissed ({option}).");
		}

		// ---- actions (buttons; the TestHarness presses the same buttons) ---------------------------------

		private static void Select(int worldId)
		{
			_selected = worldId;
			_note = null;
			if (IsOpen)
				Build();
		}

		private static void ClaimSelected()
		{
			var view = CurrentView();
			if (!view.CanClaim)
				return;
			// Taking over a colony prints nobody, so the crew does not matter; a fresh home gets a crew rolled by the host.
			Send(view.SelectedWorldId, randomCrew: true, crew: null);
		}

		private static void OpenCrew()
		{
			var view = CurrentView();
			if (!view.CanChooseCrew || view.Selected == null)
				return;
			int worldId = view.SelectedWorldId;
			var screen = HomeCrewScreen.Open(worldId, view.Selected.Name, crew => OnCrewConfirmed(worldId, crew), () => Open("crew back"), out string error);
			if (screen == null)
			{
				_note = string.Format(STRINGS.UI.SHARED_UNIVERSE.CREW.UNAVAILABLE, error);
				Build();
				return;
			}
			_note = null;
			DestroyDialog(); // the cards replace the list until Back or Claim
		}

		private static void OnCrewConfirmed(int worldId, List<MinionStartingStats> crew)
		{
			Send(worldId, randomCrew: false, crew: crew);
		}

		private static void Send(int worldId, bool randomCrew, List<MinionStartingStats> crew)
		{
			string line;
			_note = null;
			if (MultiplayerSession.IsClient)
			{
				line = HomeClaimClient.RequestClaim(worldId, randomCrew, crew, fromPicker: true);
				if (line.StartsWith("not sent", System.StringComparison.Ordinal))
					_note = string.Format(PICKER.NOT_SENT, line.Substring("not sent".Length).TrimStart(':', ' '));
			}
			else
			{
				line = HomeClaimService.ClaimForLocalHost(worldId, randomCrew, crew, out var result);
				if (result != null && ClaimOutcomes.IsAccepted(result.Outcome))
				{
					DebugConsole.Log($"[SharedUniverse] Home picker (host): {line}");
					Close("claimed");
					FocusHome(worldId);
					return;
				}
				_note = result != null ? string.Format(PICKER.LAST_REFUSED, HomePickerText.Outcome(result.Outcome, result.Message)) : line;
			}
			DebugConsole.Log($"[SharedUniverse] Home picker: {line}");
			if (HomeCrewScreen.Instance == null && CanShow(out _))
				Build(); // shows "claim sent", the refusal, or why it was not sent
		}

		// ---- TestHarness -----------------------------------------------------------------------

		public static string Describe()
		{
			var view = CurrentView();
			string rows = string.Join(";", view.Rows.ConvertAll(r => $"w{r.WorldId}:{r.State}:{r.Arrival}{(r.Selected ? "*" : string.Empty)}"));
			string buttons = string.Join(",", new List<string>(Buttons.Keys).ConvertAll(k => k + "=" + (IsEnabled(Buttons[k]) ? "on" : "off")));
			string crew = HomeCrewScreen.Instance != null
				? string.Join(",", HomeCrewScreen.Instance.Cards.ConvertAll(c => c.Stats?.Name ?? "-"))
				: "-";
			return $"open={IsOpen} step={Step} phase={view.Phase} selected={view.SelectedWorldId} arrival={view.SelectedArrival} block={view.Block} "
				+ $"canClaim={view.CanClaim} canCrew={view.CanChooseCrew} home={view.HomeWorldId} pending={view.PendingWorldId} "
				+ $"activeWorld={(ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1)} menu={MenuAvailable} auto={_autoOpened} "
				+ $"buttons=[{buttons}] crew=[{crew}] rows=[{rows}] status='{_note ?? HomePickerText.Status(view)}'";
		}

		public static Dictionary<string, object> Snapshot()
		{
			var view = CurrentView();
			var rows = new List<object>();
			foreach (var r in view.Rows)
			{
				RowButtons.TryGetValue(r.WorldId, out var go);
				rows.Add(new Dictionary<string, object>
				{
					["world"] = r.WorldId,
					["name"] = r.Name,
					["worldName"] = r.WorldName,
					["biome"] = r.Biome.ToString(),
					["difficulty"] = r.Difficulty.ToString(),
					["start"] = r.IsStartWorld,
					["state"] = r.State.ToString(),
					["owner"] = r.OwnerName,
					["dupes"] = r.LiveDuplicants,
					["arrival"] = r.Arrival.ToString(),
					["selected"] = r.Selected,
					["pending"] = r.Pending,
					["label"] = HomePickerText.RowStatus(r),
					["button"] = ButtonState(go),
				});
			}
			var buttons = new Dictionary<string, object>();
			foreach (var kv in Buttons)
				buttons[kv.Key] = ButtonState(kv.Value);
			return new Dictionary<string, object>
			{
				["open"] = IsOpen,
				["step"] = Step,
				["host"] = !MultiplayerSession.IsClient,
				["phase"] = view.Phase.ToString(),
				["block"] = view.Block.ToString(),
				["selected"] = view.SelectedWorldId,
				["arrival"] = view.SelectedArrival.ToString(),
				["canClaim"] = view.CanClaim,
				["canChooseCrew"] = view.CanChooseCrew,
				["home"] = view.HomeWorldId,
				["pending"] = view.PendingWorldId,
				["last"] = view.LastOutcome?.ToString() ?? string.Empty,
				["status"] = _note ?? HomePickerText.Status(view),
				["detail"] = HomePickerText.Detail(view),
				["autoOpened"] = _autoOpened,
				["menu"] = MenuAvailable,
				["activeWorld"] = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1,
				["dedicated"] = SharedUniverseSettings.IsDedicatedServer,
				["rows"] = rows,
				["buttons"] = buttons,
				["crew"] = HomeCrewScreen.Snapshot(),
			};
		}

		internal static Dictionary<string, object> ButtonState(GameObject go)
		{
			var data = new Dictionary<string, object> { ["present"] = go != null };
			if (go == null)
				return data;
			var label = go.GetComponentInChildren<LocText>();
			data["label"] = label != null ? label.text : string.Empty;
			data["enabled"] = IsEnabled(go);
			return data;
		}

		private static bool IsEnabled(GameObject go)
		{
			var button = go != null ? go.GetComponent<KButton>() : null;
			return button != null && button.isInteractable;
		}

		private static string Press(GameObject go, string what)
		{
			var button = go != null ? go.GetComponent<KButton>() : null;
			if (button == null)
				return $"{what}: no such button (step={Step})";
			if (!button.isInteractable)
				return $"{what}: button disabled";
			button.SignalClick(KKeyCode.Mouse0);
			return $"{what}: pressed";
		}

		public static string Command(string[] a, System.Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : string.Empty;
			string result;
			switch (sub)
			{
				case "":
					return Describe();
				case "state":
					if (a.Length < 3) return "usage: picker state NAME";
					return writeJson("picker_" + a[2], Snapshot()) + " " + Describe();
				case "open":
					return Open("harness");
				case "menu":
					return OpenFromPauseMenu();
				case "close":
					return Close("harness");
				case "select":
				{
					if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.None, CultureInfo.InvariantCulture, out int world))
						return "usage: picker select WORLD";
					RowButtons.TryGetValue(world, out var go);
					result = Press(go, "select w" + world);
					break;
				}
				case "crew":
				case "claim":
				case "later":
					Buttons.TryGetValue(sub, out var button);
					result = Press(button, sub);
					break;
				case "reroll":
				{
					if (HomeCrewScreen.Instance == null) return "reroll: the crew cards are not open";
					if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
						return "usage: picker reroll INDEX";
					result = HomeCrewScreen.Instance.Reroll(index);
					break;
				}
				case "rename":
				{
					if (HomeCrewScreen.Instance == null) return "rename: the crew cards are not open";
					if (a.Length < 4 || !int.TryParse(a[2], NumberStyles.None, CultureInfo.InvariantCulture, out int index))
						return "usage: picker rename INDEX NAME";
					return HomeCrewScreen.Instance.Rename(index, string.Join(" ", a, 3, a.Length - 3));
				}
				case "confirm":
					result = Press(HomeCrewScreen.Instance != null ? HomeCrewScreen.Instance.ConfirmButtonObject : null, "confirm");
					break;
				case "back":
					result = Press(HomeCrewScreen.Instance != null ? HomeCrewScreen.Instance.BackButtonObject : null, "back");
					break;
				case "esc":
					try { result = PressEscape(); }
					catch (System.Exception ex) { return "esc: " + ex.GetType().Name + ": " + ex.Message; }
					break;
				case "shot":
					if (a.Length < 3) return "usage: picker shot NAME";
					return Screenshot(a[2]);
				default:
					return "usage: picker [state NAME|open|menu|close|select W|crew|claim|later|reroll I|rename I NAME|confirm|back|esc|shot NAME]";
			}
			return result + " -> " + Describe();
		}

		/// <summary>What the pause menu's "Home World" entry does, found in PauseScreen's own button list (built by ConfigureButtonInfos).</summary>
		private static string OpenFromPauseMenu()
		{
			var pause = PauseScreen.Instance;
			if (pause == null)
				return "menu: no PauseScreen";
			pause.ConfigureButtonInfos();
			string label = STRINGS.UI.SHARED_UNIVERSE.MENU.HOME_WORLD;
			if (pause.buttons != null)
				foreach (var info in pause.buttons)
					if (info != null && info.text == label && info.onClick != null)
					{
						info.onClick.Invoke();
						return "menu: pressed '" + label + "' -> " + Describe();
					}
			return $"menu: no '{label}' entry (available={MenuAvailable})";
		}

		/// <summary>
		/// The Escape key the way the game delivers it: KScreenManager offers KeyDown, then KeyUp, to the active screens from
		/// the top of the stack until one consumes it (the picker's PDialog, or the crew cards' KModalScreen).
		/// </summary>
		private static string PressEscape()
		{
			var manager = KScreenManager.Instance;
			if (manager == null || Game.Instance == null || !Utils.IsInGame())
				return "esc: not in a game";
			var down = new KButtonEvent(null, InputEventType.KeyDown, global::Action.Escape);
			manager.OnKeyDown(down);
			string by = down.Consumed && manager.lastConsumedEventScreen != null ? manager.lastConsumedEventScreen.GetType().Name : "-";
			var up = new KButtonEvent(null, InputEventType.KeyUp, global::Action.Escape);
			manager.OnKeyUp(up);
			bool pauseMenu = PauseScreen.Instance != null && PauseScreen.Instance.gameObject.activeInHierarchy;
			return $"esc: consumed={down.Consumed} by={by} pauseMenu={pauseMenu}";
		}

		/// <summary>UnityEngine.ScreenCapture through reflection: the mod does not reference the ScreenCaptureModule assembly.</summary>
		private static string Screenshot(string name)
		{
			string dir = TestHarness.Dir;
			if (string.IsNullOrEmpty(dir))
				return "shot: no test dir";
			string path = System.IO.Path.Combine(dir, "shot_" + name + ".png");
			var type = System.Type.GetType("UnityEngine.ScreenCapture, UnityEngine.ScreenCaptureModule");
			if (type == null)
				foreach (var assembly in System.AppDomain.CurrentDomain.GetAssemblies())
					if ((type = assembly.GetType("UnityEngine.ScreenCapture")) != null)
						break;
			var method = type?.GetMethod("CaptureScreenshot", new[] { typeof(string) });
			if (method == null)
				return "shot: UnityEngine.ScreenCapture not available";
			method.Invoke(null, new object[] { path });
			return "shot: " + path + " (written at the end of the frame)";
		}
	}
}
