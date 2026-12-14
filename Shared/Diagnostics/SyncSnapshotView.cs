#nullable enable
using System.Collections.Generic;
using System.Globalization;
using Shared.OxySync;

namespace Shared.Diagnostics
{
    /// <summary>
    /// The part of the world a client was receiving when the snapshot was taken. The host streams SyncVars, anims and
    /// critter positions only for the chunk interest groups a client subscribes to (its camera rectangle, see
    /// PlayerCursorPacket.UpdateChunkSubscriptions) and sends a full state when the client subscribes again; whatever a
    /// client holds elsewhere is as old as its last visit. Snapshot c366: 77 % of the LAN client's StatusItems blobs in
    /// w0 (the other player's world) differed or were never received, 1.4 % in its own w4.
    /// <para>
    /// Exact when the host dump lists the client's groups (G records, since this change); otherwise approximated by the
    /// client's active world, which still counts its own off-screen chunks as in view.
    /// </para>
    /// </summary>
    public sealed class SyncSnapshotView
    {
        public const int ChunkSize = 16;

        private readonly SortedSet<int>? _groups;

        public int ActiveWorld { get; }
        public int GridWidth { get; }
        public bool Exact => _groups != null;
        public int GroupCount => _groups?.Count ?? 0;

        public SyncSnapshotView(SortedSet<int>? groups, int activeWorld, int gridWidth)
        {
            _groups = groups;
            ActiveWorld = activeWorld;
            GridWidth = gridWidth;
        }

        public static SyncSnapshotView For(SyncSnapshotDump host, SyncSnapshotDump client)
        {
            host.Views.TryGetValue(client.Get("playerId"), out var groups);
            int.TryParse(client.Get("activeWorld", "-1"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int world);
            return new SyncSnapshotView(groups, world, GridWidthOf(host.Get("grid", client.Get("grid"))));
        }

        /// <summary>"1978x411" to 1978 (0 when unknown).</summary>
        public static int GridWidthOf(string grid)
        {
            int x = grid.IndexOf('x');
            return x > 0 && int.TryParse(grid.Substring(0, x), NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) ? w : 0;
        }

        /// <summary>A group the client receives updates for: broadcast and custom groups always, chunk groups when subscribed.</summary>
        public bool Covers(int group)
        {
            if (!InterestGroupIds.IsChunkGroup(group)) return true;
            if (_groups != null) return _groups.Contains(group);
            if (ActiveWorld < 0) return true;
            return InterestGroupIds.TryUnpack(group, out int world, out _, out _) && world == ActiveWorld;
        }

        /// <summary>Whether the chunk of <paramref name="cell"/> in <paramref name="world"/> is in view (unknown places count as in view).</summary>
        public bool CoversCell(int world, int cell)
        {
            if (cell < 0 || world < 0 || GridWidth <= 0) return true;
            return Covers(InterestGroupIds.ForCell(world, cell % GridWidth, cell / GridWidth, ChunkSize));
        }

        public string Describe() => Exact
            ? "exact: " + GroupCount.ToString(CultureInfo.InvariantCulture) + " subscribed chunk groups"
            : ActiveWorld >= 0
                ? "approximate: the client's active world w" + ActiveWorld.ToString(CultureInfo.InvariantCulture) + " (no subscription list in this snapshot)"
                : "unknown: every difference counts";
    }
}
