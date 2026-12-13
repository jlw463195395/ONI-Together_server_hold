using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using ONI_Together.DebugTools;
using UnityEngine;
using static LogicGateVisualizer;

namespace ONI_Together.Misc
{
    public static class BuildingUtils
    {
        public static bool ValidCell(GameObject visualizer, BuildingDef def, int cell, Orientation orientation)
        {
            if (Grid.IsValidCell(cell)
                && Grid.IsVisible(cell))
            {
                bool IsValidPlaceLocation = def.IsValidPlaceLocation(visualizer, cell, orientation, out string failReason);
                bool IgnorableFailReason =
                    failReason == global::STRINGS.UI.TOOLTIPS.HELP_BUILDLOCATION_WALL
                    || failReason == global::STRINGS.UI.TOOLTIPS.HELP_BUILDLOCATION_CORNER
                    || failReason == global::STRINGS.UI.TOOLTIPS.HELP_BUILDLOCATION_CORNER_FLOOR
                    || (failReason == global::STRINGS.UI.TOOLTIPS.HELP_BUILDLOCATION_BACK_WALL_REQUIRED);

                bool validCell = (IsValidPlaceLocation || IgnorableFailReason);
                bool replacement = false;
                return (validCell || replacement);
            }

            return false;
        }

        public static byte[] EncodeStorageToBytes(Storage storage)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);

            writer.Write(storage.capacityKg);

            var validItems = new List<GameObject>();
            for (int i = 0; i < storage.items.Count; i++)
            {
                var go = storage.items[i];
                if (go == null) continue;
                var pe = go.GetComponent<PrimaryElement>();
                if (pe == null || pe.Mass <= 0f) continue;
                if (!go.TryGetComponent<KPrefabID>(out _)) continue;
                validItems.Add(go);
            }

            writer.Write(validItems.Count);
            foreach (var go in validItems)
            {
                var pe = go.GetComponent<PrimaryElement>();
                var prefabID = go.GetComponent<KPrefabID>();
                // Ensure every host-encoded stored item carries a registered NetId so clients never
                // materialize a NetId==0 item that StorageReconciler.CountsItem ignores and duplicates.
                var identity = go.GetComponent<ONI_Together.Networking.Components.NetworkIdentity>();
                if (ONI_Together.Networking.MultiplayerSession.IsHostInSession &&
                    go.GetComponent<CreatureBrain>() == null &&
                    go.GetComponent<MinionIdentity>() == null &&
                    go.GetComponent<Health>() == null)
                {
                    if (identity == null)
                        identity = go.AddOrGet<ONI_Together.Networking.Components.NetworkIdentity>();
                    if (identity != null && identity.NetId == 0)
                        identity.RegisterIdentity();
                }
                writer.Write(identity != null ? identity.NetId : 0);
                writer.Write(prefabID.PrefabTag.GetHashCode());
                writer.Write(pe.Mass);
                writer.Write(pe.Temperature);
                writer.Write(pe.DiseaseIdx);
                writer.Write(pe.DiseaseCount);
            }

