using System.Collections.Generic;
using ONI_Together.DebugTools;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// Client (perf audit 2026-12-14, A-F12): a loose item without a position component (debris, dropped items) that the
	/// host reports in another cell is moved there over <see cref="DurationSeconds"/> instead of being set there (the
	/// EntityReconciler corrected ~3 items a minute by teleport). Local gravity is stopped for the glide and the item
	/// gets its faller back at the end; a correction longer than <see cref="MaxGlideCells"/> still jumps.
	/// </summary>
	internal static class ScatterGlide
	{
		internal const float DurationSeconds = 0.15f;
		internal const float MaxGlideCells = 3f;

		private struct Glide
		{
			public GameObject Go;
			public Pickupable Pickupable;
			public Vector3 From, To;
			public float Start;
		}

		private static readonly List<Glide> Active = new List<Glide>(16);
		private static GameObject _runner;
		private static long _errors;

		/// <summary>Moves <paramref name="go"/> to the host's <paramref name="position"/>; true when a glide took over the faller.</summary>
		internal static bool MoveTo(GameObject go, Pickupable pickupable, Vector3 position)
		{
			Vector3 from = go.transform.GetPosition();
			int existing = IndexOf(go);
			if (!go.activeInHierarchy || (position - from).sqrMagnitude > MaxGlideCells * MaxGlideCells)
			{
				if (existing >= 0) Active.RemoveAt(existing);
				go.transform.SetPosition(position);
				MotionStats.ScatterSnaps++;
				return false;
			}
			if (GameComps.Gravities.Has(go))
				GameComps.Gravities.Remove(go);
			var glide = new Glide { Go = go, Pickupable = pickupable, From = from, To = position, Start = Time.unscaledTime };
			if (existing >= 0) Active[existing] = glide;
			else Active.Add(glide);
			MotionStats.ScatterGlides++;
			EnsureRunner();
			return true;
		}

		private static int IndexOf(GameObject go)
		{
			for (int i = 0; i < Active.Count; i++)
				if (Active[i].Go == go) return i;
			return -1;
		}

		private static void EnsureRunner()
		{
			if (_runner != null) return;
			_runner = new GameObject("ONI_Together_ScatterGlide");
			Object.DontDestroyOnLoad(_runner);
			_runner.AddComponent<Runner>();
		}

		private static void Tick()
		{
			if (Active.Count == 0) return;
			float now = Time.unscaledTime;
			for (int i = Active.Count - 1; i >= 0; i--)
			{
				var g = Active[i];
				if (g.Go == null || !g.Go.activeInHierarchy || g.Pickupable == null || g.Pickupable.storage != null || ONI_Together.Patches.World.SolidConduitSyncHelper.IsOnSolidConduit(g.Pickupable))
				{
					Active.RemoveAt(i);
					continue;
				}
				float t = (now - g.Start) / DurationSeconds;
				if (t >= 1f)
				{
					g.Go.transform.SetPosition(g.To);
					if (!GameComps.Fallers.Has(g.Go)) GameComps.Fallers.Add(g.Go, Vector2.zero);
					Active.RemoveAt(i);
					continue;
				}
				float s = t * t * (3f - 2f * t); // smoothstep: no jolt at either end
				g.Go.transform.SetPosition(Vector3.Lerp(g.From, g.To, s));
			}
		}

		internal static void Clear() => Active.Clear();

		private sealed class Runner : MonoBehaviour
		{
			private void Update()
			{
				try
				{
					if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
					{
						Active.Clear();
						return;
					}
					Tick();
				}
				catch (System.Exception ex)
				{
					Active.Clear();
					if (++_errors <= 5 || _errors % 600 == 0)
						DebugConsole.LogWarning($"[ScatterGlide] tick failed (#{_errors}): {ex.Message}");
				}
			}
		}
	}
}
