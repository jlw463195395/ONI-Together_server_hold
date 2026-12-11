using System;
using System.Globalization;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.ServerMode;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Lightweight IMGUI/HUD status bar + WorldSelector row indicators for per-planet pause &amp; independent timeline.
	/// Displays the viewed planet's independent cycle vs global cycle ("本星 C50 | 全局 C100 [已暂停]"),
	/// one-click per-planet pause/resume, "Pause All My Worlds", secondary asteroid claim/release,
	/// and self-service single-planet rollback (Ctrl+F9).
	/// </summary>
	internal sealed class WorldTimelineUi : MonoBehaviour
	{
		private static WorldTimelineUi _instance;
		private static bool _dirty;

		private GUIStyle _boxStyle;
		private GUIStyle _labelStyle;
		private GUIStyle _pausedLabelStyle;
		private GUIStyle _btnStyle;

		public static void Ensure()
		{
			if (_instance != null)
				return;
			var go = new GameObject("OniTogetherWorldTimelineUi");
			DontDestroyOnLoad(go);
			_instance = go.AddComponent<WorldTimelineUi>();
		}

		public static void MarkDirty() => _dirty = true;

		private void OnDestroy()
		{
			if (_instance == this)
				_instance = null;
		}

		private void Update()
		{
			if (!MultiplayerSession.InActiveSession || !Utils.IsInGame())
				return;

			// Allow BOTH Host and Clients to open the Checkpoint / Single-Planet Rollback dialog with Ctrl+F9!
			if (!MultiplayerSession.IsHost && !Utils.IsAnyTextInputFocused())
			{
				bool ctrl = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
				if (ctrl && Input.GetKeyDown(KeyCode.F9))
					QuickCheckpointScreen.Toggle();
			}

			if (_dirty)
			{
				_dirty = false;
				try { WorldSelector.Instance?.RefreshToggles(); }
				catch { }
			}
		}

		private void OnGUI()
		{
			if (!WorldTimelineService.IsPerWorldPauseActive || !Utils.IsInGame())
				return;
			if (ClusterManager.Instance == null || GameClock.Instance == null)
				return;

			EnsureStyles();

			int activeWorld = PerPlayerOwnership.HomeWorldOf(ClusterManager.Instance.activeWorldId);
			if (activeWorld < 0)
				return;

			var state = WorldTimelineState.Instance;
			if (state == null)
				return;

			bool isPaused = WorldTimelineService.IsWorldPaused(activeWorld);
			int globalCycle = GameClock.Instance.GetCycle() + 1;
			int globalPct = Mathf.Clamp(Mathf.FloorToInt(GameClock.Instance.GetCurrentCycleAsPercentage() * 100f), 0, 99);

			int localCycle = globalCycle;
			int localPct = globalPct;
			WorldPauseReason reason = WorldPauseReason.None;
			if (state.Model.TryGetEntry(activeWorld, out var entry) && entry != null)
			{
				localCycle = entry.ActiveCycle;
				localPct = entry.ActiveCyclePercent;
				reason = entry.PauseReason;
			}

			string worldName = PodMailState.WorldName(activeWorld);
			string ownerKey = PerPlayerOwnership.OwnerOfWorld(activeWorld);
			string localKey = PerPlayerOwnership.LocalKey;
			bool canControl = WorldTimelineModel.CanControlWorldPause(localKey, ownerKey, MultiplayerSession.IsHost);
			bool isSecondaryClaimable = string.IsNullOrEmpty(ownerKey) && !WorldTimelineService.IsClaimableHomeWorld(activeWorld);
			bool isMySecondary = !string.IsNullOrEmpty(ownerKey)
				&& string.Equals(ownerKey, localKey, StringComparison.Ordinal)
				&& !WorldTimelineService.IsClaimableHomeWorld(activeWorld);

			string statusTag = isPaused
				? ((reason & WorldPauseReason.Offline) != 0 ? "离线冻结" : "已暂停")
				: "运行中";

			string title = string.Format(
				CultureInfo.InvariantCulture,
				"「{0}」 本星 C{1} ({2:D2}%)  |  全局 C{3} ({4:D2}%)  [{5}]",
				worldName, localCycle, localPct, globalCycle, globalPct, statusTag);

			float width = 560f;
			float height = 56f;
			float x = (Screen.width - width) * 0.5f;
			float y = 8f;

			GUILayout.BeginArea(new Rect(x, y, width, height), _boxStyle);
			GUILayout.BeginVertical();

			GUILayout.Label(title, isPaused ? _pausedLabelStyle : _labelStyle);

			GUILayout.BeginHorizontal();
			if (canControl)
			{
				if (GUILayout.Button(isPaused ? "恢复本星 (空格)" : "暂停本星 (空格)", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(WorldPauseOpKind.ToggleWorld, activeWorld);
			}

			var myWorlds = WorldTimelineService.GetOwnedWorldIds(localKey);
			if (myWorlds.Count > 1)
			{
				bool anyMineRunning = false;
				for (int i = 0; i < myWorlds.Count; i++)
				{
					if (!WorldTimelineService.IsWorldPaused(myWorlds[i]))
					{
						anyMineRunning = true;
						break;
					}
				}
				if (GUILayout.Button(anyMineRunning ? "暂停我全部星球" : "恢复我全部星球", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(anyMineRunning ? WorldPauseOpKind.PauseAllMine : WorldPauseOpKind.ResumeAllMine, -1);
			}

			if (isSecondaryClaimable)
			{
				if (GUILayout.Button("认领此分星", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(WorldPauseOpKind.ClaimSecondary, activeWorld);
			}
			else if (isMySecondary)
			{
				if (GUILayout.Button("放弃此分星", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(WorldPauseOpKind.ReleaseSecondary, activeWorld);
			}

			if (GUILayout.Button("星球回档 (Ctrl+F9)", _btnStyle, GUILayout.Height(22f)))
				QuickCheckpointScreen.Toggle();

			if (MultiplayerSession.IsHost)
			{
				bool globalPaused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused;
				if (GUILayout.Button(globalPaused ? "恢复全服" : "全服暂停", _btnStyle, GUILayout.Height(22f)))
					WorldTimelineService.RequestWorldOp(WorldPauseOpKind.ToggleGlobalPause, -1);
			}

			GUILayout.EndHorizontal();
			GUILayout.EndVertical();
			GUILayout.EndArea();
		}

		private void EnsureStyles()
		{
			if (_boxStyle != null)
				return;

			var bg = new Texture2D(1, 1);
			bg.SetPixel(0, 0, new Color(0.10f, 0.12f, 0.17f, 0.86f));
			bg.Apply();

			_boxStyle = new GUIStyle(GUI.skin.box)
			{
				padding = new RectOffset(8, 8, 4, 4),
			};
			_boxStyle.normal.background = bg;

			_labelStyle = new GUIStyle(GUI.skin.label)
			{
				alignment = TextAnchor.MiddleCenter,
				fontSize = 13,
				fontStyle = FontStyle.Bold,
			};
			_labelStyle.normal.textColor = new Color(0.88f, 0.96f, 1.0f);

			_pausedLabelStyle = new GUIStyle(_labelStyle);
			_pausedLabelStyle.normal.textColor = new Color(1.0f, 0.80f, 0.35f);

			_btnStyle = new GUIStyle(GUI.skin.button)
			{
				fontSize = 12,
				padding = new RectOffset(6, 6, 2, 2),
			};
		}
	}

	/// <summary>Annotates WorldSelector sidebar rows with each planet's independent cycle &amp; pause tag.</summary>
	[HarmonyPatch(typeof(WorldSelector), nameof(WorldSelector.RefreshToggles))]
	internal static class WorldSelector_TimelineLabel_Patch
	{
		private static void Postfix(WorldSelector __instance)
		{
			try
			{
				if (!WorldTimelineService.IsPerWorldPauseActive || __instance?.worldRows == null)
					return;
				var state = WorldTimelineState.Instance;
				if (state == null)
					return;

				foreach (var kv in __instance.worldRows)
				{
					int wid = kv.Key;
					var toggle = kv.Value;
					if (toggle == null)
						continue;
					var hr = toggle.GetComponent<HierarchyReferences>();
					if (hr == null || !hr.HasReference("Label"))
						continue;
					var label = hr.GetReference<LocText>("Label");
					if (label == null)
						continue;

					var world = ClusterManager.Instance?.GetWorld(wid);
					if (world == null || world.IsModuleInterior)
						continue;

					string baseName = world.GetProperName();
					int cyc = state.Model.TryGetEntry(wid, out var e) && e != null
						? e.ActiveCycle
						: (GameClock.Instance != null ? GameClock.Instance.GetCycle() + 1 : 1);
					bool paused = WorldTimelineService.IsWorldPaused(wid);
					label.text = paused
						? $"{baseName} [暂停 C{cyc}]"
						: $"{baseName} [C{cyc}]";
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimelineUi] WorldSelector label update failed: {ex.Message}");
			}
		}
	}
}
