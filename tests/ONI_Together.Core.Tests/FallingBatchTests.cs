using System;
using System.Collections.Generic;
using System.IO;
using Shared.Sync;

/// <summary>Slice 2 (protocol 39): FallingParticlesBatchPacket body (FallingParticleCodec) and the governor's loss ceiling.</summary>
static class FallingBatchTests
{
    public static readonly (string Name, System.Action Run)[] All =
    {
        ("falling batch: droplets round-trip with the host frame, liquid flag and optional germs", RoundTrip),
        ("falling batch: a frame's droplets split into batches that stay under the unreliable size line", SplitUnderLine),
        ("falling batch: a slice of a list serializes only that slice", SliceOnly),
        ("governor: the measured loss caps the scale at 1 - 2 x loss and does not compound", GovernorLossCeiling),
    };

    static List<FallingParticle> Make(int n, bool germs)
    {
        var list = new List<FallingParticle>();
        for (int i = 0; i < n; i++)
            list.Add(new FallingParticle
            {
                Cell = 1000000 + i * 977,
                ElementIdx = (ushort)(i % 7),
                Mass = 0.005f + i * 0.31f,
                Temperature = 280f + i,
                DiseaseIdx = germs ? (byte)(i % 3) : byte.MaxValue,
                DiseaseCount = germs ? 1000000 + i : 0,
                IsLiquid = i % 2 == 0,
            });
        return list;
    }

    static (uint Frame, List<FallingParticle> Back, int Bytes) Trip(List<FallingParticle> p, int start, int count, uint frame)
    {
        var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.UTF8, true))
            FallingParticleCodec.Write(w, frame, p, start, count);
        int bytes = (int)ms.Length;
        ms.Position = 0;
        var back = new List<FallingParticle>();
        uint f;
        using (var r = new BinaryReader(ms))
            f = FallingParticleCodec.Read(r, back);
        return (f, back, bytes);
    }

    static void RoundTrip()
    {
        var input = Make(12, germs: true);
        input.Add(new FallingParticle { Cell = 7, ElementIdx = 3, Mass = 0.7f, Temperature = 300f, DiseaseIdx = byte.MaxValue, IsLiquid = true });
        var (frame, back, _) = Trip(input, 0, input.Count, 987654u);
        Check.Equal(987654u, frame);
        Check.Equal(input.Count, back.Count);
        for (int i = 0; i < input.Count; i++)
        {
            Check.Equal(input[i].Cell, back[i].Cell);
            Check.Equal(input[i].ElementIdx, back[i].ElementIdx);
            Check.True(Math.Abs(input[i].Mass - back[i].Mass) <= input[i].Mass * 0.001f);
            Check.True(Math.Abs(input[i].Temperature - back[i].Temperature) <= 0.026f);
            Check.Equal(input[i].IsLiquid, back[i].IsLiquid);
            Check.Equal(input[i].DiseaseIdx, back[i].DiseaseIdx);
            Check.Equal(input[i].DiseaseIdx == byte.MaxValue ? 0 : input[i].DiseaseCount, back[i].DiseaseCount);
        }
    }

    static void SplitUnderLine()
    {
        var all = Make(400, germs: true); // worst case: far cells, germs on every droplet
        int batches = 0;
        for (int start = 0; start < all.Count;)
        {
            int take = FallingParticleCodec.TakeBatch(all.Count - start, 960);
            var (_, back, bytes) = Trip(all, start, take, 1u);
            Check.True(bytes <= 960);
            Check.Equal(take, back.Count);
            start += take;
            batches++;
        }
        Check.True(batches >= 8 && batches <= 10);
        Check.Equal(1, FallingParticleCodec.TakeBatch(0, 960)); // never zero: the caller loops on what is left
    }

    static void SliceOnly()
    {
        var all = Make(10, germs: false);
        var (_, back, _) = Trip(all, 4, 3, 2u);
        Check.Equal(3, back.Count);
        Check.Equal(all[4].Cell, back[0].Cell);
        Check.Equal(all[6].Cell, back[2].Cell);
    }

    static void GovernorLossCeiling()
    {
        Check.True(Math.Abs(AdaptiveBandwidthGovernor.LossCeiling(0.0) - 1.0) < 1e-9);
        Check.True(Math.Abs(AdaptiveBandwidthGovernor.LossCeiling(0.1) - 0.8) < 1e-9);
        Check.True(Math.Abs(AdaptiveBandwidthGovernor.LossCeiling(0.6) - 0.5) < 1e-9);
        var g = new AdaptiveBandwidthGovernor();
        int full = g.ComputeBudget(96 * 1024, 1, 500 * 1024, 20, 0, 0.0, 0.0);
        Check.Equal(96 * 1024, full);
        int lossy = 0;
        for (int i = 1; i <= 40; i++) // 10 s of steady 10 % loss: proportional, not down to the floor
            lossy = g.ComputeBudget(96 * 1024, 1, 500 * 1024, 20, 0, i * 0.25, 0.1);
        Check.Equal((int)Math.Round(96 * 1024 * 0.8), lossy);
        int recovered = 0;
        for (int i = 41; i <= 120; i++) // loss gone: back to the full budget
            recovered = g.ComputeBudget(96 * 1024, 1, 500 * 1024, 20, 0, i * 0.25, 0.0);
        Check.Equal(96 * 1024, recovered);
    }
}
