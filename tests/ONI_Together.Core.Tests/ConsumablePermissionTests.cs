using System;
using Shared.SharedUniverse;

/// <summary>
/// Who decides a duplicant's own food permissions (Shared/SharedUniverse/ConsumablePermissionRules.cs).
/// 2026-12-15: a client dropped every edit of a duplicant whose NetId is negative, so 3 of 10 duplicants
/// came back as "everything allowed" after each server restart or rejoin.
/// </summary>
internal static class ConsumablePermissionTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("diet: a negative NetId is a real NetId, only 0 is none", NegativeNetIdsAreReal),
		("diet: a client sends edits of duplicants with negative NetIds", ClientSendsNegativeNetIds),
		("diet: a client refuses an edit the host could never apply", ClientRefusesWithoutNetId),
		("diet: the host keeps its own edit of a duplicant without a NetId", HostKeepsOwnEdit),
		("diet: header, default rows and applied packets are not synced per duplicant", NotSyncedCases),
		("diet: random duplicant NetIds are negative about half the time and all of them are sent", GuidHashNetIdsAreAllSent),
		("diet: the host echoes only a differing result or a stored duplicant", HostEchoRules),
	};

	// The three duplicants of the 2026-12-15 report (尼古拉, JWY, YW) and two of the seven that kept their setting.
	private static readonly int[] ReportedNegative = { -274550942, -12723904, -130512041 };
	private static readonly int[] ReportedPositive = { 2077149112, 285870127 };

	private static void Expect(bool condition, string what)
	{
		if (!condition)
			throw new Exception(what);
	}

	private static void NegativeNetIdsAreReal()
	{
		Expect(ConsumablePermissionRules.UnassignedNetId == 0, "0 is the unassigned NetId");
		Expect(!ConsumablePermissionRules.IsAssignedNetId(0), "0 is no NetId");
		foreach (int id in ReportedNegative)
			Expect(ConsumablePermissionRules.IsAssignedNetId(id), $"{id} is a NetId");
		foreach (int id in ReportedPositive)
			Expect(ConsumablePermissionRules.IsAssignedNetId(id), $"{id} is a NetId");
		Expect(ConsumablePermissionRules.IsAssignedNetId(int.MinValue), "int.MinValue is a NetId");
		Expect(ConsumablePermissionRules.IsAssignedNetId(-1), "-1 is a NetId");
	}

	private static void ClientSendsNegativeNetIds()
	{
		foreach (int id in ReportedNegative)
			Expect(Classify(isHost: false, duplicantRow: true, netId: id) == ConsumableEdit.Send, $"client sends NetId {id}");
		foreach (int id in ReportedPositive)
			Expect(Classify(isHost: false, duplicantRow: true, netId: id) == ConsumableEdit.Send, $"client sends NetId {id}");
		Expect(Classify(isHost: true, duplicantRow: true, netId: ReportedNegative[0]) == ConsumableEdit.Send, "host sends a negative NetId too");
	}

	private static void ClientRefusesWithoutNetId()
	{
		Expect(Classify(isHost: false, duplicantRow: true, netId: 0) == ConsumableEdit.Refuse, "client does not change a duplicant the host cannot find");
	}

	private static void HostKeepsOwnEdit()
	{
		Expect(Classify(isHost: true, duplicantRow: true, netId: 0) == ConsumableEdit.HostOnly, "host keeps its edit, clients load it from the save");
	}

	private static void NotSyncedCases()
	{
		Expect(ConsumablePermissionRules.ClassifyEdit(false, false, false, true, ReportedNegative[0]) == ConsumableEdit.NotSynced, "no session");
		Expect(ConsumablePermissionRules.ClassifyEdit(true, false, true, true, ReportedNegative[0]) == ConsumableEdit.NotSynced, "applying a packet is not sent back");
		Expect(ConsumablePermissionRules.ClassifyEdit(true, false, false, false, 0) == ConsumableEdit.NotSynced, "a header or default row is no duplicant edit");
		Expect(ConsumablePermissionRules.ClassifyEdit(true, false, true, true, 0) == ConsumableEdit.NotSynced, "an applied packet is never refused");
	}

	private static void GuidHashNetIdsAreAllSent()
	{
		// NetworkIdentityRegistry.Register hands out Guid.NewGuid().GetHashCode().
		int negative = 0;
		for (int i = 0; i < 2000; i++)
		{
			int id = Guid.NewGuid().GetHashCode();
			if (id == 0)
				continue;
			if (id < 0)
				negative++;
			Expect(Classify(isHost: false, duplicantRow: true, netId: id) == ConsumableEdit.Send, $"client sends NetId {id}");
		}
		Expect(negative > 600 && negative < 1400, $"about half are negative ({negative} of 2000)");
	}

	private static void HostEchoRules()
	{
		Expect(!ConsumablePermissionRules.ShouldEchoHostResult(false, true, true), "allowed as asked: nothing to correct");
		Expect(!ConsumablePermissionRules.ShouldEchoHostResult(false, false, false), "forbidden as asked: nothing to correct");
		Expect(ConsumablePermissionRules.ShouldEchoHostResult(false, true, false), "a diet restriction keeps it forbidden: clients are told");
		Expect(ConsumablePermissionRules.ShouldEchoHostResult(false, false, true), "any other difference: clients are told");
		Expect(ConsumablePermissionRules.ShouldEchoHostResult(true, true, true), "a stored duplicant is always echoed");
		Expect(ConsumablePermissionRules.ShouldEchoHostResult(true, false, false), "a stored duplicant is always echoed");
	}

	private static ConsumableEdit Classify(bool isHost, bool duplicantRow, int netId) =>
		ConsumablePermissionRules.ClassifyEdit(true, isHost, false, duplicantRow, netId);
}
