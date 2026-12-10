using System.Collections;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;
using UnityEngine.UI;
using CREW = ONI_Together.STRINGS.UI.SHARED_UNIVERSE.CREW;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// ONI's own starting-duplicant cards for a claimed home. <c>MinionSelectScreen</c> itself cannot be reused in game (it is
	/// an object of the backend scene that deactivates itself once a save is loaded, nothing references it as a prefab, its
	/// back button quits to the main menu, its <c>BaseNaming</c> renames the colony and the save path on spawn, and
	/// <c>OnProceed</c> builds a new base). So this is a small <c>CharacterSelectionController</c> of our own that hosts the
	/// same <c>CharacterContainer</c> cards the printing pod uses (<c>ImmigrantScreen.instance.containerPrefab</c>), set up
	/// like MinionSelectScreen: <c>IsStarterMinion</c>, three cards with reroll, interest and model filters, the select
	/// buttons disabled; "Claim with this crew" is the proceed button and hands the cards' stats to the picker.
	/// </summary>
	internal sealed class HomeCrewScreen : CharacterSelectionController
	{
		public static HomeCrewScreen Instance { get; private set; }

		private System.Action<List<MinionStartingStats>> _onConfirm;
		private System.Action _onBack;
		/// <summary>Only used when the copied layout leaves a card without a size (roughly the printing pod's card).</summary>
		private static readonly Vector2 FallbackCardSize = new Vector2(320f, 620f);
		/// <summary>Room left for the HUD bars at the top and bottom of the screen, and at the sides (canvas units).</summary>
		private const float TopMargin = 64f, BottomMargin = 72f, SideMargin = 16f;
		/// <summary>The cards are not shrunk below half size, whatever the screen.</summary>
		private const float MinScale = 0.5f;

		private bool _finished;
		private bool _cleaningUp;
		private string _layoutNote = "?";
		private string _fitNote = "?";
		private List<string> _worldTags;
		private int _worldId = -1;

		internal GameObject ConfirmButtonObject;
		internal GameObject BackButtonObject;

		public int WorldId => _worldId;

		/// <summary>Whether the card prefab is available (the printing pod's screen exists in every loaded game).</summary>
		public static bool TryGetCardPrefab(out CharacterContainer prefab, out string error)
		{
			prefab = null;
			error = null;
			var immigrant = ImmigrantScreen.instance;
			if (immigrant == null)
			{
				error = "no ImmigrantScreen";
				return false;
			}
			prefab = immigrant.containerPrefab;
			if (prefab == null)
			{
				error = "ImmigrantScreen has no card prefab";
				return false;
			}
			return true;
		}

		public static HomeCrewScreen Open(int worldId, string homeName, System.Action<List<MinionStartingStats>> onConfirm, System.Action onBack, out string error)
		{
			Close();
			if (!TryGetCardPrefab(out var prefab, out error))
				return null;
			GameObject parent = GameScreenManager.Instance != null ? GameScreenManager.Instance.ssOverlayCanvas : null;
			if (parent == null)
			{
				error = "no overlay canvas";
				return null;
			}

			GameObject root = null;
			try
			{
				root = PUIElements.CreateUI(parent, "OniTogetherHomeCrew");
				var rootRect = root.GetComponent<RectTransform>();
				rootRect.anchorMin = Vector2.zero;
				rootRect.anchorMax = Vector2.one;
				rootRect.offsetMin = Vector2.zero;
				rootRect.offsetMax = Vector2.zero;
				root.SetActive(false); // Awake (OnPrefabInit) runs once the fields below are set
				var screen = root.AddComponent<HomeCrewScreen>();
				screen._worldId = worldId;
				screen._onConfirm = onConfirm;
				screen._onBack = onBack;
				screen._worldTags = StartingCrewSpawner.WorldTagsOf(worldId);

				var panel = PUIElements.CreateUI(root, "Panel", true, PUIAnchoring.Center, PUIAnchoring.Center);
				var panelRect = panel.GetComponent<RectTransform>();
				panelRect.pivot = new Vector2(0.5f, 0.5f);
				panelRect.anchoredPosition = Vector2.zero;
				var background = panel.AddComponent<Image>();
				background.sprite = PUITuning.Images.BoxBorder;
				background.type = Image.Type.Sliced;
				background.color = PUITuning.Colors.DialogDarkBackground;
				var column = panel.AddComponent<VerticalLayoutGroup>();
				column.padding = new RectOffset(16, 16, 12, 14);
				column.spacing = 8f;
				column.childAlignment = TextAnchor.UpperCenter;
				column.childControlWidth = true;
				column.childControlHeight = true;
				column.childForceExpandWidth = false;
				column.childForceExpandHeight = false;
				var fitter = panel.AddComponent<ContentSizeFitter>();
				fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
				fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;

				Attach(new PLabel("Title") { Text = string.Format(CREW.TITLE, homeName), TextStyle = PUITuning.Fonts.UILightStyle, TextAlignment = TextAnchor.MiddleCenter }
					.SetKleiPinkColor().Build(), panel);
				Attach(new PLabel("Hint") { Text = string.Format(CREW.HINT, homeName), TextStyle = PUITuning.Fonts.TextLightStyle, TextAlignment = TextAnchor.MiddleCenter }
					.Build(), panel);

				// Mods such as DGSM2 expect a child named "Content" on CharacterSelectionController subclasses.
				var contentStub = PUIElements.CreateUI(panel, "Content", false);
				contentStub.AddComponent<LayoutElement>().ignoreLayout = true;

				var cards = PUIElements.CreateUI(panel, "Cards", false);
				screen._layoutNote = CopyCardLayout(ImmigrantScreen.instance.containerParent, cards);

				var buttons = PUIElements.CreateUI(panel, "Buttons", false);
				var row = buttons.AddComponent<HorizontalLayoutGroup>();
				row.spacing = 10f;
				row.childAlignment = TextAnchor.MiddleCenter;
				row.childControlWidth = true;
				row.childControlHeight = true;
				row.childForceExpandWidth = false;
				row.childForceExpandHeight = false;
				screen.BackButtonObject = Attach(new PButton("Back") { Text = CREW.BUTTON_BACK, OnClick = _ => screen.Back() }.SetKleiBlueStyle().Build(), buttons);
				// No OnClick: CharacterSelectionController wires the proceed button (EnableProceedButton -> OnProceed).
				screen.ConfirmButtonObject = Attach(new PButton("Confirm") { Text = CREW.BUTTON_CONFIRM }.SetKleiPinkStyle().Build(), buttons);

				screen.containerPrefab = prefab;
				screen.containerParent = cards;
				screen.proceedButton = screen.ConfirmButtonObject.GetComponent<KButton>();
				ONI_Together.Patches.GamePatches.ImmigrantScreenPatch.EnsureDgsmIntegration();
				Instance = screen;
				root.SetActive(true);
				// Unity logs exceptions thrown in Awake instead of passing them on; a screen without cards is useless.
				if (screen.containers == null || screen.containers.Count == 0)
					throw new System.InvalidOperationException("no duplicant card was created");
				DebugConsole.Log($"[SharedUniverse] Crew cards for w{worldId} ({screen.containers.Count} cards, layout {screen._layoutNote}).");
				return screen;
			}
			catch (System.Exception ex)
			{
				error = ex.GetType().Name + ": " + ex.Message;
				DebugConsole.LogError($"[SharedUniverse] Could not open the crew cards for w{worldId}: {ex}");
				Instance = null;
				if (root != null)
					Object.Destroy(root);
				return null;
			}
		}

		public static void Close()
		{
			var screen = Instance;
			Instance = null;
			if (screen == null)
				return;
			screen._finished = true;
			if (screen.IsActive())
				screen.Deactivate();
			else
				Object.Destroy(screen.gameObject);
		}

		/// <summary>The cards that hold a rolled duplicant, left to right.</summary>
		public List<CharacterContainer> Cards
		{
			get
			{
				var list = new List<CharacterContainer>();
				if (containers != null)
					foreach (var container in containers)
						if (container is CharacterContainer card && card != null)
							list.Add(card);
				return list;
			}
		}

		public override void OnPrefabInit()
		{
			IsStarterMinion = true;
			pause = false; // a modal would pause a single-player game; multiplayer never pauses for it (PauseScreenPatch)
			base.OnPrefabInit(); // KModalScreen: dim background, activateOnSpawn
			InitializeContainers();
		}

		public override void OnSpawn()
		{
			base.OnSpawn();
			// MinionSelectScreen.OnSpawn: the proceed button works at once and the cards cannot be "selected".
			EnableProceedButton();
			foreach (var card in Cards)
			{
				card.DisableSelectButton();
				card.OnReshuffled += EnsureSwimming;
			}
			if (ScreenResize.Instance != null)
				ScreenResize.Instance.OnResize += OnScreenResized;
			StartCoroutine(AfterFirstRoll());
		}

		private void OnScreenResized()
		{
			DebugConsole.Log($"[SharedUniverse] Crew cards after a resize: {FitToScreen()}.");
		}

		/// <summary>
		/// 188 at 1024x576: three 300x600 cards with title and buttons are taller than the screen (ONI's UI keeps its pixel
		/// scale on a small screen), so Back and Confirm were off screen and the top HUD bar covered the cards. The panel is
		/// scaled down to fit between the HUD bars (never below <see cref="MinScale"/>); on 1080p and larger it stays at 1.
		/// </summary>
		private string FitToScreen()
		{
			var panel = transform.Find("Panel") as RectTransform;
			var root = transform as RectTransform;
			if (panel == null || root == null)
				return "no panel";
			panel.localScale = Vector3.one;
			LayoutRebuilder.ForceRebuildLayoutImmediate(panel);
			float height = root.rect.height - TopMargin - BottomMargin;
			float width = root.rect.width - 2f * SideMargin;
			float scale = Mathf.Min(1f, height / Mathf.Max(1f, panel.rect.height), width / Mathf.Max(1f, panel.rect.width));
			scale = Mathf.Max(MinScale, scale);
			panel.localScale = new Vector3(scale, scale, 1f);
			return $"scale {scale:F2} for {panel.rect.width:F0}x{panel.rect.height:F0} in {root.rect.width:F0}x{root.rect.height:F0}";
		}

		/// <summary>CharacterContainer rolls at the end of its first frame; then aquatic homes get the swimming trait, as MinionSelectScreen does for an aquatic start.</summary>
		private IEnumerator AfterFirstRoll()
		{
			for (int frame = 0; frame < 120; frame++)
			{
				bool ready = true;
				foreach (var card in Cards)
					if (card.Stats == null)
						ready = false;
				if (ready)
					break;
				yield return null;
			}
			foreach (var card in Cards)
				EnsureSwimming(card);
			CheckCardLayout();
		}

		/// <summary>
		/// The cards row copies the printing pod's layout without seeing its prefab; if that leaves a card collapsed (no
		/// preferred size), give the cards a fixed size instead. Logged either way, so a runtime check can see what happened.
		/// </summary>
		private void CheckCardLayout()
		{
			var panel = transform.Find("Panel") as RectTransform;
			var row = containerParent != null ? containerParent.GetComponent<RectTransform>() : null;
			if (panel == null || row == null)
				return;
			LayoutRebuilder.ForceRebuildLayoutImmediate(panel);
			bool collapsed = false;
			var sizes = new List<string>();
			foreach (var card in Cards)
			{
				var rect = card.GetComponent<RectTransform>();
				sizes.Add($"{rect.rect.width:F0}x{rect.rect.height:F0}");
				if (rect.rect.width < 50f || rect.rect.height < 50f)
					collapsed = true;
			}
			if (collapsed && containerParent.TryGetComponent(out HorizontalLayoutGroup group))
			{
				group.childControlWidth = false;
				group.childControlHeight = false;
				foreach (var card in Cards)
				{
					var rect = card.GetComponent<RectTransform>();
					if (rect.rect.width < 50f || rect.rect.height < 50f)
						rect.sizeDelta = FallbackCardSize;
				}
				LayoutRebuilder.ForceRebuildLayoutImmediate(panel);
			}
			string room = MakeRoomForCardControls(panel);
			string fit = FitToScreen();
			_fitNote = fit;
			DebugConsole.Log($"[SharedUniverse] Crew cards {string.Join(",", sizes)}{(collapsed ? " (collapsed, now " + FallbackCardSize + ")" : string.Empty)}; panel {panel.rect.width:F0}x{panel.rect.height:F0}; screen {Screen.width}x{Screen.height}; layout {_layoutNote}; {room}; {fit}.");
		}

		/// <summary>
		/// Each card carries its reroll, interest and model controls in a bar above its own rect (188, 2560x1440: the bar
		/// covered the hint line under the title). The printing pod's screen leaves room for it around its card row; here the
		/// cards row gets padding for whatever the cards draw outside their rects, measured on the cards themselves.
		/// </summary>
		private string MakeRoomForCardControls(RectTransform panel)
		{
			if (!containerParent.TryGetComponent(out LayoutGroup group))
				return "no card row layout";
			float above = 0f, below = 0f;
			foreach (var card in Cards)
			{
				var rect = card.GetComponent<RectTransform>();
				Bounds bounds = RectTransformUtility.CalculateRelativeRectTransformBounds(rect);
				above = Mathf.Max(above, bounds.max.y - rect.rect.yMax);
				below = Mathf.Max(below, rect.rect.yMin - bounds.min.y);
			}
			int top = Mathf.Clamp(Mathf.CeilToInt(above), 0, 160);
			int bottom = Mathf.Clamp(Mathf.CeilToInt(below), 0, 160);
			if (top > 0 || bottom > 0)
			{
				var padding = group.padding;
				group.padding = new RectOffset(padding.left, padding.right, padding.top + top + (top > 0 ? 6 : 0), padding.bottom + bottom);
				LayoutRebuilder.ForceRebuildLayoutImmediate(panel);
			}
			return $"controls outside the cards {above:F0} above, {below:F0} below; panel now {panel.rect.width:F0}x{panel.rect.height:F0}";
		}

		private void EnsureSwimming(CharacterContainer card)
		{
			if (card == null || card.Stats == null)
				return;
			if (StartingCrewSpawner.EnsureSwimming(card.Stats, _worldTags))
				card.SetMinion(card.Stats);
		}

		/// <summary>Rerolls card <paramref name="index"/> by pressing its own reroll button.</summary>
		public string Reroll(int index)
		{
			var cards = Cards;
			if (index < 0 || index >= cards.Count)
				return $"no card {index} (cards={cards.Count})";
			var button = cards[index].reshuffleButton;
			string before = cards[index].Stats?.Name ?? "-";
			if (button != null && button.isInteractable && button.gameObject.activeInHierarchy)
				button.SignalClick(KKeyCode.Mouse0);
			else
				cards[index].Reshuffle(is_starter: true);
			return $"card {index}: {before} -> {cards[index].Stats?.Name ?? "-"}";
		}

		/// <summary>
		/// Renames card <paramref name="index"/> the way a player does: the card's pencil button (EditableTitleBar opens
		/// its input field at the end of the frame), then the name typed and Enter (the field's onEndEdit, which goes to
		/// CharacterContainer.OnNameChanged). Done over a few frames; "picker state" shows the new name.
		/// </summary>
		public string Rename(int index, string name)
		{
			var cards = Cards;
			if (index < 0 || index >= cards.Count)
				return $"no card {index} (cards={cards.Count})";
			var title = cards[index].characterNameTitle;
			if (title == null || title.inputField == null || title.editNameButton == null)
				return $"card {index}: no editable name";
			if (string.IsNullOrWhiteSpace(name))
				return "usage: picker rename INDEX NAME";
			StartCoroutine(RenameRoutine(cards[index], title, name.Trim()));
			return $"card {index}: renaming {cards[index].Stats?.Name ?? "-"} to {name.Trim()}";
		}

		private IEnumerator RenameRoutine(CharacterContainer card, EditableTitleBar title, string name)
		{
			if (!title.inputField.gameObject.activeInHierarchy)
			{
				title.editNameButton.SignalClick(KKeyCode.Mouse0);
				for (int frame = 0; frame < 30 && !title.inputField.gameObject.activeInHierarchy; frame++)
					yield return null;
			}
			if (!title.inputField.gameObject.activeInHierarchy)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Crew card rename: the name field of {card.Stats?.Name} did not open.");
				yield break;
			}
			title.inputField.text = name;
			title.inputField.onEndEdit.Invoke(name);
			DebugConsole.Log($"[SharedUniverse] Crew card renamed to {card.Stats?.Name}.");
		}

		public override void OnProceed()
		{
			if (_finished)
				return;
			var crew = new List<MinionStartingStats>();
			foreach (var card in Cards)
				if (card.Stats != null)
					crew.Add(card.Stats);
			if (crew.Count == 0)
			{
				KMonoBehaviour.PlaySound(GlobalAssets.GetSound("Negative"));
				return;
			}
			foreach (var card in Cards)
				card.ForceStopEditingTitle();
			_finished = true;
			var confirm = _onConfirm;
			Deactivate();
			confirm?.Invoke(crew);
		}

		public override void OnPressBack()
		{
			Back();
		}

		public void Back()
		{
			if (_finished)
				return;
			_finished = true;
			var back = _onBack;
			Deactivate();
			back?.Invoke();
		}

		public override void OnDeactivate()
		{
			base.OnDeactivate();
			// Deactivate destroys the object only at the end of the frame; the picker reopens right away.
			if (Instance == this)
				Instance = null;
			if (!_finished)
			{
				// Escape (KModalScreen.OnKeyDown): same as Back. A scene change only cleans up.
				_finished = true;
				if (!_cleaningUp)
					_onBack?.Invoke();
			}
		}

		public override void OnCleanUp()
		{
			if (ScreenResize.Instance != null)
				ScreenResize.Instance.OnResize -= OnScreenResized;
			_cleaningUp = true;
			if (Instance == this)
				Instance = null;
			base.OnCleanUp();
		}

		public static Dictionary<string, object> Snapshot()
		{
			var data = new Dictionary<string, object>();
			var screen = Instance;
			data["open"] = screen != null;
			data["available"] = TryGetCardPrefab(out _, out string error);
			data["error"] = error ?? string.Empty;
			if (screen == null)
				return data;
			data["world"] = screen._worldId;
			var cards = new List<object>();
			foreach (var card in screen.Cards)
			{
				var stats = card.Stats;
				var rect = card.GetComponent<RectTransform>();
				cards.Add(new Dictionary<string, object>
				{
					["name"] = stats?.Name ?? string.Empty,
					["personality"] = stats?.personality?.Id ?? string.Empty,
					["model"] = stats?.personality?.model.ToString() ?? string.Empty,
					["traits"] = stats?.Traits != null ? string.Join(",", stats.Traits.ConvertAll(t => t?.Id ?? "?")) : string.Empty,
					["size"] = rect != null ? $"{rect.rect.width:F0}x{rect.rect.height:F0}" : "?",
				});
			}
			data["cards"] = cards;
			var panel = screen.transform.Find("Panel") as RectTransform;
			data["panel"] = panel != null ? $"{panel.rect.width:F0}x{panel.rect.height:F0}" : "?";
			data["screen"] = $"{Screen.width}x{Screen.height}";
			data["layout"] = screen._layoutNote;
			data["fit"] = screen._fitNote;
			data["confirm"] = HomePickerScreen.ButtonState(screen.ConfirmButtonObject);
			data["back"] = HomePickerScreen.ButtonState(screen.BackButtonObject);
			return data;
		}

		private static GameObject Attach(GameObject child, GameObject parent)
		{
			child.transform.SetParent(parent.transform, false);
			return child;
		}

		/// <summary>
		/// The cards row copies the layout of the printing pod's own card row (ImmigrantScreen.containerParent), so the
		/// card prefab sits the way the game lays it out; a plain horizontal row if that layout is unknown.
		/// </summary>
		/// <returns>What was copied, for the log.</returns>
		private static string CopyCardLayout(GameObject template, GameObject cards)
		{
			var grid = template != null ? template.GetComponent<GridLayoutGroup>() : null;
			if (grid != null)
			{
				var copy = cards.AddComponent<GridLayoutGroup>();
				copy.padding = grid.padding;
				copy.cellSize = grid.cellSize;
				copy.spacing = grid.spacing;
				copy.startCorner = grid.startCorner;
				copy.startAxis = grid.startAxis;
				copy.childAlignment = grid.childAlignment;
				copy.constraint = GridLayoutGroup.Constraint.FixedRowCount;
				copy.constraintCount = 1;
				return $"grid cell={grid.cellSize} spacing={grid.spacing}";
			}
			var row = cards.AddComponent<HorizontalLayoutGroup>();
			var source = template != null ? template.GetComponent<HorizontalOrVerticalLayoutGroup>() : null;
			if (source is HorizontalLayoutGroup)
			{
				row.padding = source.padding;
				row.spacing = source.spacing;
				row.childAlignment = source.childAlignment;
				row.childControlWidth = source.childControlWidth;
				row.childControlHeight = source.childControlHeight;
				row.childForceExpandWidth = false;
				row.childForceExpandHeight = false;
				return $"row spacing={source.spacing} control={source.childControlWidth}/{source.childControlHeight} expand={source.childForceExpandWidth}/{source.childForceExpandHeight}";
			}
			row.spacing = 8f;
			row.childAlignment = TextAnchor.UpperCenter;
			row.childControlWidth = false;
			row.childControlHeight = false;
			row.childForceExpandWidth = false;
			row.childForceExpandHeight = false;
			return "default row (" + (template == null ? "no template" : source != null ? source.GetType().Name : "no layout group") + ")";
		}
	}
}
