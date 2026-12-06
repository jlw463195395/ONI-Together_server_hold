using ONI_Together.DebugTools;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;
using PER_PLAYER = ONI_Together.STRINGS.UI.PER_PLAYER;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// M6 schedule screen: shows the viewed player's schedules (plus shared ones and any holding their duplicants); a button
	/// at the top switches to the next player and then to everybody. Entries are hidden, not removed, so vanilla's index
	/// mapping (scheduleEntries[i] = schedules[i], used by the schedule packets) stays intact. Never throws.
	/// </summary>
	internal static class ScheduleUi
	{
		private const string ButtonName = "OniTogether_ScheduleView";
		private static string _view;
		private static string _duplicateSourceOwner;
		private static GameObject _button;
		private static ScheduleScreen _buttonScreen;
		private static bool _warned;

		/// <summary>True while the screen's add or duplicate button runs (the new schedule belongs to the viewed player).</summary>
		public static bool CreatingFromScreen { get; private set; }

		/// <summary>The viewed owner key, or <see cref="ScheduleRules.ViewAll"/>. Defaults to the local player (a dedicated server: all).</summary>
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

		public static void SetView(string view)
		{
			_view = view;
			Refresh();
		}

		public static void NextView() => SetView(ScheduleRules.NextView(PerPlayerOwnership.ViewOwners(), CurrentView));

		public static void Reset()
		{
			_view = null;
			if (_button != null)
				Object.Destroy(_button);
			_button = null;
			_buttonScreen = null;
			PlayerSchedulePatches.ScheduleScreen_OnSchedulesChanged_Patch.Reset();
		}

		public static void BeginScreenCreate(string sourceOwner)
		{
			CreatingFromScreen = true;
			_duplicateSourceOwner = sourceOwner;
		}

		public static void EndScreenCreate()
		{
			CreatingFromScreen = false;
			_duplicateSourceOwner = null;
		}

		/// <summary>Owner of a schedule made with the screen's buttons: the viewed player; in the "all" view the duplicated
		/// schedule's owner or the local player.</summary>
		public static string OwnerForNewSchedule()
		{
			if (!PlayerScheduleState.Active)
				return null;
			string view = CurrentView;
			if (view != ScheduleRules.ViewAll)
				return view;
			return !string.IsNullOrEmpty(_duplicateSourceOwner) ? _duplicateSourceOwner : PerPlayerOwnership.LocalKey;
		}

		public static bool IsVisible(Schedule schedule)
		{
			var state = PlayerScheduleState.Instance;
			if (state == null || !state.IsPerPlayer)
				return true;
			string view = CurrentView;
			string owner = state.OwnerOf(schedule);
			return ScheduleRules.IsVisible(state.Mode, view, owner, owner != null && owner != view && PlayerScheduleState.HoldsDupeOf(schedule, view));
		}

		public static string ViewLabel()
		{
			string view = CurrentView;
			return view == ScheduleRules.ViewAll ? PER_PLAYER.SCHEDULE_VIEW_ALL.ToString() : string.Format(PER_PLAYER.SCHEDULE_VIEW, PerPlayerOwnership.NameOf(view));
		}

		/// <summary>Updates the view button and hides the entries outside the view.</summary>
		public static void Refresh()
		{
			try
			{
				var screen = ScheduleScreen.Instance;
				if (screen == null || screen.scheduleEntries == null)
					return;
				bool perPlayer = PlayerScheduleState.Active;
				EnsureButton(screen, perPlayer);
				bool renamingAny = PlayerSchedulePatches.ScheduleScreen_OnSchedulesChanged_Patch.HasActiveRenameInput(screen);
				if (_button != null)
				{
					_button.SetActive(perPlayer);
					var text = _button.GetComponentInChildren<LocText>();
					if (perPlayer && text != null)
						text.SetText(ViewLabel());
					if (!renamingAny)
						_button.transform.SetAsFirstSibling();
				}
				foreach (var entry in screen.scheduleEntries)
					if (entry != null)
					{
						var inputGo = entry.GetNameInputField();
						bool entryRenaming = inputGo != null && inputGo.activeInHierarchy;
						entry.gameObject.SetActive(entryRenaming || !perPlayer || IsVisible(entry.schedule));
					}
			}
			catch (System.Exception ex)
			{
				if (!_warned)
				{
					_warned = true;
					DebugConsole.LogWarning($"[PerPlayer] Schedule screen refresh failed (shown once): {ex.Message}");
				}
			}
		}

		private static void EnsureButton(ScheduleScreen screen, bool perPlayer)
		{
			if (_button != null && _buttonScreen == screen)
				return;
			_button = null;
			_buttonScreen = screen;
			if (!perPlayer || screen.scheduleEntryContainer == null)
				return;
			var existing = screen.scheduleEntryContainer.transform.Find(ButtonName);
			if (existing != null)
			{
				_button = existing.gameObject;
				return;
			}
			var button = new PButton(ButtonName)
			{
				Text = ViewLabel(),
				ToolTip = PER_PLAYER.SCHEDULE_VIEW_TOOLTIP,
				Margin = new RectOffset(10, 10, 6, 6),
				FlexSize = new Vector2(1f, 0f),
				OnClick = _ => NextView(),
			};
			button.SetKleiBlueStyle();
			_button = button.AddTo(screen.scheduleEntryContainer, 0);
		}
	}
}
