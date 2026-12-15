using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.SharedUniverse;
using PeterHan.PLib.UI;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Time;
using UnityEngine;
using SM = ONI_Together.STRINGS.UI.SERVER_MODE;

namespace ONI_Together.ServerMode
{
	/// <summary>
	/// Quick SL &amp; Per-Planet Independent Rollback dialog (Pause menu or Ctrl+F9):
	/// - Host: toggle between "单星独立回档" (pick any planet to splice-rollback without touching others) and "全宇宙回档",
	///   plus auto-checkpoint cadence &amp; instant manual checkpoint.
	/// - Client: self-service "单星独立回档" for their own owned planet(s), showing each planet's own independent active cycle
	///   and Host's safety validation feedback, plus "save checkpoint now" (sends <c>/checkpoint</c> to the host, 30 s global cooldown).
	/// </summary>
	internal static class QuickCheckpointScreen
	{
		private const float DialogSortKey = 120f;

		private static GameObject _dialog;
		private static PDialog _spec;
		private static CheckpointTimelineMeta _pendingConfirm;
		private static string _statusNote;
		private static bool _singleWorldMode = true;
		private static int _selectedWorldId = -1;
		private static List<CheckpointTimelineMeta> _clientCheckpoints = new List<CheckpointTimelineMeta>();
		private static bool _clientWaitingList;
		private static float _clientRollbackPendingUntil;
		private static bool IsClientRollbackPending => Time.unscaledTime < _clientRollbackPendingUntil;
		private static double? _clientSaveRequestedAt; // MonotonicClock seconds of the last "save checkpoint" click
		private static double _saveCooldownRefreshDueAt; // MonotonicClock seconds when the queued dialog refresh fires

		public static bool IsOpen => _dialog != null;

		public static void OnSessionEnded()
		{
			_clientCheckpoints.Clear();
			_clientWaitingList = false;
			_clientRollbackPendingUntil = 0f;
			_clientSaveRequestedAt = null;
			_pendingConfirm = null;
			_statusNote = null;
			_selectedWorldId = -1;
			DestroyDialog();
		}

		public static void Toggle()
		{
			if (IsOpen) Close("toggle");
			else Open();
		}

		public static void Open()
		{
			if (!MultiplayerSession.InActiveSession)
				return;
			if (!MultiplayerSession.IsHost && !WorldTimelineService.IsPerWorldPauseActive)
				return;

			try
			{
				_pendingConfirm = null;
				_statusNote = null;
				_singleWorldMode = !MultiplayerSession.IsHost || WorldTimelineService.IsPerWorldPauseActive;
				_selectedWorldId = ResolveDefaultTargetWorld();

				if (!MultiplayerSession.IsHost)
				{
					_clientWaitingList = true;
					PacketSender.SendToHost(new CheckpointListRequestPacket
					{
						SenderId = MultiplayerSession.LocalUserID,
					});
				}
				Build();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Opening QuickCheckpointScreen failed: {ex}");
			}
		}

		public static void OnClientCheckpointListReceived(List<CheckpointTimelineMeta> checkpoints)
		{
			_clientCheckpoints = checkpoints ?? new List<CheckpointTimelineMeta>();
			_clientWaitingList = false;
			if (IsOpen && !MultiplayerSession.IsHost)
				Build();
		}

		public static void OnClientRollbackResult(bool accepted, int worldId, string message)
		{
			_pendingConfirm = null;
			_clientRollbackPendingUntil = 0f;
			_statusNote = string.IsNullOrEmpty(message)
				? (accepted ? "主机已受理单星回档请求，即将重载..." : "单星回档请求被主机拒绝。")
				: message;
			if (accepted)
			{
				Close("client-rollback-accepted");
			}
			else
			{
				WorldTimelineService.ShowLocalToast(_statusNote);
				if (IsOpen)
					Build();
			}
		}

		public static void Close(string why)
		{
			_pendingConfirm = null;
			_statusNote = null;
			_clientWaitingList = false;
			DestroyDialog();
			DebugConsole.Log($"[QuickSL] Checkpoint dialog closed ({why}).");
		}

		private static List<int> GetSelectableWorlds()
		{
			var result = new List<int>();
			if (MultiplayerSession.IsHost)
			{
				var cm = ClusterManager.Instance;
				if (cm?.WorldContainers != null)
				{
					for (int i = 0; i < cm.WorldContainers.Count; i++)
					{
						var w = cm.WorldContainers[i];
						if (w != null && !w.IsModuleInterior && w.IsDiscovered)
							result.Add(w.id);
					}
				}
				result.Sort();
				return result;
			}
			return WorldTimelineService.GetOwnedWorldIds(PerPlayerOwnership.LocalKey);
		}

