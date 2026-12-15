using System;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Per-planet day clock. With per-world pause on (WorldTimelineState.IsEnabled in a session) every planet's time of
	/// day comes from its own WorldTimelineEntry.ActiveSeconds instead of the global GameClock: schedules, NewDay /
	/// Nighttime / NewBlock for the things on that planet, day-night traits, critters, the cycle sensor, sunlight and the
	/// clock UI of the planet in view. Off (single player, feature off, menu) everything reads GameClock as before.
	///
	/// Clock world: an asteroid with a timeline entry; a rocket interior landed on one uses that asteroid's clock; a
	/// rocket in flight or anything not on a tracked planet uses the global clock. Main thread only.
	/// </summary>
	internal static class WorldClockService
	{
		public const int NoScope = -2;

		internal const int NewDayHash = 631075836;
		internal const int NighttimeHash = -722330267;
		internal const int NewBlockHash = -1215042067;

		private static bool _active;
		private static bool _warned;

		/// <summary>Per-planet clocks are in force (refreshed every frame on the main thread).</summary>
		public static bool IsActive => _active;

		public static void RefreshActive()
		{
			try
			{
				var state = WorldTimelineState.Instance;
				_active = state != null && GameClock.Instance != null && ClusterManager.Instance != null
					&& MultiplayerSession.InActiveSession && state.IsEnabled;
			}
			catch (Exception)
			{
				_active = false;
			}
		}

		public static void Deactivate()
		{
			_active = false;
			ResetBaselines();
		}

		// ---- clock world resolution ----

		/// <summary>The planet whose clock <paramref name="rawWorldId"/> runs on, or -1 for the global clock.</summary>
		public static int ResolveClockWorldId(int rawWorldId)
		{
			if (rawWorldId < 0 || rawWorldId == ClusterManager.INVALID_WORLD_IDX)
				return -1;
			var cm = ClusterManager.Instance;
			var world = cm != null ? cm.GetWorld(rawWorldId) : null;
			if (world == null)
				return -1;
			if (world.IsModuleInterior)
			{
				int parent = world.ParentWorldId;
				if (parent < 0 || parent == rawWorldId || parent == ClusterManager.INVALID_WORLD_IDX)
					return -1; // in flight
				var parentWorld = cm.GetWorld(parent);
				if (parentWorld == null || parentWorld.IsModuleInterior)
					return -1;
				rawWorldId = parent;
			}
			var state = WorldTimelineState.Instance;
			return state != null && state.Model.TryGetEntry(rawWorldId, out var e) && e != null ? rawWorldId : -1;
		}

		/// <summary>Clock world of an entity (state machine instance, component, game object); -1 = global.</summary>
		public static int ClockWorldOf(object ctx)
		{
			if (ctx == null)
				return -1;
			try
			{
				return ResolveClockWorldId(WorldTimelineService.TryResolveWorldId(ctx));
			}
			catch (Exception)
			{
				return -1;
			}
		}

		public static int ViewedClockWorld()
		{
			var cm = ClusterManager.Instance;
			return cm != null ? ResolveClockWorldId(cm.activeWorldId) : -1;
		}

		public static bool TryGetSeconds(int clockWorld, out double seconds)
		{
			seconds = 0.0;
			if (clockWorld < 0)
				return false;
			var state = WorldTimelineState.Instance;
			if (state == null || !state.Model.TryGetEntry(clockWorld, out var e) || e == null)
				return false;
			seconds = e.ActiveSeconds;
			return true;
		}

		/// <summary>Seconds of the clock <paramref name="clockWorld"/> runs on (the global time for -1).</summary>
		public static double SecondsOf(int clockWorld)
		{
			if (TryGetSeconds(clockWorld, out double s))
				return s;
			return GameClock.Instance != null ? GameClock.Instance.GetTimeAsDouble() : 0.0;
		}

		/// <summary>Seconds for an entity, falling back to the open scope and then to the global clock.</summary>
		private static bool TrySecondsFor(object ctx, out double seconds)
		{
			int w = ctx != null ? ClockWorldOf(ctx) : ScopeWorld;
			if (w == NoScope)
				w = -1;
			return TryGetSeconds(w, out seconds);
		}

		// ---- scope: "this code runs for planet w" (schedule queries, event dispatch, UI of a selected object) ----

		private static readonly int[] _scope = new int[32];
		private static int _depth;

		/// <summary>The planet of the innermost open scope, -1 for an explicit global scope, <see cref="NoScope"/> for none.</summary>
		public static int ScopeWorld => _depth > 0 && _depth <= _scope.Length ? _scope[_depth - 1] : NoScope;

		public static void Push(int clockWorld)
		{
			if (_depth < _scope.Length)
				_scope[_depth] = clockWorld;
			_depth++;
		}

		public static void Pop()
		{
			if (_depth > 0)
				_depth--;
		}

		/// <summary>Harmony prefix helper: opens a scope for <paramref name="ctx"/> when the clocks are active.</summary>
		public static bool PushFor(object ctx)
		{
			if (!_active)
				return false;
			Push(ClockWorldOf(ctx));
			return true;
		}

		// ---- IL shims (WorldClockIl rewrites GameClock calls in the listed vanilla methods to these) ----

		public static float EntityCyclePct(GameClock clock, object ctx)
			=> _active && TrySecondsFor(ctx, out double s) ? WorldClockMath.GetCyclePct(s) : clock.GetCurrentCycleAsPercentage();

		public static float EntityTimeInCycle(GameClock clock, object ctx)
			=> _active && TrySecondsFor(ctx, out double s) ? WorldClockMath.GetTimeInCycle(s) : clock.GetTimeSinceStartOfCycle();

		public static bool EntityIsNight(GameClock clock, object ctx)
			=> _active && TrySecondsFor(ctx, out double s) ? WorldClockMath.IsNight(s) : clock.IsNighttime();

		public static float ScopedCyclePct(GameClock clock) => EntityCyclePct(clock, null);

		public static float ScopedTimeInCycle(GameClock clock) => EntityTimeInCycle(clock, null);

		public static bool ScopedIsNight(GameClock clock) => EntityIsNight(clock, null);

		public static float ViewedCyclePct(GameClock clock)
			=> _active && TryGetSeconds(ViewedClockWorld(), out double s) ? WorldClockMath.GetCyclePct(s) : clock.GetCurrentCycleAsPercentage();

		public static float ViewedTimeInCycle(GameClock clock)
			=> _active && TryGetSeconds(ViewedClockWorld(), out double s) ? WorldClockMath.GetTimeInCycle(s) : clock.GetTimeSinceStartOfCycle();

		public static bool ViewedIsNight(GameClock clock)
			=> _active && TryGetSeconds(ViewedClockWorld(), out double s) ? WorldClockMath.IsNight(s) : clock.IsNighttime();

		public static int ViewedCycle(GameClock clock)
			=> _active && TryGetSeconds(ViewedClockWorld(), out double s) ? WorldClockMath.GetCycleIndex(s) : clock.GetCycle();

		/// <summary>Replaces GameUtil.GetCurrentCycle() (1-based) in the clock UI.</summary>
		public static int ViewedCurrentCycle()
		{
			var clock = GameClock.Instance;
			return clock == null ? 1 : ViewedCycle(clock) + 1;
		}

		// ---- schedules ----

		/// <summary>The planet whose schedule hour is being ticked (Schedule.Tick filters its duplicants), NoScope if none.</summary>
		public static int TickWorld { get; private set; } = NoScope;

		private struct HourMark
		{
			public double Seconds;
			public int Hour;
		}

		private static readonly Dictionary<int, HourMark> _lastHour = new Dictionary<int, HourMark>();
		private static readonly List<int> _worldScratch = new List<int>(16);
		private static readonly HashSet<int> _scheduleWorlds = new HashSet<int>();

		/// <summary>Block index of <paramref name="schedule"/> on <paramref name="clockWorld"/> (-1: global clock).</summary>
		public static int BlockIdxFor(Schedule schedule, int clockWorld)
		{
			int count = schedule?.blocks != null ? schedule.blocks.Count : WorldClockMath.BlocksPerCycle;
			return WorldClockMath.GetBlockIdx(SecondsOf(clockWorld), count);
		}

		/// <summary>The planet a schedule query without a scope is about: the first living assignee's, else the one in view.</summary>
		public static int DefaultWorldFor(Schedule schedule)
		{
			var assigned = schedule?.assigned;
			if (assigned != null)
			{
				for (int i = 0; i < assigned.Count; i++)
				{
					var s = assigned[i]?.Get();
					if (s != null)
						return ClockWorldOf(s);
				}
			}
			return ViewedClockWorld();
		}

		/// <summary>
		/// Replaces ScheduleManager.Sim33ms: each planet (and the global clock, for duplicants in flight) changes hour on
		/// its own, and only the duplicants on that planet get the schedule tick.
		/// </summary>
		public static void TickSchedules(ScheduleManager manager)
		{
			var schedules = manager?.GetSchedules();
			if (schedules == null || schedules.Count == 0)
				return;

			_worldScratch.Clear();
			_worldScratch.Add(-1);
			var state = WorldTimelineState.Instance;
			if (state != null)
			{
				foreach (var e in state.Model.LiveEntries)
				{
					if (e != null && !e.IsPaused)
						_worldScratch.Add(e.WorldId);
				}
			}

			for (int i = 0; i < _worldScratch.Count; i++)
			{
				int w = _worldScratch[i];
				double seconds = SecondsOf(w);
				int hour = WorldClockMath.GetHour(seconds);
				bool known = _lastHour.TryGetValue(w, out var mark);
				_lastHour[w] = new HourMark { Seconds = seconds, Hour = hour };
				// First sample, a clock that went back (rollback, snap) or jumped by more than a cycle: new baseline only.
				if (!known || seconds < mark.Seconds - 0.001 || seconds - mark.Seconds > WorldClockMath.SecondsPerCycle || mark.Hour == hour)
					continue;

				for (int j = 0; j < schedules.Count; j++)
				{
					var schedule = schedules[j];
					if (schedule != null && HasAssigneeOn(schedule, w))
						TickScheduleOn(schedule, w);
				}
			}
			UpdateTimetableRows(schedules);
		}

		private static bool HasAssigneeOn(Schedule schedule, int clockWorld)
		{
			var assigned = schedule.assigned;
			if (assigned == null)
				return false;
			for (int i = 0; i < assigned.Count; i++)
			{
				var s = assigned[i]?.Get();
				if (s != null && ClockWorldOf(s) == clockWorld)
					return true;
			}
			return false;
		}

		private static void TickScheduleOn(Schedule schedule, int clockWorld)
		{
			int prevTick = TickWorld;
			TickWorld = clockWorld;
			Push(clockWorld);
			try
			{
				schedule.Tick();
			}
			catch (Exception ex)
			{
				WarnOnce("schedule tick", ex);
			}
			finally
			{
				Pop();
				TickWorld = prevTick;
			}
		}

		/// <summary>Schedule.Tick prefix during a per-planet tick: the duplicants elsewhere sit this hour out.</summary>
		public static List<Ref<Schedulable>> FilterAssignedForTick(Schedule schedule)
		{
			if (TickWorld == NoScope || schedule?.assigned == null)
				return null;
			var all = new List<Ref<Schedulable>>(schedule.assigned);
			schedule.assigned.Clear();
			for (int i = 0; i < all.Count; i++)
			{
				var s = all[i]?.Get();
				if (s != null && ClockWorldOf(s) == TickWorld)
					schedule.assigned.Add(all[i]);
			}
			return all;
		}

		public static void RestoreAssigned(Schedule schedule, List<Ref<Schedulable>> all)
		{
			if (all == null || schedule?.assigned == null)
				return;
			schedule.assigned.Clear();
			schedule.assigned.AddRange(all);
		}

		/// <summary>The schedule alarm and notification only for the local player's planets or the one in view.</summary>
		public static bool ShouldPlayAlarm()
		{
			int w = TickWorld;
			if (!_active || w == NoScope || w < 0)
				return true;
			try
			{
				return w == ViewedClockWorld() || PerPlayerOwnership.IsWorldRelevantToLocalPlayer(w);
			}
			catch (Exception)
			{
				return true;
			}
		}

		/// <summary>Multi-day schedules: keep the vanilla row counter on the row of the planet the schedule screen shows.</summary>
		private static void UpdateTimetableRows(List<Schedule> schedules)
		{
			int viewed = ViewedClockWorld();
			for (int i = 0; i < schedules.Count; i++)
			{
				var schedule = schedules[i];
				int count = schedule?.blocks != null ? schedule.blocks.Count : 0;
				int days = count / WorldClockMath.BlocksPerCycle;
				if (days < 2)
					continue;
				int w = HasAssigneeOn(schedule, viewed) ? viewed : DefaultWorldFor(schedule);
				int row = BlockIdxFor(schedule, w) / WorldClockMath.BlocksPerCycle;
				if (row < 0 || row >= days || schedule.ProgressTimetableIdx == row)
					continue;
				schedule.ProgressTimetableIdx = row;
				try
				{
					if (ScheduleScreen.Instance != null)
						ScheduleScreen.Instance.OnChangeCurrentTimetable();
				}
				catch (Exception ex)
				{
					WarnOnce("timetable row", ex);
				}
			}
		}

		// ---- NewDay / Nighttime / NewBlock per planet ----

		/// <summary>0: no routing; 1: the global GameClock is triggering; 2: a planet's own clock is (RouteWorld).</summary>
		internal static int RouteMode;
		internal static int RouteWorld = -1;

		private static readonly Dictionary<Type, bool> _worldBoundTypes = new Dictionary<Type, bool>();
		private static readonly Dictionary<int, double> _lastEventSeconds = new Dictionary<int, double>();
		private static readonly GameClock.GameClockBlockEventData _blockData = new GameClock.GameClockBlockEventData();

		/// <summary>
		/// Subscribers to the global clock that belong to one entity on one planet. Everything else (reports, story,
		/// achievements, space POIs, other mods) keeps the global events.
		/// </summary>
		private static bool IsWorldBound(Type type)
		{
			if (type == null)
				return false;
			if (_worldBoundTypes.TryGetValue(type, out bool bound))
				return bound;
			var owner = type.DeclaringType;
			bound = typeof(Operational).IsAssignableFrom(type)
				|| type == typeof(GermExposureMonitor.Instance)
				|| owner == typeof(DecorMonitor)
				|| owner == typeof(TiredMonitor)
				|| owner == typeof(TaskAvailabilityMonitor)
				|| owner == typeof(MoltDropperMonitor)
				|| owner == typeof(RationMonitor)
				|| owner == typeof(Reactor)
				|| owner == typeof(ConduitSleepStates)
				|| owner == typeof(ConduitSleepMonitor)
				|| owner == typeof(BeeHive)
				|| owner == typeof(BeeHiveMonitor);
			_worldBoundTypes[type] = bound;
			return bound;
		}

		/// <summary>EventSystem.Entry.Invoke prefix: is this subscriber reached by the clock event being triggered now?</summary>
		public static bool ShouldDeliver(ref EventSystem.Entry entry)
		{
			int hash = entry.hash;
			if (hash != NewDayHash && hash != NighttimeHash && hash != NewBlockHash)
				return true;
			try
			{
				object owner = entry.extended ? entry.context : entry.handler?.Target;
				int w = owner != null && IsWorldBound(owner.GetType()) ? ClockWorldOf(owner) : -1;
				// Global clock: everything without a planet clock. A planet clock: only that planet's subscribers.
				return RouteMode == 1 ? w < 0 : w >= 0 && w == RouteWorld;
			}
			catch (Exception ex)
			{
				WarnOnce("event routing", ex);
				return RouteMode == 1;
			}
		}

		/// <summary>After every clock advance (host and client): fire each planet's own NewDay / Nighttime / NewBlock.</summary>
		public static void DispatchWorldEvents()
		{
			var state = WorldTimelineState.Instance;
			var clock = GameClock.Instance;
			if (!_active || state == null || clock == null)
				return;

			_worldScratch.Clear();
			foreach (var e in state.Model.LiveEntries)
			{
				if (e != null)
					_worldScratch.Add(e.WorldId);
			}

			for (int i = 0; i < _worldScratch.Count; i++)
			{
				int w = _worldScratch[i];
				if (!TryGetSeconds(w, out double after))
					continue;
				bool known = _lastEventSeconds.TryGetValue(w, out double before);
				_lastEventSeconds[w] = after;
				if (!known || after < before - 0.001 || after - before > WorldClockMath.SecondsPerCycle)
					continue;

				WorldClockMath.Crossings(before, after, out bool newDay, out bool night, out bool newBlock);
				if (newDay)
					Fire(clock, w, NewDayHash, null);
				if (night)
					Fire(clock, w, NighttimeHash, null);
				if (newBlock)
				{
					_blockData.block = WorldClockMath.GetBlock(after);
					Fire(clock, w, NewBlockHash, _blockData);
				}
			}
		}

		private static void Fire(GameClock clock, int clockWorld, int hash, object data)
		{
			int prevMode = RouteMode;
			int prevWorld = RouteWorld;
			RouteMode = 2;
			RouteWorld = clockWorld;
			Push(clockWorld);
			try
			{
				clock.Trigger(hash, data);
			}
			catch (Exception ex)
			{
				WarnOnce("planet clock event", ex);
			}
			finally
			{
				Pop();
				RouteMode = prevMode;
				RouteWorld = prevWorld;
			}
		}

		/// <summary>New baselines after a load, a rollback, a migration or a clock snap: no event or tick fires for the jump.</summary>
		public static void ResetBaselines()
		{
			_lastHour.Clear();
			_lastEventSeconds.Clear();
		}

		/// <summary>One planet's clock was snapped (client correction): its next sample is a new baseline.</summary>
		public static void ResetBaselines(int clockWorld)
		{
			_lastHour.Remove(clockWorld);
			_lastEventSeconds.Remove(clockWorld);
		}

		internal static void WarnOnce(string what, Exception ex)
		{
			if (_warned)
				return;
			_warned = true;
			DebugConsole.LogWarning($"[WorldClock] {what} failed (shown once): {ex.Message}");
		}
	}
}
