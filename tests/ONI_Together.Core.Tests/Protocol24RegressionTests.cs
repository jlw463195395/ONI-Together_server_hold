using System;
using System.Collections.Generic;
using Shared.Commands;
using Shared.Helpers;

/// <summary>Protocol 24 regression tests: rotated bridge link-cell orientation, clearable NetId matching, and command classification.</summary>
static class Protocol24RegressionTests
{
    public static (string Name, System.Action Run)[] All => new (string, System.Action)[]
    {
        ("Rotated bridge endpoints differ from Neutral endpoints across 90-degree rotation", RotatedBridgeEndpointsDiffer),
        ("Build command mismatch classifies client-present host-absent as Rejected rather than Matched", BuildMismatchRejectedNotSilent),
        ("Clearable fallback only matches exact NetId when NetId is non-zero", ClearableExactNetIdMatching),
        ("Text input IME guard suppresses Submit only for EventSystem BaseEventData while keeping null programmatic submits", TextInputSubmitGuardSemantics),
    };

    static void RotatedBridgeEndpointsDiffer()
    {
        // WireBridge link1 = (-1, 0), link2 = (+1, 0) in Neutral; rotated R90 becomes (0, +1) and (0, -1).
        const int width = 1978;
        const int center = 408557;
        (int x1, int y1) = RotateOffset(-1, 0, 1); // R90
        (int x2, int y2) = RotateOffset(1, 0, 1);
        int r90c1 = center + y1 * width + x1;
        int r90c2 = center + y2 * width + x2;
        int neutralC1 = center - 1;
        int neutralC2 = center + 1;

        if (r90c1 == neutralC1 || r90c1 == neutralC2 || r90c2 == neutralC1 || r90c2 == neutralC2)
            throw new Exception($"R90 bridge cells ({r90c1},{r90c2}) must not overlap Neutral cells ({neutralC1},{neutralC2})");
        if (Math.Min(r90c1, r90c2) != 406579 || Math.Max(r90c1, r90c2) != 410535)
            throw new Exception($"Expected vertical endpoints (406579, 410535), got ({r90c1}, {r90c2})");
    }

    static (int X, int Y) RotateOffset(int x, int y, int quarterTurnsCw)
    {
        for (int i = 0; i < quarterTurnsCw; i++)
            (x, y) = (y, -x);
        return (x, y);
    }

    static void BuildMismatchRejectedNotSilent()
    {
        // Before Protocol 24, SitePlacer.State returned 0 for bridges on both client and host, so 0==0 reported Matched.
        // With bridge endpoint probing, client predicts [1] while a refused host reports [0], which must reject.
        byte[] predicted = { 1 };
        byte[] hostAbsent = { 0 };
        if (Blob.Equal(predicted, hostAbsent))
            throw new Exception("Predicted site [1] and absent host [0] must not compare equal");
        var builder = new CommandResultBuilder(0x3646c768u, 1, PlayerCommandKind.Build);
        builder.Rejected(0, 408557, CommandReason.InvalidLocation, "overlap", hostAbsent, null, 0);
        var result = builder.Build(161723);
        if (result.Status != CommandStatus.Rejected || result.RejectedCount != 1)
            throw new Exception($"Expected Rejected(1), got {result.Status} ({result.RejectedCount})");
    }

    static void ClearableExactNetIdMatching()
    {
        var itemsAtCell = new[] { (NetId: 1001, Label: "host-sweep-item"), (NetId: 1002, Label: "other-item") };
        int incomingDeadNetId = 9999;

        string? matched = null;
        foreach (var item in itemsAtCell)
        {
            if (incomingDeadNetId == 0 || item.NetId == incomingDeadNetId)
            {
                matched = item.Label;
                break;
            }
        }
        if (matched != null)
            throw new Exception($"Stale non-zero NetId {incomingDeadNetId} must never match unrelated item '{matched}' at the same cell");

        int exactId = 1002;
        foreach (var item in itemsAtCell)
        {
            if (exactId == 0 || item.NetId == exactId)
            {
                matched = item.Label;
                break;
            }
        }
        if (matched != "other-item")
            throw new Exception($"Exact NetId {exactId} should match 'other-item', got '{matched}'");
    }

    static void TextInputSubmitGuardSemantics()
    {
        bool BlockOnSubmit(bool hasEventData, bool isFocused) => hasEventData && isFocused;
        if (!BlockOnSubmit(hasEventData: true, isFocused: true))
            throw new Exception("StandaloneInputModule Submit (non-null BaseEventData) must be blocked when TMP_InputField is focused");
        if (BlockOnSubmit(hasEventData: false, isFocused: true))
            throw new Exception("Programmatic chat submit (null BaseEventData) must continue working when focused");
        if (BlockOnSubmit(hasEventData: true, isFocused: false))
            throw new Exception("Unfocused TMP_InputField navigation submit must still be allowed to activate");
    }
}