		private static int ResolveDefaultTargetWorld()
		{
			var selectable = GetSelectableWorlds();
			if (selectable.Count == 0)
				return -1;
			int active = ClusterManager.Instance != null ? PerPlayerOwnership.HomeWorldOf(ClusterManager.Instance.activeWorldId) : -1;
			if (selectable.Contains(active))
				return active;
			return selectable[0];
		}

		private static void Build()
		{
			DestroyDialog();

			bool isHost = MultiplayerSession.IsHost;
			var selectableWorlds = GetSelectableWorlds();
			if (_selectedWorldId < 0 || !selectableWorlds.Contains(_selectedWorldId))
				_selectedWorldId = selectableWorlds.Count > 0 ? selectableWorlds[0] : -1;
			if (!isHost)
				_singleWorldMode = true;

			string targetWorldName = _selectedWorldId >= 0 ? PodMailState.WorldName(_selectedWorldId) : "无";

			var dialog = new PDialog("OniTogetherQuickSL")
			{
				Title = _singleWorldMode ? "星球独立回档 & 存档管理" : (string)SM.QUICK_SL_DIALOG_TITLE,
				SortKey = DialogSortKey,
				DialogClosed = _ =>
				{
					_spec = null;
					_dialog = null;
					_pendingConfirm = null;
					_statusNote = null;
					_clientWaitingList = false;
				},
			};

			var body = dialog.Body;
			body.Direction = PanelDirection.Vertical;
			body.Alignment = TextAnchor.UpperLeft;
			body.Spacing = 8;

			body.AddChild(new PLabel("Intro")
			{
				Text = _singleWorldMode
					? "单星独立回档：仅把所选星球回退至历史检查点，其他玩家的星球完全保留当前最新进度（全员短暂重载 ~5 秒）。\n安全校验：若历史档之后有复制人或火箭跨出/跨入该星，会自动拦截以防刷人或丢人。"
					: (string)SM.QUICK_SL_DIALOG_INTRO,
				TextStyle = PUITuning.Fonts.TextLightStyle,
				TextAlignment = TextAnchor.MiddleLeft,
			});

			// Mode & Target World selector bar
			var modeBar = new PPanel("ModeBar")
			{
				Direction = PanelDirection.Horizontal,
				Alignment = TextAnchor.MiddleLeft,
				Spacing = 8,
				FlexSize = new Vector2(1f, 0f),
			};

			if (isHost)
			{
				modeBar.AddChild(MakeButton("ModeToggleBtn",
					_singleWorldMode ? "模式：单星独立回档 (切全宇宙)" : "模式：全宇宙回档 (切单星)",
					pink: false, enabled: true, onClick: () =>
					{
						_singleWorldMode = !_singleWorldMode;
						_pendingConfirm = null;
						_statusNote = null;
						Build();
					}));
			}

			if (_singleWorldMode && selectableWorlds.Count > 0)
			{
				modeBar.AddChild(MakeButton("WorldPickBtn",
					$"目标星球：{targetWorldName}" + (selectableWorlds.Count > 1 ? " (点击切换)" : string.Empty),
					pink: false, enabled: selectableWorlds.Count > 1 && !IsClientRollbackPending, onClick: () =>
					{
						int idx = selectableWorlds.IndexOf(_selectedWorldId);
						_selectedWorldId = selectableWorlds[(idx + 1) % selectableWorlds.Count];
						_pendingConfirm = null;
						_statusNote = null;
						Build();
					}));
			}
			if (!isHost)
			{
				modeBar.AddChild(MakeButton("RefreshBtn", "刷新主机存档列表", pink: false, enabled: !_clientWaitingList && !IsClientRollbackPending, onClick: () =>
				{
					_clientWaitingList = true;
					PacketSender.SendToHost(new CheckpointListRequestPacket { SenderId = MultiplayerSession.LocalUserID });
					Build();
				}));

				// Same global cooldown as the host's /checkpoint handler; the host sends a fresh list after saving.
				bool saveAllowed = CheckpointCommandRules.IsAllowed(_clientSaveRequestedAt, MonotonicClock.Seconds, out double saveRemaining);
				if (!saveAllowed)
					QueueSaveCooldownRefresh(saveRemaining);
				modeBar.AddChild(MakeButton("ClientSaveNowBtn", SM.QUICK_SL_CLIENT_SAVE_NOW_BUTTON, pink: false, enabled: saveAllowed && !IsClientRollbackPending, onClick: RequestHostCheckpoint));
			}
			body.AddChild(modeBar);

			// Host-only auto-save & instant save controls
			if (isHost)
			{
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
						: (string)SM.QUICK_SL_SAVE_FAILED;
					Build();
				}));
				body.AddChild(topBar);
			}

			var checkpoints = isHost
				? SingleWorldRollbackService.ListCheckpointsWithTimeline()
				: _clientCheckpoints;

			if (checkpoints.Count > 0 && (!_singleWorldMode || _selectedWorldId >= 0))
			{
				var latest = checkpoints[0];
				string latestLabel = FormatCheckpointRowLabel(latest, _singleWorldMode, _selectedWorldId);
				string btnText = _singleWorldMode
					? $"一键仅回档「{targetWorldName}」到最新：{latestLabel}"
					: string.Format(SM.QUICK_SL_LOAD_LATEST_BUTTON, latestLabel);
				body.AddChild(MakeButton("LoadLatestBtn", btnText,
					pink: true, enabled: !QuickCheckpointService.IsReloading && !IsClientRollbackPending, onClick: () =>
					{
						_pendingConfirm = latest;
						_statusNote = null;
						Build();
					}, flexible: true));
			}

			// Inline confirmation box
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
				string label = FormatCheckpointRowLabel(_pendingConfirm, _singleWorldMode, _selectedWorldId);
				string confirmText = _singleWorldMode
					? $"确认仅回档星球「{targetWorldName}」至 {label}？\n其他玩家的星球会保持当前最新状态不回退；主机将先备份实时快照再执行拼接重载。"
					: string.Format(SM.QUICK_SL_CONFIRM_TEXT, label);
				confirmPanel.AddChild(new PLabel("ConfirmText")
				{
					Text = confirmText,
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
				int targetWid = _selectedWorldId;
				bool doSingle = _singleWorldMode;
				confirmButtons.AddChild(MakeButton("ConfirmYes", SM.QUICK_SL_CONFIRM_YES, pink: true, enabled: !QuickCheckpointService.IsReloading && !IsClientRollbackPending, onClick: () =>
				{
					if (doSingle)
					{
						if (isHost)
						{
							if (!SingleWorldRollbackService.TryRollbackSingleWorld(
								targetWid, target.FileName, PerPlayerOwnership.LocalKey, Utils.GetLocalPlayerName(), isHost: true, out string msg))
							{
								_pendingConfirm = null;
								_statusNote = msg;
								WorldTimelineService.ShowLocalToast(msg);
								Build();
							}
						}
						else
						{
							if (IsClientRollbackPending)
								return;
							_clientRollbackPendingUntil = Time.unscaledTime + 15f;
							_pendingConfirm = null;
							_statusNote = "已向主机提交单星独立回档请求，等待安全校验与拼接...";
							PacketSender.SendToHost(new SingleWorldRollbackRequestPacket
							{
								SenderId = MultiplayerSession.LocalUserID,
								WorldId = targetWid,
								CheckpointFileName = target.FileName,
							});
							Build();
						}
					}
					else
					{
						string fullPath = System.IO.Path.Combine(QuickCheckpointService.GetCheckpointDir() ?? string.Empty, target.FileName);
						if (!QuickCheckpointService.ReloadCheckpoint(fullPath, out string err))
						{
							_pendingConfirm = null;
							_statusNote = string.Format(SM.QUICK_SL_RELOAD_FAILED, err);
							Build();
						}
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
				var notePanel = new PPanel("StatusNotePanel")
				{
					Direction = PanelDirection.Vertical,
					Alignment = TextAnchor.MiddleLeft,
					Margin = new RectOffset(8, 8, 5, 5),
					BackColor = new Color(0.32f, 0.18f, 0.10f, 0.92f),
					FlexSize = new Vector2(1f, 0f),
				};
				notePanel.AddChild(new PLabel("StatusNote")
				{
					Text = _statusNote,
					TextStyle = PUITuning.Fonts.UILightStyle,
					TextAlignment = TextAnchor.MiddleLeft,
				});
				body.AddChild(notePanel);
			}

			// Checkpoint list
			var listPanel = new PPanel("CheckpointList")
			{
				Direction = PanelDirection.Vertical,
				Alignment = TextAnchor.UpperLeft,
				Spacing = 4,
				FlexSize = new Vector2(1f, 0f),
			};

			if (!isHost && _clientWaitingList && checkpoints.Count == 0)
			{
				listPanel.AddChild(new PLabel("Loading")
				{
					Text = "正在向主机获取存档检查点列表...",
					TextStyle = PUITuning.Fonts.TextLightStyle,
					TextAlignment = TextAnchor.MiddleLeft,
				});
			}
			else if (_singleWorldMode && _selectedWorldId < 0)
			{
				listPanel.AddChild(new PLabel("NoWorld")
				{
					Text = "你尚未认领星球，无法发起单星独立回档。",
					TextStyle = PUITuning.Fonts.TextLightStyle,
					TextAlignment = TextAnchor.MiddleLeft,
				});
			}
			else if (checkpoints.Count == 0)
			{
				listPanel.AddChild(new PLabel("Empty")
				{
					Text = isHost ? (string)SM.QUICK_SL_EMPTY : "主机暂无可用检查点，请等待房主存档（Ctrl+F5）或自动检查点后点击刷新。",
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
					string rowLabel = FormatCheckpointRowLabel(cp, _singleWorldMode, _selectedWorldId);
					row.AddChild(new PLabel("Meta_" + i)
					{
						Text = $"{rowLabel}  ·  {sizeMb} MB",
						TextStyle = PUITuning.Fonts.TextLightStyle,
						TextAlignment = TextAnchor.MiddleLeft,
						FlexSize = new Vector2(1f, 0f),
					});
					var captured = cp;
					row.AddChild(MakeButton("Load_" + i, _singleWorldMode ? "回档此星" : (string)SM.QUICK_SL_ROW_LOAD_BUTTON, pink: false, enabled: !QuickCheckpointService.IsReloading && !IsClientRollbackPending, onClick: () =>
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
			float scrollHeight = Mathf.Clamp(Screen.height - 380f, 160f, 340f);
			scroll.AddOnRealize(go =>
			{
				var le = go.AddOrGet<UnityEngine.UI.LayoutElement>();
				le.minWidth = 580f;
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

		/// <summary>Client: asks the host for a manual checkpoint through the chat command channel (<c>/checkpoint</c>).</summary>
		private static void RequestHostCheckpoint()
		{
			if (MultiplayerSession.IsHost || IsClientRollbackPending)
				return;
			if (!CheckpointCommandRules.IsAllowed(_clientSaveRequestedAt, MonotonicClock.Seconds, out _))
				return;

			var chat = OxySyncChat.Instance;
			if (chat == null)
			{
				_statusNote = SM.QUICK_SL_CLIENT_SAVE_UNAVAILABLE;
				Build();
				return;
			}

			_clientSaveRequestedAt = MonotonicClock.Seconds;
			_pendingConfirm = null;
			_statusNote = SM.QUICK_SL_CLIENT_SAVE_REQUESTED;
			try
			{
				chat.SendMessage("/checkpoint");
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Sending /checkpoint failed: {ex.Message}");
				_clientSaveRequestedAt = null;
				_statusNote = SM.QUICK_SL_CLIENT_SAVE_UNAVAILABLE;
			}
			Build();
		}

		/// <summary>Rebuilds the open dialog once the save cooldown ends, so the greyed-out button comes back.</summary>
		private static void QueueSaveCooldownRefresh(double remainingSeconds)
		{
			// A due time instead of a flag: a refresh lost with its coroutine (scene change) cannot block later ones.
			double now = MonotonicClock.Seconds;
			if (now < _saveCooldownRefreshDueAt)
				return;
			float delay = (float)remainingSeconds + 0.1f;
			_saveCooldownRefreshDueAt = now + delay;
			try
			{
				CoroutineRunner.RunOne(RefreshAfterSaveCooldown(delay));
			}
			catch (System.Exception ex)
			{
				_saveCooldownRefreshDueAt = 0;
				DebugConsole.LogWarning($"[QuickSL] Scheduling the save cooldown refresh failed: {ex.Message}");
			}
		}

		private static IEnumerator RefreshAfterSaveCooldown(float delaySeconds)
		{
			yield return new WaitForSecondsRealtime(delaySeconds);
			_saveCooldownRefreshDueAt = 0;
			try
			{
				if (IsOpen && !MultiplayerSession.IsHost)
					Build();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[QuickSL] Refreshing the dialog after the save cooldown failed: {ex.Message}");
			}
		}

		private static string FormatCheckpointRowLabel(CheckpointTimelineMeta cp, bool singleWorldMode, int worldId)
		{
			string kind = QuickCheckpointService.KindLabel(cp.Kind);
			if (singleWorldMode && worldId >= 0)
				return cp.FormatForWorld(worldId, kind);
			return string.Format(CultureInfo.InvariantCulture, "[{0}] 第 {1} 周期 {2:D2}% ({3:HH:mm:ss})",
				kind, cp.GlobalCycle, cp.GlobalCyclePercent, cp.TimestampLocal);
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
