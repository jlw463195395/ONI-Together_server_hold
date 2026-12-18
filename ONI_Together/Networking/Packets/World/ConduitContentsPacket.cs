using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;
using System.Collections.Generic;
using System.IO;

namespace ONI_Together.Networking.Packets.World
{
	// One entry per pipe cell with non-trivially-changed contents.
	// ConduitType: 0 = gas, 1 = liquid. Solid pipes (rails) deferred — their
	// SolidConduitFlow.ConduitContents references a host-local pickupable handle
	// that does not survive serialization.
	public struct ConduitCellUpdate
	{
		public int Cell;
		public byte ConduitType;
		public int Element;        // SimHashes (int-backed enum)
		public float Mass;
		public float Temperature;
		public byte DiseaseIdx;
		public int DiseaseCount;
		public byte FlowDirection;
		public int FlowElement;
		public float FlowMass;
	}

	/// <summary>
	/// Pipe contents. Protocol 39 (Slice 2): compact body (ConduitEntryCodec, about 8-9 B per pipe cell instead of 31)
	/// headed by the host's native frame number, so the client drops contents older than what a pipe cell already shows.
	/// Packets fill up to <see cref="FullBytes"/> estimated bytes (unreliable ones stay under the 1000 B chunking line).
	/// </summary>
	public class ConduitContentsPacket : IPacket
	{
		public const byte CONDUIT_GAS = 0;
		public const byte CONDUIT_LIQUID = 1;
		/// <summary>Estimated body size at which a packet counts as full.</summary>
		public const int FullBytes = 880;
		public const int MaxEntries = 120;

		public List<ConduitCellUpdate> Updates = new List<ConduitCellUpdate>();
		/// <summary>The host's native frame number (SimEdge.HostFrame) the contents were read at.</summary>
		public uint HostFrame = ONI_Together.Networking.Synchronization.SimEdge.HostFrame;
		// ---- Slice 3b: conduit freeze ----
		/// <summary>Tick edge (flow, tick sequence, host elapsedTime remainder) and the host's freeze flag; written before the body.
		/// A tick-edge packet without updates is a pulse (a moving homogeneous loop with 0 deltas still re-phases the client).</summary>
		public ConduitTickHeader Tick;
		// ---- end Slice 3b ----
		private int _estimatedBytes = 19;
		private List<int> _palette;

		public bool IsFull => _estimatedBytes >= FullBytes || Updates.Count >= MaxEntries;

		/// <summary>Adds an entry and its worst-case compact size (cell gap 3, flags, palette index, mass 2, temperature 3,
		/// disease 6, flow 3, and 4 per element new to the packet's palette).</summary>
		public void Add(ConduitCellUpdate u)
		{
			Updates.Add(u);
			bool disease = u.DiseaseIdx != byte.MaxValue && u.DiseaseCount != 0;
			_estimatedBytes += 10 + (disease ? 6 : 0) + (u.FlowDirection != 0 ? 3 : 0);
			_palette ??= new List<int>(4);
			if (!_palette.Contains(u.Element)) { _palette.Add(u.Element); _estimatedBytes += 4; }
			if (u.FlowDirection != 0 && !_palette.Contains(u.FlowElement)) { _palette.Add(u.FlowElement); _estimatedBytes += 4; }
		}

		[System.ThreadStatic] private static List<ConduitCodecEntry> _scratch;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			var entries = _scratch ??= new List<ConduitCodecEntry>(64);
			entries.Clear();
			foreach (var u in Updates)
				entries.Add(new ConduitCodecEntry
				{
					Cell = u.Cell,
					ConduitType = u.ConduitType,
					Element = u.Element,
					Mass = u.Mass,
					Temperature = u.Temperature,
					DiseaseIdx = u.DiseaseIdx,
					DiseaseCount = u.DiseaseCount,
					FlowDirection = u.FlowDirection,
					FlowElement = u.FlowElement,
					FlowMass = u.FlowMass,
				});
			Tick.Write(writer); // Slice 3b: conduit freeze header
			ConduitEntryCodec.Write(writer, HostFrame, entries);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			var entries = _scratch ??= new List<ConduitCodecEntry>(64);
			entries.Clear();
			Tick = ConduitTickHeader.Read(reader); // Slice 3b: conduit freeze header
			HostFrame = ConduitEntryCodec.Read(reader, entries);
			Updates = new List<ConduitCellUpdate>(entries.Count);
			foreach (var e in entries)
				Updates.Add(new ConduitCellUpdate
				{
					Cell = e.Cell,
					ConduitType = e.ConduitType,
					Element = e.Element,
					Mass = e.Mass,
					Temperature = e.Temperature,
					DiseaseIdx = e.DiseaseIdx,
					DiseaseCount = e.DiseaseCount,
					FlowDirection = e.FlowDirection,
					FlowElement = e.FlowElement,
					FlowMass = e.FlowMass,
				});
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost) return;

			ConduitFlowSyncer.Instance?.OnContentsReceived(this);
		}
	}
}
