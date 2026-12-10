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
		private const float ReliableElemGuardSeconds = 2.0f;
		private static float[] _lastReliableElemChange;

		public static void ResetOnLevelLoad()
		{
			_lastReliableElemChange = null;
		}

		/// <summary>
		/// Marks <paramref name="cell"/> as having just received an authoritative reliable element change
		/// (e.g. via <see cref="DigCompletePacket"/>) so out-of-order unreliable mass updates cannot roll it back.
		/// </summary>
		public static void MarkReliableElementChange(int cell)
		{
			if (!Grid.IsValidCell(cell) || Grid.CellCount <= 0)
				return;
			if (_lastReliableElemChange == null || _lastReliableElemChange.Length != Grid.CellCount)
				_lastReliableElemChange = new float[Grid.CellCount];
			float now = UnityEngine.Time.unscaledTime;
			_lastReliableElemChange[cell] = now > 0f ? now : 0.001f;
		}

		public List<CellUpdate> Updates = new List<CellUpdate>();

		/// <summary>
		/// Protocol 20: false for Unreliable mass/temperature deltas so an out-of-order unreliable packet
		/// can never roll back a newer Reliable element change (e.g. Gas -> 700g Water on a Gas Vent).
		/// </summary>
		public bool AllowElementChange = true;

		public struct CellUpdate
		{
			public int Cell;
			public ushort ElementIdx;
			public float Temperature, Mass;
			public byte DiseaseIdx;
			public int DiseaseCount;
		}

		public void Serialize(BinaryWriter w)
		{
			using var _ = Profiler.Scope();

			using (var ms = new MemoryStream())
			{
				using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, true))
				using (var compressedWriter = new BinaryWriter(deflate))
				{
					compressedWriter.Write(Updates.Count);
					foreach (var u in Updates)
					{
						compressedWriter.Write(u.Cell);
						compressedWriter.Write(u.ElementIdx);
						compressedWriter.Write(u.Temperature);
						compressedWriter.Write(u.Mass);
						compressedWriter.Write(u.DiseaseIdx);
						compressedWriter.Write(u.DiseaseCount);
					}
				}

				byte[] compressedData = ms.ToArray();
				w.Write(AllowElementChange);
				w.Write(compressedData.Length); // Write compressed length
				w.Write(compressedData);        // Write compressed payload
			}
		}

		public void Deserialize(BinaryReader r)
		{
			using var _ = Profiler.Scope();

			AllowElementChange = r.ReadBoolean();
			int compressedLength = r.ReadInt32();
			if (compressedLength < 0 || compressedLength > MaxCompressedBytes)
			{
				Updates = new List<CellUpdate>(0);
				return;
			}
			byte[] compressedData = r.ReadBytes(compressedLength);
			if (compressedData.Length < compressedLength)
			{
				Updates = new List<CellUpdate>(0);
				return;
			}

			using (var ms = new MemoryStream(compressedData))
			using (var deflate = new DeflateStream(ms, CompressionMode.Decompress))
			using (var reader = new BinaryReader(deflate))
			{
				int count = reader.ReadInt32();
				if (count < 0 || count > MaxUpdatesPerPacket)
				{
					Updates = new List<CellUpdate>(0);
					return;
				}
				Updates = new List<CellUpdate>(count);
				for (int i = 0; i < count; i++)
				{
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

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost) return;

			// Minimum simulation temperature - cells with mass must have temperature above this
			const float SIM_MIN_TEMPERATURE = 1f; // 1 Kelvin
			float now = UnityEngine.Time.unscaledTime;
			float stamp = now > 0f ? now : 0.001f;

			foreach (var u in Updates)
			{
				// Skip invalid cells
				if (!Grid.IsValidCell(u.Cell)) continue;

				float temperature = u.Temperature;
				float mass = u.Mass;

				// Validation: The sim requires that if mass > 0, temperature must be > SIM_MIN_TEMPERATURE
				// If we have invalid data, we need to fix it or skip the update
				if (mass > 0f)
				{
					// Ensure temperature is valid for non-vacuum cells
					if (temperature <= SIM_MIN_TEMPERATURE || float.IsNaN(temperature) || float.IsInfinity(temperature))
					{
						// Use a safe default temperature (room temperature ~293K / 20C)
						temperature = 293.15f;
					}
				}
				else
				{
					// For vacuum cells (mass == 0), temperature doesn't matter but set to 0 for consistency
					temperature = 0f;
				}

				// Skip if mass is negative (corrupt data)
				if (mass < 0f || float.IsNaN(mass) || float.IsInfinity(mass))
				{
					continue;
				}

				// Unreliable mass/temperature packets must never overwrite a cell that just received
				// a newer reliable element change (prevents out-of-order UDP mass deltas from erasing
				// a 700g liquid/solid update), while still allowing genuine client drift to self-heal
				// once the guard window expires.
				bool elementDiffers = Grid.ElementIdx[u.Cell] != u.ElementIdx;
				if (!AllowElementChange && elementDiffers)
				{
					if (_lastReliableElemChange != null
						&& u.Cell < _lastReliableElemChange.Length
						&& _lastReliableElemChange[u.Cell] > 0f
						&& (now - _lastReliableElemChange[u.Cell]) < ReliableElemGuardSeconds)
					{
						continue;
					}
				}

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
					if (elementDiffers || mass <= 0f)
						continue;
					restoreTileProps = true;
				}

				bool isDoorCell = Grid.HasDoor[u.Cell];

				if (AllowElementChange && elementDiffers)
				{
					if (_lastReliableElemChange == null || _lastReliableElemChange.Length != Grid.CellCount)
						_lastReliableElemChange = new float[Grid.CellCount];
					_lastReliableElemChange[u.Cell] = stamp;
				}

				SimMessages.ModifyCell(
						u.Cell, u.ElementIdx,
						temperature, mass,
						u.DiseaseIdx, u.DiseaseCount,
						SimMessages.ReplaceType.Replace
				);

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
		}
	}
}
