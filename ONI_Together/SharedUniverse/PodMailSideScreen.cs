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
				Spacing = 6,
				Margin = new RectOffset(10, 10, 8, 8),
				FlexSize = Vector2.right,
			};
			panel.AddChild(new PLabel("Status") { Text = " ", TextStyle = PUITuning.Fonts.TextDarkStyle, TextAlignment = TextAnchor.UpperLeft, FlexSize = Vector2.right }
				.AddOnRealize(go => _status = go));
			var destination = new PButton("Destination") { Text = " ", ToolTip = POD_MAIL.DESTINATION_TOOLTIP, FlexSize = Vector2.right, OnClick = _ => OnDestination() };
			destination.SetKleiBlueStyle();
			panel.AddChild(destination.AddOnRealize(go => _destination = go));
			var auto = new PButton("AutoSend") { Text = " ", ToolTip = POD_MAIL.AUTO_TOOLTIP, FlexSize = Vector2.right, OnClick = _ => OnAutoSend() };
			auto.SetKleiBlueStyle();
			panel.AddChild(auto.AddOnRealize(go => _autoSend = go));
			var send = new PButton("SendNow") { Text = POD_MAIL.SEND_NOW, ToolTip = POD_MAIL.SEND_NOW_TOOLTIP, FlexSize = Vector2.right, OnClick = _ => OnSendNow() };
			send.SetKleiPinkStyle();
			panel.AddChild(send.AddOnRealize(go => _sendNow = go));
			panel.AddChild(new PLabel("Shipments") { Text = " ", TextStyle = PUITuning.Fonts.TextDarkStyle, TextAlignment = TextAnchor.UpperLeft, FlexSize = Vector2.right }
				.AddOnRealize(go => _shipments = go));
			panel.AddTo(gameObject, 0);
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
				var refusal = state.CheckSend(box);
				SetText(_status, string.Format(POD_MAIL.STATUS, GameUtil.GetFormattedMass(box.AmountStored), GameUtil.GetFormattedMass(box.UserMaxCapacity))
					+ "\n" + RefusalText(refusal));
				SetText(_destination, box.Destination >= 0
					? string.Format(POD_MAIL.DESTINATION, state.DescribeHome(box.Destination))
					: POD_MAIL.DESTINATION_NONE.ToString());
				SetText(_autoSend, box.AutoSend ? POD_MAIL.AUTO_ON : POD_MAIL.AUTO_OFF);
				if (_sendNow != null)
					PButton.SetButtonEnabled(_sendNow, refusal == PodMailRefusal.None);
				SetText(_shipments, ShipmentText(state, box.WorldId));
			}
			catch (System.Exception ex)
			{
				Warn("refresh", ex);
			}
		}

		private static string ShipmentText(PodMailState state, int world)
		{
			var lines = new List<string>();
			foreach (var s in state.ShipmentViews().Where(s => s.From == world || s.To == world).OrderBy(s => s.ArriveAt))
			{
				string when = GameUtil.GetFormattedCycles(PodMailRules.Remaining(s.ArriveAt, state.Now));
				string what = GameUtil.GetFormattedMass(s.Mass);
				lines.Add(s.From == world
					? string.Format(POD_MAIL.SHIPMENT_TO, state.DescribeHome(s.To), what, when)
					: string.Format(POD_MAIL.SHIPMENT_FROM, state.DescribeHome(s.From), what, when));
			}
			return lines.Count == 0 ? POD_MAIL.NO_SHIPMENTS.ToString() : string.Join("\n", lines.Take(8));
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
