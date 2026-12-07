using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;
using PER_PLAYER = ONI_Together.STRINGS.UI.PER_PLAYER;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Protocol 20 shared owner filter &amp; switcher bar for the four colony management screens
	/// (JobsTableScreen / Priorities, ConsumablesTableScreen, VitalsTableScreen, SkillsScreen).
	/// Defaults to the local player (showing own home + unclaimed/outer worlds &amp; rockets in space),
	/// with a top button to switch to any other player or "Everybody", matching ScheduleUi.
	/// Rows are hidden rather than removed so vanilla sorting, scrollers, and 3rd-party UI mods stay intact.
	/// </summary>
	internal static class TableOwnerUi
	{
		private const string ButtonName = "OniTogether_TableOwnerView";
		private static string _view;
		private static bool _warned;

		private static readonly Dictionary<KScreen, GameObject> _buttons = new Dictionary<KScreen, GameObject>();

		static TableOwnerUi()
		{
			PerPlayerOwnership.OnOwnershipChanged += RefreshAllOpenScreens;
			PlayerDefaultsState.OnChanged += RefreshAllOpenScreens;
		}

		public static bool IsPerPlayerActive =>
			PlayerDefaultsState.Active || PlayerScheduleState.Active;

		public static string CurrentView
		{
			get
			{
				if (!string.IsNullOrEmpty(_view))
					return _view;
				string local = PerPlayerOwnership.LocalKey;
				bool dedicatedHost = SharedUniverseSettings.IsDedicatedServer && !WorldImmigrationState.IsClientRoleNow();
				return local.Length > 0 && !dedicatedHost ? local : ScheduleRules.ViewAll;
			}
		}

		/// <summary>Concrete owner key for per-player defaults (defaults to local player when viewing "all").</summary>
		public static string ViewedOwnerOrLocal()
		{
			string view = CurrentView;
			if (!string.IsNullOrEmpty(view) && view != ScheduleRules.ViewAll)
				return view;
			string local = PerPlayerOwnership.LocalKey;
			if (!string.IsNullOrEmpty(local))
				return local;
			return PerPlayerOwnership.StartWorldOwner() ?? string.Empty;
		}

		/// <summary>True when the local player is allowed to mutate per-player defaults for <paramref name="ownerKey"/>.</summary>
		public static bool CanEditOwner(string ownerKey)
		{
			if (string.IsNullOrEmpty(ownerKey))
				return false;
			if (!MultiplayerSession.InActiveSession)
				return true;
			if (MultiplayerSession.IsClient && HomeClaimClient.State.Info == null)
				return false;
			string local = PerPlayerOwnership.LocalKey;
			if (string.IsNullOrEmpty(local))
				return false;
			return string.Equals(ownerKey, local, System.StringComparison.Ordinal);
		}

		/// <summary>True when bulk edits (column header / reset / cascade) may touch this duplicant.</summary>
		public static bool CanEditMinion(GameObject go)
		{
			if (!IsPerPlayerActive)
				return true;
			if (go == null)
				return false;
			if (MultiplayerSession.IsClient && HomeClaimClient.State.Info == null)
				return false;
			int worldId = go.GetMyWorldId();
			if (PerPlayerOwnership.IsOtherPlayersHome(worldId))
				return false;
			return IsMinionVisible(go);
		}

		/// <summary>True when bulk edits (column header / reset / cascade) may touch this assignable identity.</summary>
		public static bool CanEditMinion(IAssignableIdentity identity)
		{
			if (!IsPerPlayerActive)
				return true;
			if (identity == null)
				return false;
			if (MultiplayerSession.IsClient && HomeClaimClient.State.Info == null)
				return false;
			int worldId = WorldIdOfIdentity(identity);
			if (worldId >= 0 && PerPlayerOwnership.IsOtherPlayersHome(worldId))
				return false;
			return IsMinionVisible(identity);
		}

		public static void SetView(string view)
		{
			_view = view;
			RefreshAllOpenScreens();
		}

		public static void NextView() => SetView(ScheduleRules.NextView(PerPlayerOwnership.ViewOwners(), CurrentView));

		public static void Reset()
		{
			_view = null;
			foreach (var btn in _buttons.Values)
				if (btn != null)
					Object.Destroy(btn);
			_buttons.Clear();
		}

		public static string ViewLabel()
		{
			string view = CurrentView;
			return view == ScheduleRules.ViewAll
				? PER_PLAYER.TABLE_VIEW_ALL.ToString()
				: string.Format(PER_PLAYER.TABLE_VIEW, PerPlayerOwnership.NameOf(view));
		}

		public static bool IsManagedTableScreen(TableScreen screen) =>
			screen is JobsTableScreen || screen is ConsumablesTableScreen || screen is VitalsTableScreen;

		public static int WorldIdOfIdentity(IAssignableIdentity identity)
		{
			if (identity == null)
				return -1;
			if (identity is MinionAssignablesProxy proxy)
			{
				var target = proxy.GetTargetGameObject();
				return target != null ? target.GetMyWorldId() : -1;
			}
			if (identity is Component comp && comp != null)
				return comp.gameObject.GetMyWorldId();
			return -1;
		}

		public static bool IsMinionVisible(IAssignableIdentity identity)
		{
			if (!IsPerPlayerActive)
				return true;
			int worldId = WorldIdOfIdentity(identity);
			string owner = worldId >= 0 ? PerPlayerOwnership.OwnerOfWorld(worldId) : null;
			return TableOwnerVisibility.IsMinionVisible(true, CurrentView, owner);
		}

		public static bool IsMinionVisible(GameObject go)
		{
			if (!IsPerPlayerActive || go == null)
				return true;
			string owner = PerPlayerOwnership.OwnerOf(go);
			return TableOwnerVisibility.IsMinionVisible(true, CurrentView, owner);
		}

		public static void RefreshAllOpenScreens()
		{
			try
			{
				var mm = ManagementMenu.Instance;
				if (mm != null)
				{
					if (mm.jobsScreen != null)
					{
						SyncJobsScreenAdvancedToggle(mm.jobsScreen);
						mm.jobsScreen.MarkRowsDirty();
						if (mm.jobsScreen.gameObject.activeInHierarchy)
							ApplyToTableScreen(mm.jobsScreen);
					}
					if (mm.consumablesScreen != null)
					{
						mm.consumablesScreen.MarkRowsDirty();
						if (mm.consumablesScreen.gameObject.activeInHierarchy)
							ApplyToTableScreen(mm.consumablesScreen);
					}
					if (mm.vitalsScreen != null)
					{
						mm.vitalsScreen.MarkRowsDirty();
						if (mm.vitalsScreen.gameObject.activeInHierarchy)
							ApplyToTableScreen(mm.vitalsScreen);
					}
					if (mm.skillsScreen != null && mm.skillsScreen.gameObject.activeInHierarchy)
						ApplyToSkillsScreen(mm.skillsScreen);
				}
			}
			catch (System.Exception ex)
			{
				if (!_warned)
				{
					_warned = true;
					DebugConsole.LogWarning($"[PerPlayer] TableOwnerUi refresh failed (shown once): {ex.Message}");
				}
			}
		}

		public static void SyncJobsScreenAdvancedToggle(JobsTableScreen screen)
		{
			if (screen == null || screen.toggleAdvancedModeButton == null || screen.toggleAdvancedModeButton.fgImage == null)
				return;
			var state = PlayerDefaultsState.Instance;
			if (state == null || !state.IsPerPlayer)
				return;
			bool adv = state.GetAdvancedPersonalPriorities(ViewedOwnerOrLocal());
			screen.toggleAdvancedModeButton.fgImage.gameObject.SetActive(adv);
		}

		public static void ApplyToTableScreen(TableScreen screen)
		{
			if (screen == null || !IsManagedTableScreen(screen))
				return;
			try
			{
				bool perPlayer = IsPerPlayerActive;
				EnsureButton(screen, screen.scroll_content_transform != null ? screen.scroll_content_transform.gameObject : null, perPlayer);

				if (screen is JobsTableScreen jobs)
					SyncJobsScreenAdvancedToggle(jobs);

				string view = CurrentView;
				bool hasVisibleUnassignedWorld = false;

				if (screen.rows != null)
				{
					for (int i = 0; i < screen.rows.Count; i++)
					{
						var row = screen.rows[i];
						if (row == null)
							continue;
						if (row.rowType == TableRow.RowType.Minion || row.rowType == TableRow.RowType.StoredMinon)
						{
							int worldId = WorldIdOfIdentity(row.GetIdentity());
							string owner = worldId >= 0 ? PerPlayerOwnership.OwnerOfWorld(worldId) : null;
							bool visible = TableOwnerVisibility.IsMinionVisible(perPlayer, view, owner);
							if (row.gameObject.activeSelf != visible)
								row.gameObject.SetActive(visible);
							if (visible && (worldId < 0 || worldId == 255))
								hasVisibleUnassignedWorld = true;
						}
					}
				}

				if (perPlayer && screen.worldDividers != null)
				{
					foreach (var kv in screen.worldDividers)
					{
						if (kv.Value == null)
							continue;
						int worldId = kv.Key;
						bool visible;
						if (worldId == 255)
						{
							visible = hasVisibleUnassignedWorld;
						}
						else
						{
							var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
							bool discovered = DlcManager.FeatureClusterSpaceEnabled() && world != null && world.IsDiscovered;
							visible = discovered && TableOwnerVisibility.IsWorldVisible(true, view, PerPlayerOwnership.OwnerOfWorld(worldId));
						}
						if (kv.Value.activeSelf != visible)
							kv.Value.SetActive(visible);
					}
				}

				if (_buttons.TryGetValue(screen, out var btn) && btn != null)
				{
					if (btn.activeSelf != perPlayer)
						btn.SetActive(perPlayer);
					if (perPlayer)
					{
						var text = btn.GetComponentInChildren<LocText>();
						string label = ViewLabel();
						if (text != null && text.text != label)
							text.SetText(label);
						if (btn.transform.GetSiblingIndex() != 0)
							btn.transform.SetAsFirstSibling();
					}
				}
			}
			catch (System.Exception ex)
			{
				if (!_warned)
				{
					_warned = true;
					DebugConsole.LogWarning($"[PerPlayer] TableScreen filter failed (shown once): {ex.Message}");
				}
			}
		}

		public static void ApplyToSkillsScreen(SkillsScreen screen)
		{
			if (screen == null)
				return;
			try
			{
				bool perPlayer = IsPerPlayerActive;
				EnsureButton(screen, screen.Prefab_minionLayout, perPlayer);

				string view = CurrentView;
				IAssignableIdentity firstVisible = null;
				bool currentSelectedVisible = false;

				if (screen.sortableRows != null)
				{
					for (int i = 0; i < screen.sortableRows.Count; i++)
					{
						var widget = screen.sortableRows[i];
						if (widget == null)
							continue;
						int worldId = WorldIdOfIdentity(widget.assignableIdentity);
						string owner = worldId >= 0 ? PerPlayerOwnership.OwnerOfWorld(worldId) : null;
						bool visible = TableOwnerVisibility.IsMinionVisible(perPlayer, view, owner);
						if (widget.gameObject.activeSelf != visible)
							widget.gameObject.SetActive(visible);
						if (visible)
						{
							if (firstVisible == null)
								firstVisible = widget.assignableIdentity;
							if (widget.assignableIdentity == screen.CurrentlySelectedMinion)
								currentSelectedVisible = true;
						}
					}
				}

				if (perPlayer && screen.worldDividers != null)
				{
					foreach (var kv in screen.worldDividers)
					{
						if (kv.Value == null)
							continue;
						var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(kv.Key) : null;
						bool discovered = DlcManager.FeatureClusterSpaceEnabled() && world != null && world.IsDiscovered;
						bool visible = discovered && TableOwnerVisibility.IsWorldVisible(true, view, PerPlayerOwnership.OwnerOfWorld(kv.Key));
						if (kv.Value.activeSelf != visible)
							kv.Value.SetActive(visible);
					}
				}

				if (_buttons.TryGetValue(screen, out var btn) && btn != null)
				{
					if (btn.activeSelf != perPlayer)
						btn.SetActive(perPlayer);
					if (perPlayer)
					{
						var text = btn.GetComponentInChildren<LocText>();
						string label = ViewLabel();
						if (text != null && text.text != label)
							text.SetText(label);
						if (btn.transform.GetSiblingIndex() != 0)
							btn.transform.SetAsFirstSibling();
					}
				}

				if (perPlayer && !currentSelectedVisible && firstVisible != null && screen.CurrentlySelectedMinion != firstVisible)
				{
					screen.CurrentlySelectedMinion = firstVisible;
				}
			}
			catch (System.Exception ex)
			{
				if (!_warned)
				{
					_warned = true;
					DebugConsole.LogWarning($"[PerPlayer] SkillsScreen filter failed (shown once): {ex.Message}");
				}
			}
		}

		private static void EnsureButton(KScreen screen, GameObject parent, bool perPlayer)
		{
			if (_buttons.TryGetValue(screen, out var existing) && existing != null)
				return;
			_buttons.Remove(screen);
			if (!perPlayer || parent == null)
				return;

			var found = parent.transform.Find(ButtonName);
			if (found != null)
			{
				_buttons[screen] = found.gameObject;
				return;
			}

			var button = new PButton(ButtonName)
			{
				Text = ViewLabel(),
				ToolTip = PER_PLAYER.TABLE_VIEW_TOOLTIP,
				Margin = new RectOffset(10, 10, 5, 5),
				FlexSize = new Vector2(1f, 0f),
				OnClick = _ => NextView(),
			};
			button.SetKleiBlueStyle();
			_buttons[screen] = button.AddTo(parent, 0);
		}
	}
}