            return ms.ToArray();
        }

        public static void EncodeStorageContents(Storage storage, Dictionary<string, Variant> optionalValues, string keyPrefix = "")
        {
            optionalValues[keyPrefix + "stor"] = EncodeStorageToBytes(storage);
        }

        public static void RebuildStorageFromBytes(Storage storage, byte[] data, string diseaseReason = "Multiplayer Sync")
        {
            RebuildFromBlob(storage, data, diseaseReason);
        }

        public static void RebuildStorageFromData(Storage storage, Dictionary<string, Variant> data, string keyPrefix = "", string diseaseReason = "Multiplayer Sync")
        {
            if (storage == null) return;

            if (data.TryGetValue(keyPrefix + "stor", out var blobVar) && blobVar.ByteArray != null)
            {
                RebuildStorageFromBytes(storage, blobVar.ByteArray, diseaseReason);
                return;
            }
            
            DebugConsole.LogError($"[Storage/RebuildStorageFromData] Failed to rebuild storage from data! Key: {keyPrefix + "stor"} not found!");
        }

        // capacityKg + count
        private const int BLOB_HEADER_SIZE = sizeof(float) + sizeof(int);

        /// <summary>
        /// Makes the client's storage hold the host's items (StorageReconciler.ApplyNow): items with the host's NetId
        /// are kept and updated, missing ones are created under the host's NetId, extras removed. It used to delete
        /// everything and rebuild it under new client NetIds on every change, resetting food freshness each time.
        /// </summary>
        private static void RebuildFromBlob(Storage storage, byte[] blob, string diseaseReason)
        {
            if (blob == null || blob.Length < BLOB_HEADER_SIZE)
                return;

            // The state-machine syncers apply blobs from their Update (StateMachineSyncer.OnClientApplyExtra), where an
            // exception would show ONI's crash screen (the nuclear reactor's every frame): log a warning instead.
            try
            {
                using var ms = new MemoryStream(blob);
                using var reader = new BinaryReader(ms);

                reader.ReadSingle(); // capacityKg
                int count = reader.ReadInt32();
                if (count < 0 || count > 4096) return;
                var items = new List<Networking.Packets.World.StorageChunkStatePacket.ItemEntry>(count);
                for (int i = 0; i < count; i++)
                {
                    int netId = reader.ReadInt32();
                    int hash = reader.ReadInt32();
                    float mass = reader.ReadSingle();
                    float temperature = reader.ReadSingle();
                    byte diseaseIdx = reader.ReadByte();
                    int diseaseCount = reader.ReadInt32();
                    if (mass <= 0f) continue;
                    items.Add(new Networking.Packets.World.StorageChunkStatePacket.ItemEntry
                    {
                        NetId = netId, PrefabHash = hash, IsElement = ElementLoader.GetElement(new Tag(hash)) != null,
                        Mass = mass, Temperature = temperature, DiseaseIdx = diseaseIdx, DiseaseCount = diseaseCount,
                    });
                }
                Networking.Synchronization.StorageReconciler.ApplyNow(storage, items);
            }
            catch (System.Exception ex)
            {
                if (++_blobErrors <= 5 || _blobErrors % 200 == 0)
                    DebugConsole.LogWarning($"[Storage/RebuildFromBlob] applying a storage blob failed (#{_blobErrors}): {ex}");
            }
        }

        private static long _blobErrors;

        // UP = Utility Path
        private const int UP_FIRST_CELL_BITS = 22;
        private const int UP_SEG_BITS = 4;
        private const int UP_SEG_COUNT_BITS = 2;
        private const int UP_MAX_SEGMENTS = 2;
        private const int UP_MAX_LEN_PER_SEG = 4;
        private const int UP_MAX_CELLS_PER_CHUNK = 1 + UP_MAX_SEGMENTS * UP_MAX_LEN_PER_SEG; // 9
        
        // Derived bit masks/shifts
        private const int UP_FIRST_CELL_MASK = (1 << UP_FIRST_CELL_BITS) - 1;
        private const int UP_SEGMENTS_BITS = UP_SEG_BITS * UP_MAX_SEGMENTS;
        private const int UP_SEGMENTS_MASK = (1 << UP_SEGMENTS_BITS) - 1;
        private const int UP_SEGMENTS_SHIFT = UP_FIRST_CELL_BITS;
        private const int UP_SEG_COUNT_MASK = (1 << UP_SEG_COUNT_BITS) - 1;
        private const int UP_SEG_COUNT_SHIFT = UP_FIRST_CELL_BITS + UP_SEGMENTS_BITS;
        
        /// <summary>
        /// Encodes a utility build path into an array of 32-bit chunks, each packing up to 9 cells.
        /// Bits 0-21: firstCell index. Bits 22-29: up to 2 direction-run segments (4-bit each:
        /// 2-bit direction + 2-bit run length-1). Bits 30-31: segment count.
        /// </summary>
        public static uint[] EncodeUtilityPath(List<BaseUtilityBuildTool.PathNode> path)
        {
            if (path == null || path.Count <= 1)
                return null;

            List<uint> chunks = new List<uint>();
            int pos = 0;
            int count = path.Count;

            while (pos < count)
            {
                int chunkEnd = pos + UP_MAX_CELLS_PER_CHUNK;
                if (chunkEnd > count)
                    chunkEnd = count;

                int chunkSize = chunkEnd - pos;
                if (chunkSize <= 1)
                    break;

                int firstCell = path[pos].cell;
                uint data = (uint)(firstCell & UP_FIRST_CELL_MASK);

                int segmentsPacked = 0;
                int segmentCount = 0;
                int i = pos + 1;

                while (i < chunkEnd && segmentCount < UP_MAX_SEGMENTS)
                {
                    int from = path[i - 1].cell;
                    int to = path[i].cell;
                    UtilityConnections dir = UtilityConnectionsExtensions.DirectionFromToCell(from, to);
                    if (dir == (UtilityConnections)0)
                        break;

                    int dirIndex;
                    if (dir == UtilityConnections.Right) dirIndex = 0;
                    else if (dir == UtilityConnections.Up) dirIndex = 1;
                    else if (dir == UtilityConnections.Left) dirIndex = 2;
                    else dirIndex = 3;

                    int len = 1;
                    i++;
                    while (i < chunkEnd && len < UP_MAX_LEN_PER_SEG)
                    {
                        int prev = path[i - 1].cell;
                        int curr = path[i].cell;
                        if (UtilityConnectionsExtensions.DirectionFromToCell(prev, curr) != dir)
                            break;
                        len++;
                        i++;
                    }

                    int seg = (dirIndex & UP_SEG_COUNT_MASK) | (((len - 1) & UP_SEG_COUNT_MASK) << UP_SEG_COUNT_BITS);
                    segmentsPacked |= seg << (segmentCount * UP_MAX_LEN_PER_SEG);
                    segmentCount++;
                }

                data |= (uint)(segmentsPacked & UP_SEGMENTS_MASK) << UP_SEGMENTS_SHIFT;
                data |= (uint)(segmentCount & UP_SEG_COUNT_MASK) << UP_SEG_COUNT_SHIFT;

                chunks.Add(data);
                pos = i;
            }

            return chunks.ToArray();
        }
        
        /// <summary>
        /// Decodes an array of 9-cell chunk uints back into a flat int[] of Grid cell indices.
        /// Each chunk is decoded via DecodeChunk and concatenated in order.
        /// </summary>
        public static int[] DecodeUtilityPath(uint[] pathData)
        {
            if (pathData == null || pathData.Length == 0)
                return null;

            List<int> cells = new List<int>(pathData.Length * UP_MAX_CELLS_PER_CHUNK);

            foreach (uint chunk in pathData)
            {
                if (chunk == 0)
                    continue;

                int[] chunkCells = DecodeUtilityPathChunk(chunk);
                if (chunkCells != null)
                    cells.AddRange(chunkCells);
            }

            return cells.ToArray();
        }

        /// <summary>
        /// Encodes a utility build path into an array of 64-bit chunks. Lower 32 bits = path data
        /// (same as EncodeUtilityPath). Upper 32 bits = validity bitmask (bits 0-8 for up to 9 cells).
        /// </summary>
        public static ulong[] EncodeUtilityPathWithValidity(List<BaseUtilityBuildTool.PathNode> path)
        {
            // A single cell is a chunk without segments (DecodeUtilityPathChunk reads it back); "<= 1" dropped every
            // one-cell wire or pipe a player placed with a click, on every other machine.
            if (path == null || path.Count == 0)
                return null;

            List<ulong> chunks = new List<ulong>();
            int pos = 0;
            int count = path.Count;

            while (pos < count)
            {
                int chunkEnd = pos + UP_MAX_CELLS_PER_CHUNK;
                if (chunkEnd > count)
                    chunkEnd = count;

                uint validityMask = 0;
                for (int j = pos; j < chunkEnd; j++)
                {
                    if (path[j].valid)
                        validityMask |= 1u << (j - pos);
                }

                int firstCell = path[pos].cell;
                uint data = (uint)(firstCell & UP_FIRST_CELL_MASK);

                int segmentsPacked = 0;
                int segmentCount = 0;
                int i = pos + 1;

                while (i < chunkEnd && segmentCount < UP_MAX_SEGMENTS)
                {
                    int from = path[i - 1].cell;
                    int to = path[i].cell;
                    UtilityConnections dir = UtilityConnectionsExtensions.DirectionFromToCell(from, to);
                    if (dir == (UtilityConnections)0)
                        break;

                    int dirIndex;
                    if (dir == UtilityConnections.Right) dirIndex = 0;
                    else if (dir == UtilityConnections.Up) dirIndex = 1;
                    else if (dir == UtilityConnections.Left) dirIndex = 2;
                    else dirIndex = 3;

                    int len = 1;
                    i++;
                    while (i < chunkEnd && len < UP_MAX_LEN_PER_SEG)
                    {
                        int prev = path[i - 1].cell;
                        int curr = path[i].cell;
                        if (UtilityConnectionsExtensions.DirectionFromToCell(prev, curr) != dir)
                            break;
                        len++;
                        i++;
                    }

                    int seg = (dirIndex & UP_SEG_COUNT_MASK) | (((len - 1) & UP_SEG_COUNT_MASK) << UP_SEG_COUNT_BITS);
                    segmentsPacked |= seg << (segmentCount * UP_MAX_LEN_PER_SEG);
                    segmentCount++;
                }

                data |= (uint)(segmentsPacked & UP_SEGMENTS_MASK) << UP_SEGMENTS_SHIFT;
                data |= (uint)(segmentCount & UP_SEG_COUNT_MASK) << UP_SEG_COUNT_SHIFT;

                chunks.Add(((ulong)validityMask << 32) | data);
                pos = i;
            }

            return chunks.ToArray();
        }

        /// <summary>
        /// Decodes a single 32-bit chunk into an array of Grid cell indices.
        /// Bits 0–21: firstCell. Bits 22–29: up to two 4-bit direction-run segments
        /// (2-bit direction, 2-bit run length − 1). Bits 30–31: segment count.
        /// Reconstructs cells by walking from firstCell through each direction-run.
        /// Returns null if data is 0 or firstCell is invalid.
        /// </summary>
        public static int[] DecodeUtilityPathChunk(uint data)
        {
            if (data == 0)
                return null;

            int firstCell = (int)(data & ((1 << UP_FIRST_CELL_BITS) - 1));
            int segmentsPacked = (int)((data >> UP_FIRST_CELL_BITS) & ((1 << (UP_SEG_BITS * UP_MAX_SEGMENTS)) - 1));
            int segmentCount = (int)((data >> (UP_FIRST_CELL_BITS + UP_SEG_BITS * UP_MAX_SEGMENTS)) & ((1 << UP_SEG_COUNT_BITS) - 1));

            if (!Grid.IsValidCell(firstCell))
                return null;

            List<int> cells = new List<int>(UP_MAX_CELLS_PER_CHUNK);
            cells.Add(firstCell);
            int cell = firstCell;

            for (int s = 0; s < segmentCount && s < UP_MAX_SEGMENTS; s++)
            {
                int seg = (segmentsPacked >> (s * UP_SEG_BITS)) & 0xF;
                int dir = seg & 0x3;
                int len = ((seg >> 2) & 0x3) + 1;

                int delta;
                switch (dir)
                {
                    case 0: delta = 1; break;
                    case 1: delta = Grid.WidthInCells; break;
                    case 2: delta = -1; break;
                    case 3: delta = -Grid.WidthInCells; break;
                    default: continue;
                }

                for (int i = 0; i < len; i++)
                {
                    cell += delta;
                    if (!Grid.IsValidCell(cell))
                        break;
                    cells.Add(cell);
                }
            }

            return cells.ToArray();
        }

        [HarmonyPatch(typeof(LogicPorts), nameof(LogicPorts.OnSpawn))]
		public class LogicPorts_OnSpawn_Patch
		{
			public static void Postfix(LogicPorts __instance) => LogicPortsCmps.Add(__instance);
		}
		[HarmonyPatch(typeof(LogicPorts), nameof(LogicPorts.OnCleanUp))]
		public class LogicPorts_OnCleanUp_Patch
		{
			public static void Prefix(LogicPorts __instance) => LogicPortsCmps.Remove(__instance);
		}

		static readonly global::Components.Cmps<LogicPorts> LogicPortsCmps = new();
		static readonly HashSet<ILogicUIElement> AllLogicPortCells = [];
		/// <summary>
		/// Iterates every ILogicUIElement in uiVisElements and removes any whose
		/// cell has no Building component on any object layer. Called periodically
		/// to sweep up orphaned port entries that survive the normal cleanup path.
		/// </summary>
		public static void CleanupOrphanedLogicVisElements()
		{
			var mgr = Game.Instance?.logicCircuitManager;
			if (mgr == null)
				return;

			AllLogicPortCells.Clear();
			foreach (var portVis in mgr.GetVisElements())
			{
				if (portVis == null)
					continue;
				// Preserve LogicGate & LogicGateVisualizer ports (and any live building/gate at that cell).
				if (portVis is LogicGate || portVis is LogicGateVisualizer)
					continue;
				int cell = portVis.GetLogicUICell();
				if (Grid.IsValidCell(cell) && Grid.Objects[cell, (int)ObjectLayer.LogicGate] != null)
					continue;
				AllLogicPortCells.Add(portVis);
			}
			foreach (LogicPorts portsComponent in LogicPortsCmps.Items)
			{
				if (portsComponent.IsNullOrDestroyed())
					continue;

				if (portsComponent.inputPorts != null)
				{
					foreach (var inPort in portsComponent.inputPorts)
						AllLogicPortCells.Remove(inPort);
				}

				if (portsComponent.outputPorts != null)
				{
					foreach (var outPort in portsComponent.outputPorts)
						AllLogicPortCells.Remove(outPort);
				}
			}
			foreach (var orphan in AllLogicPortCells)
				mgr.RemoveVisElem(orphan);
			AllLogicPortCells.Clear();
		}

    }
}
