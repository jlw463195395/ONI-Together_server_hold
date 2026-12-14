#nullable enable
using System;
using System.IO;

namespace Shared.Perf
{
    /// <summary>
    /// perf/net M5 (G3, P0-6): compact WorldUpdatePacket entries, written before deflate. 19 raw bytes per cell
    /// (int cell, ushort element, float temperature, float mass, byte germ, int germs) become about 7-9:
    /// <list type="bullet">
    /// <item>cells sorted ascending, each as the varint gap to the previous one (first: the cell itself);</item>
    /// <item>element as a varint;</item>
    /// <item>mass: 16-bit log2 code over 1e-7 .. 2e5 kg (relative error under 0.022 %, far below the 2 %
    /// send threshold and the 5 % resync tolerance), 0 = no mass, 0xFFFF = escape followed by the float;</item>
    /// <item>temperature: 16-bit 0.05 K steps up to 3276.7 K (error under 0.025 K, the send threshold is 2 K),
    /// 0xFFFF = escape followed by the float;</item>
    /// <item>germ index byte, and a varint count only when the index is not 255 (no germs).</item>
    /// </list>
    /// Wire change (new WorldUpdatePacket layout flag); round-trip covered by core tests.
    /// </summary>
    public static class CellUpdateCodec
    {
        public const ushort Escape = 0xFFFF;
        private const double LogMin = -23.253496664211536; // log2(1e-7)
        private const double LogMax = 17.609640474436812;  // log2(2e5)
        private const int MassCodes = 65533;               // codes 1..65534
        private const double MassStep = (LogMax - LogMin) / MassCodes;
        public const float TemperatureStep = 0.05f;
        public const byte NoDisease = 255;

        public static void WriteVarUInt(BinaryWriter w, uint v)
        {
            while (v >= 0x80)
            {
                w.Write((byte)(v | 0x80));
                v >>= 7;
            }
            w.Write((byte)v);
        }

        public static uint ReadVarUInt(BinaryReader r)
        {
            uint result = 0;
            int shift = 0;
            while (true)
            {
                byte b = r.ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
                shift += 7;
                if (shift > 28) throw new InvalidDataException("varint too long");
            }
        }

        public static ushort MassCode(float mass)
        {
            if (mass == 0f) return 0;
            if (float.IsNaN(mass) || float.IsInfinity(mass) || mass < 1e-7f || mass > 2e5f) return Escape;
            double code = Math.Round((Math.Log(mass, 2.0) - LogMin) / MassStep) + 1.0;
            if (code < 1) code = 1;
            if (code > MassCodes + 1) code = MassCodes + 1;
            return (ushort)code;
        }

        public static float MassFromCode(ushort code)
        {
            if (code == 0) return 0f;
            return (float)Math.Pow(2.0, LogMin + (code - 1) * MassStep);
        }

        public static ushort TemperatureCode(float kelvin)
        {
            if (float.IsNaN(kelvin) || kelvin < 0f || kelvin > (Escape - 1) * TemperatureStep) return Escape;
            return (ushort)Math.Round(kelvin / TemperatureStep);
        }

        public static float TemperatureFromCode(ushort code) => code * TemperatureStep;

        /// <summary>Writes one entry; <paramref name="previousCell"/> starts at -1 and entries must be sorted by cell.</summary>
        public static void WriteEntry(BinaryWriter w, ref int previousCell, int cell, ushort element, float mass, float temperature, byte diseaseIdx, int diseaseCount)
        {
            if (cell <= previousCell) throw new ArgumentException("cells must be strictly ascending", nameof(cell));
            WriteVarUInt(w, previousCell < 0 ? (uint)cell : (uint)(cell - previousCell));
            previousCell = cell;
            WriteVarUInt(w, element);
            ushort m = MassCode(mass);
            w.Write(m);
            if (m == Escape) w.Write(mass);
            ushort t = TemperatureCode(temperature);
            w.Write(t);
            if (t == Escape) w.Write(temperature);
            w.Write(diseaseIdx);
            if (diseaseIdx != NoDisease) WriteVarUInt(w, (uint)Math.Max(0, diseaseCount));
        }

        public static void ReadEntry(BinaryReader r, ref int previousCell, out int cell, out ushort element, out float mass, out float temperature, out byte diseaseIdx, out int diseaseCount)
        {
            uint gap = ReadVarUInt(r);
            cell = previousCell < 0 ? (int)gap : previousCell + (int)gap;
            previousCell = cell;
            element = (ushort)ReadVarUInt(r);
            ushort m = r.ReadUInt16();
            mass = m == Escape ? r.ReadSingle() : MassFromCode(m);
            ushort t = r.ReadUInt16();
            temperature = t == Escape ? r.ReadSingle() : TemperatureFromCode(t);
            diseaseIdx = r.ReadByte();
            diseaseCount = diseaseIdx != NoDisease ? (int)ReadVarUInt(r) : 0;
        }
    }

    /// <summary>
    /// perf/net M5: bytes per queued item, learned from what actually went out (EWMA). The cell budget was charged
    /// 14 B per update while a deflated entry cost about 7 B, so the per-player budget really allowed half of what
    /// it said; with the compact encoding the real cost is lower still.
    /// </summary>
    public sealed class BytesPerItemEstimator
    {
        public double Value { get; private set; }
        public double Min { get; }
        public double Max { get; }
        public double Weight { get; }

        public BytesPerItemEstimator(double initial, double min, double max, double weight = 0.2)
        {
            Min = min;
            Max = max;
            Weight = weight;
            Value = Clamp(initial);
        }

        private double Clamp(double v) => v < Min ? Min : v > Max ? Max : v;

        public void Observe(long bytes, int items)
        {
            if (items <= 0 || bytes <= 0) return;
            Value = Clamp(Value + Weight * ((double)bytes / items - Value));
        }

        public int Estimate(int items) => items <= 0 ? 0 : (int)Math.Ceiling(items * Value);
    }
}
