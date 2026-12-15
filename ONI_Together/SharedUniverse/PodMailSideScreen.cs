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
	/// The pod mail row in the Printing Pod's side screen (PLib): the outbox fill and destination on one line, a button that
	/// opens or closes the mail card (<see cref="PodMailCard"/>, the separate card on the left), and a one-line summary
	/// of the mail in transit. Everything else lives on the card, so the pod's own screen stays short. Shown only for an
	/// active mailbox; the card reopens by itself when a pod whose card was left open is selected again. Every UI path
	/// catches its exceptions and warns once (the game shows an error as a crash screen).
	/// </summary>
	internal sealed class PodMailSideScreen : SideScreenContent
	{
		private static PodMailSideScreen _live;
		private static bool _warned;

		private PodMailbox _target;
		private bool _built;
		private GameObject _status;
		private GameObject _toggleCard;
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

		/// <summary>Below the pod's own screen: the first screen of a tab names the tab.</summary>
		public override int GetSideScreenSortOrder() => -5;

		public override void SetTarget(GameObject target)
		{
			try
			{
				base.SetTarget(target);
				_target = target != null ? target.GetComponent<PodMailbox>() : null;
				_live = this;
				Build();
				if (_target != null && _target.IsUiExpanded)
					PodMailCard.Open(_target);
				Refresh();
			}
			catch (System.Exception ex)
			{
				Warn("target", ex);
			}
		}

		public override void ClearTarget()
		{
			PodMailCard.Close();
			_target = null;
			if (_live == this)
				_live = null;
			base.ClearTarget();
		}

		/// <summary>DetailsScreen hides this screen when another object is selected or the panel closes.</summary>
		public override void OnCmpDisable()
		{
			try
			{
				PodMailCard.Close();
			}
			catch (System.Exception ex)
			{
				Warn("disable", ex);
			}
			base.OnCmpDisable();
		}

		/// <summary>Redraws the open row and card (PodMailState calls it twice a second, and when a host snapshot arrives).</summary>
		public static void RefreshOpen()
		{
			if (ONI_Together.Misc.Utils.IsAnyTextInputFocused())
				return;
			var live = _live;
			if (live != null && live._target != null && live.gameObject.activeInHierarchy)
				live.Refresh();
			PodMailCard.RefreshOpen();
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
			var row = new PPanel("Row")
			{
				Direction = PanelDirection.Horizontal,
				Alignment = TextAnchor.MiddleLeft,
				Spacing = 6,
				FlexSize = Vector2.right,
			};
			row.AddChild(new PLabel("Status")
			{
				Text = " ",
				TextStyle = PUITuning.Fonts.TextDarkStyle,
				TextAlignment = TextAnchor.MiddleLeft,
				FlexSize = Vector2.right,
			}.AddOnRealize(go => _status = go));
			var toggle = new PButton("ToggleCard")
			{
				Text = POD_MAIL.OPEN_CARD,
				ToolTip = POD_MAIL.OPEN_CARD_TOOLTIP,
				Margin = new RectOffset(10, 10, 5, 5),
				OnClick = _ => OnToggleCard(),
			};
			toggle.SetKleiPinkStyle();
			row.AddChild(toggle.AddOnRealize(go => _toggleCard = go));
			panel.AddChild(row);
			panel.AddChild(new PLabel("Shipments")
			{
				Text = " ",
				TextStyle = PUITuning.Fonts.TextDarkStyle,
				TextAlignment = TextAnchor.UpperLeft,
				FlexSize = Vector2.right,
			}.AddOnRealize(go => _shipments = go));
			panel.AddTo(gameObject, 0);
		}

		private void OnToggleCard()
		{
			try
			{
				var box = _target;
				if (box == null)
					return;
				if (PodMailCard.IsOpenFor(box))
				{
					box.IsUiExpanded = false;
					PodMailCard.Close();
				}
				else
				{
					box.IsUiExpanded = true;
					PodMailCard.Open(box);
				}
				Refresh();
			}
			catch (System.Exception ex)
			{
				Warn("toggle", ex);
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
				string fill = string.Format(POD_MAIL.STATUS, box.FormatAmount(box.AmountStored), box.FormatAmount(box.UserMaxCapacity));
				string where = box.Destination >= 0
					? string.Format(POD_MAIL.DESTINATION, state.DescribeHome(box.Destination))
					: POD_MAIL.DESTINATION_NONE.ToString();
				SetText(_status, fill + "\n" + where);
				SetText(_toggleCard, PodMailCard.IsOpenFor(box) ? POD_MAIL.CLOSE_CARD : POD_MAIL.OPEN_CARD);

				string shipText = ShipmentText(state, box.WorldId, false, 0);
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

		/// <summary>Mail to and from <paramref name="world"/>: one summary line, or up to <paramref name="maxVisible"/> lines.</summary>
		internal static string ShipmentText(PodMailState state, int world, bool detailed, int maxVisible)
		{
			var matching = state.ShipmentViews()
				.Where(s => s.From == world || s.To == world)
				.OrderBy(s => s.ArriveAt)
				.ToList();
			if (matching.Count == 0)
				return string.Empty;

			if (!detailed || maxVisible <= 0)
			{
				var next = matching[0];
				string when = GameUtil.GetFormattedCycles(PodMailRules.Remaining(next.ArriveAt, state.Now));
				return string.Format(POD_MAIL.SHIPMENTS_SUMMARY, matching.Count, when);
			}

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
