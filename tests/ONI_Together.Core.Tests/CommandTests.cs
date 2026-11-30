using Shared.Commands;

/// <summary>M3 command pipeline: envelope and result wire formats, host sequencing, client pending table, batching.</summary>
static class CommandTests
{
    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("command envelope round-trips and rejects malformed blocks", EnvelopeRoundTrip),
        ("cell payload round-trips, bounds and lists distinct cells", PayloadRoundTrip),
        ("command result round-trips, clips text and rejects unknown values", ResultRoundTrip),
        ("result builder summarizes accepted, partial, rejected and failed", BuilderStatuses),
        ("result builder lists only cells the client must act on", BuilderListsActionableCells),
        ("mask states classify refusals by the tool's intent", MaskClassification),
        ("object actions classify by intent, not by a later action of the same frame", ObjectActionClassification),
        ("keyed state is canonical and classifies value changes", KeyedStateRules),
        ("sequencer applies in order once and answers duplicates", SequencerInOrder),
        ("sequencer buffers ahead of a gap and drains when it fills", SequencerBuffersGap),
        ("sequencer skips an expired gap and reports it lost", SequencerExpiresGap),
        ("sequencer restarts for a new session and refuses retired ones", SequencerSessions),
        ("sequencer overflows, caches results and takes the first sequence as baseline", SequencerLimits),
        ("pending table counts every outcome and never loses a command", PendingAccounting),
        ("pending table defers to newer commands touching a cell", PendingNewerTouching),
        ("command aspects overlap only where kinds change the same part of a cell", AspectRules),
        ("pending table resends, times out and keeps the last rejections", PendingResendAndTimeout),
        ("batch accepts one kind and header and is due by age or size", BatchRules),
        ("client and host agree end to end despite resends and reordering", EndToEnd),
    };

    static void EnvelopeRoundTrip()
    {
        var envelope = new CommandEnvelope { PlayerId = 76561198000000001UL, Session = 0xdeadbeef, Sequence = 42, Kind = PlayerCommandKind.Build, Payload = new byte[] { 1, 2, 3 } };
        var copy = RoundTrip(envelope.Write, CommandEnvelope.Read);
        Equal(envelope.PlayerId, copy.PlayerId);
        Equal(envelope.Session, copy.Session);
        Equal(42u, copy.Sequence);
        Equal(PlayerCommandKind.Build, copy.Kind);
        Sequence(new byte[] { 1, 2, 3 }, copy.Payload);
        Equal("build#42@deadbeef", copy.ToString());

        // wrong format version
        var bytes = Bytes(envelope.Write);
        bytes[0] = 9;
        ThrowsData(() => Read(bytes, CommandEnvelope.Read));
        // truncated payload
        var cut = Bytes(envelope.Write);
        ThrowsData(() => Read(cut.Take(cut.Length - 1).ToArray(), CommandEnvelope.Read));
        // oversize payload refused on both sides
        var big = new CommandEnvelope { Payload = new byte[CommandEnvelope.MaxPayloadBytes + 1] };
        ThrowsData(() => Bytes(big.Write));
        var forged = Bytes(w => { w.Write(CommandEnvelope.FormatVersion); w.Write(1UL); w.Write(1u); w.Write(1u); w.Write((ushort)1); w.Write(-5); });
        ThrowsData(() => Read(forged, CommandEnvelope.Read));
        True(CommandText.IsKnown(PlayerCommandKind.Setting), "setting is known");
        False(CommandText.IsKnown(PlayerCommandKind.None));
        False(CommandText.IsKnown((PlayerCommandKind)999));
    }

    static void PayloadRoundTrip()
    {
        var payload = new CellCommandPayload { Header = new byte[] { 7 } };
        payload.Entries.Add(new CellCommandEntry { Cell = 30, Predicted = new byte[] { 1 }, Data = new byte[] { 9, 9 } });
        payload.Entries.Add(new CellCommandEntry { Cell = 10, Predicted = new byte[0], Data = new byte[0] });
        payload.Entries.Add(new CellCommandEntry { Cell = 30, Predicted = new byte[] { 0 } });
        var copy = CellCommandPayload.FromBytes(payload.ToBytes());
        Sequence(new byte[] { 7 }, copy.Header);
        Equal(3, copy.Entries.Count);
        Equal(30, copy.Entries[0].Cell);
        Sequence(new byte[] { 1 }, copy.Entries[0].Predicted);
        Sequence(new byte[] { 9, 9 }, copy.Entries[0].Data);
        Equal(0, copy.Entries[1].Data.Length);
        Sequence(new[] { 10, 30 }, copy.DistinctCells());

        var bytes = payload.ToBytes();
        bytes[0] = 2;
        ThrowsData(() => CellCommandPayload.FromBytes(bytes));
        var tooMany = Bytes(w => { w.Write(CellCommandPayload.FormatVersion); w.Write(0); w.Write(CellCommandPayload.MaxEntries + 1); });
        ThrowsData(() => CellCommandPayload.FromBytes(tooMany));
        var hugeBlob = new CellCommandPayload { Header = new byte[CellCommandPayload.MaxBlobBytes + 1] };
        ThrowsData(() => hugeBlob.ToBytes());
        True(Blob.Equal(null, new byte[0]), "null equals empty");
        False(Blob.Equal(new byte[] { 1 }, new byte[] { 2 }));
    }

    static void ResultRoundTrip()
    {
        var builder = new CommandResultBuilder(5, 9, PlayerCommandKind.Dig);
        builder.Matched(0, 100);
        builder.Rejected(1, 101, CommandReason.Obstacle, "blocked\nhere", new byte[] { 0 });
        builder.Diverged(2, 102, new byte[] { 1 }, new byte[] { 4, 4 }, 77);
        var result = builder.Build(12345);
        var copy = RoundTrip(result.Write, CommandResult.Read);
        Equal(5u, copy.Session);
        Equal(9u, copy.Sequence);
        Equal(PlayerCommandKind.Dig, copy.Kind);
        Equal(CommandStatus.Partial, copy.Status);
        Equal(CommandReason.Obstacle, copy.Reason);
        Equal("blocked here", copy.ReasonText);
        Equal(12345L, copy.ServerTick);
        Equal(3, copy.EntryCount);
        Equal(1, copy.MatchedCount);
        Equal(1, copy.RejectedCount);
        Equal(1, copy.DivergedCount);
        Equal(2, copy.Cells.Count);
        Equal(CellResult.Rejected, copy.Cells[0].Result);
        Equal(1, copy.Cells[0].Index);
        Equal(101, copy.Cells[0].Cell);
        Equal(CommandReason.Obstacle, copy.Cells[0].Reason);
        Equal(CellResult.Diverged, copy.Cells[1].Result);
        Equal(77, copy.Cells[1].NetId);
        Sequence(new byte[] { 4, 4 }, copy.Cells[1].Extra);
        True(copy.Describe().StartsWith("partial 1/3 rejected: blocked on the host"), copy.Describe());

        Equal(CommandResult.MaxReasonTextLength, CommandResult.Clip(new string('x', 500)).Length);
        var bytes = Bytes(result.Write);
        bytes[1 + 4 + 4 + 2] = 7; // status byte
        ThrowsData(() => Read(bytes, CommandResult.Read));
        bytes = Bytes(result.Write);
        bytes[0] = 0;
        ThrowsData(() => Read(bytes, CommandResult.Read));
    }

    static void BuilderStatuses()
    {
        var accepted = new CommandResultBuilder(1, 1, PlayerCommandKind.Mop);
        accepted.Matched(0, 1);
        accepted.Diverged(1, 2, new byte[] { 1 });
        var a = accepted.Build(0);
        Equal(CommandStatus.Accepted, a.Status);
        Equal(CommandReason.None, a.Reason);
        Equal("accepted, 1/2 corrected", a.Describe());

        var rejected = new CommandResultBuilder(1, 2, PlayerCommandKind.Mop);
        rejected.Rejected(0, 1, CommandReason.HostState, null, new byte[] { 0 });
        rejected.Rejected(1, 2, CommandReason.Blocked, "other", new byte[] { 0 });
        var r = rejected.Build(0);
        Equal(CommandStatus.Rejected, r.Status);
        Equal(CommandReason.HostState, r.Reason); // the first reason wins

        var partial = new CommandResultBuilder(1, 3, PlayerCommandKind.Mop);
        partial.Matched(0, 1);
        partial.Rejected(1, 2, CommandReason.None, null, null);
        var p = partial.Build(0);
        Equal(CommandStatus.Partial, p.Status);
        Equal(CommandReason.Failed, p.Reason); // a refusal always carries a reason

        var failed = new CommandResultBuilder(1, 4, PlayerCommandKind.Setting);
        False(failed.Failed);
        failed.Fail(CommandReason.Malformed, "bad");
        True(failed.Failed && failed.Reason == CommandReason.Malformed, "failure is visible before building");
        var f = failed.Build(0);
        Equal(CommandStatus.Rejected, f.Status);
        Equal(CommandReason.Malformed, f.Reason);
        Equal(0, f.EntryCount);

        var empty = new CommandResultBuilder(1, 5, PlayerCommandKind.Cancel).Build(0);
        Equal(CommandStatus.Accepted, empty.Status);
        Equal(CommandStatus.Accepted, CommandResult.Summarize(0, 0, 0));
        Equal(CommandStatus.Rejected, CommandResult.Summarize(0, 3, 0));
        Equal(CommandStatus.Partial, CommandResult.Summarize(0, 3, 1));
    }

    static void BuilderListsActionableCells()
    {
        var builder = new CommandResultBuilder(1, 1, PlayerCommandKind.Build);
        Equal(CellResult.Matched, builder.Compare(0, 10, new byte[] { 1 }, new byte[] { 1 }, CellResult.Rejected, CommandReason.InvalidLocation, null));
        Equal(CellResult.Matched, builder.Compare(1, 11, new byte[] { 1 }, new byte[] { 1 }, CellResult.Rejected, CommandReason.InvalidLocation, null, null, 555));
        Equal(CellResult.Rejected, builder.Compare(2, 12, new byte[] { 1 }, new byte[] { 0 }, CellResult.Rejected, CommandReason.InvalidLocation, "Obstructed"));
        Equal(CellResult.Diverged, builder.Compare(3, 13, new byte[] { 0 }, new byte[] { 1 }, CellResult.Diverged, CommandReason.None, null, new byte[] { 3 }, 556));
        var listed = builder.Matched(4, 14, 0, list: true); // an object that spawns later: its NetId is filled in before sending
        True(listed != null, "listed on request");
        listed!.NetId = 999;
        var result = builder.Build(1);
        Equal(5, result.EntryCount);
        Equal(3, result.MatchedCount);
        Equal(4, result.Cells.Count); // the matched cell without a NetId is not listed
        Equal(999, result.Cells[3].NetId);
        Equal(11, result.Cells[0].Cell);
        Equal(CellResult.Matched, result.Cells[0].Result);
        Equal(555, result.Cells[0].NetId);
        Equal("Obstructed", result.ReasonText);
        Sequence(new byte[] { 0 }, result.Cells[1].State);
    }

    static void MaskClassification()
    {
        // dig / deconstruct / build: the client set bits
        Equal(CellResult.Matched, CellStates.ClassifyMask(0b101, 0b101, true));
        Equal(CellResult.Rejected, CellStates.ClassifyMask(0b101, 0b001, true));
        Equal(CellResult.Diverged, CellStates.ClassifyMask(0b001, 0b101, true));
        Equal(CellResult.Matched, CellStates.ClassifyMask(0, 0, true));
        // cancel: the client cleared bits
        Equal(CellResult.Rejected, CellStates.ClassifyMask(0b000, 0b010, false));
        Equal(CellResult.Diverged, CellStates.ClassifyMask(0b010, 0b000, false));
        Equal(1UL << 44, CellStates.Mask(CellStates.Mask(1UL << 44)));
        Equal(0UL, CellStates.Mask(new byte[3]));
        Equal(0UL, CellStates.Mask(null));
    }

    static void ObjectActionClassification()
    {
        // 188: menu deconstruct and menu cancel in one frame; the deconstruct's prediction already shows the cancel
        Equal(CellResult.Diverged, CellStates.ClassifyObjectAction(true, false, true, true, intentMarks: true));
        Equal(CellResult.Matched, CellStates.ClassifyObjectAction(true, false, true, false, intentMarks: false));
        // real refusals: deconstruct not marked on the host, cancel still marked on the host
        Equal(CellResult.Rejected, CellStates.ClassifyObjectAction(true, true, true, false, intentMarks: true));
        Equal(CellResult.Rejected, CellStates.ClassifyObjectAction(true, false, true, true, intentMarks: false));
        // cancel, then deconstruct again in one frame: the host's cancel is no refusal
        Equal(CellResult.Diverged, CellStates.ClassifyObjectAction(true, true, true, false, intentMarks: false));
        // existence: gone on the host is diverged, kept on the host after a client cancel is rejected
        Equal(CellResult.Diverged, CellStates.ClassifyObjectAction(true, false, false, false, intentMarks: true));
        Equal(CellResult.Rejected, CellStates.ClassifyObjectAction(false, false, true, false, intentMarks: false));
        Equal(CellResult.Matched, CellStates.ClassifyObjectAction(false, false, false, false, intentMarks: false));
    }

    static void KeyedStateRules()
    {
        var a = new KeyedState();
        a.Set(5, 1);
        a.Set(-3, 2);
        a.Set(5, 7); // last value wins
        var b = new KeyedState();
        b.Set(-3, 2);
        b.Set(5, 7);
        Sequence(a.ToBytes(), b.ToBytes());
        var copy = KeyedState.FromBytes(a.ToBytes());
        True(copy.TryGet(5, out int v) && v == 7, "value read back");
        Equal(2, copy.Count);
        Equal(0, KeyedState.FromBytes(null).Count);

        Equal(CellResult.Matched, KeyedState.Classify(a, b));
        var changed = new KeyedState();
        changed.Set(-3, 2);
        changed.Set(5, 6);
        Equal(CellResult.Rejected, KeyedState.Classify(a, changed));
        var missing = new KeyedState();
        missing.Set(-3, 2);
        Equal(CellResult.Rejected, KeyedState.Classify(a, missing));
        var more = new KeyedState();
        more.Set(-3, 2);
        more.Set(5, 7);
        more.Set(9, 1);
        Equal(CellResult.Diverged, KeyedState.Classify(a, more));

        var forged = Bytes(w => w.Write(KeyedState.MaxPairs + 1));
        ThrowsData(() => KeyedState.FromBytes(forged));
        var full = new KeyedState();
        for (int i = 0; i < KeyedState.MaxPairs + 10; i++)
            full.Set(i, i);
        Equal(KeyedState.MaxPairs, full.Count);
    }

    static void SequencerInOrder()
    {
        var seq = new CommandSequencer<string, string>();
        var ready = new List<string>();
        Equal(SequenceVerdict.Ready, seq.Offer(1, 77, 1, "a", 0, ready));
        Equal(SequenceVerdict.Ready, seq.Offer(1, 77, 2, "b", 0, ready));
        Sequence(new[] { "a", "b" }, ready);
        seq.StoreResult(1, 77, 2, "result-b");
        ready.Clear();
        Equal(SequenceVerdict.Duplicate, seq.Offer(1, 77, 2, "b again", 1, ready));
        Equal(0, ready.Count);
        True(seq.TryGetResult(1, 77, 2, out var cached) && cached == "result-b", "cached result for the duplicate");
        False(seq.TryGetResult(1, 77, 1, out _));
        False(seq.TryGetResult(1, 78, 2, out _));
        Equal(3u, seq.NextExpected(1));
        // players are independent
        Equal(SequenceVerdict.Ready, seq.Offer(2, 5, 1, "x", 0, ready));
        Equal(2, seq.PlayerCount);
        Equal(2L, seq.StatsOf(1).Applied);
        Equal(1L, seq.StatsOf(1).Duplicates);
        Equal(3L, seq.Totals().Applied);
    }

    static void SequencerBuffersGap()
    {
        var seq = new CommandSequencer<string, string>(maxBuffered: 8);
        var ready = new List<string>();
        seq.Offer(1, 1, 1, "1", 0, ready);
        Equal(SequenceVerdict.Buffered, seq.Offer(1, 1, 3, "3", 0.1, ready));
        Equal(SequenceVerdict.Buffered, seq.Offer(1, 1, 4, "4", 0.2, ready));
        Equal(SequenceVerdict.Waiting, seq.Offer(1, 1, 4, "4 again", 0.3, ready)); // a resend of a buffered command
        Equal(2, seq.BufferedCount(1));
        Sequence(new[] { "1" }, ready);
        Equal(SequenceVerdict.Ready, seq.Offer(1, 1, 2, "2", 0.5, ready));
        Sequence(new[] { "1", "2", "3", "4" }, ready);
        Equal(0, seq.BufferedCount(1));
        Equal(5u, seq.NextExpected(1));
    }

    static void SequencerExpiresGap()
    {
        var seq = new CommandSequencer<string, string>(gapTimeoutSeconds: 3);
        var ready = new List<string>();
        var lost = new List<(ulong, uint, uint)>();
        seq.Offer(1, 1, 1, "1", 0, ready);
        seq.Offer(1, 1, 4, "4", 1, ready);
        seq.Offer(1, 1, 6, "6", 1.5, ready);
        ready.Clear();
        Equal(0, seq.ExpireGaps(3.5, ready, lost)); // gap since 1.0: not yet
        Equal(1, seq.ExpireGaps(4.0, ready, lost));
        Sequence(new[] { "4" }, ready);
        Equal(1, lost.Count);
        Equal((1UL, 2u, 3u), lost[0]);
        // the second gap (5) started when the first was skipped
        Equal(0, seq.ExpireGaps(6.9, ready, lost));
        Equal(1, seq.ExpireGaps(7.0, ready, lost));
        Sequence(new[] { "4", "6" }, ready);
        Equal((1UL, 5u, 5u), lost[1]);
        Equal(3L, seq.StatsOf(1).Lost);
        // a lost sequence that turns up later is a duplicate (refused, never applied out of order)
        ready.Clear();
        Equal(SequenceVerdict.Duplicate, seq.Offer(1, 1, 2, "2 late", 8, ready));
        Equal(0, ready.Count);
    }

    static void SequencerSessions()
    {
        var seq = new CommandSequencer<string, string>();
        var ready = new List<string>();
        seq.Offer(1, 100, 1, "a", 0, ready);
        seq.Offer(1, 100, 2, "b", 0, ready);
        seq.StoreResult(1, 100, 2, "rb");
        Equal(SequenceVerdict.Ready, seq.Offer(1, 200, 1, "new session", 1, ready));
        Equal(2u, seq.NextExpected(1));
        False(seq.TryGetResult(1, 100, 2, out _)); // old results dropped with the old session
        Equal(SequenceVerdict.Stale, seq.Offer(1, 100, 3, "late old", 2, ready));
        Equal(1L, seq.StatsOf(1).Stale);
        Equal(2L, seq.StatsOf(1).Sessions);
        Sequence(new[] { "a", "b", "new session" }, ready);
        seq.Forget(1);
        Equal(0, seq.PlayerCount);
        Equal(SequenceVerdict.Ready, seq.Offer(1, 100, 9, "after forget", 3, ready)); // forgotten: a fresh baseline
    }

    static void SequencerLimits()
    {
        var seq = new CommandSequencer<int, string>(maxBuffered: 2, maxCachedResults: 2);
        var ready = new List<int>();
        Equal(SequenceVerdict.Ready, seq.Offer(1, 1, 10, 10, 0, ready)); // first seen = baseline
        Equal(11u, seq.NextExpected(1));
        Equal(SequenceVerdict.Buffered, seq.Offer(1, 1, 13, 13, 0, ready));
        Equal(SequenceVerdict.Buffered, seq.Offer(1, 1, 14, 14, 0, ready));
        Equal(SequenceVerdict.Overflow, seq.Offer(1, 1, 15, 15, 0, ready));
        Equal(1L, seq.StatsOf(1).Overflows);
        seq.StoreResult(1, 1, 1, "r1");
        seq.StoreResult(1, 1, 2, "r2");
        seq.StoreResult(1, 1, 3, "r3");
        False(seq.TryGetResult(1, 1, 1, out _)); // evicted
        True(seq.TryGetResult(1, 1, 3, out var r3) && r3 == "r3", "newest kept");
        seq.StoreResult(9, 1, 1, "unknown player"); // ignored
        False(seq.TryGetResult(9, 1, 1, out _));
        Throws<ArgumentOutOfRangeException>(() => new CommandSequencer<int, string>(maxBuffered: 0));
        Throws<ArgumentOutOfRangeException>(() => new CommandSequencer<int, string>(gapTimeoutSeconds: 0));
    }

    static void PendingAccounting()
    {
        var table = new PendingCommandTable();
        table.Reset(0xabc);
        Equal(0xabcu, table.Session);
        uint s1 = table.Allocate(), s2 = table.Allocate(), s3 = table.Allocate(), s4 = table.Allocate();
        Sequence(new uint[] { 1, 2, 3, 4 }, new[] { s1, s2, s3, s4 });
        table.Add(s1, PlayerCommandKind.Dig, new[] { 5, 3 }, 0, "p1");
        table.Add(s2, PlayerCommandKind.Dig, new[] { 7 }, 0, null);
        table.Add(s3, PlayerCommandKind.Build, new[] { 8 }, 0, null);
        table.Add(s4, PlayerCommandKind.Setting, new[] { 9 }, 0, null);
        Equal(4, table.Count);

        True(table.TryComplete(Result(0xabc, s1, CommandStatus.Accepted), 0.05, out var e1), "complete 1");
        Equal("p1", (string?)e1.Tag);
        Sequence(new[] { 3, 5 }, e1.Cells);
        True(table.TryComplete(Result(0xabc, s2, CommandStatus.Partial, rejected: 1), 0.1, out _), "complete 2");
        True(table.TryComplete(Result(0xabc, s3, CommandStatus.Rejected, rejected: 1), 0.1, out _), "complete 3");
        False(table.TryComplete(Result(0xabc, s3, CommandStatus.Rejected), 0.2, out _)); // answered twice
        False(table.TryComplete(Result(0x999, s4, CommandStatus.Accepted), 0.2, out _)); // other session
        Equal(1L, table.Accepted);
        Equal(1L, table.Partial);
        Equal(1L, table.Rejected);
        Equal(1L, table.UnknownResults);
        Equal(2L, table.RejectedCells);
        Equal(1, table.Count);
        Equal(table.Sent, table.Accounted);
        True(Math.Abs(table.LastRoundTrip - 0.1) < 1e-9, "round trip measured");

        table.Reset(0xdef); // reload: the open command is abandoned, not lost
        Equal(1L, table.Abandoned);
        Equal(0, table.Count);
        Equal(1u, table.Allocate());
        Equal(table.Sent, table.Accounted);

        var tiny = new PendingCommandTable(maxPending: 1);
        True(tiny.Add(1, PlayerCommandKind.Dig, null, 0, null), "first fits");
        False(tiny.Add(2, PlayerCommandKind.Dig, null, 0, null));
        Equal(1L, tiny.Dropped);
        Equal(tiny.Sent, tiny.Accounted);
        True(table.Describe(1).Contains("lost=0"), table.Describe(1));
    }

    static void PendingNewerTouching()
    {
        var table = new PendingCommandTable();
        table.Reset(1);
        table.Add(1, PlayerCommandKind.Dig, new[] { 10, 11 }, 0, null);
        table.Add(2, PlayerCommandKind.Cancel, new[] { 11 }, 0, null);
        table.Add(3, PlayerCommandKind.Prioritize, new[] { 12 }, 0, null);
        True(table.HasNewerTouching(11, 1, PlayerCommandKind.Dig), "the cancel is newer than the dig on cell 11");
        False(table.HasNewerTouching(10, 1, PlayerCommandKind.Dig));
        False(table.HasNewerTouching(11, 2, PlayerCommandKind.Cancel));
        // another player's site in cell 12 is not held back by this client's pending prioritize there
        False(table.HasNewerTouching(12, 0, PlayerCommandKind.Build));
        True(table.HasNewerTouching(12, 0, PlayerCommandKind.Prioritize), "same part of the cell");
        True(table.HasNewerTouching(11, 0, PlayerCommandKind.Build), "a pending cancel can remove sites");
        table.TryComplete(Result(1, 2, CommandStatus.Accepted), 0, out _);
        False(table.HasNewerTouching(11, 1, PlayerCommandKind.Dig));

        // settings of one building: a newer change of another setting does not hold back this one's host value (188)
        var settings = new PendingCommandTable();
        settings.Reset(1);
        settings.Add(1, PlayerCommandKind.Setting, new[] { 50 }, 0, null, part: 111);
        settings.Add(2, PlayerCommandKind.Setting, new[] { 50 }, 0, null, part: 222);
        settings.Add(3, PlayerCommandKind.Setting, new[] { 50 }, 0, null, part: 111);
        True(settings.HasNewerTouching(50, 1, PlayerCommandKind.Setting, 111), "a newer change of the same setting");
        False(settings.HasNewerTouching(50, 2, PlayerCommandKind.Setting, 222), "only other settings are newer");
        True(settings.HasNewerTouching(50, 2, PlayerCommandKind.Setting, 0), "part 0 means every setting");
        settings.Add(4, PlayerCommandKind.Setting, new[] { 50 }, 0, null);
        True(settings.HasNewerTouching(50, 3, PlayerCommandKind.Setting, 111), "a newer command of unknown part touches all");
        False(settings.HasNewerTouching(50, 3, PlayerCommandKind.Dig, 111), "another aspect");
    }

    static void PendingResendAndTimeout()
    {
        var table = new PendingCommandTable(keepRejections: 2);
        table.Reset(1);
        table.Add(1, PlayerCommandKind.Mop, new[] { 1 }, 0, null);
        table.Add(2, PlayerCommandKind.Mop, new[] { 2 }, 1, null);
        Equal(0, table.DueForResend(2.9, 3, 3).Count);
        var due = table.DueForResend(3.0, 3, 3);
        Equal(1, due.Count);
        Equal(2, due[0].Attempts);
        Equal(0, table.DueForResend(5.9, 3, 3).Where(e => e.Sequence == 1).Count()); // waits again after a resend
        Equal(1, table.DueForResend(6.0, 3, 3).Count); // seq 1's third send (seq 2 was resent at 5.9)
        Equal(0, table.DueForResend(99, 3, 3).Where(e => e.Sequence == 1).Count()); // max attempts reached
        Equal(4L, table.Resent);
        Equal(10.0, table.OldestAge(10));
        var expired = table.Expire(10.5, 10);
        Equal(1, expired.Count);
        Equal(1u, expired[0].Sequence);
        Equal(1L, table.TimedOut);
        Equal(1, table.Count);
        Equal(table.Sent, table.Accounted);

        for (uint s = 10; s < 14; s++)
        {
            table.Add(s, PlayerCommandKind.Build, new[] { (int)s }, 20, null);
            var r = Result(1, s, CommandStatus.Rejected, rejected: 1);
            r.Cells.Add(new CellOutcome { Index = 0, Cell = (int)s, Result = CellResult.Rejected, Reason = CommandReason.Obstacle });
            table.TryComplete(r, 21, out _);
        }
        Equal(2, table.Rejections.Count);
        Equal(13u, table.Rejections[1].Sequence);
        Equal(13, table.Rejections[1].FirstCell);
        Equal(PlayerCommandKind.Build, table.Rejections[1].Kind);
        Equal(1.0, table.Rejections[1].Age);
    }

    static void AspectRules()
    {
        True(CommandAspectMap.Overlap(PlayerCommandKind.Dig, PlayerCommandKind.Cancel), "dig and cancel share markers");
        True(CommandAspectMap.Overlap(PlayerCommandKind.Build, PlayerCommandKind.UtilityBuild), "both place sites");
        True(CommandAspectMap.Overlap(PlayerCommandKind.Deconstruct, PlayerCommandKind.BuildingAction), "both mark for deconstruction");
        False(CommandAspectMap.Overlap(PlayerCommandKind.Dig, PlayerCommandKind.Build));
        False(CommandAspectMap.Overlap(PlayerCommandKind.Prioritize, PlayerCommandKind.Build));
        False(CommandAspectMap.Overlap(PlayerCommandKind.Harvest, PlayerCommandKind.Setting));
        Equal(CommandAspects.None, CommandAspectMap.Of(PlayerCommandKind.None));
        foreach (PlayerCommandKind kind in Enum.GetValues(typeof(PlayerCommandKind)))
        {
            if (kind != PlayerCommandKind.None)
                True(CommandAspectMap.Overlap(kind, kind), $"{kind} overlaps itself");
        }
    }

    static void BatchRules()
    {
        var batch = new CommandBatch(PlayerCommandKind.Deconstruct, new byte[] { 1, 2 }, 10);
        True(batch.Accepts(PlayerCommandKind.Deconstruct, new byte[] { 1, 2 }), "same kind and header");
        False(batch.Accepts(PlayerCommandKind.Deconstruct, new byte[] { 1, 3 }));
        False(batch.Accepts(PlayerCommandKind.Cancel, new byte[] { 1, 2 }));
        batch.Add(5, new byte[] { 0 }, new byte[0]);
        batch.Add(6, null!, null!);
        Equal(2, batch.Count);
        Equal(0, batch.Payload.Entries[1].Predicted.Length);
        False(batch.IsDue(10.05, 0.1, 100));
        True(batch.IsDue(10.2, 0.1, 100), "due by age");
        True(batch.IsDue(10.0, 0.1, 2), "due by size");
    }

    static void EndToEnd()
    {
        // The client sends 1..5; the transport duplicates 2 and delivers 4 before 3. The host applies every command
        // exactly once in order and answers each; the client ends with nothing pending and nothing lost.
        var client = new PendingCommandTable();
        client.Reset(42);
        var host = new CommandSequencer<CommandEnvelope, CommandResult>();
        var applied = new List<uint>();
        var answers = new List<CommandResult>();
        var sent = new List<CommandEnvelope>();
        for (int i = 0; i < 5; i++)
        {
            uint s = client.Allocate();
            var env = new CommandEnvelope { PlayerId = 7, Session = 42, Sequence = s, Kind = PlayerCommandKind.Dig };
            client.Add(s, env.Kind, new[] { 100 + i }, i * 0.1, env);
            sent.Add(env);
        }
        var wire = new[] { sent[0], sent[1], sent[1], sent[3], sent[2], sent[4] };
        double now = 1;
        foreach (var env in wire)
        {
            var copy = RoundTrip(env.Write, CommandEnvelope.Read);
            var ready = new List<CommandEnvelope>();
            var verdict = host.Offer(copy.PlayerId, copy.Session, copy.Sequence, copy, now, ready);
            if (verdict == SequenceVerdict.Duplicate && host.TryGetResult(copy.PlayerId, copy.Session, copy.Sequence, out var cached))
                answers.Add(cached);
            foreach (var cmd in ready)
            {
                applied.Add(cmd.Sequence);
                var builder = new CommandResultBuilder(cmd.Session, cmd.Sequence, cmd.Kind);
                builder.Matched(0, 0);
                var result = builder.Build(1000 + cmd.Sequence);
                host.StoreResult(cmd.PlayerId, cmd.Session, cmd.Sequence, result);
                answers.Add(result);
            }
            now += 0.01;
        }
        Sequence(new uint[] { 1, 2, 3, 4, 5 }, applied);
        Equal(6, answers.Count); // five results and one re-answer of the duplicate
        foreach (var answer in answers)
            client.TryComplete(RoundTrip(answer.Write, CommandResult.Read), now, out _);
        Equal(0, client.Count);
        Equal(5L, client.Accepted);
        Equal(1L, client.UnknownResults);
        Equal(client.Sent, client.Accounted);
        Equal(5L, host.StatsOf(7).Applied);
        Equal(1L, host.StatsOf(7).Duplicates);
    }

    // ---- helpers ------------------------------------------------------------------------------

    static CommandResult Result(uint session, uint sequence, CommandStatus status, int rejected = 0)
    {
        return new CommandResult { Session = session, Sequence = sequence, Status = status, RejectedCount = rejected, EntryCount = Math.Max(1, rejected) };
    }

    static byte[] Bytes(System.Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using (var writer = new BinaryWriter(ms))
            write(writer);
        return ms.ToArray();
    }

    static T Read<T>(byte[] bytes, Func<BinaryReader, T> read)
    {
        using var ms = new MemoryStream(bytes);
        using var reader = new BinaryReader(ms);
        return read(reader);
    }

    static T RoundTrip<T>(System.Action<BinaryWriter> write, Func<BinaryReader, T> read)
    {
        return Read(Bytes(write), read);
    }

    static void True(bool value, string what)
    {
        if (!value) throw new InvalidOperationException($"expected true: {what}");
    }

    static void False(bool value)
    {
        if (value) throw new InvalidOperationException("expected false");
    }

    static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new InvalidOperationException($"expected {expected}, got {actual}");
    }

    static void Sequence<T>(IReadOnlyList<T> expected, IReadOnlyList<T> actual)
    {
        if (!expected.SequenceEqual(actual))
            throw new InvalidOperationException($"expected [{string.Join(", ", expected)}], got [{string.Join(", ", actual)}]");
    }

    static void Throws<TException>(System.Action action) where TException : Exception
    {
        try { action(); }
        catch (TException) { return; }
        throw new InvalidOperationException($"expected {typeof(TException).Name}");
    }

    static void ThrowsData(System.Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new InvalidOperationException("expected InvalidDataException");
    }
}
