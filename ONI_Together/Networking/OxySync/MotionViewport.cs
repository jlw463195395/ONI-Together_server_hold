using System.Collections.Generic;
using ONI_Together.Networking.Components;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Networking.OxySync
{
    /// <summary>
    /// Host: the "in a client's view" test for position rates (perf audit A-F11, <see cref="ViewportRules"/>): the
    /// OxySync transform tiers and DupeWorldInterest's per-viewer throttle. The connected viewports are copied once per
    /// frame, so the per-entity test neither allocates nor walks the session dictionary.
    /// </summary>
    internal static class MotionViewport
    {
        private static readonly List<(ulong PlayerId, RectInt Rect)> Viewports = new List<(ulong, RectInt)>(8);
        private static int _frame = -1;

        private static void Refresh(WorldStateSyncer ws)
        {
            int frame = Time.frameCount;
            if (frame == _frame) return;
            _frame = frame;
            ws.GetActiveClientViewports(Viewports);
        }

        internal static bool IsCellInAnyClientView(WorldStateSyncer ws, int cell)
        {
            if (ws == null || !Grid.IsValidCell(cell)) return false;
            Refresh(ws);
            Grid.CellToXY(cell, out int x, out int y);
            for (int i = 0; i < Viewports.Count; i++)
            {
                var r = Viewports[i].Rect;
                if (ViewportRules.Contains(x, y, r.xMin, r.yMin, r.xMax, r.yMax))
                    return true;
            }
            return false;
        }

        internal static bool IsCellInPlayerView(WorldStateSyncer ws, ulong playerId, int cell)
        {
            if (ws == null || !Grid.IsValidCell(cell) || !ws.ClientViewports.TryGetValue(playerId, out var r)) return false;
            Grid.CellToXY(cell, out int x, out int y);
            return ViewportRules.Contains(x, y, r.xMin, r.yMin, r.xMax, r.yMax);
        }
    }
}
