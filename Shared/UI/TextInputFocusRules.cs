#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace Shared.UI
{
	/// <summary>
	/// Pure decisions behind the text-input focus guard and its diagnostics (no Unity types, so the core tests run them).
	/// </summary>
	public static class TextInputFocusRules
	{
		/// <summary>
		/// A programmatic <c>Selectable.Select()</c> moves the EventSystem selection, which deselects (and ends) the text
		/// field the player is typing in. Player clicks never go through <c>Select()</c> (pointer events call
		/// <c>EventSystem.SetSelectedGameObject</c> directly), so while a text field owns the keyboard every
		/// <c>Select()</c> of something that is not itself a text field is code moving the focus away: block it.
		/// Selecting another text field (a rename bar opening, a search box) or the object that is already selected stays allowed.
		/// </summary>
		public static bool ShouldBlockProgrammaticSelect(bool textInputOwnsKeyboard, bool targetIsTextInput, bool targetIsAlreadySelected)
			=> textInputOwnsKeyboard && !targetIsTextInput && !targetIsAlreadySelected;

		/// <summary>
		/// A focus loss or text change is the player's own doing when Return / Enter / Escape / Tab went down this frame,
		/// a mouse button is down / changed this frame (clicking elsewhere), or the window is not focused (alt-tab).
		/// </summary>
		public static bool IsUserInitiated(bool commitOrCancelKey, bool mouseButtonActivity, bool applicationFocused)
			=> commitOrCancelKey || mouseButtonActivity || !applicationFocused;

		/// <summary>
		/// The IME composition was thrown away by the game rather than committed or edited by the player: it was
		/// non-empty last frame, is empty now, and the game no longer asks for the IME (TMP sets the mode to On only while
		/// a field is focused; Moono cancels the composition the frame the mode stops being On).
		/// </summary>
		public static bool IsCompositionDropped(int previousCompositionLength, int currentCompositionLength, bool imeModeOn)
			=> previousCompositionLength > 0 && currentCompositionLength == 0 && !imeModeOn;
	}

	/// <summary>
	/// Rate limiter for warnings: the first <c>burst</c> pass, then at most one per <c>intervalSeconds</c>.
	/// Suppressed calls are counted and reported (then reset) by the next one that passes.
	/// </summary>
	public sealed class DiagRateLimiter
	{
		private readonly int _burst;
		private readonly double _intervalSeconds;
		private int _passed;
		private double _lastPassAt = double.NegativeInfinity;
		private int _suppressed;

		public DiagRateLimiter(int burst, double intervalSeconds)
		{
			_burst = Math.Max(0, burst);
			_intervalSeconds = Math.Max(0, intervalSeconds);
		}

		public int TotalPassed => _passed;

		/// <summary>True if this event may be logged now; <paramref name="suppressedSinceLast"/> is how many were dropped since the last one that passed.</summary>
		public bool TryPass(double now, out int suppressedSinceLast)
		{
			if (_passed < _burst || now - _lastPassAt >= _intervalSeconds)
			{
				_passed++;
				_lastPassAt = now;
				suppressedSinceLast = _suppressed;
				_suppressed = 0;
				return true;
			}
			_suppressed++;
			suppressedSinceLast = 0;
			return false;
		}
	}

	/// <summary>
	/// Fixed-size ring of (time, name) for "what was dispatched in the last N ms". Adding never allocates.
	/// </summary>
	public sealed class RecentNameRing
	{
		private readonly double[] _times;
		private readonly string?[] _names;
		private int _next;
		private int _count;

		public RecentNameRing(int capacity)
		{
			int size = Math.Max(1, capacity);
			_times = new double[size];
			_names = new string?[size];
		}

		public int Count => _count;

		public void Add(double time, string? name)
		{
			if (string.IsNullOrEmpty(name))
				return;
			_times[_next] = time;
			_names[_next] = name;
			_next = (_next + 1) % _times.Length;
			if (_count < _times.Length)
				_count++;
		}

		/// <summary>"A×2, B×1" for the entries in (now - windowSeconds, now], newest name first; "none" when empty.</summary>
		public string Summarize(double now, double windowSeconds, int maxNames = 12)
		{
			var counts = new Dictionary<string, int>(StringComparer.Ordinal);
			var order = new List<string>();
			for (int i = 0; i < _count; i++)
			{
				int idx = (_next - 1 - i + _times.Length) % _times.Length;
				double age = now - _times[idx];
				if (age < 0 || age > windowSeconds)
					continue;
				string name = _names[idx]!;
				if (counts.TryGetValue(name, out int n))
					counts[name] = n + 1;
				else
				{
					counts[name] = 1;
					order.Add(name);
				}
			}
			if (order.Count == 0)
				return "none";
			var sb = new StringBuilder();
			for (int i = 0; i < order.Count && i < maxNames; i++)
			{
				if (i > 0)
					sb.Append(", ");
				sb.Append(order[i]).Append('×').Append(counts[order[i]]);
			}
			if (order.Count > maxNames)
				sb.Append(", +").Append(order.Count - maxNames).Append(" more");
			return sb.ToString();
		}
	}
}
