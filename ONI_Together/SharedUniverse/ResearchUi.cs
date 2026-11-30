using System.Collections.Generic;
using System.Globalization;
using ONI_Together.DebugTools;
using PeterHan.PLib.UI;
using Shared.SharedUniverse;
using UnityEngine;
using UnityEngine.UI;
using PER_PLAYER = ONI_Together.STRINGS.UI.PER_PLAYER;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// M6 research screen additions: vanilla already shows the local queue (it is mirrored into vanilla's queue); a label at
	/// the top of the screen adds what the other players research and where unclaimed worlds' points go. Never throws.
	/// </summary>
	internal static class ResearchUi
	{
		private const string LabelName = "OniTogether_PerPlayerResearch";
		private static GameObject _label;
		private static ResearchScreen _labelScreen;
		private static bool _warned;

		private static ResearchScreen Screen => ManagementMenu.Instance != null ? ManagementMenu.Instance.researchScreen : null;

		/// <summary>Deselects the entries of vanilla's current queue (before the mirror replaces it).</summary>
		public static void DeselectQueue()
		{
			try
			{
				var screen = Screen;
				if (screen != null && screen.entryMap != null)
					screen.CancelResearch();
			}
			catch (System.Exception ex)
			{
				Warn("deselect", ex);
			}
		}

		/// <summary>Redraws the progress bars after the host's points arrived.</summary>
		public static void RefreshProgress()
		{
			try
			{
				var screen = Screen;
				if (screen != null && screen.entryMap != null)
					screen.UpdateProgressBars();
			}
			catch (System.Exception ex)
			{
				Warn("progress", ex);
			}
		}

		private static float _lastRefresh = -10f;

		/// <summary>
		/// Updates (and on first use creates) the label; hides it in global mode. Only while the screen is shown;
		/// <paramref name="throttled"/> (points arriving) at most twice a second. False when it skipped a throttled update.
		/// </summary>
		public static bool Refresh(bool throttled = false)
		{
			try
			{
				var screen = Screen;
				if (screen == null || !screen.IsScreenActive())
					return true;
				if (throttled && UnityEngine.Time.unscaledTime - _lastRefresh < 0.5f)
					return false;
				_lastRefresh = UnityEngine.Time.unscaledTime;
				var state = PlayerResearchState.Instance;
				bool show = state != null && state.IsPerPlayer;
				if (!show)
				{
					if (_label != null)
						_label.SetActive(false);
					return true;
				}
				if (_label == null || _labelScreen != screen)
					Create(screen);
				if (_label == null)
					return true;
				_label.SetActive(true);
				var text = _label.GetComponentInChildren<LocText>();
				if (text != null)
					text.SetText(BuildText(state));
				_label.transform.SetAsLastSibling();
			}
			catch (System.Exception ex)
			{
				Warn("label", ex);
			}
			return true;
		}

		public static string BuildText(PlayerResearchState state)
		{
			string local = PerPlayerOwnership.LocalKey;
			string own = state.DisplayOwner();
			var lines = new List<string> { string.Format(PER_PLAYER.RESEARCH_YOURS, DescribeOwner(state, own)) };
			var others = new List<string>();
			foreach (var e in state.Model.Entries())
			{
				if (e.Key == own)
					continue;
				others.Add(PerPlayerOwnership.NameOf(e.Key) + ": " + DescribeOwner(state, e.Key));
			}
			lines.Add(others.Count > 0 ? string.Format(PER_PLAYER.RESEARCH_OTHERS, string.Join(", ", others)) : PER_PLAYER.RESEARCH_OTHERS_NONE.ToString());
			string def = state.DefaultOwner();
			if (def != own || local.Length == 0)
				lines.Add(string.Format(PER_PLAYER.RESEARCH_ROUTING, PerPlayerOwnership.NameOf(def)));
			return string.Join("\n", lines);
		}

		private static string DescribeOwner(PlayerResearchState state, string owner)
		{
			string target = state.Model.TargetOf(owner);
			var active = state.ActiveInstanceOf(owner);
			if (string.IsNullOrEmpty(target) || active == null)
				return PER_PLAYER.RESEARCH_NONE;
			return string.Format(PER_PLAYER.RESEARCH_TARGET_FORMAT, TechName(target), active.tech.Name,
				PlayerResearchState.Percent(active).ToString("0", CultureInfo.InvariantCulture));
		}

		private static string TechName(string id) => Db.Get().Techs.TryGet(id)?.Name ?? id;

		private static void Create(ResearchScreen screen)
		{
			if (_label != null)
				Object.Destroy(_label);
			_label = null;
			_labelScreen = screen;
			var go = new PLabel(LabelName)
			{
				Text = string.Empty,
				TextStyle = PUITuning.Fonts.UILightStyle,
				TextAlignment = TextAnchor.UpperLeft,
				BackColor = new Color(0f, 0f, 0f, 0.6f),
				Margin = new RectOffset(10, 10, 6, 6),
			}.Build();
			go.transform.SetParent(screen.transform, false);
			var layout = go.GetComponent<LayoutElement>() ?? go.AddComponent<LayoutElement>();
			layout.ignoreLayout = true;
			var rt = go.GetComponent<RectTransform>();
			rt.anchorMin = new Vector2(0.5f, 1f);
			rt.anchorMax = new Vector2(0.5f, 1f);
			rt.pivot = new Vector2(0.5f, 1f);
			rt.anchoredPosition = new Vector2(0f, -64f);
			var fitter = go.GetComponent<ContentSizeFitter>() ?? go.AddComponent<ContentSizeFitter>();
			fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;
			fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
			_label = go;
		}

		private static void Warn(string what, System.Exception ex)
		{
			if (_warned)
				return;
			_warned = true;
			DebugConsole.LogWarning($"[PerPlayer] Research screen {what} failed (shown once): {ex.Message}");
		}
	}
}
