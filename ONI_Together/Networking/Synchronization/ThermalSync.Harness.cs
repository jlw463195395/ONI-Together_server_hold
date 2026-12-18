using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Shared.Sync;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// TestHarness "thermal [TAG]" (Slice 4b): the summary line; with TAG also the camera area's building temperatures
    /// ("cell:layer" -> K), items (NetId -> [K, refrigeration level, atmosphere quality, client holds the host's state]) and
    /// radiation (cell -> rads, non-zero) -> thermal_TAG.json, for a host / client comparison. The same filters as the streams.
    /// </summary>
    internal static partial class ThermalSync
    {
        internal static string Harness(string[] a, Func<string, object, string> writeJson)
        {
            string line = SummaryLine();
            if (a.Length < 2) return line;
            if (Game.Instance == null || Grid.WidthInCells <= 0) return line + " (no game)";
            string path = writeJson("thermal_" + a[1], Snapshot(line));
            return line + " -> " + path;
        }

        private static string SummaryLine()
        {
            bool host = MultiplayerSession.IsHost;
            var sb = new StringBuilder(320);
            sb.Append("thermal role=").Append(host ? "host" : MultiplayerSession.IsClient ? "client" : "none")
                .Append(" hostStreams=").Append(ClientNativeMirror.HostStreams).Append(" active=").Append(ClientNativeMirror.Active);
            for (int s = 0; s < ThermalSyncRules.StreamCount; s++)
            {
                sb.Append(" | ").Append(StreamNames[s]).Append(':');
                if (host)
                {
                    var h = Host[s];
                    sb.Append(" scans=").Append(h.Scans).Append(" sent=").Append(h.Entries).Append(" bytes=").Append(h.Bytes)
                        .Append(" capped=").Append(h.Capped).Append(" paused=").Append(h.SkippedPaused).Append(" swap=").Append(h.SkippedSwap);
                }
                else
                {
                    var c = Client[s];
                    sb.Append(" packets=").Append(c.Packets).Append(" applied=").Append(c.Applied).Append(" notFound=").Append(c.NotFound)
                        .Append(" stale=").Append(c.Stale).Append(" ignored=").Append(c.Ignored);
                }
            }
            if (host)
            {
                sb.Append(" | peers=").Append(Peers.Count);
                // the viewport each client reported (WorldStateSyncer), which the scans cover with an 8-cell margin
                var ws = Components.WorldStateSyncer.Instance;
                if (ws != null)
                    foreach (var kv in ws.ClientViewports)
                    {
                        var r = kv.Value;
                        int confirmed = Peers.TryGetValue(kv.Key, out var peer) ? peer.RadiationConfirmed.CountSet : -1;
                        sb.Append(" view[").Append(kv.Key % 100000).Append("]=").Append(r.xMin).Append(',').Append(r.yMin).Append("..")
                            .Append(r.xMax).Append(',').Append(r.yMax).Append(" radConfirmed=").Append(confirmed);
                    }
            }
            else
            {
                sb.Append(" | rotStates=").Append(RotStates.Count).Append(" rotOverrides=").Append(RotOverrides).Append(" radOverlay=").Append(Overlay.Count);
                int ox0 = int.MaxValue, oy0 = int.MaxValue, ox1 = int.MinValue, oy1 = int.MinValue;
                for (int i = 0; i < Overlay.Count; i++)
                {
                    Grid.CellToXY(Overlay.CellAt(i), out int ox, out int oy);
                    if (ox < ox0) ox0 = ox; if (oy < oy0) oy0 = oy; if (ox > ox1) ox1 = ox; if (oy > oy1) oy1 = oy;
                }
                if (Overlay.Count > 0) sb.Append(" overlayBox=").Append(ox0).Append(',').Append(oy0).Append("..").Append(ox1).Append(',').Append(oy1);
                var cm = Components.CursorManager.Instance;
                if (cm != null) sb.Append(" reportedView=").Append(cm.DescribeLastView());
            }
            sb.Append(" errors=").Append(Errors);
            return sb.ToString();
        }

        private static unsafe Dictionary<string, object> Snapshot(string line)
        {
            var area = GridVisibleArea.GetVisibleArea();
            int x0 = Math.Max(0, area.Min.x), y0 = Math.Max(0, area.Min.y);
            int x1 = Math.Min(Grid.WidthInCells - 1, area.Max.x), y1 = Math.Min(Grid.HeightInCells - 1, area.Max.y);
            var buildings = new Dictionary<string, float>();
            var items = new Dictionary<string, object>();
            var radiation = new Dictionary<string, float>();
            int rotHeld = 0;
            var partitioner = GameScenePartitioner.Instance;
            if (partitioner != null && x1 >= x0 && y1 >= y0)
            {
                int w = x1 - x0 + 1, h = y1 - y0 + 1;
                Gathered.Clear();
                partitioner.GatherEntries(x0, y0, w, h, partitioner.completeBuildings, Gathered);
                for (int i = 0; i < Gathered.Count; i++)
                {
                    if (!(Gathered[i].obj is BuildingComplete building) || building == null) continue;
                    if (!TryReadBuilding(building, out int cell, out int layer, out _) || !TryBuildingKelvin(building, out float kelvin)) continue;
                    buildings[cell.ToString(CultureInfo.InvariantCulture) + ":" + layer.ToString(CultureInfo.InvariantCulture)] = (float)Math.Round(kelvin, 2);
                }
                Gathered.Clear();
                partitioner.GatherEntries(x0, y0, w, h, partitioner.pickupablesLayer, Gathered);
                for (int i = 0; i < Gathered.Count; i++)
                    if (Gathered[i].obj is Pickupable item && item != null && EntityReconciler.Counts(item, out var identity))
                        AddItem(items, item, identity.NetId, ref rotHeld);
                Gathered.Clear();
                partitioner.GatherEntries(x0, y0, w, h, partitioner.storedPickupablesLayer, Gathered);
                for (int i = 0; i < Gathered.Count; i++)
                {
                    if (!(Gathered[i].obj is Pickupable stored) || stored == null || stored.storage == null) continue;
                    if (stored.GetSMI<Rottable.Instance>() == null && (stored.KPrefabID == null || !stored.KPrefabID.HasTag(GameTags.Edible))) continue;
                    var identity = stored.gameObject.GetExistingNetIdentity();
                    if (identity != null && identity.NetId != 0) AddItem(items, stored, identity.NetId, ref rotHeld);
                }
                Gathered.Clear();
            }
            if (DlcManager.IsExpansion1Active() && Grid.radiation != null)
            {
                for (int y = y0; y <= y1; y++)
                {
                    for (int x = x0; x <= x1; x++)
                    {
                        int cell = Grid.XYToCell(x, y);
                        if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] == ClusterManager.INVALID_WORLD_IDX) continue;
                        float rads = Grid.radiation[cell];
                        if (!ThermalSyncRules.IsZeroRadiation(rads))
                            radiation[cell.ToString(CultureInfo.InvariantCulture)] = (float)Math.Round(rads, 1);
                    }
                }
            }
            return new Dictionary<string, object>
            {
                ["line"] = line,
                ["role"] = MultiplayerSession.IsHost ? "host" : "client",
                ["active"] = ClientNativeMirror.Active,
                ["area"] = new[] { x0, y0, x1, y1 },
                ["buildings"] = buildings,
                ["items"] = items,
                ["radiation"] = radiation,
                ["rotHeld"] = rotHeld,
                ["counts"] = new Dictionary<string, object>
                {
                    ["buildings"] = buildings.Count,
                    ["items"] = items.Count,
                    ["radiation"] = radiation.Count,
                },
                ["describe"] = Describe(),
            };
        }

        private static void AddItem(Dictionary<string, object> items, Pickupable item, int netId, ref int rotHeld)
        {
            var pe = item.PrimaryElement;
            if (pe == null) return;
            var smi = item.GetSMI<Rottable.Instance>();
            int level = -1, atmosphere = -1;
            bool held = false;
            if (smi != null)
            {
                // On a mirror client these go through ThermalRotPatches: the host's state when one is held.
                level = (int)Rottable.RefrigerationLevel(smi);
                atmosphere = (int)Rottable.AtmosphereQuality(smi);
                held = RotStates.ContainsKey(item.gameObject.GetInstanceID());
                if (held) rotHeld++;
            }
            items[netId.ToString(CultureInfo.InvariantCulture)] = new object[] { Math.Round(pe.Temperature, 2), level, atmosphere, held };
        }
    }
}
