using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>
    /// When a host and a client digest of the same chunk count as different. The two digests are taken a round trip
    /// apart on two simulations that run on their own, so the tolerances have to absorb that: gas moves fastest and
    /// gets the widest ones. A tolerance of 0 switches its check off (mass: only the absolute floor is left).
    /// </summary>
    public struct CellResyncTolerances
    {
        /// <summary>Liquid and solid mass: share of the larger side.</summary>
        public float MassRelative;
        /// <summary>Gas mass: share of the larger side.</summary>
        public float GasMassRelative;
        /// <summary>Kelvin, liquid and solid mean temperature; gases get <see cref="GasTemperatureFactor"/> times this. 0 = off.</summary>
        public float TemperatureK;
        /// <summary>Compare which liquids / gases are present (<see cref="CellResyncReason.Liquid"/>, <see cref="CellResyncReason.Gas"/>).</summary>
        public bool Liquids, Gases;
        /// <summary>Protocol 38: compare Vacuum cell count and layout hash (<see cref="CellResyncReason.Vacuum"/>).</summary>
        public bool Vacuum;

        /// <summary>Mass errors below these never count (a few cells of gas, a fraction of a liquid cell, a part of a tile).</summary>
        public const float GasFloorKg = 2f, LiquidFloorKg = 20f, SolidFloorKg = 50f;
        /// <summary>A phase lighter than this on either side has no meaningful mean temperature.</summary>
        public const float GasThermalKg = 2f, LiquidThermalKg = 10f, SolidThermalKg = 10f;
        public const float GasTemperatureFactor = 2f;

        public static CellResyncTolerances Default => new CellResyncTolerances
        {
            MassRelative = 0.05f, GasMassRelative = 0.25f, TemperatureK = 3f, Liquids = true, Gases = false, Vacuum = true,
        };
    }

    /// <summary>The worst mass and temperature error of a comparison; a score of 1 is exactly at the tolerance.</summary>
    public struct CellResyncErrors
    {
        public float MassScore, MassKg;
        public CellPhase MassPhase;
        public float TemperatureScore, TemperatureK;
        public CellPhase TemperaturePhase;
    }

    public static class CellResyncCompare
    {
        public static CellResyncReason Classify(in CellResyncDigest host, in CellResyncDigest client, in CellResyncTolerances t, out CellResyncErrors e)
        {
            e = default;
            var reasons = CellResyncReason.None;
            if (host.Cells != client.Cells) reasons |= CellResyncReason.Cells;
            if (host.SolidHash != client.SolidHash) reasons |= CellResyncReason.Solid;
            if (t.Liquids && (PresenceDiffers(host.LiquidStrong, host.LiquidWeak, client.LiquidStrong, client.LiquidWeak)
                || host.LiquidCells != client.LiquidCells || host.LiquidHash != client.LiquidHash))
                reasons |= CellResyncReason.Liquid;
            if (t.Gases && PresenceDiffers(host.GasStrong, host.GasWeak, client.GasStrong, client.GasWeak))
                reasons |= CellResyncReason.Gas;
            if (t.Vacuum && (host.VacuumCells != client.VacuumCells || host.VacuumHash != client.VacuumHash))
                reasons |= CellResyncReason.Vacuum;

            Mass(host.GasMass, client.GasMass, CellResyncTolerances.GasFloorKg, t.GasMassRelative, CellPhase.Gas, ref e);
            Mass(host.LiquidMass, client.LiquidMass, CellResyncTolerances.LiquidFloorKg, t.MassRelative, CellPhase.Liquid, ref e);
            Mass(host.SolidMass, client.SolidMass, CellResyncTolerances.SolidFloorKg, t.MassRelative, CellPhase.Solid, ref e);
            if (e.MassScore > 1f) reasons |= CellResyncReason.Mass;

            if (t.TemperatureK > 0f)
            {
                Temperature(host.GasMass, client.GasMass, CellResyncTolerances.GasThermalKg, host.GasTemperature, client.GasTemperature,
                    t.TemperatureK * CellResyncTolerances.GasTemperatureFactor, CellPhase.Gas, ref e);
                Temperature(host.LiquidMass, client.LiquidMass, CellResyncTolerances.LiquidThermalKg, host.LiquidTemperature, client.LiquidTemperature,
                    t.TemperatureK, CellPhase.Liquid, ref e);
                Temperature(host.SolidMass, client.SolidMass, CellResyncTolerances.SolidThermalKg, host.SolidTemperature, client.SolidTemperature,
                    t.TemperatureK, CellPhase.Solid, ref e);
                if (e.TemperatureScore > 1f) reasons |= CellResyncReason.Temperature;
            }
            return reasons;
        }

        /// <summary>Hysteresis: an element strong on one side must be at least weakly present on the other.</summary>
        public static bool PresenceDiffers(ulong hostStrong, ulong hostWeak, ulong clientStrong, ulong clientWeak) =>
            ((hostStrong & ~clientWeak) | (clientStrong & ~hostWeak)) != 0;

        private static void Mass(float host, float client, float floorKg, float relative, CellPhase phase, ref CellResyncErrors e)
        {
            float error = Math.Abs(host - client);
            if (!(error > 0f)) return;
            float limit = Math.Max(floorKg, Math.Max(0f, relative) * Math.Max(host, client));
            float score = error / limit;
            if (score > e.MassScore) { e.MassScore = score; e.MassKg = error; e.MassPhase = phase; }
        }

        private static void Temperature(float hostMass, float clientMass, float minMass, float host, float client, float limit, CellPhase phase, ref CellResyncErrors e)
        {
            if (hostMass < minMass || clientMass < minMass || !(host > 0f) || !(client > 0f)) return;
            float error = Math.Abs(host - client);
            float score = error / limit;
            if (score > e.TemperatureScore) { e.TemperatureScore = score; e.TemperatureK = error; e.TemperaturePhase = phase; }
        }
    }

    /// <summary>
    /// World-level escalation: at the end of each rotation round over a world, the share of its chunks whose latest
    /// check mismatched. That share at or above the threshold for <c>rounds</c> rounds in a row fires once, then the
    /// world rests for <see cref="WorldCooldownSeconds"/> (a world resync takes a while to land and be checked).
    /// </summary>
    public sealed class CellResyncEscalation
    {
        private sealed class State
        {
            public int Consecutive;
            public double CooldownUntil = double.NegativeInfinity;
            public double LastPercent;
            public int Observed, Mismatched;
        }

        private readonly Dictionary<int, State> _worlds = new Dictionary<int, State>();

        /// <summary>Rounds that saw fewer chunks with a result than this say nothing (a world that just came into view).</summary>
        public int MinObserved { get; set; } = 8;
        public double WorldCooldownSeconds { get; set; } = 600;
        public long Fired { get; private set; }

        public bool EndRound(int world, int observed, int mismatched, double percent, int rounds, double now)
        {
            if (!_worlds.TryGetValue(world, out var s)) _worlds[world] = s = new State();
            s.Observed = observed;
            s.Mismatched = mismatched;
            s.LastPercent = observed > 0 ? 100.0 * mismatched / observed : 0.0;
            if (observed < MinObserved || s.LastPercent < percent) s.Consecutive = 0;
            else s.Consecutive++;
            if (s.Consecutive < Math.Max(1, rounds) || now < s.CooldownUntil) return false;
            s.Consecutive = 0;
            s.CooldownUntil = now + WorldCooldownSeconds;
            Fired++;
            return true;
        }

        public int Consecutive(int world) => _worlds.TryGetValue(world, out var s) ? s.Consecutive : 0;

        public double LastPercent(int world) => _worlds.TryGetValue(world, out var s) ? s.LastPercent : 0.0;

        public IEnumerable<(int World, double Percent, int Observed, int Mismatched, int Consecutive)> Worlds()
        {
            foreach (var kv in _worlds)
                yield return (kv.Key, kv.Value.LastPercent, kv.Value.Observed, kv.Value.Mismatched, kv.Value.Consecutive);
        }

        public void ResetCounters() => Fired = 0;
    }
}
