using System;
using System.Collections.Generic;
using System.IO;
using Shared.Sync;

/// <summary>Slice 2 (protocol 39): compact ConduitContentsPacket body (ConduitEntryCodec) and half floats.</summary>
static class ConduitCodecRoundTripTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("conduit codec: half floats keep 3 significant digits, zero, subnormals and infinities", HalfFloatAccuracy),
        ("conduit codec: entries round-trip (cells, types, palette, disease, flow incl. Up = 8) with the host frame", RoundTrip),
        ("conduit codec: typical pipe entries take about 8-9 B instead of 31", CompactSize),
        ("conduit codec: oversized entry counts are refused", RejectsOversized),
    };

    static void HalfFloatAccuracy()
    {
        foreach (float v in new[] { 0.001f, 0.0123f, 0.5f, 0.9999f, 1f, 7.25f, 10f, 123.4f, 1000f, 60000f })
        {
            float back = HalfFloat.ToFloat(HalfFloat.FromFloat(v));
            Check.True(Math.Abs(back - v) <= v * 0.001f);
        }
        Check.Equal(0f, HalfFloat.ToFloat(HalfFloat.FromFloat(0f)));
        float tiny = 3e-6f; // half subnormal range
        Check.True(Math.Abs(HalfFloat.ToFloat(HalfFloat.FromFloat(tiny)) - tiny) < 1e-7f);
        Check.True(float.IsPositiveInfinity(HalfFloat.ToFloat(HalfFloat.FromFloat(1e6f))));
        Check.True(HalfFloat.ToFloat(HalfFloat.FromFloat(-2.5f)) == -2.5f);
    }

    static List<ConduitCodecEntry> Sample()
    {
        return new List<ConduitCodecEntry>
        {
            new ConduitCodecEntry { Cell = 5000, ConduitType = 1, Element = 1836671383, Mass = 9.87f, Temperature = 293.15f, DiseaseIdx = byte.MaxValue },
            new ConduitCodecEntry { Cell = 120, ConduitType = 0, Element = -1528777920, Mass = 0.85f, Temperature = 310.4f, DiseaseIdx = 2, DiseaseCount = 12345,
                FlowDirection = 8, FlowElement = -1528777920, FlowMass = 0.33f },
            new ConduitCodecEntry { Cell = 121, ConduitType = 0, Element = -1528777920, Mass = 0.001f, Temperature = 0f, DiseaseIdx = byte.MaxValue,
                FlowDirection = 2, FlowElement = 1836671383, FlowMass = 1.5f },
            new ConduitCodecEntry { Cell = 900000, ConduitType = 1, Element = 1836671383, Mass = 0f, Temperature = 2800f, DiseaseIdx = byte.MaxValue },
        };
    }

    static (uint Frame, List<ConduitCodecEntry> Entries, int Bytes) Trip(List<ConduitCodecEntry> input, uint frame)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
            ConduitEntryCodec.Write(w, frame, input);
        int bytes = (int)ms.Length;
        ms.Position = 0;
        var output = new List<ConduitCodecEntry>();
        uint back;
        using (var r = new BinaryReader(ms))
            back = ConduitEntryCodec.Read(r, output);
        return (back, output, bytes);
    }

    static void RoundTrip()
    {
        var input = Sample();
        var (frame, output, _) = Trip(new List<ConduitCodecEntry>(input), 123456789u);
        Check.Equal(123456789u, frame);
        Check.Equal(input.Count, output.Count);
        input.Sort((a, b) => a.Cell.CompareTo(b.Cell)); // the codec sends cells ascending
        for (int i = 0; i < input.Count; i++)
        {
            var a = input[i];
            var b = output[i];
            Check.Equal(a.Cell, b.Cell);
            Check.Equal(a.ConduitType, b.ConduitType);
            Check.Equal(a.Element, b.Element);
            Check.True(Math.Abs(a.Mass - b.Mass) <= Math.Max(1e-6f, a.Mass * 0.001f));
            Check.True(Math.Abs(a.Temperature - b.Temperature) <= 0.025f + 1e-3f);
            Check.Equal(a.DiseaseIdx, b.DiseaseIdx);
            Check.Equal(a.DiseaseIdx == byte.MaxValue ? 0 : a.DiseaseCount, b.DiseaseCount);
            Check.Equal(a.FlowDirection, b.FlowDirection);
            if (a.FlowDirection != 0)
            {
                Check.Equal(a.FlowElement, b.FlowElement);
                Check.True(Math.Abs(a.FlowMass - b.FlowMass) <= a.FlowMass * 0.001f);
            }
        }
    }

    static void CompactSize()
    {
        // 60 neighbouring liquid pipe cells, two elements, no germs, no flow info: the common case.
        var input = new List<ConduitCodecEntry>();
        for (int i = 0; i < 60; i++)
            input.Add(new ConduitCodecEntry
            {
                Cell = 40000 + i * 3,
                ConduitType = 1,
                Element = i % 2 == 0 ? 1836671383 : -1528777920,
                Mass = 5f + i * 0.07f,
                Temperature = 300f + i * 0.3f,
                DiseaseIdx = byte.MaxValue,
            });
        var (_, output, bytes) = Trip(input, 42u);
        Check.Equal(60, output.Count);
        double perEntry = (bytes - 20) / 60.0; // header: frame, palette (2 x 4 B), count
        Check.True(perEntry <= 9.0);
        Check.True(bytes < 60 * 31 / 3); // under a third of the old 31 B layout
    }

    static void RejectsOversized()
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
        {
            w.Write((byte)1); // frame 1
            w.Write((byte)0); // empty palette
            // count 5000 as a varint
            w.Write((byte)(5000 & 0x7F | 0x80));
            w.Write((byte)(5000 >> 7));
        }
        ms.Position = 0;
        bool threw = false;
        try { using var r = new BinaryReader(ms); ConduitEntryCodec.Read(r, new List<ConduitCodecEntry>()); }
        catch (InvalidDataException) { threw = true; }
        Check.True(threw);
    }
}
