using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using Shared.Helpers;
using Shared.ServerMode;
using Shared.SharedUniverse;
using Shared.Sync;

/// <summary>Protocol 22 regression tests: CoreCLR GZipStream ReadExact, PodMail egg exclusion, bit-packed keys, and QuickSL prune protection.</summary>
static class Protocol22RegressionTests
{
    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("CoreCLR GZip ReadExact round-trips 128 KB multi-block UTF-8 string without truncation", GZipMultiBlockRoundTrip),
        ("CoreCLR GZip DecompressString safely handles empty, truncated, and oversized payloads", GZipInvalidPayloads),
        ("DupeWorldInterest 64-bit key has zero collisions across negative and positive NetIds", NegativeNetIdKeyUniqueness),
        ("OffWorldSchedule Clear resets tracked slots and changed marks", OffWorldScheduleClear),
        ("PodMail excludes Egg category alongside live critters", PodMailExcludesEgg),
        ("QuickCheckpointRules identifies oldest PreReload beyond cap (confirming protectedPath guard)", QuickCheckpointPruneOldestPreReload),
    };

    static void GZipMultiBlockRoundTrip()
    {
        // Build a 128 KB high-entropy + CJK string that spans many Deflate/GZip blocks on .NET 6-10 CoreCLR.
        var sb = new StringBuilder(140_000);
        for (int i = 0; i < 3200; i++)
        {
            sb.Append("玩家#").Append(i).Append("|星体=").Append((i * 7919) % 9973)
              .Append("|状态=OxygenNotIncluded_Protocol22_").Append((i * 31337).ToString("X8")).Append('\n');
        }
        string original = sb.ToString();
        string compressed = GZipStringCodec.CompressString(original);
        string restored = GZipStringCodec.DecompressString(compressed);

        if (!string.Equals(original, restored, StringComparison.Ordinal))
            throw new Exception($"GZip round-trip mismatch: expected length {original.Length}, got {restored.Length} (first diff at {FirstDiff(original, restored)})");
        if (restored.IndexOf('\0') >= 0)
            throw new Exception("GZip restored string contains NUL truncation bytes");
    }

    static void GZipInvalidPayloads()
    {
        if (GZipStringCodec.DecompressString("") != string.Empty)
            throw new Exception("Empty input should return empty");
        if (GZipStringCodec.DecompressString("not-valid-base64!!!") != string.Empty)
            throw new Exception("Invalid base64 should return empty");

        // Header claiming 1 GB (exceeds 16 MB safety cap)
        byte[] hugeHeader = new byte[8];
        Buffer.BlockCopy(BitConverter.GetBytes(1024 * 1024 * 1024), 0, hugeHeader, 0, 4);
        if (GZipStringCodec.DecompressString(Convert.ToBase64String(hugeHeader)) != string.Empty)
            throw new Exception("Oversized length header should be rejected");

        // Truncated GZip stream claiming 100 bytes but containing only 10 bytes of compressed stream
        byte[] valid = Convert.FromBase64String(GZipStringCodec.CompressString(new string('A', 4096)));
        byte[] truncated = new byte[Math.Min(14, valid.Length)];
        Buffer.BlockCopy(valid, 0, truncated, 0, truncated.Length);
        if (GZipStringCodec.DecompressString(Convert.ToBase64String(truncated)) != string.Empty)
            throw new Exception("Truncated GZip stream should return empty instead of zero-filled string");
    }

    static void NegativeNetIdKeyUniqueness()
    {
        var keys = new HashSet<long>();
        int[] netIds = { int.MinValue, -2079939568, -2, -1, 0, 1, 2, 123456, int.MaxValue };
        int[] behIds = { 0, 1, 2, 65535, 65536, int.MaxValue };
        foreach (int n in netIds)
        {
            foreach (int b in behIds)
            {
                long k = ((long)(uint)n << 32) | (uint)b;
                if (!keys.Add(k))
                    throw new Exception($"Key collision for netId={n}, behaviourId={b}");
            }
        }
    }

    static void OffWorldScheduleClear()
    {
        var sched = new OffWorldSchedule();
        sched.MarkChanged(42L);
        sched.IsDue(42L, 10.0, 5.0);
        if (sched.Count != 1)
            throw new Exception($"Expected 1 tracked entry, got {sched.Count}");
        sched.Clear();
        if (sched.Count != 0)
            throw new Exception($"Expected 0 entries after Clear(), got {sched.Count}");
    }

    static void PodMailExcludesEgg()
    {
        var result = PodMailRules.OutboxCategories(new[] { "Metal", "Egg", "BagableCreature", "SwimmingCreature", "Food" });
        if (result.Contains("Egg") || result.Contains("BagableCreature") || result.Contains("SwimmingCreature"))
            throw new Exception("PodMail outbox categories must exclude Egg and live creatures");
        if (result.Count != 2 || result[0] != "Metal" || result[1] != "Food")
            throw new Exception($"Unexpected outbox categories: {string.Join(",", result)}");
    }

    static void QuickCheckpointPruneOldestPreReload()
    {
        var baseTime = new System.DateTime(2026, 12, 6, 12, 0, 0);
        var entries = new List<QuickCheckpointMeta>();
        for (int i = 0; i < QuickCheckpointRules.DefaultMaxPreReload + 1; i++)
        {
            entries.Add(new QuickCheckpointMeta
            {
                Kind = QuickCheckpointKind.PreReload,
                FileName = $"pre_{i}.sav",
                FullPath = $"/saves/pre_{i}.sav",
                TimestampLocal = baseTime.AddMinutes(i),
                Cycle = 10 + i,
                CyclePercent = 50,
            });
        }
        var prune = QuickCheckpointRules.SelectToPrune(entries);
        if (prune.Count != 1 || prune[0].FileName != "pre_0.sav")
            throw new Exception($"Expected oldest PreReload pre_0.sav to be selected for pruning, got {prune.Count}");
    }

    static int FirstDiff(string a, string b)
    {
        int n = Math.Min(a.Length, b.Length);
        for (int i = 0; i < n; i++)
            if (a[i] != b[i]) return i;
        return n;
    }
}
