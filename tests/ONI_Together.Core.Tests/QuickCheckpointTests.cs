using System;
using System.Collections.Generic;
using System.Linq;
using Shared.ServerMode;

internal static class QuickCheckpointTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("quick SL filename format and parse roundtrip", FilenameRoundtrip),
        ("quick SL filename parser rejects malformed names", FilenameRejectsMalformed),
        ("quick SL retention prunes oldest per kind independently", RetentionPrunesPerKind),
        ("quick SL scheduler triggers on 0.5 cycle and pauses cleanly", SchedulerCycleHalf),
        ("quick SL scheduler triggers on real unpaused minutes and ignores pause", SchedulerRealMinutes),
        ("quick SL scheduler re-anchors on reload to earlier game time", SchedulerReloadReanchor),
        ("quick SL interval cycle and parser", IntervalCycleAndParse),
        ("pause hold MarkPlayerPaused keeps pause after release", PauseHoldMarkPlayerPaused),
    };

    static void FilenameRoundtrip()
    {
        var ts = new DateTime(2026, 12, 1, 11, 22, 33);
        string autoName = QuickCheckpointRules.FormatFileName(QuickCheckpointKind.Auto, ts, 42, 50);
        Equal("cp_auto_20261201_112233_c0042_p50.sav", autoName);
        True(QuickCheckpointRules.TryParseFileName(autoName, out var meta) && meta != null);
        Equal(QuickCheckpointKind.Auto, meta!.Kind);
        Equal(42, meta.Cycle);
        Equal(50, meta.CyclePercent);
        Equal(ts, meta.TimestampLocal);

        string manualName = QuickCheckpointRules.FormatFileName(QuickCheckpointKind.Manual, ts, 1234, 99);
        True(QuickCheckpointRules.TryParseFileName(manualName, out var m2) && m2 != null);
        Equal(QuickCheckpointKind.Manual, m2!.Kind);
        Equal(1234, m2.Cycle);
        Equal(99, m2.CyclePercent);

        string preName = QuickCheckpointRules.FormatFileName(QuickCheckpointKind.PreReload, ts, 0, 150);
        True(QuickCheckpointRules.TryParseFileName(preName, out var m3) && m3 != null);
        Equal(QuickCheckpointKind.PreReload, m3!.Kind);
        Equal(1, m3.Cycle);
        Equal(99, m3.CyclePercent);
    }

    static void FilenameRejectsMalformed()
    {
        foreach (string bad in new[] { "", "foo.sav", "cp_auto_20261201.sav", "cp_bogus_20261201_112233_c0001_p00.sav", "cp_auto_20261201_112233_c0001_p00.txt", "cp_auto_20261201_112233_c0000_p00.sav", "cp_auto_20261201_112233_c0001_p100.sav" })
            False(QuickCheckpointRules.TryParseFileName(bad, out _), bad);
    }

    static void RetentionPrunesPerKind()
    {
        var list = new List<QuickCheckpointMeta>();
        var t0 = new DateTime(2026, 12, 1, 10, 0, 0);
        for (int i = 0; i < 10; i++)
            list.Add(new QuickCheckpointMeta { FileName = $"auto_{i}.sav", Kind = QuickCheckpointKind.Auto, TimestampLocal = t0.AddMinutes(i), Cycle = i + 1 });
        for (int i = 0; i < 5; i++)
            list.Add(new QuickCheckpointMeta { FileName = $"manual_{i}.sav", Kind = QuickCheckpointKind.Manual, TimestampLocal = t0.AddMinutes(i), Cycle = i + 1 });
        for (int i = 0; i < 6; i++)
            list.Add(new QuickCheckpointMeta { FileName = $"pre_{i}.sav", Kind = QuickCheckpointKind.PreReload, TimestampLocal = t0.AddMinutes(i), Cycle = i + 1 });

        var prune = QuickCheckpointRules.SelectToPrune(list, maxAuto: 8, maxManual: 8, maxPreReload: 4);
        var prunedNames = prune.Select(p => p.FileName).OrderBy(x => x).ToList();
        Equal("auto_0.sav,auto_1.sav,pre_0.sav,pre_1.sav", string.Join(",", prunedNames));
    }

    static void SchedulerCycleHalf()
    {
        var s = new QuickCheckpointScheduler();
        False(s.ShouldAutoSave(QuickCheckpointInterval.CycleHalf, 100f, 1f, isPaused: false)); // initializes anchor at 100
        False(s.ShouldAutoSave(QuickCheckpointInterval.CycleHalf, 399f, 1f, isPaused: false));
        False(s.ShouldAutoSave(QuickCheckpointInterval.CycleHalf, 405f, 1f, isPaused: true));  // paused never fires
        True(s.ShouldAutoSave(QuickCheckpointInterval.CycleHalf, 405f, 1f, isPaused: false));  // >= 300s elapsed
        False(s.ShouldAutoSave(QuickCheckpointInterval.CycleHalf, 600f, 1f, isPaused: false)); // anchor moved to 405
        True(s.ShouldAutoSave(QuickCheckpointInterval.CycleHalf, 705f, 1f, isPaused: false));
    }

    static void SchedulerRealMinutes()
    {
        var s = new QuickCheckpointScheduler();
        s.Reset(50f);
        for (int i = 0; i < 50; i++)
            False(s.ShouldAutoSave(QuickCheckpointInterval.Real3Min, 50f, 5f, isPaused: true)); // paused time does not count
        for (int i = 0; i < 35; i++)
            False(s.ShouldAutoSave(QuickCheckpointInterval.Real3Min, 50f + i, 5f, isPaused: false)); // 175s < 180s
        True(s.ShouldAutoSave(QuickCheckpointInterval.Real3Min, 90f, 5f, isPaused: false)); // 180s reached
        False(s.ShouldAutoSave(QuickCheckpointInterval.Real3Min, 95f, 5f, isPaused: false)); // reset
    }

    static void SchedulerReloadReanchor()
    {
        var s = new QuickCheckpointScheduler();
        s.Reset(1000f);
        False(s.ShouldAutoSave(QuickCheckpointInterval.CycleQuarter, 200f, 1f, isPaused: false)); // rolled back -> re-anchored at 200
        False(s.ShouldAutoSave(QuickCheckpointInterval.CycleQuarter, 340f, 1f, isPaused: false));
        True(s.ShouldAutoSave(QuickCheckpointInterval.CycleQuarter, 350f, 1f, isPaused: false));
    }

    static void IntervalCycleAndParse()
    {
        Equal(QuickCheckpointInterval.CycleQuarter, QuickCheckpointRules.NextInterval(QuickCheckpointInterval.CycleHalf));
        Equal(QuickCheckpointInterval.CycleFull, QuickCheckpointRules.NextInterval(QuickCheckpointInterval.CycleQuarter));
        Equal(QuickCheckpointInterval.Real3Min, QuickCheckpointRules.NextInterval(QuickCheckpointInterval.CycleFull));
        Equal(QuickCheckpointInterval.Real5Min, QuickCheckpointRules.NextInterval(QuickCheckpointInterval.Real3Min));
        Equal(QuickCheckpointInterval.Off, QuickCheckpointRules.NextInterval(QuickCheckpointInterval.Real5Min));
        Equal(QuickCheckpointInterval.CycleHalf, QuickCheckpointRules.NextInterval(QuickCheckpointInterval.Off));

        True(QuickCheckpointRules.TryParseInterval("0.5", out var v1) && v1 == QuickCheckpointInterval.CycleHalf);
        True(QuickCheckpointRules.TryParseInterval("3m", out var v2) && v2 == QuickCheckpointInterval.Real3Min);
        True(QuickCheckpointRules.TryParseInterval("off", out var v3) && v3 == QuickCheckpointInterval.Off);
        False(QuickCheckpointRules.TryParseInterval("nope", out _));
    }

    static void PauseHoldMarkPlayerPaused()
    {
        var hold = new PauseHold();
        hold.Acquire(PauseHoldReason.Joining);
        hold.MarkPlayerPaused();
        // Even if resume=true were requested, MarkPlayerPaused returns Unpause (keeps sticky pause) instead of Resume.
        Equal(PauseHoldAction.Unpause, hold.Release(PauseHoldReason.All, resume: true));
    }

    static void True(bool v, string? msg = null) { if (!v) throw new InvalidOperationException(msg ?? "expected true"); }
    static void False(bool v, string? msg = null) { if (v) throw new InvalidOperationException(msg ?? "expected false"); }
    static void Equal<T>(T exp, T act) where T : notnull { if (!EqualityComparer<T>.Default.Equals(exp, act)) throw new InvalidOperationException($"expected {exp}, got {act}"); }
}
