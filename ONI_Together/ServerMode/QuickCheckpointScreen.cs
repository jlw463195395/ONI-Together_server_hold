using System.Collections.Generic;
using System.Globalization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using PeterHan.PLib.UI;
using Shared.ServerMode;
using UnityEngine;
using SM = ONI_Together.STRINGS.UI.SERVER_MODE;

namespace ONI_Together.ServerMode
{
	/// <summary>
	/// Host-only Quick SL checkpoint manager dialog (Pause menu or Ctrl+F9):
	/// cycle auto-checkpoint cadence, take an instant manual checkpoint, or pick any saved
	/// checkpoint with an inline confirmation step before rolling everyone back.
	/// </summary>
	internal static class QuickCheckpointScreen
	{
		private const float DialogSortKey = 120f;

		private static GameObject _dialog;
		private static PDialog _spec;
		private static QuickCheckpointMeta _pendingConfirm;
		private static string _statusNote;

		public static bool IsOpen => _dialog != null;

		public static void Toggle()
		{
			if (IsOpen) Close("toggle");
			else Open();
		}

		public static void Open()
		{
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			try
			{
				_pendingConfirm = null;
				_statusNote = null;
				Build();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Opening QuickCheckpointScreen failed: {ex}");
			}
		}

		public static void Close(string why)
		{
			_pendingConfirm = null;
			_statusNote = null;
			DestroyDialog();
			DebugConsole.Log($"[QuickSL] Checkpoint dialog closed ({why}).");
		}

