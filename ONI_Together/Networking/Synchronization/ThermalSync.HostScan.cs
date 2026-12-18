using ONI_Together.Networking.Packets.World;
using Shared.Sync;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>Slice 4b, host: what each stream reads in one client's viewport, and the packets it sends.</summary>
    internal static partial class ThermalSync
    {
        /// <summary>
        /// A building's slot (origin cell, object layer) and structure temperature. Constructed tiles (no structure
        /// temperature: TileTemperature reads the cell) and bypassed doors (the cell's temperature) are the cell stream's.
        /// </summary>
        private static bool TryReadBuilding(BuildingComplete building, out int cell, out int layer, out uint key)
        {
            cell = layer = 0;
            key = 0;
            var def = building.Def;
            if (def == null || !def.UseStructureTemperature) return false;
            cell = Grid.PosToCell(building);
            layer = (int)def.ObjectLayer;
            return Grid.IsValidCell(cell) && ThermalSyncRules.TryBuildingKey(cell, layer, out key);
        }

        private static bool TryBuildingKelvin(BuildingComplete building, out float kelvin)
        {
            kelvin = 0f;
            var handle = GameComps.StructureTemperatures.GetHandle(building.gameObject);
            if (!handle.IsValid()) return false;
            var payload = GameComps.StructureTemperatures.GetPayload(handle);
            if (payload.bypass || payload.primaryElement == null) return false;
            kelvin = payload.primaryElement.Temperature;
            return kelvin > 0f && !float.IsInfinity(kelvin);
        }

        private static bool IsTemperatureControl(BuildingComplete building) =>
            building.Def != null && TemperatureControlIds.Contains(building.Def.PrefabID);

        private static void CollectBuildings(ulong playerId, int x0, int y0, int x1, int y1)
        {
            var partitioner = GameScenePartitioner.Instance;
            if (partitioner == null) return;
            var hot = HotCells.Enabled ? HotCells.Set : null;
            uint step = HotCells.Step;
            Gathered.Clear();
            partitioner.GatherEntries(x0, y0, x1 - x0 + 1, y1 - y0 + 1, partitioner.completeBuildings, Gathered);
            for (int i = 0; i < Gathered.Count; i++)
            {
                if (!(Gathered[i].obj is BuildingComplete building) || building == null) continue;
                if (!TryReadBuilding(building, out int cell, out _, out uint key)) continue;
                int world = Grid.WorldIdx[cell];
                var skip = SkipOf(playerId, world);
                if (skip != ThermalSkip.None)
                {
                    Collector.Hold(skip);
                    continue;
                }
                if (!TryBuildingKelvin(building, out float kelvin)) continue;
                bool fine = IsTemperatureControl(building) || (hot != null && hot.ClassOf(cell, step) != HotClass.Normal);
                Collector.OfferBuilding(key, (byte)world, kelvin, fine);
            }
            Gathered.Clear();
        }

        /// <summary>The host's rot state of a rottable (0 without one).</summary>
        private static byte RotStateOf(Rottable.Instance smi) =>
            smi == null ? (byte)0 : ThermalSyncRules.PackRot((int)Rottable.RefrigerationLevel(smi), (int)Rottable.AtmosphereQuality(smi));

        /// <summary>Loose items (EntityReconciler's filter: NetId, no critters, duplicants or worn gear) and food in storages.</summary>
        private static void CollectItems(ulong playerId, int x0, int y0, int x1, int y1)
        {
            var partitioner = GameScenePartitioner.Instance;
            if (partitioner == null) return;
            int w = x1 - x0 + 1, h = y1 - y0 + 1;
            Gathered.Clear();
            partitioner.GatherEntries(x0, y0, w, h, partitioner.pickupablesLayer, Gathered);
            for (int i = 0; i < Gathered.Count; i++)
            {
                if (!(Gathered[i].obj is Pickupable item) || item == null) continue;
                if (!EntityReconciler.Counts(item, out var identity)) continue;
                OfferItem(playerId, item, identity.NetId, item.GetSMI<Rottable.Instance>());
            }
            Gathered.Clear();
            partitioner.GatherEntries(x0, y0, w, h, partitioner.storedPickupablesLayer, Gathered);
            for (int i = 0; i < Gathered.Count; i++)
            {
                if (!(Gathered[i].obj is Pickupable stored) || stored == null || stored.storage == null) continue;
                var smi = stored.GetSMI<Rottable.Instance>();
                if (smi == null && (stored.KPrefabID == null || !stored.KPrefabID.HasTag(GameTags.Edible))) continue;
                var identity = stored.gameObject.GetExistingNetIdentity();
                if (identity == null || identity.NetId == 0) continue;
                OfferItem(playerId, stored, identity.NetId, smi);
            }
            Gathered.Clear();
        }

        private static void OfferItem(ulong playerId, Pickupable item, int netId, Rottable.Instance smi)
        {
            int cell = Grid.PosToCell(item);
            if (!Grid.IsValidCell(cell)) return;
            int world = Grid.WorldIdx[cell];
            var skip = SkipOf(playerId, world);
            if (skip != ThermalSkip.None)
            {
                Collector.Hold(skip);
                return;
            }
            var pe = item.PrimaryElement;
            if (pe == null) return;
            float kelvin = pe.Temperature;
            if (!(kelvin > 0f) || float.IsInfinity(kelvin)) return;
            Collector.OfferItem(unchecked((uint)netId), (byte)world, kelvin, RotStateOf(smi), smi != null);
        }

        private static unsafe void CollectRadiation(ThermalPeerShadow peer, ulong playerId, int x0, int y0, int x1, int y1)
        {
            if (Grid.radiation == null) return;
            int width = Grid.WidthInCells, rows = y1 - y0 + 1;
            int count = ThermalSyncRules.RowWindow(rows, x1 - x0 + 1, ThermalSyncRules.MaxRadiationCellsPerScan, ref peer.RadiationRowCursor, out int start);
            for (int k = 0; k < count; k++)
            {
                int row = (y0 + (start + k) % rows) * width;
                for (int x = x0; x <= x1; x++)
                {
                    int cell = row + x;
                    int world = Grid.WorldIdx[cell];
                    if (world == ClusterManager.INVALID_WORLD_IDX) continue;
                    var skip = SkipOf(playerId, world);
                    if (skip != ThermalSkip.None)
                    {
                        Collector.Hold(skip);
                        continue;
                    }
                    Collector.OfferRadiation(cell, (byte)world, Grid.radiation[cell]);
                }
            }
        }

        /// <summary>Caps, encodes and sends one client's candidates; only what reached the transport enters its shadow.</summary>
        private static void SendSelected(MultiplayerPlayer player, ThermalStream stream, uint seq, HostCounters counters)
        {
            counters.Capped += Collector.Select();
            counters.SkippedPaused += Collector.SkippedPaused;
            counters.SkippedSwap += Collector.SkippedSwap;
            counters.Forgotten += Collector.Forgotten;
            if (Collector.Selected.Count == 0) return;
            ThermalCodec.ToRecords(stream, Collector.Selected, Records);
            int entry = 0;
            for (int rec = 0; rec < Records.Count;)
            {
                int take = ThermalCodec.TakeRecords(stream, Records, rec, seq, ThermalSyncRules.MaxBodyBytes);
                int covered = ThermalCodec.EntriesCovered(Records, rec, take);
                var packet = ThermalSyncPacket.Encode(stream, seq, Records, rec, take);
                if (PacketSender.SendToPlayer(player.PlayerId, packet, PacketSendMode.Unreliable))
                {
                    Collector.MarkSent(entry, covered);
                    counters.Packets++;
                    counters.Bytes += packet.Body.Length;
                }
                else
                {
                    counters.SendFailed++;
                }
                entry += covered;
                rec += take;
            }
            counters.Entries += Collector.Sent;
            for (int r = 0; r < counters.ByReason.Length; r++) counters.ByReason[r] += Collector.SentByReason[r];
            Records.Clear();
        }
    }
}
