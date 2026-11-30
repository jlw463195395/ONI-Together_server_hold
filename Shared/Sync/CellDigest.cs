using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Shared.Sync
{
    public enum CellPhase : byte { Vacuum = 0, Gas = 1, Liquid = 2, Solid = 3 }

    /// <summary>
    /// One world's part of one 16x16 chunk of the global grid (the chunk grid of <see cref="EntityDigest"/> and the
    /// interest groups): a hash of the element histogram (which elements, how many cells each; independent of
    /// where in the chunk), a hash of where the solid cells are, total and per-phase mass, and the mass-weighted
    /// mean temperature. Integer mixing only, so equal cells give equal digests on every machine.
    /// </summary>
    public struct CellChunkDigest
    {
        public int Cells;
        public ulong ElementHash;
        public ulong SolidHash;
        public double Mass;
        public double GasMass;
        public double LiquidMass;
        public double ThermalMass;
        public double HeatMass;

        public void Add(int cell, int element, CellPhase phase, float mass, float temperature)
        {
            Cells++;
            ElementHash += EntityDigest.Mix(0x5EED0000UL ^ (uint)element);
            if (phase == CellPhase.Solid)
                SolidHash += EntityDigest.Mix(((ulong)(uint)cell << 16) ^ (uint)element);
            if (!(mass > 0f) || float.IsInfinity(mass))
                return;
            Mass += mass;
            if (phase == CellPhase.Gas) GasMass += mass;
            else if (phase == CellPhase.Liquid) LiquidMass += mass;
            if (temperature > 0f && !float.IsInfinity(temperature))
            {
                ThermalMass += mass;
                HeatMass += (double)mass * temperature;
            }
        }

        public double MeanTemperature => ThermalMass > 0 ? HeatMass / ThermalMass : 0.0;
    }

    /// <summary>A digest row as written to and read from the harness file: one line of comma-separated fields.</summary>
    public sealed class CellDigestEntry
    {
        public const string Columns = "world,cx,cy,cells,elementHash,solidHash,mass,gasMass,liquidMass,temperature";

        public int World;
        public int ChunkX;
        public int ChunkY;
        public int Cells;
        public ulong ElementHash;
        public ulong SolidHash;
        public double Mass;
        public double GasMass;
        public double LiquidMass;
        public double Temperature;

        public static CellDigestEntry From(int world, int chunkX, int chunkY, in CellChunkDigest digest) => new CellDigestEntry
        {
            World = world,
            ChunkX = chunkX,
            ChunkY = chunkY,
            Cells = digest.Cells,
            ElementHash = digest.ElementHash,
            SolidHash = digest.SolidHash,
            Mass = digest.Mass,
            GasMass = digest.GasMass,
            LiquidMass = digest.LiquidMass,
            Temperature = digest.MeanTemperature,
        };

        public string Format()
        {
            var c = CultureInfo.InvariantCulture;
            return string.Join(",",
                World.ToString(c), ChunkX.ToString(c), ChunkY.ToString(c), Cells.ToString(c),
                ElementHash.ToString("x16", c), SolidHash.ToString("x16", c),
                Mass.ToString("G9", c), GasMass.ToString("G9", c), LiquidMass.ToString("G9", c), Temperature.ToString("G7", c));
        }

        public static bool TryParse(string row, out CellDigestEntry entry)
        {
            entry = new CellDigestEntry();
            if (string.IsNullOrEmpty(row)) return false;
            var f = row.Split(',');
            if (f.Length != 10) return false;
            var c = CultureInfo.InvariantCulture;
            const NumberStyles hex = NumberStyles.AllowHexSpecifier;
            return int.TryParse(f[0], NumberStyles.Integer, c, out entry.World)
                && int.TryParse(f[1], NumberStyles.Integer, c, out entry.ChunkX)
                && int.TryParse(f[2], NumberStyles.Integer, c, out entry.ChunkY)
                && int.TryParse(f[3], NumberStyles.Integer, c, out entry.Cells)
                && ulong.TryParse(f[4], hex, c, out entry.ElementHash)
                && ulong.TryParse(f[5], hex, c, out entry.SolidHash)
                && double.TryParse(f[6], NumberStyles.Float, c, out entry.Mass)
                && double.TryParse(f[7], NumberStyles.Float, c, out entry.GasMass)
                && double.TryParse(f[8], NumberStyles.Float, c, out entry.LiquidMass)
                && double.TryParse(f[9], NumberStyles.Float, c, out entry.Temperature);
        }
    }

    public sealed class CellChunkDelta
    {
        public int World, ChunkX, ChunkY;
        public bool ElementMatch, SolidMatch;
        public double HostMass, ClientMass, MassError, MassErrorPercent;
        public double HostTemperature, ClientTemperature, TemperatureError;
        public bool HasTemperature;
    }

    public sealed class CellWorldSummary
    {
        public int World, Chunks, ElementMismatch, SolidMismatch;
        public double HostMass, MassError, HeatWeight, WeightedTemperatureError;
        public double MassErrorPercent => HostMass > 0 ? 100.0 * MassError / HostMass : 0.0;
        public double ElementMismatchPercent => Chunks > 0 ? 100.0 * ElementMismatch / Chunks : 0.0;
        public double TemperatureErrorMeanK => HeatWeight > 0 ? WeightedTemperatureError / HeatWeight : 0.0;
    }

    /// <summary>Host vs client cell digests: how many chunks disagree on elements, and by how much mass and temperature.</summary>
    public sealed class CellDigestReport
    {
        public int HostChunks, ClientChunks, Matched, HostOnly, ClientOnly;
        public int ElementMismatch, SolidMismatch, TemperatureChunks;
        /// <summary>Chunks that differ in any way that matters (<see cref="CellDigestCompare.IsDrifted"/>), and by mass or temperature alone.</summary>
        public int DriftChunks, MassDriftChunks, TemperatureDriftChunks;
        public double HostMass, MassError;
        public double TemperatureErrorMeanK, TemperatureErrorP95K, TemperatureErrorMaxK;
        public double ChunkMassErrorP95Percent, ChunkMassErrorMaxPercent;
        public List<CellChunkDelta> WorstMass = new List<CellChunkDelta>();
        public List<CellChunkDelta> WorstTemperature = new List<CellChunkDelta>();
        public List<CellChunkDelta> ElementMismatches = new List<CellChunkDelta>();
        public List<CellWorldSummary> Worlds = new List<CellWorldSummary>();

        public double ElementMismatchPercent => Matched > 0 ? 100.0 * ElementMismatch / Matched : 0.0;
        public double SolidMismatchPercent => Matched > 0 ? 100.0 * SolidMismatch / Matched : 0.0;
        public double MassErrorPercent => HostMass > 0 ? 100.0 * MassError / HostMass : 0.0;
        public double DriftPercent => Matched > 0 ? 100.0 * DriftChunks / Matched : 0.0;
        public double MassDriftPercent => Matched > 0 ? 100.0 * MassDriftChunks / Matched : 0.0;
        public double TemperatureDriftPercent => Matched > 0 ? 100.0 * TemperatureDriftChunks / Matched : 0.0;

        public string Summary() => string.Format(CultureInfo.InvariantCulture,
            "chunks={0} hostOnly={1} clientOnly={2} elementMismatch={3} ({4:F2}%) solidMismatch={5} ({6:F2}%) massErr={7:F3}% chunkMassErrP95={8:F2}% tempErrMean={9:F3}K tempErrP95={10:F2}K tempErrMax={11:F1}K drifted={12:F2}%",
            Matched, HostOnly, ClientOnly, ElementMismatch, ElementMismatchPercent, SolidMismatch, SolidMismatchPercent,
            MassErrorPercent, ChunkMassErrorP95Percent, TemperatureErrorMeanK, TemperatureErrorP95K, TemperatureErrorMaxK, DriftPercent);
    }

    public static class CellDigestCompare
    {
        /// <summary>Chunks lighter than this on either side have no meaningful mean temperature.</summary>
        public const double MinThermalMassKg = 1.0;

        /// <summary>Mass errors are taken relative to at least this much mass, so near-vacuum chunks do not dominate.</summary>
        public const double MassFloorKg = 1.0;

        /// <summary>A chunk counts as drifted (paused snapshots, so no sim noise): mass off by more than this percent ...</summary>
        public const double DriftMassPercent = 1.0;
        /// <summary>... or the mean temperature by more than this, or any element or solid difference.</summary>
        public const double DriftTemperatureK = 1.0;

        public static bool MassDrifted(CellChunkDelta d) => d.MassErrorPercent > DriftMassPercent;
        public static bool TemperatureDrifted(CellChunkDelta d) => d.HasTemperature && d.TemperatureError > DriftTemperatureK;
        public static bool IsDrifted(CellChunkDelta d) => !d.ElementMatch || !d.SolidMatch || MassDrifted(d) || TemperatureDrifted(d);

        public static CellDigestReport Compare(IEnumerable<CellDigestEntry> host, IEnumerable<CellDigestEntry> client, int worst = 10)
        {
            var report = new CellDigestReport();
            var clientByKey = new Dictionary<(int, int, int), CellDigestEntry>();
            foreach (var c in client)
            {
                clientByKey[(c.World, c.ChunkX, c.ChunkY)] = c;
                report.ClientChunks++;
            }

            var deltas = new List<CellChunkDelta>();
            var worlds = new SortedDictionary<int, CellWorldSummary>();
            var seen = new HashSet<(int, int, int)>();
            foreach (var h in host)
            {
                report.HostChunks++;
                var key = (h.World, h.ChunkX, h.ChunkY);
                if (!clientByKey.TryGetValue(key, out var c)) { report.HostOnly++; continue; }
                seen.Add(key);
                var d = new CellChunkDelta
                {
                    World = h.World, ChunkX = h.ChunkX, ChunkY = h.ChunkY,
                    ElementMatch = h.ElementHash == c.ElementHash && h.Cells == c.Cells,
                    SolidMatch = h.SolidHash == c.SolidHash,
                    HostMass = h.Mass, ClientMass = c.Mass,
                    MassError = Math.Abs(h.Mass - c.Mass),
                    HostTemperature = h.Temperature, ClientTemperature = c.Temperature,
                };
                d.MassErrorPercent = 100.0 * d.MassError / Math.Max(MassFloorKg, h.Mass);
                d.HasTemperature = h.Mass >= MinThermalMassKg && c.Mass >= MinThermalMassKg && h.Temperature > 0 && c.Temperature > 0;
                if (d.HasTemperature) d.TemperatureError = Math.Abs(h.Temperature - c.Temperature);
                deltas.Add(d);

                if (!worlds.TryGetValue(h.World, out var w)) worlds[h.World] = w = new CellWorldSummary { World = h.World };
                w.Chunks++;
                w.HostMass += h.Mass;
                w.MassError += d.MassError;
                if (!d.ElementMatch) w.ElementMismatch++;
                if (!d.SolidMatch) w.SolidMismatch++;
                if (d.HasTemperature)
                {
                    w.HeatWeight += h.Mass;
                    w.WeightedTemperatureError += h.Mass * d.TemperatureError;
                }
            }
            foreach (var key in clientByKey.Keys)
                if (!seen.Contains(key)) report.ClientOnly++;

            report.Matched = deltas.Count;
            double heatWeight = 0, weightedTempError = 0;
            var tempErrors = new List<double>();
            var massErrors = new List<double>(deltas.Count);
            foreach (var d in deltas)
            {
                if (!d.ElementMatch) report.ElementMismatch++;
                if (!d.SolidMatch) report.SolidMismatch++;
                if (IsDrifted(d)) report.DriftChunks++;
                if (MassDrifted(d)) report.MassDriftChunks++;
                if (TemperatureDrifted(d)) report.TemperatureDriftChunks++;
                report.HostMass += d.HostMass;
                report.MassError += d.MassError;
                massErrors.Add(d.MassErrorPercent);
                if (d.HasTemperature)
                {
                    tempErrors.Add(d.TemperatureError);
                    heatWeight += d.HostMass;
                    weightedTempError += d.HostMass * d.TemperatureError;
                }
            }
            report.TemperatureChunks = tempErrors.Count;
            report.TemperatureErrorMeanK = heatWeight > 0 ? weightedTempError / heatWeight : 0.0;
            report.TemperatureErrorP95K = Quantile(tempErrors, 0.95);
            report.TemperatureErrorMaxK = tempErrors.Count > 0 ? tempErrors.Max() : 0.0;
            report.ChunkMassErrorP95Percent = Quantile(massErrors, 0.95);
            report.ChunkMassErrorMaxPercent = massErrors.Count > 0 ? massErrors.Max() : 0.0;

            report.WorstMass = deltas.Where(d => d.MassError > 0).OrderByDescending(d => d.MassError).Take(worst).ToList();
            report.WorstTemperature = deltas.Where(d => d.HasTemperature && d.TemperatureError > 0).OrderByDescending(d => d.TemperatureError).Take(worst).ToList();
            report.ElementMismatches = deltas.Where(d => !d.ElementMatch || !d.SolidMatch).OrderByDescending(d => d.MassError).Take(worst * 2).ToList();
            report.Worlds = worlds.Values.ToList();
            return report;
        }

        /// <summary>Nearest-rank quantile; 0 for an empty list.</summary>
        public static double Quantile(List<double> values, double p)
        {
            if (values.Count == 0) return 0.0;
            var sorted = values.OrderBy(v => v).ToList();
            int rank = (int)Math.Ceiling(Math.Max(0.0, Math.Min(1.0, p)) * sorted.Count);
            return sorted[Math.Max(0, Math.Min(sorted.Count - 1, rank - 1))];
        }
    }
}