		private static void Build()
		{
			DestroyDialog();

			var dialog = new PDialog("OniTogetherQuickSL")
			{
				Title = SM.QUICK_SL_DIALOG_TITLE,
				SortKey = DialogSortKey,
				DialogClosed = _ =>
				{
					_spec = null;
					_dialog = null;
					_pendingConfirm = null;
					_statusNote = null;
				},
			};

			var body = dialog.Body;
			body.Direction = PanelDirection.Vertical;
			body.Alignment = TextAnchor.UpperLeft;
			body.Spacing = 8;

			body.AddChild(new PLabel("Intro")
			{
				Text = SM.QUICK_SL_DIALOG_INTRO,
				TextStyle = PUITuning.Fonts.TextLightStyle,
				TextAlignment = TextAnchor.MiddleLeft,
			});

			// Top controls: Auto-save cadence cycle + Save Now + Load Latest
			var topBar = new PPanel("TopBar")
			{
				Direction = PanelDirection.Horizontal,
				Alignment = TextAnchor.MiddleLeft,
				Spacing = 8,
				FlexSize = new Vector2(1f, 0f),
			};
			topBar.AddChild(MakeButton("IntervalBtn",
				string.Format(SM.QUICK_SL_INTERVAL_BUTTON, QuickCheckpointService.IntervalLabel(QuickCheckpointService.CurrentInterval)),
				pink: false, enabled: true, onClick: () =>
				{
					QuickCheckpointService.CurrentInterval = QuickCheckpointRules.NextInterval(QuickCheckpointService.CurrentInterval);
					_pendingConfirm = null;
					Build();
				}));
			topBar.AddChild(MakeButton("SaveNowBtn", SM.QUICK_SL_SAVE_NOW_BUTTON, pink: false, enabled: !QuickCheckpointService.IsReloading, onClick: () =>
			{
				var saved = QuickCheckpointService.SaveCheckpoint(QuickCheckpointKind.Manual);
				_pendingConfirm = null;
				_statusNote = saved != null
					? string.Format(SM.QUICK_SL_SAVED_MANUAL, saved.Cycle, saved.CyclePercent)
					: SM.QUICK_SL_SAVE_FAILED;
				Build();
			}));
			body.AddChild(topBar);

			var checkpoints = QuickCheckpointService.ListCheckpoints();
			if (checkpoints.Count > 0)
			{
				var latest = checkpoints[0];
				body.AddChild(MakeButton("LoadLatestBtn",
					string.Format(SM.QUICK_SL_LOAD_LATEST_BUTTON, QuickCheckpointService.FormatLabel(latest)),
					pink: true, enabled: !QuickCheckpointService.IsReloading, onClick: () =>
					{
						_pendingConfirm = latest;
						_statusNote = null;
						Build();
					}, flexible: true));
			}

			// Inline confirmation box before executing rollback
			if (_pendingConfirm != null)
			{
				var confirmPanel = new PPanel("ConfirmPanel")
				{
					Direction = PanelDirection.Vertical,
					Alignment = TextAnchor.UpperLeft,
					Spacing = 6,
					Margin = new RectOffset(8, 8, 6, 6),
					BackColor = new Color(0.28f, 0.14f, 0.14f, 0.9f),
					FlexSize = new Vector2(1f, 0f),
				};
				confirmPanel.AddChild(new PLabel("ConfirmText")
				{
					Text = string.Format(SM.QUICK_SL_CONFIRM_TEXT, QuickCheckpointService.FormatLabel(_pendingConfirm)),
					TextStyle = PUITuning.Fonts.UILightStyle,
					TextAlignment = TextAnchor.MiddleLeft,
				});
				var confirmButtons = new PPanel("ConfirmButtons")
				{
					Direction = PanelDirection.Horizontal,
					Alignment = TextAnchor.MiddleCenter,
					Spacing = 10,
					FlexSize = new Vector2(1f, 0f),
				};
				var target = _pendingConfirm;
				confirmButtons.AddChild(MakeButton("ConfirmYes", SM.QUICK_SL_CONFIRM_YES, pink: true, enabled: true, onClick: () =>
				{
					if (!QuickCheckpointService.ReloadCheckpoint(target.FullPath, out string err))
					{
						_pendingConfirm = null;
						_statusNote = string.Format(SM.QUICK_SL_RELOAD_FAILED, err);
						Build();
					}
				}));
				confirmButtons.AddChild(MakeButton("ConfirmNo", SM.QUICK_SL_CONFIRM_NO, pink: false, enabled: true, onClick: () =>
				{
					_pendingConfirm = null;
					Build();
				}));
				confirmPanel.AddChild(confirmButtons);
				body.AddChild(confirmPanel);
			}

			if (!string.IsNullOrEmpty(_statusNote))
			{
				body.AddChild(new PLabel("StatusNote")
				{
					Text = _statusNote,
					TextStyle = PUITuning.Fonts.UILightStyle,
					TextAlignment = TextAnchor.MiddleLeft,
				});
			}

			// Checkpoint list
			var listPanel = new PPanel("CheckpointList")
			{
				Direction = PanelDirection.Vertical,
				Alignment = TextAnchor.UpperLeft,
				Spacing = 4,
				FlexSize = new Vector2(1f, 0f),
			};
			if (checkpoints.Count == 0)
			{
				listPanel.AddChild(new PLabel("Empty")
				{
					Text = SM.QUICK_SL_EMPTY,
					TextStyle = PUITuning.Fonts.TextLightStyle,
					TextAlignment = TextAnchor.MiddleLeft,
				});
			}
			else
			{
				int shown = Mathf.Min(checkpoints.Count, 20);
				for (int i = 0; i < shown; i++)
				{
					var cp = checkpoints[i];
					var row = new PPanel("Row_" + i)
					{
						Direction = PanelDirection.Horizontal,
						Alignment = TextAnchor.MiddleLeft,
						Spacing = 8,
						FlexSize = new Vector2(1f, 0f),
					};
					string sizeMb = (cp.FileSizeBytes / (1024f * 1024f)).ToString("0.0", CultureInfo.InvariantCulture);
					row.AddChild(new PLabel("Meta_" + i)
					{
						Text = $"{QuickCheckpointService.FormatLabel(cp)}  ·  {sizeMb} MB",
						TextStyle = PUITuning.Fonts.TextLightStyle,
						TextAlignment = TextAnchor.MiddleLeft,
						FlexSize = new Vector2(1f, 0f),
					});
					var captured = cp;
					row.AddChild(MakeButton("Load_" + i, SM.QUICK_SL_ROW_LOAD_BUTTON, pink: false, enabled: !QuickCheckpointService.IsReloading, onClick: () =>
					{
						_pendingConfirm = captured;
						_statusNote = null;
						Build();
					}));
					listPanel.AddChild(row);
				}
			}

			var scroll = new PScrollPane("CheckpointScroll")
			{
				Child = listPanel,
				ScrollHorizontal = false,
				ScrollVertical = true,
				AlwaysShowVertical = checkpoints.Count > 5,
				TrackSize = 8f,
				FlexSize = new Vector2(1f, 0f),
			};
			float scrollHeight = Mathf.Clamp(Screen.height - 360f, 160f, 340f);
			scroll.AddOnRealize(go =>
			{
				var le = go.AddOrGet<UnityEngine.UI.LayoutElement>();
				le.minWidth = 540f;
				le.minHeight = 140f;
				le.preferredHeight = scrollHeight;
			});
			body.AddChild(scroll);

			var footer = new PPanel("Footer")
			{
				Direction = PanelDirection.Horizontal,
				Alignment = TextAnchor.MiddleCenter,
				Spacing = 10,
				FlexSize = new Vector2(1f, 0f),
			};
			footer.AddChild(MakeButton("CloseBtn", SM.QUICK_SL_CLOSE_BUTTON, pink: false, enabled: true, onClick: () => Close("close")));
			body.AddChild(footer);

			if (dialog.Parent == null)
				dialog.Parent = PDialog.GetParentObject();
			_spec = dialog;
			_dialog = dialog.Build();
			if (_dialog.TryGetComponent(out KScreen screen))
				screen.Activate();
		}

		private static PButton MakeButton(string name, string text, bool pink, bool enabled, System.Action onClick, bool flexible = false)
		{
			var btn = new PButton(name)
			{
				Text = text,
				Margin = new RectOffset(10, 10, 5, 5),
				OnClick = _ =>
				{
					try { onClick(); }
					catch (System.Exception ex) { DebugConsole.LogWarning($"[QuickSL] Button '{name}' failed: {ex}"); }
				},
			};
			if (flexible) btn.FlexSize = new Vector2(1f, 0f);
			if (pink) btn.SetKleiPinkStyle(); else btn.SetKleiBlueStyle();
			btn.AddOnRealize(go => PButton.SetButtonEnabled(go, enabled));
			return btn;
		}

		private static void DestroyDialog()
		{
			var spec = _spec;
			var dialog = _dialog;
			_spec = null;
			_dialog = null;
			if (spec != null)
				spec.DialogClosed = null;
			if (dialog == null)
				return;
			if (dialog.TryGetComponent(out KScreen screen) && screen.IsActive())
				screen.Deactivate();
			else
				Object.Destroy(dialog);
		}
	}
}
