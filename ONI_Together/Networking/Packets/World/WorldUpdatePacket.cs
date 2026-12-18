using ONI_Together.Networking.Packets.Architecture;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World
{
	public class WorldUpdatePacket : IPacket
	{
		private const int MaxUpdatesPerPacket = 65536;
		private const int MaxCompressedBytes = 4 * 1024 * 1024;

		public static void ResetOnLevelLoad()
		{
			ONI_Together.Networking.Synchronization.CellOrder.ResetOnLevelLoad();
		}

		/// <summary>
		/// Slice 2 (protocol 39): a reliable event (<see cref="DigCompletePacket"/>) changed <paramref name="cell"/> at host
		/// native frame <paramref name="hostFrame"/>; host cell data that cannot contain it yet is dropped from now on
		/// (replaces the 2 s ReliableElemGuard).
		/// </summary>
		public static void MarkCellEvent(int cell, uint hostFrame)
		{
			if (!Grid.IsValidCell(cell) || Grid.CellCount <= 0)
				return;
			var order = ONI_Together.Networking.Synchronization.CellOrder.Client;
			order.EnsureSize(Grid.CellCount);
			order.MarkEvent(cell, hostFrame);
		}

		public List<CellUpdate> Updates = new List<CellUpdate>();

		/// <summary>
		/// Protocol 20: false for Unreliable mass/temperature deltas. Since protocol 39 the order of host frames keeps an
		/// out-of-order packet from rolling back a newer element change; the flag only tells which lane the host used.
		/// </summary>
		public bool AllowElementChange = true;

		/// <summary>
		/// Protocol 39: the packet carries <see cref="HostFrame"/>, <see cref="Seq"/>, <see cref="WorldId"/> and
		/// <see cref="WorldEpoch"/>, and every update in it belongs to that one world. False for the legacy batcher.
		/// </summary>
		public bool Ordered;
		/// <summary>The host's native frame number (SimEdge.HostFrame) of the Grid these values were read from.</summary>
		public uint HostFrame;
		/// <summary>Per-client packet sequence of the host's cell stream (acknowledged by the client).</summary>
		public ushort Seq;
		public byte WorldId = byte.MaxValue;
		/// <summary>Changes with each live swap of <see cref="WorldId"/> (CellOrder.EpochOfSwap).</summary>
		public byte WorldEpoch;
		/// <summary>Built on the client from a CellChunkResyncPacket: not a packet of the host's cell stream, so not acknowledged.</summary>
		internal bool LocalRepair;

		public struct CellUpdate
		{
			public int Cell;
			public ushort ElementIdx;
			public float Temperature, Mass;
			public byte DiseaseIdx;
			public int DiseaseCount;
		}

		// perf/net M5 (G3): first byte = flags; bit 0 AllowElementChange (the old bool), bit 7 compact entries
		// (Shared.Perf.CellUpdateCodec). Old payloads (0 / 1) still read. Wire change.
		private const byte FlagAllowElementChange = 1;
		private const byte FlagOrdered = 2;
		private const byte FlagCompact = 0x80;
		private static readonly System.Comparison<CellUpdate> ByCell = (a, b) => a.Cell.CompareTo(b.Cell);

		public void Serialize(BinaryWriter w)
		{
			using var _ = Profiler.Scope();

			// Sorted and one entry per cell (the last one wins): the compact layout writes ascending cell gaps.
			Updates.Sort(ByCell);
			int n = 0;
			for (int i = 0; i < Updates.Count; i++)
			{
				if (n > 0 && Updates[n - 1].Cell == Updates[i].Cell)
					Updates[n - 1] = Updates[i];
				else
					Updates[n++] = Updates[i];
			}
			if (n < Updates.Count)
				Updates.RemoveRange(n, Updates.Count - n);

			var raw = PooledDeflate.BeginRaw();
			Shared.Perf.CellUpdateCodec.WriteVarUInt(raw, (uint)Updates.Count);
			int previous = -1;
			for (int i = 0; i < Updates.Count; i++)
			{
				var u = Updates[i];
				Shared.Perf.CellUpdateCodec.WriteEntry(raw, ref previous, u.Cell, u.ElementIdx, u.Mass, u.Temperature, u.DiseaseIdx, u.DiseaseCount);
			}
			w.Write((byte)((AllowElementChange ? FlagAllowElementChange : 0) | (Ordered ? FlagOrdered : 0) | FlagCompact));
			if (Ordered)
			{
				Shared.Perf.CellUpdateCodec.WriteVarUInt(w, HostFrame);
				w.Write(Seq);
				w.Write(WorldId);
				w.Write(WorldEpoch);
			}
			PooledDeflate.WriteCompressed(w);
		}

		public void Deserialize(BinaryReader r)
		{
			using var _ = Profiler.Scope();

			byte flags = r.ReadByte();
			AllowElementChange = (flags & FlagAllowElementChange) != 0;
			Ordered = (flags & FlagOrdered) != 0;
			if (Ordered)
			{
				HostFrame = Shared.Perf.CellUpdateCodec.ReadVarUInt(r);
				Seq = r.ReadUInt16();
				WorldId = r.ReadByte();
				WorldEpoch = r.ReadByte();
			}
			bool compact = (flags & FlagCompact) != 0;
			int compressedLength = r.ReadInt32();
			if (compressedLength < 0 || compressedLength > MaxCompressedBytes)
			{
				Updates = EmptyUpdates;
				return;
			}
			// Protocol 39 (Slice 2): the compressed bytes and the inflated body go through per-thread buffers and the update
			// list comes from a pool (returned after dispatch): 100-200 cell packets/s at 3x were all short-lived garbage
			// for Mono's non-moving Boehm GC.
			byte[] compressedData = Rent(ref _compressedBuffer, compressedLength);
			if (ReadFully(r, compressedData, compressedLength) < compressedLength)
			{
				Updates = EmptyUpdates;
				return;
			}
			int inflatedLength = Inflate(compressedData, compressedLength);
			if (inflatedLength < 0)
			{
				Updates = EmptyUpdates;
				return;
			}

			using (var ms = new MemoryStream(_inflatedBuffer, 0, inflatedLength, false))
			using (var reader = new BinaryReader(ms))
			{
				int count = compact ? (int)Shared.Perf.CellUpdateCodec.ReadVarUInt(reader) : reader.ReadInt32();
				if (count < 0 || count > MaxUpdatesPerPacket)
				{
					Updates = EmptyUpdates;
					return;
				}
				Updates = RentList(count);
				_pooledList = true;
				int previous = -1;
				for (int i = 0; i < count; i++)
				{
					if (compact)
					{
						Shared.Perf.CellUpdateCodec.ReadEntry(reader, ref previous, out int cell, out ushort element, out float mass, out float temperature, out byte diseaseIdx, out int diseaseCount);
						Updates.Add(new CellUpdate
						{
							Cell = cell,
							ElementIdx = element,
							Mass = mass,
							Temperature = temperature,
							DiseaseIdx = diseaseIdx,
							DiseaseCount = diseaseCount,
						});
						continue;
					}
					Updates.Add(new CellUpdate
					{
						Cell = reader.ReadInt32(),
						ElementIdx = reader.ReadUInt16(),
						Temperature = reader.ReadSingle(),
						Mass = reader.ReadSingle(),
						DiseaseIdx = reader.ReadByte(),
						DiseaseCount = reader.ReadInt32()
					});
				}
			}
		}

		[System.ThreadStatic] private static byte[] _compressedBuffer;
		[System.ThreadStatic] private static byte[] _inflatedBuffer;
		/// <summary>Inflated bodies above this are refused (a corrupt or hostile stream; 65536 entries need about 1.3 MB).</summary>
		private const int MaxInflatedBytes = 8 * 1024 * 1024;
		private static readonly Stack<List<CellUpdate>> ListPool = new Stack<List<CellUpdate>>();
		private const int ListPoolMax = 32;
		/// <summary>What a received packet holds once its pooled list went back (or when it carried nothing): one shared,
		/// never-filled list instead of a new empty one per packet. Only receive paths assign it; senders build fresh packets.</summary>
		private static readonly List<CellUpdate> EmptyUpdates = new List<CellUpdate>(0);
		private bool _pooledList;

		private static byte[] Rent(ref byte[] buffer, int length)
		{
			if (buffer == null || buffer.Length < length)
				buffer = new byte[System.Math.Max(length, buffer == null ? 4096 : buffer.Length * 2)];
			return buffer;
		}

		private static int ReadFully(BinaryReader r, byte[] into, int length)
		{
			int total = 0;
			while (total < length)
			{
				int n = r.Read(into, total, length - total);
				if (n <= 0) break;
				total += n;
			}
			return total;
		}

		/// <summary>Inflates into <see cref="_inflatedBuffer"/>; returns the length, or -1 when it grows past the limit.</summary>
		private static int Inflate(byte[] compressed, int length)
		{
			var output = Rent(ref _inflatedBuffer, System.Math.Max(4096, length * 4));
			int total = 0;
			using (var src = new MemoryStream(compressed, 0, length, false))
			using (var deflate = new DeflateStream(src, CompressionMode.Decompress))
			{
				while (true)
				{
					if (total == output.Length)
					{
						if (output.Length >= MaxInflatedBytes) return -1;
						var grown = new byte[System.Math.Min(MaxInflatedBytes, output.Length * 2)];
						System.Buffer.BlockCopy(output, 0, grown, 0, total);
						_inflatedBuffer = output = grown;
					}
					int n = deflate.Read(output, total, output.Length - total);
					if (n <= 0) break;
					total += n;
				}
			}
			return total;
		}

		private static List<CellUpdate> RentList(int capacity)
		{
			List<CellUpdate> list = null;
			lock (ListPool)
			{
				if (ListPool.Count > 0) list = ListPool.Pop();
			}
			if (list == null) return new List<CellUpdate>(capacity);
			list.Clear();
			if (list.Capacity < capacity) list.Capacity = capacity;
			return list;
		}

		/// <summary>Returns the pooled update list after dispatch, unless the packet window keeps this packet object.</summary>
		private void ReleaseList()
		{
			_pooledList = false;
			if (Updates == null || ONI_Together.DebugTools.PacketTracker.CapturingDetails)
				return;
			var list = Updates;
			Updates = EmptyUpdates;
			lock (ListPool)
			{
				if (ListPool.Count < ListPoolMax) ListPool.Push(list);
			}
		}

		public void OnDispatched()
		{
			// Slice 4a: host cell data (the cell stream and CellChunkResync) is what a native-mirror client's sim may take.
			using var mirrorScope = ONI_Together.Networking.Synchronization.ClientSimWriteFilter.Enter(Shared.Sync.MirrorWriteScope.HostCells);
			try
			{
				DispatchCells();
			}
			finally
			{
				if (_pooledList)
					ReleaseList();
			}
		}

		private void DispatchCells()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost) return;

			int applied = 0;
			bool probe = ONI_Together.Networking.Synchronization.SyncLatencyProbe.Enabled;
			// Protocol 39: drop data of a world from before this client's last swap of it, then per cell what is older
			// than the cell already holds (CellOrderFilter).
			var order = Ordered ? ONI_Together.Networking.Synchronization.CellOrder.Client : null;
			if (order != null)
			{
				// Acknowledged as received even when its world epoch is stale: the host must not resend it.
				if (!LocalRepair)
					ONI_Together.Networking.Synchronization.CellOrder.Ack.OnReceived(Seq);
				order.EnsureSize(Grid.CellCount);
				if (!order.AcceptPacket(WorldId, WorldEpoch, UnityEngine.Time.unscaledTime))
					return;
			}

			foreach (var u in Updates)
			{
				// Skip invalid cells
				if (!Grid.IsValidCell(u.Cell)) continue;

				float mass = u.Mass;

				// Skip if mass is negative (corrupt data)
				if (mass < 0f || float.IsNaN(mass) || float.IsInfinity(mass))
				{
					continue;
				}

				Element elem = u.ElementIdx < ElementLoader.elements.Count ? ElementLoader.elements[u.ElementIdx] : null;
				bool isZeroTempAllowed = elem != null
					&& (elem.id == SimHashes.Unobtanium || elem.id == SimHashes.Vacuum || elem.id == SimHashes.Void);
				float defaultTemp = elem != null ? elem.defaultValues.temperature : Shared.Sync.CellSyncSanitizer.FallbackTemperatureK;
				float temperature = Shared.Sync.CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowed, mass, u.Temperature, defaultTemp);

				// Avoid calling SimMessages.ModifyCell with T=0f, M>0f on unchanged 0K Unobtanium (Neutronium),
				// which triggers ONI's "zero temp with non-zero mass" warning and defaultValues.temperature overwrite.
				if (Shared.Sync.CellSyncSanitizer.ShouldSkipUnchangedZeroKPositiveMassCell(
					isZeroTempAllowed,
					Grid.ElementIdx[u.Cell],
					u.ElementIdx,
					Grid.Mass[u.Cell],
					mass,
					Grid.Temperature[u.Cell],
					temperature))
				{
					continue;
				}

				// Protocol 39: older host data than the cell already holds (an out-of-order unreliable delta behind a
				// newer element change, or a delta from before a completed dig) is dropped; genuine drift heals with the
				// next update, without the old 2 s guard window.
				if (order != null && !order.Accept(u.Cell, HostFrame))
					continue;

				// Do not overwrite constructed solid tiles / joint plates with solid natural elements via Replace;
				// doing so clears the tile's SolidImpermeable sim properties and makes tiles/joint plates
				// appear as raw dirt/rock on clients. MeshTile / GasPermeableMembrane set Grid.Foundation[cell] = true
				// with doReplaceElement == false, so ice freezing or sand falling inside them MUST NOT be dropped.
				var tileObj = Grid.Objects[u.Cell, (int)ObjectLayer.FoundationTile];
				SimCellOccupier occupier = null;
				if (tileObj != null) tileObj.TryGetComponent(out occupier);
				if (occupier == null)
				{
					var bldgObj = Grid.Objects[u.Cell, (int)ObjectLayer.Building];
					if (bldgObj != null) bldgObj.TryGetComponent(out occupier);
				}

				// A constructed solid tile or joint plate owns its cell element/existence (via build/deconstruct packets),
				// so never overwrite its element or replace it with Vacuum. However, SAME-ELEMENT temperature updates
				// MUST be applied (restoring SimCellOccupier's cell properties) so metal/insulated tiles sync thermally
				// instead of drifting forever and deadlocking CellResync!
				bool restoreTileProps = false;
				if (occupier != null && occupier.doReplaceElement)
				{
					// Compare against the tile's OWN element, NOT Grid.ElementIdx[cell]: right after
					// BuildCompletePacket spawns a tile, SimDLL has not applied ReplaceAndDisplaceElement yet,
					// so Grid.ElementIdx[cell] is still gas/Oxygen — an in-flight Oxygen cell update otherwise
					// sees elementDiffers==false and overwrites the brand-new tile, triggering OnSolidElementChanged!
					var tileElem = occupier.primaryElement != null ? occupier.primaryElement.Element : null;
					if (tileElem == null || tileElem.idx != u.ElementIdx || mass <= 0f)
						continue;
					restoreTileProps = true;
				}

				bool isDoorCell = Grid.HasDoor[u.Cell];

				SimMessages.ModifyCell(
						u.Cell, u.ElementIdx,
						temperature, mass,
						u.DiseaseIdx, u.DiseaseCount,
						SimMessages.ReplaceType.Replace
				);
				applied++;
				if (probe)
					ONI_Together.Networking.Synchronization.SyncLatencyProbe.OnClientApplied(u.Cell, u.ElementIdx, mass);

				if (restoreTileProps)
				{
					SimMessages.SetCellProperties(u.Cell, (byte)occupier.GetSimCellProperties());
					// SimMessages.ModifyCell above already updated the sim cell temperature; calling
					// PrimaryElement.Temperature setter while SimCellOccupier.OnSetTemperature is bound
					// does nothing except spam "Only set a tile's temperature during initialization".
					if (occupier.primaryElement != null && occupier.primaryElement.setTemperatureCallback == null && temperature > 0f)
						occupier.primaryElement.Temperature = temperature;
				}
				else if (isDoorCell && u.ElementIdx < ElementLoader.elements.Count && ElementLoader.elements[u.ElementIdx].IsSolid)
				{
					SimMessages.SetCellProperties(u.Cell, 4); // SolidImpermeable: keep closed airlocks gas-tight
				}
			}

			// Phase 1.2: the cells reach the Grid at the next native call; ClientSimFlush may run it at the end of this frame.
			if (applied > 0)
				ONI_Together.Networking.Synchronization.ClientSimFlush.MarkApplied(applied);
		}
	}
}
