using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;

namespace Shared.Sync
{
    /// <summary>Why a chunk was repaired. Flags: one chunk can fail several checks at once.</summary>
    [Flags]
    public enum CellResyncReason : ushort
    {
        None = 0,
        /// <summary>The world owns a different number of cells in the chunk (Grid.WorldIdx differs).</summary>
        Cells = 1,
        /// <summary>The solid layout (positions and elements of the solid cells) differs.</summary>
        Solid = 2,
        /// <summary>A liquid is a large share of the chunk's liquid on one side and (almost) absent on the other.</summary>
        Liquid = 4,
        /// <summary>The same for gases (off by default: gas fronts cross chunk borders all the time).</summary>
        Gas = 8,
        /// <summary>Gas, liquid or solid mass of the chunk off by more than the tolerance.</summary>
        Mass = 16,
        /// <summary>The mass-weighted mean temperature of a phase off by more than the tolerance.</summary>
        Temperature = 32,
        /// <summary>Part of a world-level resync (escalation or harness).</summary>
        World = 64,
        /// <summary>Asked for by the harness.</summary>
        Manual = 128,
        /// <summary>Protocol 38: vacuum cell count or position/element hash differs (catches thin ghost gas in vacuum chambers).</summary>
        Vacuum = 256,
    }

    public static class CellResyncReasons
    {
        private static readonly (CellResyncReason Flag, string Name)[] Names =
        {
            (CellResyncReason.Cells, "cells"), (CellResyncReason.Solid, "solid"), (CellResyncReason.Liquid, "liquid"),
            (CellResyncReason.Gas, "gas"), (CellResyncReason.Mass, "mass"), (CellResyncReason.Temperature, "temperature"),
            (CellResyncReason.World, "world"), (CellResyncReason.Manual, "manual"), (CellResyncReason.Vacuum, "vacuum"),
        };

        public static IEnumerable<(CellResyncReason Flag, string Name)> All => Names;

        public static string Format(CellResyncReason reasons)
        {
            if (reasons == CellResyncReason.None) return "none";
            var parts = new List<string>();
            foreach (var (flag, name) in Names)
                if ((reasons & flag) != 0) parts.Add(name);
            return string.Join("+", parts);
        }
    }

    /// <summary>
    /// Wire digest of one world's part of one 16x16 chunk (<see cref="CellChunkDigest"/>, split by phase so each
    /// phase gets its own tolerance): cell count, solid layout hash, which liquids and gases matter (presence masks
    /// with hysteresis, bit = element index mod 64), and mass and mass-weighted mean temperature per phase.
    /// </summary>
    public struct CellResyncDigest
    {
        public const int WireBytes = 2 + 4 + 2 + 4 + 2 + 4 + 4 * 8 + 6 * 4;

        public ushort Cells;
        public uint SolidHash;
        /// <summary>Protocol 20: count and position/element hash of liquid cells >= 10g (catches 700g vent water &amp; bead liquid locks).</summary>
        public ushort LiquidCells;
        public uint LiquidHash;
        /// <summary>Protocol 38: count and position/element hash of Vacuum cells (catches thin ghost gas &lt; 500g in vacuum chambers).</summary>
        public ushort VacuumCells;
        public uint VacuumHash;
        public ulong LiquidStrong, LiquidWeak, GasStrong, GasWeak;
        public float GasMass, LiquidMass, SolidMass;
        public float GasTemperature, LiquidTemperature, SolidTemperature;

        public void Write(BinaryWriter w)
        {
            w.Write(Cells);
            w.Write(SolidHash);
            w.Write(LiquidCells);
            w.Write(LiquidHash);
            w.Write(VacuumCells);
            w.Write(VacuumHash);
            w.Write(LiquidStrong);
            w.Write(LiquidWeak);
            w.Write(GasStrong);
            w.Write(GasWeak);
            w.Write(GasMass);
            w.Write(LiquidMass);
            w.Write(SolidMass);
            w.Write(GasTemperature);
            w.Write(LiquidTemperature);
            w.Write(SolidTemperature);
        }

