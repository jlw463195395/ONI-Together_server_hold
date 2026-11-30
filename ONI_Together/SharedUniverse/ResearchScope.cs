using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// M6: while a research station's own code runs, vanilla's <c>Research.activeResearch</c> is the tech of the station
	/// world's owner, so vanilla's checks (is research selected, does it need my point type, percent done, stop working)
	/// answer for that player. Scopes nest (a station's handler triggers other stations); leaving the outermost one puts
	/// vanilla's own value back and runs the research state's deferred mirror/broadcast. Only active in per-player mode.
	/// </summary>
	internal static class ResearchScope
	{
		private struct Frame
		{
			public TechInstance Saved;
			public string Owner;
		}

		private static readonly List<Frame> Frames = new List<Frame>();

		public static int Depth => Frames.Count;

		/// <summary>Owner whose research the innermost open scope shows, or null outside any scope.</summary>
		public static string CurrentOwner => Frames.Count > 0 ? Frames[Frames.Count - 1].Owner : null;

		/// <returns>True when a scope was opened (the caller must <see cref="Exit"/>).</returns>
		public static bool Enter(GameObject station)
		{
			var state = PlayerResearchState.Instance;
			var research = Research.Instance;
			if (state == null || research == null || station == null || !state.IsPerPlayer)
				return false;
			string owner = state.RouteOwner(station.GetMyWorldId());
			Frames.Add(new Frame { Saved = research.activeResearch, Owner = owner });
			research.activeResearch = state.ActiveInstanceOf(owner);
			return true;
		}

		public static void Exit()
		{
			if (Frames.Count == 0)
				return;
			var frame = Frames[Frames.Count - 1];
			Frames.RemoveAt(Frames.Count - 1);
			var research = Research.Instance;
			if (research != null)
				research.activeResearch = frame.Saved;
			if (Frames.Count == 0)
				PlayerResearchState.Instance?.Flush();
		}

		/// <summary>The innermost owner's research moved on (a tech finished inside the scope).</summary>
		public static void RefreshTop()
		{
			var state = PlayerResearchState.Instance;
			var research = Research.Instance;
			if (Frames.Count == 0 || state == null || research == null)
				return;
			research.activeResearch = state.ActiveInstanceOf(Frames[Frames.Count - 1].Owner);
		}

		/// <summary>Vanilla changed its own active research while scopes were open: that is the value to restore at the end.</summary>
		public static void OnVanillaActiveChanged(TechInstance vanillaActive)
		{
			if (Frames.Count == 0)
				return;
			var bottom = Frames[0];
			bottom.Saved = vanillaActive;
			Frames[0] = bottom;
			RefreshTop();
		}

		/// <summary>Shows vanilla's own value (the local queue) for the duration, e.g. while notifying the UI.</summary>
		public static OuterView Outer() => new OuterView(Frames.Count > 0);

		public static void Reset() => Frames.Clear();

		public readonly struct OuterView : System.IDisposable
		{
			private readonly bool _active;

			public OuterView(bool active)
			{
				_active = active;
				var research = Research.Instance;
				if (active && research != null)
					research.activeResearch = Frames[0].Saved;
			}

			public void Dispose()
			{
				if (_active)
					RefreshTop();
			}
		}
	}
}
