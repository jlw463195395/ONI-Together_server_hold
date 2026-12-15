using System;
using System.Collections.Generic;
using Shared.SharedUniverse;

/// <summary>
/// Per-planet day clock (Shared/SharedUniverse/WorldClockMath.cs, WorldTimelineModel clock helpers).
/// 2026-12-15: a paused planet's duplicants skipped bath / rest / bed after resuming because every phase system read the
/// global clock, and the global NewDay set every duplicant on a paused planet to DecorMinus1.
/// </summary>
internal static class WorldClockTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("world clock: cycle, time in cycle, percent, hour and block at 0 / 525 / 599.99 / 600 s", Boundaries),
		("world clock: night starts at 87.5 % (525 s) and ends at the next cycle", Night),
		("world clock: bad input (negative, NaN, infinity) reads as the start of cycle 0", BadInput),
		("world clock: a 24-block schedule follows the hour, a bionic 72-block one the cycle modulo 3", BlockIndex),
		("world clock: the previous block wraps to the last block of the schedule", PreviousBlock),
		("world clock: migration keeps the planet's cycle and takes the global time of day", AlignPhase),
		("world clock: sunlight follows sin over the day and is 0 at night or in an eclipse", Sunlight),
		("world clock: a client closes small errors smoothly and snaps big ones and pause changes", ClientBlend),
		("world clock: crossings fire NewDay, Nighttime and NewBlock once per boundary", Crossings),
		("world clock: a paused planet's day stands still while the others run", PausedWorldStandsStill),
		("world clock: the model migration aligns every planet once and keeps cycles", ModelAlign),
	};

	private static void Expect(bool condition, string what)
	{
		if (!condition)
			throw new Exception(what);
	}

	private static void Near(double expected, double actual, double eps, string what)
		=> Expect(Math.Abs(expected - actual) <= eps, $"{what}: expected {expected}, got {actual}");

	private static void Boundaries()
	{
		Expect(WorldClockMath.GetCycleIndex(0) == 0, "cycle at 0");
		Expect(WorldClockMath.GetCycleIndex(599.99) == 0, "cycle at 599.99");
		Expect(WorldClockMath.GetCycleIndex(600) == 1, "cycle at 600");
		Expect(WorldClockMath.GetCycleIndex(618 * 600.0 + 1) == 618, "cycle 618");
		Near(0, WorldClockMath.GetTimeInCycle(600), 1e-4, "time in cycle at 600");
		Near(525, WorldClockMath.GetTimeInCycle(1125), 1e-3, "time in cycle at 1125");
		Near(0.875, WorldClockMath.GetCyclePct(525), 1e-6, "pct at 525");
		Expect(WorldClockMath.GetCyclePct(599.99) < 1f, "pct below 1");
		Expect(WorldClockMath.GetHour(0) == 0 && WorldClockMath.GetHour(24.99) == 0 && WorldClockMath.GetHour(25) == 1, "hours of 25 s");
		Expect(WorldClockMath.GetHour(599.99) == 23 && WorldClockMath.GetHour(600) == 0, "last hour and wrap");
		Expect(WorldClockMath.GetBlock(524.9) == 20 && WorldClockMath.GetBlock(525) == 21, "block 21 starts the night");
		// Large clocks (cycle 1000+) still split exactly.
		Expect(WorldClockMath.GetHour(1000 * 600.0 + 300) == 12, "hour at cycle 1000 noon");
	}

	private static void Night()
	{
		Expect(!WorldClockMath.IsNight(524.9), "day just before 525");
		Expect(WorldClockMath.IsNight(525), "night at 525");
		Expect(WorldClockMath.IsNight(599.9), "night at 599.9");
		Expect(!WorldClockMath.IsNight(600), "day at 600");
	}

	private static void BadInput()
	{
		foreach (double bad in new[] { -5.0, double.NaN, double.PositiveInfinity, double.NegativeInfinity })
		{
			Expect(WorldClockMath.GetCycleIndex(bad) == 0, $"cycle of {bad}");
			Expect(WorldClockMath.GetTimeInCycle(bad) == 0f, $"time of {bad}");
			Expect(!WorldClockMath.IsNight(bad), $"night of {bad}");
		}
	}

	private static void BlockIndex()
	{
		Expect(WorldClockMath.GetBlockIdx(300, 24) == 12, "24 blocks: noon");
		Expect(WorldClockMath.GetBlockIdx(600 * 5 + 300, 24) == 12, "24 blocks: noon of cycle 5");
		// Bionic: 72 blocks = 3 rows; row = cycle % 3.
		Expect(WorldClockMath.GetBlockIdx(300, 72) == 12, "72 blocks: cycle 0 row 0");
		Expect(WorldClockMath.GetBlockIdx(600 + 300, 72) == 36, "72 blocks: cycle 1 row 1");
		Expect(WorldClockMath.GetBlockIdx(1200 + 599.99, 72) == 71, "72 blocks: cycle 2 last block");
		Expect(WorldClockMath.GetBlockIdx(1800, 72) == 0, "72 blocks: cycle 3 wraps to row 0");
		for (double t = 0; t < 600 * 9; t += 7.3)
		{
			int idx = WorldClockMath.GetBlockIdx(t, 72);
			Expect(idx >= 0 && idx < 72, $"72 blocks in range at {t}");
		}
		// A planet that stood still for 2.5 cycles is on its own row, not the global one.
		Expect(WorldClockMath.GetBlockIdx(600 * 10 + 100, 72) != WorldClockMath.GetBlockIdx(600 * 12.5 + 100, 72), "rows differ per planet");
	}

	private static void PreviousBlock()
	{
		Expect(WorldClockMath.PreviousBlockIdx(0, 24) == 23, "wrap 24");
		Expect(WorldClockMath.PreviousBlockIdx(0, 72) == 71, "wrap 72");
		Expect(WorldClockMath.PreviousBlockIdx(37, 72) == 36, "plain");
	}

	private static void AlignPhase()
	{
		// w4 at cycle 50 + 100 s, global at cycle 100 + 450 s: stays cycle 50, takes 450 s.
		double aligned = WorldClockMath.AlignPhaseOnce(50 * 600.0 + 100, 100 * 600.0 + 450);
		Expect(WorldClockMath.GetCycleIndex(aligned) == 50, "cycle kept");
		Near(450, WorldClockMath.GetTimeInCycle(aligned), 1e-6, "phase taken");
		// Already aligned: unchanged.
		Near(618 * 600.0 + 30, WorldClockMath.AlignPhaseOnce(618 * 600.0 + 30, 700 * 600.0 + 30), 1e-9, "aligned stays");
		// Negative / NaN inputs never produce a negative clock.
		Expect(WorldClockMath.AlignPhaseOnce(-10, 300) == 300, "negative active");
		Expect(WorldClockMath.AlignPhaseOnce(double.NaN, 1300) == 100, "NaN active");
	}

	private static void Sunlight()
	{
		Near(0, WorldClockMath.SunlightFactor(0f, false), 1e-6, "sunrise");
		Near(1, WorldClockMath.SunlightFactor(0.4375f, false), 1e-5, "noon of the day part");
		Near(0, WorldClockMath.SunlightFactor(0.875f, false), 1e-6, "dusk");
		Near(0, WorldClockMath.SunlightFactor(0.99f, false), 1e-6, "night");
		Near(0, WorldClockMath.SunlightFactor(0.4375f, true), 1e-6, "eclipse");
		Near(Math.Sin(0.2 / 0.875 * Math.PI), WorldClockMath.SunlightFactor(0.2f, false), 1e-5, "morning");
	}

	private static void ClientBlend()
	{
		Near(1000.3, WorldClockMath.BlendClient(1000, 1000.9, false), 1e-9, "a third of a small error");
		Near(1010, WorldClockMath.BlendClient(1000, 1010, false), 1e-9, "big error snaps");
		Near(990, WorldClockMath.BlendClient(1000, 990, false), 1e-9, "big error back snaps");
		Near(1000.5, WorldClockMath.BlendClient(1000, 1000.5, true), 1e-9, "pause change snaps");
		Near(1000, WorldClockMath.BlendClient(double.NaN, 1000, false), 1e-9, "NaN local snaps");
	}

	private static void Crossings()
	{
		WorldClockMath.Crossings(599.5, 600.2, out bool day, out bool night, out bool block);
		Expect(day && block && !night, "midnight: NewDay + NewBlock");
		WorldClockMath.Crossings(524.9, 525.1, out day, out night, out block);
		Expect(!day && night && block, "dusk: Nighttime + NewBlock");
		WorldClockMath.Crossings(301, 302, out day, out night, out block);
		Expect(!day && !night && !block, "inside a block: nothing");
		WorldClockMath.Crossings(302, 302, out day, out night, out block);
		Expect(!day && !night && !block, "stood still: nothing");
		WorldClockMath.Crossings(302, 290, out day, out night, out block);
		Expect(!day && !night && !block, "went back: nothing");
		// Counting a day of 16 ms steps: 1 NewDay, 1 Nighttime, 24 NewBlocks.
		int days = 0, nights = 0, blocks = 0;
		for (double t = 10; t < 610; t += 0.016)
		{
			WorldClockMath.Crossings(t, t + 0.016, out day, out night, out block);
			days += day ? 1 : 0;
			nights += night ? 1 : 0;
			blocks += block ? 1 : 0;
		}
		Expect(days == 1 && nights == 1 && blocks == 24, $"one day: {days} / {nights} / {blocks}");
	}

	private static void PausedWorldStandsStill()
	{
		var model = new WorldTimelineModel();
		model.EnsureWorlds(new[] { 0, 4 }, 1000);
		model.PauseWorld(4, WorldPauseReason.Player, 1000);
		// 18:00 on w4 is frozen while the global clock (and w0) run a whole cycle.
		for (int i = 0; i < 600; i++)
		{
			model.TickActiveWorlds(1.0, new[] { 0, 4 });
			model.TickAllUnpaused(0.0); // a host never double-ticks; zero is a no-op
		}
		model.TryGetEntry(0, out var w0);
		model.TryGetEntry(4, out var w4);
		Near(1600, w0!.ActiveSeconds, 1e-6, "w0 ran");
		Near(1000, w4!.ActiveSeconds, 1e-6, "w4 stood still");
		Expect(WorldClockMath.GetHour(w4.ActiveSeconds) == WorldClockMath.GetHour(1000), "w4 resumes at the same hour");
		// Client-side local advance only moves running planets.
		model.TickAllUnpaused(5.0);
		Near(1605, w0.ActiveSeconds, 1e-6, "client advance w0");
		Near(1000, w4.ActiveSeconds, 1e-6, "client advance skips paused w4");
	}

	private static void ModelAlign()
	{
		var model = new WorldTimelineModel();
		model.EnsureWorlds(new[] { 0 }, 618 * 600.0 + 200);
		model.EnsureWorlds(new[] { 4 }, 600 * 600.0 + 50);
		int moved = model.AlignAllPhasesOnce(618 * 600.0 + 200);
		model.TryGetEntry(0, out var w0);
		model.TryGetEntry(4, out var w4);
		Expect(moved == 1, $"only w4 moved ({moved})");
		Near(618 * 600.0 + 200, w0!.ActiveSeconds, 1e-9, "w0 unchanged");
		Expect(WorldClockMath.GetCycleIndex(w4!.ActiveSeconds) == 600, "w4 keeps cycle 600");
		Near(200, WorldClockMath.GetTimeInCycle(w4.ActiveSeconds), 1e-3, "w4 takes the global 200 s");
		Expect(model.AlignAllPhasesOnce(618 * 600.0 + 200) == 0, "second run moves nothing");
	}
}