        public static CellResyncDigest Read(BinaryReader r) => new CellResyncDigest
        {
            Cells = r.ReadUInt16(),
            SolidHash = r.ReadUInt32(),
            LiquidCells = r.ReadUInt16(),
            LiquidHash = r.ReadUInt32(),
            VacuumCells = r.ReadUInt16(),
            VacuumHash = r.ReadUInt32(),
            LiquidStrong = r.ReadUInt64(),
            LiquidWeak = r.ReadUInt64(),
            GasStrong = r.ReadUInt64(),
            GasWeak = r.ReadUInt64(),
            GasMass = r.ReadSingle(),
            LiquidMass = r.ReadSingle(),
            SolidMass = r.ReadSingle(),
            GasTemperature = r.ReadSingle(),
            LiquidTemperature = r.ReadSingle(),
            SolidTemperature = r.ReadSingle(),
        };
    }

    /// <summary>Accumulates the cells of one (world, chunk) into a <see cref="CellResyncDigest"/>. Reusable.</summary>
    public sealed class CellResyncDigestBuilder
    {
        /// <summary>An element is "present" above this share of its phase's mass in the chunk, "strong" above the second.</summary>
        public const double WeakShare = 0.02, StrongShare = 0.10;
        public const double LiquidWeakKg = 0.005, LiquidStrongKg = 0.05, GasWeakKg = 0.05, GasStrongKg = 0.5;
        /// <summary>
        /// Absolute caps for gas presence thresholds so a high-mass Oxygen/CO2 chunk (e.g. 300-5000 kg)
        /// never masks a vanished Hydrogen / NaturalGas / Chlorine pocket (>= 2.5 kg) from CellResync.
        /// </summary>
        public const double GasWeakMaxKg = 0.5, GasStrongMaxKg = 2.5;
        /// <summary>Minimum liquid cell mass (10 g) included in the position-sensitive liquid layout hash.</summary>
        public const float LiquidCellMinKg = 0.01f;
        private const int MaxElements = 32;

        private readonly int[] _liquidElement = new int[MaxElements], _gasElement = new int[MaxElements];
        private readonly double[] _liquidMassOf = new double[MaxElements], _gasMassOf = new double[MaxElements];
        private int _liquids, _gases, _cells, _liquidCells, _vacuumCells;
        private ulong _solid, _liquid, _vacuum;
        private double _gasMass, _liquidMass, _solidMass, _gasHeat, _liquidHeat, _solidHeat, _gasThermal, _liquidThermal, _solidThermal;

        public void Reset()
        {
            _liquids = _gases = _cells = _liquidCells = _vacuumCells = 0;
            _solid = _liquid = _vacuum = 0;
            _gasMass = _liquidMass = _solidMass = _gasHeat = _liquidHeat = _solidHeat = _gasThermal = _liquidThermal = _solidThermal = 0;
        }

        public void Add(int cell, int element, CellPhase phase, float mass, float temperature)
        {
            _cells++;
            if (phase == CellPhase.Vacuum)
            {
                _vacuumCells++;
                _vacuum += EntityDigest.Mix(((ulong)(uint)cell << 16) ^ (uint)element);
                return;
            }
            if (phase == CellPhase.Solid)
                _solid += EntityDigest.Mix(((ulong)(uint)cell << 16) ^ (uint)element);
            if (!(mass > 0f) || float.IsInfinity(mass))
                return;
            bool hot = temperature > 0f && !float.IsInfinity(temperature);
            double heat = hot ? (double)mass * temperature : 0.0, thermal = hot ? mass : 0.0;
            switch (phase)
            {
                case CellPhase.Gas:
                    _gasMass += mass; _gasHeat += heat; _gasThermal += thermal;
                    AddElement(_gasElement, _gasMassOf, ref _gases, element, mass);
                    break;
                case CellPhase.Liquid:
                    _liquidMass += mass; _liquidHeat += heat; _liquidThermal += thermal;
                    AddElement(_liquidElement, _liquidMassOf, ref _liquids, element, mass);
                    if (mass >= LiquidCellMinKg)
                    {
                        _liquidCells++;
                        _liquid += EntityDigest.Mix(((ulong)(uint)cell << 16) ^ (uint)element);
                    }
                    break;
                case CellPhase.Solid:
                    _solidMass += mass; _solidHeat += heat; _solidThermal += thermal;
                    break;
            }
        }

        private static void AddElement(int[] elements, double[] masses, ref int count, int element, float mass)
        {
            for (int i = 0; i < count; i++)
                if (elements[i] == element) { masses[i] += mass; return; }
            if (count == MaxElements) return; // a 256-cell chunk with 32+ liquids or gases: the rest go unseen
            elements[count] = element;
            masses[count++] = mass;
        }

