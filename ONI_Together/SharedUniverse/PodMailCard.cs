using ONI_Together.DebugTools;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;
using UnityEngine.UI;
using POD_MAIL = ONI_Together.STRINGS.UI.POD_MAIL;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// The pod mail card: DetailsScreen's secondary side screen, the card left of the side screen that a fabricator uses for
	/// its recipe. It holds everything mail needs in one place, top to bottom:
	/// <list type="bullet">
	/// <item>the outbox fill;</item>
	/// <item>one button per destination home, the chosen one highlighted;</item>
	/// <item>auto-send, send now, and why sending is refused;</item>
	/// <item>the shipments in transit;</item>
	/// <item>vanilla's capacity screen and filter screen (with its search box), embedded for the pod.</item>
	/// </list>
	/// The Printing Pod's own side screen keeps one compact row (<see cref="PodMailSideScreen"/>) that opens and closes the
	/// card. Every UI path catches its exceptions and warns once: the game shows an error as a crash screen.
	/// </summary>
	internal sealed class PodMailCard : KScreen
	{
		private const int MaxDestinations = 8;
		private const int MaxShipmentLines = 4;
		private const float CardWidth = 320f;

		private static GameObject _prefab;
		private static PodMailCard _open;
		private static bool _warned;

		private PodMailbox _box;
		private GameObject _filterTarget;
		private bool _built;
		private GameObject _status;
		private GameObject _noDestination;
		private readonly GameObject[] _destinations = new GameObject[MaxDestinations];
		private readonly int[] _destinationWorlds = new int[MaxDestinations];
		private GameObject _autoSend;
		private GameObject _sendNow;
		private GameObject _hint;
		private GameObject _shipments;
		private CapacityControlSideScreen _capacity;
		private TreeFilterableSideScreen _filter;

		/// <summary>True while the card shows <paramref name="box"/>.</summary>
		public static bool IsOpenFor(PodMailbox box)
		{
			var open = _open;
			return box != null && open != null && open._box == box && open.gameObject.activeInHierarchy;
		}

		public static void Open(PodMailbox box)
		{
			try
			{
				var details = DetailsScreen.Instance;
				if (box == null || details == null || IsOpenFor(box))
					return;
				var state = PodMailState.Instance;
				string home = state != null ? state.DescribeHome(box.WorldId) : box.GetProperName();
				var card = details.SetSecondarySideScreen(Prefab(), string.Format(POD_MAIL.CARD_TITLE, home)) as PodMailCard;
				if (card == null)
					return;
				_open = card;
				card.Bind(box);
			}
			catch (System.Exception ex)
			{
				Warn("open", ex);
			}
		}

		/// <summary>Closes the card if it is the secondary screen shown now (another screen may have replaced it).</summary>
		public static void Close()
		{
			try
			{
				var open = _open;
				_open = null;
				if (open == null)
					return;
				open._box = null;
				if (open.gameObject.activeSelf && DetailsScreen.Instance != null)
					DetailsScreen.Instance.ClearSecondarySideScreen();
			}
			catch (System.Exception ex)
			{
				Warn("close", ex);
			}
		}

		public static void RefreshOpen()
		{
			var open = _open;
			if (open != null && open._box != null && open.gameObject.activeInHierarchy)
				open.Refresh();
		}

		/// <summary>
		/// An inactive template: DetailsScreen clones it once and caches the clone, which builds its UI when first bound.
		/// Both live in the game scene, so they are made again after the next load.
		/// </summary>
		private static KScreen Prefab()
		{
			if (_prefab == null)
			{
				_prefab = new GameObject("OniTogether_PodMailCard", typeof(RectTransform));
				_prefab.SetActive(false);
				_prefab.AddComponent<PodMailCard>();
			}
			return _prefab.GetComponent<PodMailCard>();
		}

		private void Bind(PodMailbox box)
		{
			_box = box;
			Build();
			if (_capacity != null)
			{
				_capacity.SetTarget(box.gameObject);
				_capacity.Show();
			}
			if (_filter != null)
			{
				// SetTarget subscribes to the storage; re-enabling the card already rebuilds the rows for the same pod.
				if (_filterTarget != box.gameObject)
				{
					_filterTarget = box.gameObject;
					_filter.SetTarget(box.gameObject);
				}
				_filter.Show();
			}
			Refresh();
		}

		private void Build()
		{
			if (_built)
				return;
			_built = true;
			ConsumeMouseScroll = true;
			SetUpRootLayout();

			var panel = new PPanel("PodMailCardBody")
			{
				Direction = PanelDirection.Vertical,
				Alignment = TextAnchor.UpperLeft,
				Spacing = 4,
				Margin = new RectOffset(8, 8, 6, 2),
				FlexSize = Vector2.right,
			};
			panel.AddChild(Label("Status").AddOnRealize(go => _status = go));

			panel.AddChild(Header("DestinationHeader", POD_MAIL.SECTION_DESTINATION));
			panel.AddChild(Label("NoDestination").AddOnRealize(go => _noDestination = go));
			for (int i = 0; i < MaxDestinations; i++)
			{
				int index = i;
				_destinationWorlds[i] = PodMailRules.NoDestination;
				var button = new PButton("Destination" + i)
				{
					Text = " ",
					ToolTip = POD_MAIL.DESTINATION_PICK_TOOLTIP,
					TextAlignment = TextAnchor.MiddleLeft,
					Margin = new RectOffset(8, 8, 4, 4),
					FlexSize = Vector2.right,
					OnClick = _ => OnDestination(index),
				};
				button.SetKleiBlueStyle();
				panel.AddChild(button.AddOnRealize(go => _destinations[index] = go));
			}

			panel.AddChild(Header("SendHeader", POD_MAIL.SECTION_SEND));
			var actions = new PPanel("Actions")
			{
				Direction = PanelDirection.Horizontal,
				Alignment = TextAnchor.MiddleCenter,
				Spacing = 6,
				FlexSize = Vector2.right,
			};
			var auto = new PButton("AutoSend")
			{
				Text = " ",
				ToolTip = POD_MAIL.AUTO_TOOLTIP,
				Margin = new RectOffset(6, 6, 5, 5),
				FlexSize = Vector2.right,
				OnClick = _ => OnAutoSend(),
			};
			auto.SetKleiBlueStyle();
			actions.AddChild(auto.AddOnRealize(go => _autoSend = go));
			var send = new PButton("SendNow")
			{
				Text = POD_MAIL.SEND_NOW,
				ToolTip = POD_MAIL.SEND_NOW_TOOLTIP,
				Margin = new RectOffset(6, 6, 5, 5),
				FlexSize = Vector2.right,
				OnClick = _ => OnSendNow(),
			};
			send.SetKleiPinkStyle();
			actions.AddChild(send.AddOnRealize(go => _sendNow = go));
			panel.AddChild(actions);
			panel.AddChild(Label("Hint").AddOnRealize(go => _hint = go));

			panel.AddChild(Header("TransitHeader", POD_MAIL.SECTION_TRANSIT));
			panel.AddChild(Label("Shipments").AddOnRealize(go => _shipments = go));
			panel.AddChild(Header("CapacityHeader", POD_MAIL.SECTION_CAPACITY));
			panel.AddTo(gameObject, 0);

			// Vanilla's own screens, so the slider, the number field, the categories and the search box behave (and sync)
			// exactly as on a storage locker. The pod's main column no longer shows them (PodMailPatches).
			var capacityPrefab = FindSideScreenPrefab<CapacityControlSideScreen>();
			if (capacityPrefab != null)
				_capacity = Util.KInstantiateUI<CapacityControlSideScreen>(capacityPrefab.gameObject, gameObject);
			var filterHeader = new PPanel("FilterHeaderRow")
			{
				Direction = PanelDirection.Vertical,
				Alignment = TextAnchor.UpperLeft,
				Margin = new RectOffset(8, 8, 4, 0),
				FlexSize = Vector2.right,
			};
			filterHeader.AddChild(Header("FilterHeader", POD_MAIL.SECTION_FILTER));
			filterHeader.AddTo(gameObject);
			var filterPrefab = FindSideScreenPrefab<TreeFilterableSideScreen>();
			if (filterPrefab != null)
				_filter = Util.KInstantiateUI<TreeFilterableSideScreen>(filterPrefab.gameObject, gameObject);
			if (capacityPrefab == null || filterPrefab == null)
				DebugConsole.LogWarning($"[PodMail] Card without vanilla screens: capacity={capacityPrefab != null}, filter={filterPrefab != null}");
		}

		/// <summary>
		/// Stacks the card's parts at full width. Sizes itself only along the axes the secondary screen's container leaves
		/// free, so it neither fights that container's layout group nor collapses to nothing without one.
		/// </summary>
		private void SetUpRootLayout()
		{
			var layout = gameObject.AddComponent<VerticalLayoutGroup>();
			layout.childControlWidth = true;
			layout.childControlHeight = true;
			layout.childForceExpandWidth = true;
			layout.childForceExpandHeight = false;
			layout.spacing = 2f;
			layout.padding = new RectOffset(0, 0, 0, 6);
			var element = gameObject.AddComponent<LayoutElement>();
			element.minWidth = CardWidth;
			element.preferredWidth = CardWidth;
			var parentGroup = transform.parent != null ? transform.parent.GetComponent<HorizontalOrVerticalLayoutGroup>() : null;
			bool sizedWidth = parentGroup != null && parentGroup.childControlWidth;
			bool sizedHeight = parentGroup != null && parentGroup.childControlHeight;
			if (!sizedWidth || !sizedHeight)
			{
				var fitter = gameObject.AddComponent<ContentSizeFitter>();
				fitter.horizontalFit = sizedWidth ? ContentSizeFitter.FitMode.Unconstrained : ContentSizeFitter.FitMode.PreferredSize;
				fitter.verticalFit = sizedHeight ? ContentSizeFitter.FitMode.Unconstrained : ContentSizeFitter.FitMode.PreferredSize;
			}
		}

		private static T FindSideScreenPrefab<T>() where T : SideScreenContent
		{
			var details = DetailsScreen.Instance;
			if (details == null)
				return null;
			for (int i = 0; i < details.SideScreensCount; i++)
			{
				var reference = details.GetSideScreen(i);
				if (reference != null && reference.screenPrefab is T prefab)
					return prefab;
			}
			return null;
		}

		private static PLabel Label(string name)
		{
			return new PLabel(name)
			{
				Text = " ",
				TextStyle = PUITuning.Fonts.TextDarkStyle,
				TextAlignment = TextAnchor.UpperLeft,
				FlexSize = Vector2.right,
			};
		}

		private static PLabel Header(string name, string text)
		{
			return new PLabel(name)
			{
				Text = text,
				TextStyle = PUITuning.Fonts.TextDarkStyle.DeriveStyle(style: TMPro.FontStyles.Bold),
				TextAlignment = TextAnchor.MiddleLeft,
				Margin = new RectOffset(0, 0, 4, 0),
				FlexSize = Vector2.right,
			};
		}

		private void OnDestination(int index)
		{
			try
			{
				if (_box == null || index < 0 || index >= MaxDestinations || _destinationWorlds[index] < 0)
					return;
				PodMailActions.SetDestination(_box, _destinationWorlds[index]);
				Refresh();
			}
			catch (System.Exception ex)
			{
				Warn("destination", ex);
			}
		}

		private void OnAutoSend()
		{
			try
			{
				if (_box == null)
					return;
				PodMailActions.SetAutoSend(_box, !_box.AutoSend);
				Refresh();
			}
			catch (System.Exception ex)
			{
				Warn("auto-send", ex);
			}
		}

		private void OnSendNow()
		{
			try
			{
				if (_box == null)
					return;
				PodMailActions.SendNow(_box);
				Refresh();
			}
			catch (System.Exception ex)
			{
				Warn("send", ex);
			}
		}

		private void Refresh()
		{
			try
			{
				var box = _box;
				var state = PodMailState.Instance;
				if (!_built || box == null || state == null)
					return;
				var details = DetailsScreen.Instance;
				if (!box.IsActive || (details != null && details.target != box.gameObject))
				{
					Close();
					return;
				}

				box.RefreshUnitMode();
				var refusal = state.CheckSend(box);
				SetText(_status, string.Format(POD_MAIL.STATUS, box.FormatAmount(box.AmountStored), box.FormatAmount(box.UserMaxCapacity)));

				var worlds = state.DestinationsFor(box.WorldId);
				int count = worlds != null ? worlds.Count : 0;
				SetVisible(_noDestination, count == 0);
				if (count == 0)
					SetText(_noDestination, POD_MAIL.NO_DESTINATIONS);
				for (int i = 0; i < MaxDestinations; i++)
				{
					bool used = i < count;
					_destinationWorlds[i] = used ? worlds[i] : PodMailRules.NoDestination;
					var go = _destinations[i];
					SetVisible(go, used);
					if (!used)
						continue;
					bool chosen = worlds[i] == box.Destination;
					string home = state.DescribeHome(worlds[i]);
					SetText(go, chosen ? string.Format(POD_MAIL.DESTINATION_CURRENT, home) : home);
					SetChosenStyle(go, chosen);
				}

				SetText(_autoSend, box.AutoSend ? POD_MAIL.AUTO_ON : POD_MAIL.AUTO_OFF);
				if (_sendNow != null)
					PButton.SetButtonEnabled(_sendNow, refusal == PodMailRefusal.None);
				SetText(_hint, PodMailSideScreen.RefusalText(refusal));
				string ships = PodMailSideScreen.ShipmentText(state, box.WorldId, true, MaxShipmentLines);
				SetText(_shipments, string.IsNullOrEmpty(ships) ? POD_MAIL.NO_SHIPMENTS.ToString() : ships);
			}
			catch (System.Exception ex)
			{
				Warn("refresh", ex);
			}
		}

		private static void SetChosenStyle(GameObject go, bool chosen)
		{
			var image = go != null && go.TryGetComponent<KButton>(out var button) ? button.bgImage : null;
			if (image == null)
				return;
			var style = chosen ? PUITuning.Colors.ButtonPinkStyle : PUITuning.Colors.ButtonBlueStyle;
			if (image.colorStyleSetting == style)
				return;
			image.colorStyleSetting = style;
			image.ApplyColorStyleSetting();
		}

		private static void SetVisible(GameObject go, bool visible)
		{
			if (go != null && go.activeSelf != visible)
				go.SetActive(visible);
		}

		private static void SetText(GameObject go, string text)
		{
			if (go == null)
				return;
			var label = go.GetComponentInChildren<LocText>();
			if (label != null && label.text != text)
				label.SetText(text);
		}

		private static void Warn(string what, System.Exception ex)
		{
			if (_warned)
				return;
			_warned = true;
			DebugConsole.LogWarning($"[PodMail] Card {what} failed (shown once): {ex.Message}");
		}
	}
}
