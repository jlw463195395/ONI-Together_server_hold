using System.IO;
using Shared.Profiling;

namespace ONI_Together.Misc.World
{
	public class ChunkData
	{
		private const int MaxChunkDimension = 512;
		private const int MaxChunkCells = 65536;

		public int TileX, TileY, Width, Height;
		public ushort[] Tiles;
		public float[] Temperatures, Masses;
		public byte[] DiseaseIdx;
		public int[] DiseaseCount;

		public void Serialize(BinaryWriter w)
		{
			using var _ = Profiler.Scope();

			w.Write(TileX); w.Write(TileY);
			w.Write(Width); w.Write(Height);
			int len = Width * Height;
			w.Write(len);
			for (int i = 0; i < len; i++)
			{
				w.Write(Tiles[i]);
				w.Write(Temperatures[i]);
				w.Write(Masses[i]);
				w.Write(DiseaseIdx[i]);
				w.Write(DiseaseCount[i]);
			}
		}

		public void Deserialize(BinaryReader r)
		{
			using var _ = Profiler.Scope();

			TileX = r.ReadInt32(); TileY = r.ReadInt32();
			Width = r.ReadInt32(); Height = r.ReadInt32();
			int len = r.ReadInt32();
			if (Width < 0 || Height < 0 || Width > MaxChunkDimension || Height > MaxChunkDimension)
				throw new InvalidDataException($"[ChunkData] Invalid dimensions: {Width}x{Height}");
			if (len < 0 || len > MaxChunkCells || (long)Width * Height != len)
				throw new InvalidDataException($"[ChunkData] Invalid cell count {len} for {Width}x{Height}");
			Tiles = new ushort[len];
			Temperatures = new float[len];
			Masses = new float[len];
			DiseaseIdx = new byte[len];
			DiseaseCount = new int[len];
			for (int i = 0; i < len; i++)
			{
				Tiles[i] = r.ReadUInt16();
				Temperatures[i] = r.ReadSingle();
				Masses[i] = r.ReadSingle();
				DiseaseIdx[i] = r.ReadByte();
				DiseaseCount[i] = r.ReadInt32();
			}
		}

		public void Apply()
		{
			using var _ = Profiler.Scope();
			using var mirrorScope = ONI_Together.Networking.Synchronization.ClientSimWriteFilter.Enter(Shared.Sync.MirrorWriteScope.HostCells); // Slice 4a: host chunk data

			if (Width <= 0 || Height <= 0 || Tiles == null || Temperatures == null || Masses == null || DiseaseIdx == null || DiseaseCount == null)
				return;

			long expectedLen = (long)Width * Height;
			if (expectedLen > Tiles.Length
				|| expectedLen > Temperatures.Length
				|| expectedLen > Masses.Length
				|| expectedLen > DiseaseIdx.Length
				|| expectedLen > DiseaseCount.Length)
				return;

			for (int i = 0; i < Width; i++)
				for (int j = 0; j < Height; j++)
				{
					int idx = i + j * Width;
					int x = TileX + i, y = TileY + j;
					int cell = Grid.XYToCell(x, y);
					if (!Grid.IsValidCell(cell)) continue;

					float mass = Masses[idx];

					// Skip invalid mass data
					if (mass < 0f || float.IsNaN(mass) || float.IsInfinity(mass))
					{
						continue;
					}

					ushort elemIdx = Tiles[idx];
					Element elem = elemIdx < ElementLoader.elements.Count ? ElementLoader.elements[elemIdx] : null;
					bool isZeroTempAllowed = elem != null
						&& (elem.id == SimHashes.Unobtanium || elem.id == SimHashes.Vacuum || elem.id == SimHashes.Void);
					float defaultTemp = elem != null ? elem.defaultValues.temperature : Shared.Sync.CellSyncSanitizer.FallbackTemperatureK;
					float temperature = Shared.Sync.CellSyncSanitizer.SanitizeTemperature(isZeroTempAllowed, mass, Temperatures[idx], defaultTemp);

					if (Shared.Sync.CellSyncSanitizer.ShouldSkipUnchangedZeroKPositiveMassCell(
						isZeroTempAllowed,
						Grid.ElementIdx[cell],
						elemIdx,
						Grid.Mass[cell],
						mass,
						Grid.Temperature[cell],
						temperature))
					{
						continue;
					}

					// Protect constructed solid tiles / joint plates (SimCellOccupier.doReplaceElement) from element
					// overwrites or Vacuum replacement during WorldDataPacket / InteriorCellResync, while still
					// applying same-element temperature updates and restoring SolidImpermeable properties.
					var tileObj = Grid.Objects[cell, (int)ObjectLayer.FoundationTile];
					SimCellOccupier occupier = null;
					if (tileObj != null) tileObj.TryGetComponent(out occupier);
					if (occupier == null)
					{
						var bldgObj = Grid.Objects[cell, (int)ObjectLayer.Building];
						if (bldgObj != null) bldgObj.TryGetComponent(out occupier);
					}

					bool restoreTileProps = false;
					if (occupier != null && occupier.doReplaceElement)
					{
						var tileElem = occupier.primaryElement != null ? occupier.primaryElement.Element : null;
						if (tileElem == null || tileElem.idx != elemIdx || mass <= 0f)
							continue;
						restoreTileProps = true;
					}

					bool isDoorCell = Grid.HasDoor[cell];

					SimMessages.ModifyCell(
							cell,
							elemIdx,
							temperature,
							mass,
							DiseaseIdx[idx],
							DiseaseCount[idx],
							SimMessages.ReplaceType.Replace
					);

					if (restoreTileProps)
					{
						SimMessages.SetCellProperties(cell, (byte)occupier.GetSimCellProperties());
						if (occupier.primaryElement != null && occupier.primaryElement.setTemperatureCallback == null && temperature > 0f)
							occupier.primaryElement.Temperature = temperature;
					}
					else if (isDoorCell && elem != null && elem.IsSolid)
					{
						SimMessages.SetCellProperties(cell, 4); // SolidImpermeable: keep closed airlocks gas-tight
					}
				}
		}
	}


}
