using System;
using Shared.ServerMode;

/// <summary>
/// Player <c>/checkpoint</c> (<c>/cp</c>) command: parser (Shared/ServerMode/DedicatedCommandParser.cs) and the
/// global 30 s cooldown (Shared/ServerMode/CheckpointCommandRules.cs) shared by the host handler and the client button.
/// </summary>
internal static class CheckpointCommandTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("checkpoint cmd: /checkpoint and /cp parse as a player command", ParsesBothNames),
		("checkpoint cmd: names are case-insensitive and trimmed", ParsesAnyCase),
		("checkpoint cmd: extra args are ignored", IgnoresExtraArgs),
		("checkpoint cmd: console without slash, chat needs the slash, no prefix match", SlashAndPrefixRules),
		("checkpoint cmd: help lists /checkpoint for players and OPs", HelpListsCommand),
		("checkpoint cooldown: first save is allowed", FirstSaveAllowed),
		("checkpoint cooldown: boundaries 0 / 29.9 / 30 s", CooldownBoundaries),
		("checkpoint cooldown: one stamp blocks every player until it ends", CooldownIsGlobal),
		("checkpoint cooldown: a clock that went backwards does not block", ClockBackwardsDoesNotBlock),
		("checkpoint cooldown: shown seconds round up and stay in range", DisplaySecondsRoundUp),
	};

	private static void Expect(bool condition, string what)
	{
		if (!condition)
			throw new Exception(what);
	}

	private static void ExpectCheckpoint(string input, string what)
	{
		var parsed = DedicatedCommandParser.Parse(input);
		Expect(parsed.Kind == DedicatedCommandKind.Checkpoint, $"{what}: kind {parsed.Kind}");
		Expect(!parsed.RequiresAdmin, $"{what}: needs no OP");
		Expect(string.IsNullOrEmpty(parsed.ParseError), $"{what}: no parse error ({parsed.ParseError})");
		Expect(DedicatedCommandParser.IsAuthorized(parsed, CommandAuthority.Player), $"{what}: a player may send it");
	}

	private static void ParsesBothNames()
	{
		ExpectCheckpoint("/checkpoint", "/checkpoint");
		ExpectCheckpoint("/cp", "/cp");
		Expect(DedicatedCommandParser.Parse("/checkpoint").CommandName == "checkpoint", "command name");
		Expect(DedicatedCommandParser.Parse("/cp").CommandName == "cp", "alias name");
		Expect(DedicatedCommandParser.LooksLikeCommand("/cp"), "/cp looks like a command");
	}

	private static void ParsesAnyCase()
	{
		ExpectCheckpoint("/CheckPoint", "mixed case");
		ExpectCheckpoint("/CHECKPOINT", "upper case");
		ExpectCheckpoint("/CP", "upper alias");
		ExpectCheckpoint("   /cp   ", "surrounding spaces");
	}

	private static void IgnoresExtraArgs()
	{
		ExpectCheckpoint("/checkpoint now please", "two extra args");
		var parsed = DedicatedCommandParser.Parse("/cp \"before boss\"");
		Expect(parsed.Kind == DedicatedCommandKind.Checkpoint, "quoted extra arg");
		Expect(parsed.Args.Length == 1 && parsed.Args[0] == "before boss", "args kept as parsed");
		Expect(string.IsNullOrEmpty(parsed.ParseError), "quoted extra arg is no error");
	}

	private static void SlashAndPrefixRules()
	{
		Expect(DedicatedCommandParser.Parse("checkpoint", allowMissingLeadingSlash: true).Kind == DedicatedCommandKind.Checkpoint, "console form");
		Expect(DedicatedCommandParser.Parse("checkpoint").Kind == DedicatedCommandKind.None, "chat text without slash is chat");
		Expect(DedicatedCommandParser.Parse("/checkpoints").Kind == DedicatedCommandKind.Unknown, "/checkpoints is unknown");
		Expect(DedicatedCommandParser.Parse("/c").Kind == DedicatedCommandKind.Unknown, "/c is unknown");
		Expect(DedicatedCommandParser.Parse("/cpx").Kind == DedicatedCommandKind.Unknown, "/cpx is unknown");
	}

	private static void HelpListsCommand()
	{
		Expect(DedicatedCommandParser.BuildHelpText(false).Contains("/checkpoint"), "player help");
		Expect(DedicatedCommandParser.BuildHelpText(true).Contains("/checkpoint"), "OP help");
		Expect(DedicatedCommandParser.BuildHelpText(true).Contains("/snapshot"), "OP help still lists /snapshot");
	}

	private static void FirstSaveAllowed()
	{
		Expect(CheckpointCommandRules.IsAllowed(null, 0, out double remaining) && remaining == 0, "never saved, t=0");
		Expect(CheckpointCommandRules.IsAllowed(null, 123456.789, out remaining) && remaining == 0, "never saved, late");
		Expect(CheckpointCommandRules.CooldownSeconds == 30.0, "cooldown is 30 s");
	}

	private static void CooldownBoundaries()
	{
		const double last = 1000.0;
		Expect(!CheckpointCommandRules.IsAllowed(last, last, out double remaining), "0 s after: blocked");
		Expect(remaining == 30.0, $"0 s after: 30 s left ({remaining})");

		Expect(!CheckpointCommandRules.IsAllowed(last, last + 29.9, out remaining), "29.9 s after: blocked");
		Expect(Math.Abs(remaining - 0.1) < 1e-9, $"29.9 s after: 0.1 s left ({remaining})");
		Expect(CheckpointCommandRules.DisplaySeconds(remaining) == 1, "29.9 s after: shows 1 s");

		Expect(CheckpointCommandRules.IsAllowed(last, last + 30.0, out remaining) && remaining == 0, "30 s after: allowed");
		Expect(CheckpointCommandRules.IsAllowed(last, last + 30.001, out remaining) && remaining == 0, "just past 30 s: allowed");
		Expect(CheckpointCommandRules.IsAllowed(last, last + 3600, out remaining) && remaining == 0, "an hour later: allowed");
	}

	private static void CooldownIsGlobal()
	{
		// Player A saves at t=100; the host keeps one stamp for everyone.
		double? stamp = 100.0;
		Expect(!CheckpointCommandRules.IsAllowed(stamp, 110.0, out double remainingB), "player B 10 s later: blocked");
		Expect(CheckpointCommandRules.DisplaySeconds(remainingB) == 20, $"player B waits 20 s ({remainingB})");
		Expect(!CheckpointCommandRules.IsAllowed(stamp, 125.5, out double remainingA), "player A again 25.5 s later: blocked");
		Expect(CheckpointCommandRules.DisplaySeconds(remainingA) == 5, $"player A waits 5 s ({remainingA})");
		Expect(CheckpointCommandRules.IsAllowed(stamp, 130.0, out _), "anyone after 30 s");
	}

	private static void ClockBackwardsDoesNotBlock()
	{
		Expect(CheckpointCommandRules.IsAllowed(500.0, 499.999, out double remaining) && remaining == 0, "slightly earlier");
		Expect(CheckpointCommandRules.IsAllowed(500.0, 10.0, out remaining) && remaining == 0, "much earlier");
		Expect(CheckpointCommandRules.IsAllowed(500.0, -5.0, out remaining) && remaining == 0, "negative now");
		Expect(CheckpointCommandRules.IsAllowed(double.NaN, 10.0, out remaining) && remaining == 0, "NaN stamp");
		Expect(CheckpointCommandRules.IsAllowed(10.0, double.NaN, out remaining) && remaining == 0, "NaN now");
		// The caller then stamps the new clock, and the cooldown runs again from there.
		Expect(!CheckpointCommandRules.IsAllowed(10.0, 20.0, out remaining) && Math.Abs(remaining - 20.0) < 1e-9, "re-stamped clock cools down");
	}

	private static void DisplaySecondsRoundUp()
	{
		Expect(CheckpointCommandRules.DisplaySeconds(0) == 0, "0");
		Expect(CheckpointCommandRules.DisplaySeconds(-3) == 0, "negative");
		Expect(CheckpointCommandRules.DisplaySeconds(double.NaN) == 0, "NaN");
		Expect(CheckpointCommandRules.DisplaySeconds(0.01) == 1, "0.01 -> 1");
		Expect(CheckpointCommandRules.DisplaySeconds(29.1) == 30, "29.1 -> 30");
		Expect(CheckpointCommandRules.DisplaySeconds(30) == 30, "30 -> 30");
		Expect(CheckpointCommandRules.DisplaySeconds(1e9) == 30, "capped at the cooldown");
	}
}
