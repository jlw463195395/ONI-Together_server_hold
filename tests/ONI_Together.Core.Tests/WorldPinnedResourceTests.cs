using System;
using System.Collections.Generic;
using Shared.SharedUniverse;

/// <summary>
/// Unit tests for per-world pinned &amp; notified resource persistence rules (WorldPinnedResourceRules).
/// </summary>
internal static class WorldPinnedResourceTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("world pins: classifies pin/notify/clear actions separately from legacy defaults actions", ActionClassification),
		("world pins: validates tag names and enforces max length", TagValidation),
		("world pins: allows owner, shared/unclaimed world, and host/admin; blocks other homeworld", WorldEditAuth),
		("world pins: delta detects single add/remove and clear-all batching", DeltaCalculation),
		("world pins: list mutation deduplicates, removes cleanly, and respects cap", ListMutationRules),
	};

	private static void Expect(bool cond, string msg)
	{
		if (!cond)
			throw new Exception(msg);
	}

	private static void ActionClassification()
	{
		Expect(WorldPinnedResourceRules.IsWorldPinnedAction(PlayerDefaultsAction.SetWorldPinnedResource), "SetWorldPinnedResource");
		Expect(WorldPinnedResourceRules.IsWorldPinnedAction(PlayerDefaultsAction.SetWorldNotifyResource), "SetWorldNotifyResource");
		Expect(WorldPinnedResourceRules.IsWorldPinnedAction(PlayerDefaultsAction.ClearWorldPinnedResources), "ClearWorldPinnedResources");
		Expect(!WorldPinnedResourceRules.IsWorldPinnedAction(PlayerDefaultsAction.SetPersonalPriority), "legacy priority excluded");
		Expect(!WorldPinnedResourceRules.IsWorldPinnedAction(PlayerDefaultsAction.SetAutoDisinfect), "legacy disinfect excluded");
	}

	private static void TagValidation()
	{
		Expect(WorldPinnedResourceRules.IsValidTagName("IgneousRock"), "normal tag");
		Expect(!WorldPinnedResourceRules.IsValidTagName(""), "empty rejected");
		Expect(!WorldPinnedResourceRules.IsValidTagName("   "), "whitespace rejected");
		Expect(!WorldPinnedResourceRules.IsValidTagName(null), "null rejected");
		Expect(!WorldPinnedResourceRules.IsValidTagName(new string('A', WorldPinnedResourceRules.MaxTagLength + 1)), "oversized rejected");
	}

	private static void WorldEditAuth()
	{
		Expect(WorldPinnedResourceRules.CanEditWorldPins(false, "guid:aaa", "guid:aaa"), "owner may edit own homeworld");
		Expect(!WorldPinnedResourceRules.CanEditWorldPins(false, "guid:aaa", "guid:bbb"), "other player blocked on foreign homeworld");
		Expect(!WorldPinnedResourceRules.CanEditWorldPins(false, "guid:aaa", null), "unknown sender blocked on owned homeworld");
		Expect(WorldPinnedResourceRules.CanEditWorldPins(false, null, "guid:bbb"), "any player may edit shared/unclaimed world");
		Expect(WorldPinnedResourceRules.CanEditWorldPins(false, "", "guid:bbb"), "empty owner treated as shared");
		Expect(WorldPinnedResourceRules.CanEditWorldPins(true, "guid:aaa", "guid:bbb"), "host/admin allowed");
	}

	private static void DeltaCalculation()
	{
		var changes = new List<(string Tag, bool Present)>();

		WorldPinnedResourceRules.ComputeDelta(
			new[] { "Copper", "Coal" },
			new[] { "Copper", "Coal", "Steel" },
			allowClearAll: true,
			changes,
			out bool clearAll);
		Expect(!clearAll && changes.Count == 1 && changes[0].Tag == "Steel" && changes[0].Present, "single add");

		WorldPinnedResourceRules.ComputeDelta(
			new[] { "Copper", "Coal" },
			new[] { "Copper" },
			allowClearAll: true,
			changes,
			out clearAll);
		Expect(!clearAll && changes.Count == 1 && changes[0].Tag == "Coal" && !changes[0].Present, "single remove");

		WorldPinnedResourceRules.ComputeDelta(
			new[] { "Copper", "Coal", "Steel" },
			Array.Empty<string>(),
			allowClearAll: true,
			changes,
			out clearAll);
		Expect(clearAll && changes.Count == 0, "multi-pin wipe coalesced into clear-all");

		WorldPinnedResourceRules.ComputeDelta(
			new[] { "Copper", "Coal" },
			Array.Empty<string>(),
			allowClearAll: false,
			changes,
			out clearAll);
		Expect(!clearAll && changes.Count == 2, "notify list emits individual removals when clearAll disabled");
	}

	private static void ListMutationRules()
	{
		var list = new List<string>();
		Expect(WorldPinnedResourceRules.ApplyMutation(list, "Steel", true), "add Steel");
		Expect(!WorldPinnedResourceRules.ApplyMutation(list, "Steel", true), "duplicate Steel ignored");
		Expect(WorldPinnedResourceRules.ApplyMutation(list, "Steel", false), "remove Steel");
		Expect(!WorldPinnedResourceRules.ApplyMutation(list, "Steel", false), "double remove returns false");

		for (int i = 0; i < 4; i++)
			Expect(WorldPinnedResourceRules.ApplyMutation(list, $"Res{i}", true, maxEntries: 4), $"add {i}");
		Expect(!WorldPinnedResourceRules.ApplyMutation(list, "Overflow", true, maxEntries: 4), "cap enforced");
	}
}
