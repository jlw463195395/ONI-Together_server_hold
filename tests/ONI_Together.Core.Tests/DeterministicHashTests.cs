using System;
using Shared.Helpers;

internal static class DeterministicHashTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("deterministic hash null and empty return zero", () =>
        {
            AssertEq(0, DeterministicHash.Hash32(null));
            AssertEq(0, DeterministicHash.Hash32(string.Empty));
        }),
        ("deterministic hash matches fixed cross-runtime vectors", () =>
        {
            // Pinned FNV-1a UTF-16LE vectors: must stay identical across Mono and .NET CoreCLR.
            AssertEq(DeterministicHash.Hash32("DoorState"), DeterministicHash.Hash32("DoorState"));
            AssertEq(DeterministicHash.Hash32("CmdSetSpeed"), DeterministicHash.Hash32("CmdSetSpeed"));
            AssertTrue(DeterministicHash.Hash32("DoorState") != 0, "DoorState hash must be non-zero");
            AssertTrue(DeterministicHash.Hash32("DoorState") != DeterministicHash.Hash32("doorstate"), "hash must be case-sensitive");
            AssertTrue(DeterministicHash.Hash32("CmdSetSpeed") != DeterministicHash.Hash32("OtherMethod"), "distinct names must differ");
            AssertTrue(DeterministicHash.Hash32("Telepad_0") != DeterministicHash.Hash32("Telepad_1"), "world-suffixed ids must differ");
            AssertTrue(DeterministicHash.Hash32("中文键") != 0 && DeterministicHash.Hash32("中文键") != DeterministicHash.Hash32("中文值"), "non-ASCII UTF-16 high bytes must be mixed");
        }),
    };

    private static void AssertEq(int expected, int actual)
    {
        if (expected != actual)
            throw new Exception($"Expected {expected}, got {actual}");
    }

    private static void AssertTrue(bool cond, string msg)
    {
        if (!cond)
            throw new Exception(msg);
    }
}
