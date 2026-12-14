using System;
using Shared.UI;

internal static class TextInputFocusTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("text focus: speed-button Select while typing is blocked", () =>
			AssertTrue(TextInputFocusRules.ShouldBlockProgrammaticSelect(textInputOwnsKeyboard: true, targetIsTextInput: false, targetIsAlreadySelected: false), "a toggle Select must not steal the typing field")),
		("text focus: Select with no field focused is allowed (vanilla behaviour)", () =>
			AssertFalse(TextInputFocusRules.ShouldBlockProgrammaticSelect(false, false, false), "nothing to protect")),
		("text focus: selecting another text field is allowed (rename bar / search box)", () =>
			AssertFalse(TextInputFocusRules.ShouldBlockProgrammaticSelect(true, true, false), "moving between text fields stays possible")),
		("text focus: re-selecting the selected object is allowed", () =>
			AssertFalse(TextInputFocusRules.ShouldBlockProgrammaticSelect(true, false, true), "a no-op select is harmless")),
		("text focus: user-initiated by keys, mouse or alt-tab", () =>
		{
			AssertTrue(TextInputFocusRules.IsUserInitiated(true, false, true), "Return/Escape");
			AssertTrue(TextInputFocusRules.IsUserInitiated(false, true, true), "mouse click");
			AssertTrue(TextInputFocusRules.IsUserInitiated(false, false, false), "window unfocused");
			AssertFalse(TextInputFocusRules.IsUserInitiated(false, false, true), "nothing from the player: external");
		}),
		("text focus: composition dropped only when the IME was switched off", () =>
		{
			AssertTrue(TextInputFocusRules.IsCompositionDropped(3, 0, imeModeOn: false), "cancelled by focus loss");
			AssertFalse(TextInputFocusRules.IsCompositionDropped(3, 0, imeModeOn: true), "committed / deleted by the player");
			AssertFalse(TextInputFocusRules.IsCompositionDropped(0, 0, imeModeOn: false), "nothing was composing");
			AssertFalse(TextInputFocusRules.IsCompositionDropped(3, 2, imeModeOn: false), "still composing");
		}),
		("text focus: rate limiter passes the burst then one per interval and counts the rest", () =>
		{
			var limiter = new DiagRateLimiter(burst: 2, intervalSeconds: 10);
			AssertTrue(limiter.TryPass(0, out int s0) && s0 == 0, "burst 1");
			AssertTrue(limiter.TryPass(1, out int s1) && s1 == 0, "burst 2");
			AssertFalse(limiter.TryPass(2, out _), "inside interval");
			AssertFalse(limiter.TryPass(5, out _), "inside interval");
			AssertTrue(limiter.TryPass(11, out int s2), "interval elapsed");
			AssertEqual(2, s2);
			AssertFalse(limiter.TryPass(12, out _), "next interval");
			AssertEqual(3, limiter.TotalPassed);
		}),
		("text focus: recent ring summarizes only the window, newest first, with counts", () =>
		{
			var ring = new RecentNameRing(4);
			ring.Add(9.0, "Old");
			ring.Add(9.7, "ClientRpcPacket");
			ring.Add(9.8, "Rpc:GameSpeedSyncer.RpcApplySpeed");
			ring.Add(9.9, "ClientRpcPacket");
			ring.Add(10.0, null);
			AssertEqual("ClientRpcPacket×2, Rpc:GameSpeedSyncer.RpcApplySpeed×1", ring.Summarize(10.0, 0.5));
			AssertEqual("none", new RecentNameRing(3).Summarize(1, 0.5));
		}),
		("text focus: recent ring overwrites the oldest past capacity", () =>
		{
			var ring = new RecentNameRing(2);
			ring.Add(1, "A");
			ring.Add(2, "B");
			ring.Add(3, "C");
			AssertEqual(2, ring.Count);
			AssertEqual("C×1, B×1", ring.Summarize(3, 10));
		}),
	};

	private static void AssertTrue(bool cond, string msg)
	{
		if (!cond)
			throw new Exception(msg);
	}

	private static void AssertFalse(bool cond, string msg)
	{
		if (cond)
			throw new Exception(msg);
	}

	private static void AssertEqual<T>(T expected, T actual)
	{
		if (!Equals(expected, actual))
			throw new Exception($"Expected {expected}, got {actual}");
	}
}
