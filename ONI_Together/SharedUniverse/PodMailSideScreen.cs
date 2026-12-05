using System.Collections.Generic;
using System.Linq;
using ONI_Together.DebugTools;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;
using POD_MAIL = ONI_Together.STRINGS.UI.POD_MAIL;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// The pod's mail side screen (PLib): outbox fill, destination (cycles through the other claimed homes), auto-send,
	/// send now, and the shipments to and from this pod. Shown only for an active mailbox. The outbox's filter, capacity and
	/// priority use vanilla's storage-locker screens. Built on first use, refreshed twice a second while visible; every UI
	/// path catches its exceptions and warns once (the game shows an error as a crash screen).
	/// </summary>
	internal sealed class PodMailSideScreen : SideScreenContent
	{
		private static PodMailSideScreen _live;
		private static bool _warned;

		private PodMailbox _target;
		private bool _built;
		private GameObject _status;
		private GameObject _toggleExpand;
		private GameObject _expandedBody;
		private GameObject _hint;
		private GameObject _destination;
		private GameObject _autoSend;
		private GameObject _sendNow;
		private GameObject _shipments;

		public override bool IsValidForTarget(GameObject target)
		{
			try
			{
				var box = target != null ? target.GetComponent<PodMailbox>() : null;
				return box != null && box.IsActive;
			}
			catch (System.Exception ex)
			{
				Warn("valid", ex);
				return false;
			}
		}

		public override string GetTitle() => POD_MAIL.TITLE;

		public override int GetSideScreenSortOrder() => 0;

		public override void SetTarget(GameObject target)
		{
			try
			{
				base.SetTarget(target);
				_target = target != null ? target.GetComponent<PodMailbox>() : null;
				_live = this;
				Build();
				Refresh();
			}
			catch (System.Exception ex)
			{
				Warn("target", ex);
			}
		}

		public override void ClearTarget()
		{
			_target = null;
			if (_live == this)
				_live = null;
			base.ClearTarget();
		}

		/// <summary>Redraws the open screen (PodMailState calls it twice a second, and when a host snapshot arrives).</summary>
		public static void RefreshOpen()
		{
			if (ONI_Together.Misc.Utils.IsAnyTextInputFocused())
				return;
			var live = _live;
			if (live != null && live._target != null && live.gameObject.activeInHierarchy)
				live.Refresh();
		}

		private void Build()
		{
			if (_built)
				return;
			_built = true;
			var panel = new PPanel("OniTogether_PodMail")
			{
				Direction = PanelDirection.Vertical,
				Alignment = TextAnchor.UpperLeft,
				Spacing = 4,
				Margin = new RectOffset(8, 8, 6, 6),
				FlexSize = Vector2.right,
			};

			// Compact header row (always visible): status summary + expand/collapse toggle.
			var headerRow = new PPanel("HeaderRow")
			{
				Direction = PanelDirection.Horizontal,
				Alignment = TextAnchor.MiddleLeft,
				Spacing = 6,
				FlexSize = Vector2.right,
			};
			headerRow.AddChild(new PLabel("Status")
			{
				Text = " ",
				TextStyle = PUITuning.Fonts.TextDarkStyle,
				TextAlignment = TextAnchor.MiddleLeft,
				FlexSize = Vector2.right,
			}.AddOnRealize(go => _status = go));
			var toggleBtn = new PButton("ToggleExpand")
			{
				Text = POD_MAIL.EXPAND,
				ToolTip = POD_MAIL.EXPAND_TOOLTIP,
				Margin = new RectOffset(8, 8, 3, 3),
				OnClick = _ => OnToggleExpand(),
			};
			toggleBtn.SetKleiBlueStyle();
			headerRow.AddChild(toggleBtn.AddOnRealize(go => _toggleExpand = go));
			panel.AddChild(headerRow);

			// Expanded controls body (hidden while collapsed so Printing Pod stays short).
			var body = new PPanel("ExpandedBody")
			{
				Direction = PanelDirection.Vertical,
				Alignment = TextAnchor.UpperLeft,
				Spacing = 4,
				FlexSize = Vector2.right,
			};
			var destination = new PButton("Destination")
			{
				Text = " ",
				ToolTip = POD_MAIL.DESTINATION_TOOLTIP,
				Margin = new RectOffset(8, 8, 4, 4),
				FlexSize = Vector2.right,
				OnClick = _ => OnDestination(),
			};
			destination.SetKleiBlueStyle();
			body.AddChild(destination.AddOnRealize(go => _destination = go));

			// 2-column horizontal row for Auto-Send + Send Now to save vertical height.
			var actionRow = new PPanel("ActionRow")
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
				Margin = new RectOffset(6, 6, 4, 4),
				FlexSize = Vector2.right,
				OnClick = _ => OnAutoSend(),
			};
			auto.SetKleiBlueStyle();
			actionRow.AddChild(auto.AddOnRealize(go => _autoSend = go));

			var send = new PButton("SendNow")
			{
				Text = POD_MAIL.SEND_NOW,
				ToolTip = POD_MAIL.SEND_NOW_TOOLTIP,
				Margin = new RectOffset(6, 6, 4, 4),
				FlexSize = Vector2.right,
				OnClick = _ => OnSendNow(),
			};
			send.SetKleiPinkStyle();
			actionRow.AddChild(send.AddOnRealize(go => _sendNow = go));
			body.AddChild(actionRow);

			body.AddChild(new PLabel("Hint")
			{
				Text = " ",
				TextStyle = PUITuning.Fonts.TextDarkStyle,
				TextAlignment = TextAnchor.UpperLeft,
				FlexSize = Vector2.right,
			}.AddOnRealize(go => _hint = go));

			panel.AddChild(body.AddOnRealize(go => _expandedBody = go));

			panel.AddChild(new PLabel("Shipments")
			{
				Text = " ",
				TextStyle = PUITuning.Fonts.TextDarkStyle,
				TextAlignment = TextAnchor.UpperLeft,
				FlexSize = Vector2.right,
			}.AddOnRealize(go => _shipments = go));
			panel.AddTo(gameObject, 0);
		}

		private void OnToggleExpand()
		{
			try
			{
				if (_target == null)
					return;
				_target.IsUiExpanded = !_target.IsUiExpanded;
				Refresh();
				if (DetailsScreen.Instance != null)
					DetailsScreen.Instance.Refresh(_target.gameObject);
			}
			catch (System.Exception ex)
			{
				Warn("toggle", ex);
			}
		}

		private void OnDestination()
		{
			try
			{
				var state = PodMailState.Instance;
				if (_target == null || state == null)
					return;
				int next = PodMailRules.NextDestination(_target.Destination, state.DestinationsFor(_target.WorldId));
				PodMailActions.SetDestination(_target, next);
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
				if (_target == null)
					return;
				PodMailActions.SetAutoSend(_target, !_target.AutoSend);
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
				if (_target == null)
					return;
				PodMailActions.SendNow(_target);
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
				var box = _target;
				var state = PodMailState.Instance;
				if (box == null || state == null || !_built)
					return;

				box.RefreshUnitMode();
				var refusal = state.CheckSend(box);
				bool expanded = box.IsUiExpanded;

				SetText(_status, string.Format(POD_MAIL.STATUS, box.FormatAmount(box.AmountStored), box.FormatAmount(box.UserMaxCapacity)));
				SetText(_toggleExpand, expanded ? POD_MAIL.COLLAPSE : POD_MAIL.EXPAND);

				if (_expandedBody != null && _expandedBody.activeSelf != expanded)
					_expandedBody.SetActive(expanded);

				if (expanded)
				{
					SetText(_destination, box.Destination >= 0
						? string.Format(POD_MAIL.DESTINATION, state.DescribeHome(box.Destination))
						: POD_MAIL.DESTINATION_NONE.ToString());
					SetText(_autoSend, box.AutoSend ? POD_MAIL.AUTO_ON : POD_MAIL.AUTO_OFF);
					if (_sendNow != null)
						PButton.SetButtonEnabled(_sendNow, refusal == PodMailRefusal.None);

					if (_hint != null)
					{
						bool showHint = refusal != PodMailRefusal.None;
						if (_hint.activeSelf != showHint)
							_hint.SetActive(showHint);
						if (showHint)
							SetText(_hint, RefusalText(refusal));
					}
				}

				string shipText = ShipmentText(state, box.WorldId, expanded);
				if (_shipments != null)
				{
					bool showShips = !string.IsNullOrEmpty(shipText);
					if (_shipments.activeSelf != showShips)
						_shipments.SetActive(showShips);
					if (showShips)
						SetText(_shipments, shipText);
				}
			}
			catch (System.Exception ex)
			{
				Warn("refresh", ex);
			}
		}

		private static string ShipmentText(PodMailState state, int world, bool expanded)
		{
			var matching = state.ShipmentViews()
				.Where(s => s.From == world || s.To == world)
				.OrderBy(s => s.ArriveAt)
				.ToList();
			if (matching.Count == 0)
				return string.Empty;

			if (!expanded)
			{
				var next = matching[0];
				string when = GameUtil.GetFormattedCycles(PodMailRules.Remaining(next.ArriveAt, state.Now));
				return string.Format(POD_MAIL.SHIPMENTS_SUMMARY, matching.Count, when);
			}

			const int maxVisible = 3;
			var lines = new List<string>(System.Math.Min(matching.Count, maxVisible) + 1);
			for (int i = 0; i < matching.Count && i < maxVisible; i++)
			{
				var s = matching[i];
				string when = GameUtil.GetFormattedCycles(PodMailRules.Remaining(s.ArriveAt, state.Now));
				string what = GameUtil.GetFormattedMass(s.Mass);
				lines.Add(s.From == world
					? string.Format(POD_MAIL.SHIPMENT_TO, state.DescribeHome(s.To), what, when)
					: string.Format(POD_MAIL.SHIPMENT_FROM, state.DescribeHome(s.From), what, when));
			}
			if (matching.Count > maxVisible)
				lines.Add(string.Format(POD_MAIL.SHIPMENTS_MORE, matching.Count - maxVisible));
			return string.Join("\n", lines);
		}

		public static string RefusalText(PodMailRefusal refusal)
		{
			switch (refusal)
			{
				case PodMailRefusal.None: return POD_MAIL.READY;
				case PodMailRefusal.NoDestination: return POD_MAIL.REFUSED_NO_DESTINATION;
				case PodMailRefusal.BadDestination: return POD_MAIL.REFUSED_BAD_DESTINATION;
				case PodMailRefusal.Empty: return POD_MAIL.REFUSED_EMPTY;
				case PodMailRefusal.NotClaimed: return POD_MAIL.REFUSED_NOT_CLAIMED;
				default: return POD_MAIL.REFUSED_DISABLED;
			}
		}

		private static void SetText(GameObject go, string text)
		{
			if (go == null)
				return;
			var label = go.GetComponentInChildren<LocText>();
			if (label != null)
				label.SetText(text);
		}

		private static void Warn(string what, System.Exception ex)
		{
			if (_warned)
				return;
			_warned = true;
			DebugConsole.LogWarning($"[PodMail] Side screen {what} failed (shown once): {ex.Message}");
		}
	}
}