        public CellResyncDigest Finish()
        {
            var d = new CellResyncDigest
            {
                Cells = (ushort)Math.Min(_cells, ushort.MaxValue),
                SolidHash = (uint)(_solid ^ (_solid >> 32)),
                LiquidCells = (ushort)Math.Min(_liquidCells, ushort.MaxValue),
                LiquidHash = (uint)(_liquid ^ (_liquid >> 32)),
                VacuumCells = (ushort)Math.Min(_vacuumCells, ushort.MaxValue),
                VacuumHash = (uint)(_vacuum ^ (_vacuum >> 32)),
                GasMass = (float)_gasMass,
                LiquidMass = (float)_liquidMass,
                SolidMass = (float)_solidMass,
                GasTemperature = _gasThermal > 0 ? (float)(_gasHeat / _gasThermal) : 0f,
                LiquidTemperature = _liquidThermal > 0 ? (float)(_liquidHeat / _liquidThermal) : 0f,
                SolidTemperature = _solidThermal > 0 ? (float)(_solidHeat / _solidThermal) : 0f,
            };
            Masks(_liquidElement, _liquidMassOf, _liquids, _liquidMass, LiquidWeakKg, LiquidStrongKg, out d.LiquidWeak, out d.LiquidStrong);
            Masks(_gasElement, _gasMassOf, _gases, _gasMass, GasWeakKg, GasStrongKg, out d.GasWeak, out d.GasStrong, GasWeakMaxKg, GasStrongMaxKg);
            return d;
        }

        private static void Masks(
            int[] elements,
            double[] masses,
            int count,
            double total,
            double weakKg,
            double strongKg,
            out ulong weak,
            out ulong strong,
            double weakCapKg = double.PositiveInfinity,
            double strongCapKg = double.PositiveInfinity)
        {
            weak = strong = 0;
            double weakLimit = Math.Min(weakCapKg, Math.Max(weakKg, WeakShare * total));
            double strongLimit = Math.Min(strongCapKg, Math.Max(strongKg, StrongShare * total));
            for (int i = 0; i < count; i++)
            {
                ulong bit = 1UL << (elements[i] & 63);
                if (masses[i] >= weakLimit) weak |= bit;
                if (masses[i] >= strongLimit) strong |= bit;
            }
        }
    }

    /// <summary>One cell of a chunk repair: index inside the 16x16 chunk (row-major) and the host's state.</summary>
    public struct CellResyncCell
    {
        public byte Index;
        public ushort Element;
        public float Mass, Temperature;
        public byte DiseaseIdx;
        public int DiseaseCount;
    }

    /// <summary>The deflated cell list of a chunk repair packet: ushort count, then 16 bytes per cell.</summary>
    public static class CellResyncPayload
    {
        public const int MaxCells = EntityDigest.ChunkSize * EntityDigest.ChunkSize;

        public static byte[] Encode(IReadOnlyList<CellResyncCell> cells)
        {
            if (cells.Count > MaxCells) throw new ArgumentException("more than one chunk of cells", nameof(cells));
            using var ms = new MemoryStream();
            using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, true))
            using (var w = new BinaryWriter(deflate))
            {
                w.Write((ushort)cells.Count);
                foreach (var c in cells)
                {
                    w.Write(c.Index); w.Write(c.Element); w.Write(c.Mass); w.Write(c.Temperature); w.Write(c.DiseaseIdx); w.Write(c.DiseaseCount);
                }
            }
            return ms.ToArray();
        }

        public static List<CellResyncCell> Decode(byte[] data)
        {
            using var ms = new MemoryStream(data ?? Array.Empty<byte>());
            using var deflate = new DeflateStream(ms, CompressionMode.Decompress);
            using var r = new BinaryReader(deflate);
            int count = r.ReadUInt16();
            if (count > MaxCells) throw new InvalidDataException($"chunk repair with {count} cells");
            var cells = new List<CellResyncCell>(count);
            for (int i = 0; i < count; i++)
                cells.Add(new CellResyncCell { Index = r.ReadByte(), Element = r.ReadUInt16(), Mass = r.ReadSingle(), Temperature = r.ReadSingle(), DiseaseIdx = r.ReadByte(), DiseaseCount = r.ReadInt32() });
            return cells;
        }
    }
}
