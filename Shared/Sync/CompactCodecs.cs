#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace Shared.Sync
{
    /// <summary>IEEE 754 binary16, round to nearest even (netstandard2.1 has no System.Half).</summary>
    public static class HalfFloat
    {
        public static ushort FromFloat(float value)
        {
            uint bits = BitConverter.ToUInt32(BitConverter.GetBytes(value), 0);
            uint sign = (bits >> 16) & 0x8000u;
            int exp = (int)((bits >> 23) & 0xFF);
            uint mant = bits & 0x7FFFFFu;
            if (exp == 0xFF) return (ushort)(sign | 0x7C00u | (mant != 0 ? 0x200u : 0u)); // inf / NaN
            int e = exp - 127 + 15;
            if (e >= 0x1F) return (ushort)(sign | 0x7C00u); // overflow -> inf
            if (e <= 0)
            {
                if (e < -10) return (ushort)sign; // underflow -> signed zero
                mant |= 0x800000u;
                int shift = 14 - e;
                uint half = mant >> shift;
                uint rest = mant & ((1u << shift) - 1u), mid = 1u << (shift - 1);
                if (rest > mid || (rest == mid && (half & 1u) != 0)) half++;
                return (ushort)(sign | half);
            }
            uint h = sign | ((uint)e << 10) | (mant >> 13);
            uint r = mant & 0x1FFFu;
            if (r > 0x1000u || (r == 0x1000u && (h & 1u) != 0)) h++; // may carry into the exponent: still correct
            return (ushort)h;
        }

        public static float ToFloat(ushort half)
        {
            uint sign = (uint)(half & 0x8000) << 16;
            int exp = (half >> 10) & 0x1F;
            uint mant = (uint)(half & 0x3FF);
            uint bits;
            if (exp == 0)
            {
                if (mant == 0) bits = sign;
                else
                {
                    int e = -1;
                    do { e++; mant <<= 1; } while ((mant & 0x400u) == 0);
                    bits = sign | ((uint)(127 - 15 - e) << 23) | ((mant & 0x3FFu) << 13);
                }
            }
            else if (exp == 0x1F) bits = sign | 0x7F800000u | (mant << 13);
            else bits = sign | ((uint)(exp - 15 + 127) << 23) | (mant << 13);
            return BitConverter.ToSingle(BitConverter.GetBytes(bits), 0);
        }
    }

    internal static class Varint
    {
        public static void Write(BinaryWriter w, uint v)
        {
            while (v >= 0x80) { w.Write((byte)(v | 0x80)); v >>= 7; }
            w.Write((byte)v);
        }

        public static uint Read(BinaryReader r)
        {
            uint result = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                byte b = r.ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return result;
            }
            throw new InvalidDataException("varint too long");
        }

        /// <summary>Temperature as a varint of 0.05 K steps (2 bytes up to 819 K, 3 up to 104857 K).</summary>
        public static void WriteKelvin(BinaryWriter w, float kelvin)
        {
            float k = float.IsNaN(kelvin) || kelvin < 0f ? 0f : Math.Min(kelvin, 200000f);
            Write(w, (uint)Math.Round(k * 20f));
        }

        public static float ReadKelvin(BinaryReader r) => Read(r) / 20f;
    }

    /// <summary>One gas or liquid pipe cell (the shared shape of ConduitCellUpdate).</summary>
    public struct ConduitCodecEntry
    {
        public int Cell;
        public byte ConduitType;
        public int Element;
        public float Mass;
        public float Temperature;
        public byte DiseaseIdx;
        public int DiseaseCount;
        public byte FlowDirection;
        public int FlowElement;
        public float FlowMass;
    }

    /// <summary>
    /// Slice 2 (protocol 39): compact ConduitContentsPacket body, about 8-9 B per pipe cell instead of 31. Header:
    /// varuint host frame, element palette (varuint count + int SimHashes each), varuint entry count. Entries ascending
    /// by cell: varuint cell gap, flags (bit 0 liquid, bit 1 disease, bit 2 flow, bits 4-7 flow direction), palette index,
    /// half mass, varint temperature (0.05 K); then disease byte + varuint count, flow palette index + half flow mass.
    /// Masses keep about 3 significant digits (a pipe's client copy is a mirror of the host's for display).
    /// </summary>
    public static class ConduitEntryCodec
    {
        public const int MaxEntries = 4096;
        public const int MaxPalette = 255;
        private const byte FlagLiquid = 1, FlagDisease = 2, FlagFlow = 4;

        public static void Write(BinaryWriter w, uint hostFrame, List<ConduitCodecEntry> entries)
        {
            entries.Sort((a, b) => a.Cell.CompareTo(b.Cell));
            var palette = new List<int>(4);
            var index = new Dictionary<int, int>(4);
            int Pal(int element)
            {
                if (index.TryGetValue(element, out int i)) return i;
                if (palette.Count >= MaxPalette) throw new InvalidDataException("conduit element palette overflow");
                index[element] = palette.Count;
                palette.Add(element);
                return palette.Count - 1;
            }
            foreach (var e in entries)
            {
                Pal(e.Element);
                if (e.FlowDirection != 0) Pal(e.FlowElement);
            }
            Varint.Write(w, hostFrame);
            Varint.Write(w, (uint)palette.Count);
            foreach (int element in palette) w.Write(element);
            Varint.Write(w, (uint)entries.Count);
            int previous = -1;
            foreach (var e in entries)
            {
                Varint.Write(w, (uint)(e.Cell - previous - 1));
                previous = e.Cell;
                bool disease = e.DiseaseIdx != byte.MaxValue && e.DiseaseCount != 0;
                bool flow = e.FlowDirection != 0;
                byte flags = (byte)((e.ConduitType == 1 ? FlagLiquid : 0) | (disease ? FlagDisease : 0) | (flow ? FlagFlow : 0) | ((e.FlowDirection & 0xF) << 4));
                w.Write(flags);
                w.Write((byte)index[e.Element]);
                w.Write(HalfFloat.FromFloat(e.Mass));
                Varint.WriteKelvin(w, e.Temperature);
                if (disease)
                {
                    w.Write(e.DiseaseIdx);
                    Varint.Write(w, (uint)Math.Max(0, e.DiseaseCount));
                }
                if (flow)
                {
                    w.Write((byte)index[e.FlowElement]);
                    w.Write(HalfFloat.FromFloat(e.FlowMass));
                }
            }
        }

        public static uint Read(BinaryReader r, List<ConduitCodecEntry> into)
        {
            uint hostFrame = Varint.Read(r);
            int paletteCount = (int)Varint.Read(r);
            if (paletteCount > MaxPalette) throw new InvalidDataException("conduit palette too large");
            var palette = new int[paletteCount];
            for (int i = 0; i < paletteCount; i++) palette[i] = r.ReadInt32();
            int count = (int)Varint.Read(r);
            if (count > MaxEntries) throw new InvalidDataException("too many conduit entries");
            int previous = -1;
            for (int i = 0; i < count; i++)
            {
                int cell = previous + 1 + (int)Varint.Read(r);
                previous = cell;
                byte flags = r.ReadByte();
                var e = new ConduitCodecEntry
                {
                    Cell = cell,
                    ConduitType = (byte)((flags & FlagLiquid) != 0 ? 1 : 0),
                    Element = palette[r.ReadByte()],
                    Mass = HalfFloat.ToFloat(r.ReadUInt16()),
                    Temperature = Varint.ReadKelvin(r),
                    DiseaseIdx = byte.MaxValue,
                    FlowDirection = (byte)((flags >> 4) & 0xF), // ConduitFlow.FlowDirections: None 0, Down 1, Left 2, Right 4, Up 8
                };
                if ((flags & FlagDisease) != 0)
                {
                    e.DiseaseIdx = r.ReadByte();
                    e.DiseaseCount = (int)Varint.Read(r);
                }
                if ((flags & FlagFlow) != 0)
                {
                    e.FlowElement = palette[r.ReadByte()];
                    e.FlowMass = HalfFloat.ToFloat(r.ReadUInt16());
                }
                into.Add(e);
            }
            return hostFrame;
        }
    }

    /// <summary>One falling droplet the host shows its clients (FallingWater.AddParticle).</summary>
    public struct FallingParticle
    {
        public int Cell;
        public ushort ElementIdx;
        public float Mass;
        public float Temperature;
        public byte DiseaseIdx;
        public int DiseaseCount;
        public bool IsLiquid;
    }

    /// <summary>
    /// Slice 2 (protocol 39): the droplets one client gets in one host frame, one unreliable packet instead of one
    /// FallingObjectPacket each. Body: varuint host frame, varuint count, then per droplet varuint cell, ushort element,
    /// half mass, varint temperature (0.05 K), flags (bit 0 liquid, bit 1 disease) and the optional disease byte +
    /// varuint count. <see cref="TakeBatch"/> splits a frame's droplets under the unreliable size line.
    /// </summary>
    public static class FallingParticleCodec
    {
        public const int MaxParticles = 1024;
        /// <summary>Upper bound of one droplet's bytes (cell 5 + element 2 + mass 2 + temperature 3 + flags 1 + disease 6).</summary>
        public const int MaxBytesPerParticle = 19;

        /// <summary>How many of the <paramref name="available"/> droplets fit under <paramref name="maxBytes"/> (header included).</summary>
        public static int TakeBatch(int available, int maxBytes)
        {
            int room = (maxBytes - 10) / MaxBytesPerParticle;
            return Math.Max(1, Math.Min(available, Math.Min(room, MaxParticles)));
        }

        public static void Write(BinaryWriter w, uint hostFrame, List<FallingParticle> particles, int start, int count)
        {
            Varint.Write(w, hostFrame);
            Varint.Write(w, (uint)count);
            for (int i = start; i < start + count; i++)
            {
                var p = particles[i];
                Varint.Write(w, (uint)Math.Max(0, p.Cell));
                w.Write(p.ElementIdx);
                w.Write(HalfFloat.FromFloat(p.Mass));
                Varint.WriteKelvin(w, p.Temperature);
                bool disease = p.DiseaseIdx != byte.MaxValue && p.DiseaseCount != 0;
                w.Write((byte)((p.IsLiquid ? 1 : 0) | (disease ? 2 : 0)));
                if (disease)
                {
                    w.Write(p.DiseaseIdx);
                    Varint.Write(w, (uint)Math.Max(0, p.DiseaseCount));
                }
            }
        }

        public static uint Read(BinaryReader r, List<FallingParticle> into)
        {
            uint hostFrame = Varint.Read(r);
            int count = (int)Varint.Read(r);
            if (count > MaxParticles) throw new InvalidDataException("too many falling particles");
            for (int i = 0; i < count; i++)
            {
                var p = new FallingParticle
                {
                    Cell = (int)Varint.Read(r),
                    ElementIdx = r.ReadUInt16(),
                    Mass = HalfFloat.ToFloat(r.ReadUInt16()),
                    Temperature = Varint.ReadKelvin(r),
                    DiseaseIdx = byte.MaxValue,
                };
                byte flags = r.ReadByte();
                p.IsLiquid = (flags & 1) != 0;
                if ((flags & 2) != 0)
                {
                    p.DiseaseIdx = r.ReadByte();
                    p.DiseaseCount = (int)Varint.Read(r);
                }
                into.Add(p);
            }
            return hostFrame;
        }
    }
}
