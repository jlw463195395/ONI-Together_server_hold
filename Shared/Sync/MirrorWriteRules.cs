#nullable enable
using System;
using System.Collections.Generic;

namespace Shared.Sync
{
    /// <summary>
    /// Slice 4a (protocol 39): who is writing into a native-mirror client's sim. ClientSimWriteFilter opens these around the
    /// writes it authorises; several may be open at once.
    /// </summary>
    [Flags]
    public enum MirrorWriteScope : byte
    {
        None = 0,
        /// <summary>Host cell data: WorldUpdatePacket (cell stream, CellChunkResync), WorldDataPacket chunks, dig completions, builds.</summary>
        HostCells = 1,
        /// <summary>LiveWorldSwap: its sync-work phases, and the swapped world's cells while the swap runs.</summary>
        LiveSwap = 2,
        /// <summary>Vanilla structure: SimCellOccupier spawn / destroy, Door sim state, the client's door cell cleanup.</summary>
        Structural = 4,
        /// <summary>Slice 4b: the host's building / item temperatures and radiation field.</summary>
        Thermal = 8,
        /// <summary>TestHarness and probes (drift injection, SimNativeProbe).</summary>
        Test = 16,
    }

    /// <summary>The SimMessages calls the filter sees (SimMessages.ModifyCell is told apart by its replace type).</summary>
    public enum MirrorWriteKind : byte
    {
        /// <summary>ModifyCell, ReplaceType.None: AddRemoveSubstance, ModifyMass, BottleEmptier (adds to what is there).</summary>
        CellAdd = 0,
        /// <summary>ModifyCell, ReplaceType.Replace: ReplaceElement (tiles leaving, rocket pads, templates) and the mod's cell writes.</summary>
        CellReplace = 1,
        /// <summary>ModifyCell, ReplaceType.ReplaceAndDisplace: ReplaceAndDisplaceElement (tiles and doors closing).</summary>
        CellReplaceDisplace = 2,
        Dig = 3,
        ConsumeMass = 4,
        EmitMass = 5,
        /// <summary>ModifyEnergy: heaters, exhaust heat of buildings, rocket engines.</summary>
        Energy = 6,
        /// <summary>ModifyDiseaseOnCell.</summary>
        Disease = 7,
        /// <summary>ModifyRadiationOnCell: RadiationGridEmitter.</summary>
        Radiation = 8,
        /// <summary>ModifyBuildingEnergy: produced and pending building heat.</summary>
        BuildingEnergy = 9,
        /// <summary>ModifyElementChunkEnergy: critter body heat.</summary>
        ChunkEnergy = 10,
    }

    public enum MirrorWriteVerdict : byte
    {
        /// <summary>An open scope authorises it.</summary>
        Allow = 0,
        /// <summary>No scope, but a structural message (ReplaceElement / ReplaceAndDisplaceElement): let through.</summary>
        Structural = 1,
        Block = 2,
    }

    /// <summary>How a blocked call's completion handle is honoured: vanilla code waits on these (doors, tiles, consumers).</summary>
    public enum MirrorCallbackKind : byte
    {
        None = 0,
        /// <summary>Game.callbackManager handle (ModifyCell, Dig): goes into Game.callbackInfo, released by World.UpdateCellInfo.</summary>
        Cell = 1,
        /// <summary>Game.massConsumedCallbackManager: released and called with 0 kg consumed.</summary>
        MassConsumed = 2,
        /// <summary>Game.massEmitCallbackManager: called with "not emitted" (the handle stays its owner's).</summary>
        MassEmitted = 3,
    }

    public static class MirrorWriteRules
    {
        public const int KindCount = 11;
        public const int ScopeCount = 5;

        private const uint AllKinds = (1u << KindCount) - 1;

        /// <summary>The kinds each scope authorises, by scope bit (HostCells, LiveSwap, Structural, Thermal, Test).</summary>
        private static readonly uint[] ScopeKinds =
        {
            AllKinds,
            AllKinds,
            Bit(MirrorWriteKind.CellReplace) | Bit(MirrorWriteKind.CellReplaceDisplace) | Bit(MirrorWriteKind.Dig),
            Bit(MirrorWriteKind.Radiation) | Bit(MirrorWriteKind.BuildingEnergy) | Bit(MirrorWriteKind.ChunkEnergy),
            AllKinds,
        };

        private static uint Bit(MirrorWriteKind kind) => 1u << (int)kind;

        public static int ScopeIndex(MirrorWriteScope scope)
        {
            switch (scope)
            {
                case MirrorWriteScope.HostCells: return 0;
                case MirrorWriteScope.LiveSwap: return 1;
                case MirrorWriteScope.Structural: return 2;
                case MirrorWriteScope.Thermal: return 3;
                case MirrorWriteScope.Test: return 4;
                default: throw new ArgumentOutOfRangeException(nameof(scope), scope, "one scope bit");
            }
        }

        public static MirrorWriteScope ScopeAt(int index) => (MirrorWriteScope)(1 << index);

        /// <summary>Whether a scope authorises a kind (a structural scope does not authorise mass or energy).</summary>
        public static bool Authorises(MirrorWriteScope scopes, MirrorWriteKind kind)
        {
            uint bit = Bit(kind);
            for (int i = 0; i < ScopeCount; i++)
                if (((int)scopes & (1 << i)) != 0 && (ScopeKinds[i] & bit) != 0)
                    return true;
            return false;
        }

        public static MirrorWriteVerdict Decide(MirrorWriteKind kind, MirrorWriteScope scopes)
        {
            if (scopes != MirrorWriteScope.None && Authorises(scopes, kind))
                return MirrorWriteVerdict.Allow;
            if (kind == MirrorWriteKind.CellReplace || kind == MirrorWriteKind.CellReplaceDisplace)
                return MirrorWriteVerdict.Structural;
            return MirrorWriteVerdict.Block;
        }

        public static MirrorCallbackKind CallbackOf(MirrorWriteKind kind, int callbackIdx)
        {
            if (callbackIdx < 0) return MirrorCallbackKind.None;
            switch (kind)
            {
                case MirrorWriteKind.CellAdd:
                case MirrorWriteKind.CellReplace:
                case MirrorWriteKind.CellReplaceDisplace:
                case MirrorWriteKind.Dig:
                    return MirrorCallbackKind.Cell;
                case MirrorWriteKind.ConsumeMass:
                    return MirrorCallbackKind.MassConsumed;
                case MirrorWriteKind.EmitMass:
                    return MirrorCallbackKind.MassEmitted;
                default:
                    return MirrorCallbackKind.None;
            }
        }

        /// <summary>SimMessages.ReplaceType (0 None, 1 Replace, 2 ReplaceAndDisplace) to the kind.</summary>
        public static MirrorWriteKind CellKind(int replaceType) =>
            replaceType == 1 ? MirrorWriteKind.CellReplace : replaceType == 2 ? MirrorWriteKind.CellReplaceDisplace : MirrorWriteKind.CellAdd;

        public static string KindName(MirrorWriteKind kind)
        {
            switch (kind)
            {
                case MirrorWriteKind.CellAdd: return "cellAdd";
                case MirrorWriteKind.CellReplace: return "cellReplace";
                case MirrorWriteKind.CellReplaceDisplace: return "cellReplaceDisplace";
                case MirrorWriteKind.Dig: return "dig";
                case MirrorWriteKind.ConsumeMass: return "consumeMass";
                case MirrorWriteKind.EmitMass: return "emitMass";
                case MirrorWriteKind.Energy: return "energy";
                case MirrorWriteKind.Disease: return "disease";
                case MirrorWriteKind.Radiation: return "radiation";
                case MirrorWriteKind.BuildingEnergy: return "buildingEnergy";
                case MirrorWriteKind.ChunkEnergy: return "chunkEnergy";
                default: return "kind" + (int)kind;
            }
        }
    }

    /// <summary>A blocked call's completion handle, honoured at the next native frame (as the sim would have).</summary>
    public struct MirrorPendingCallback
    {
        public MirrorCallbackKind Kind;
        public int CallbackIdx;
        public int Cell;
        public ushort ElementIdx;
        public float Mass;
        public float Temperature;
        /// <summary>The filter's frame counter when it was blocked.</summary>
        public long Frame;
    }

    /// <summary>
    /// Slice 4a: the completion handles of blocked calls. Drained once per native frame (Game.StepTheSim postfix), each one
    /// exactly once; a handle blocked while the queue drains (a callback that writes again) waits for the next frame.
    /// </summary>
    public sealed class MirrorCallbackQueue
    {
        private readonly Queue<MirrorPendingCallback> _queue = new Queue<MirrorPendingCallback>();

        public int Count => _queue.Count;
        public long Queued, Delivered, Failed, MaxDepth;

        public void Enqueue(in MirrorPendingCallback item)
        {
            _queue.Enqueue(item);
            Queued++;
            if (_queue.Count > MaxDepth) MaxDepth = _queue.Count;
        }

        /// <summary>Delivers what was queued before frame <paramref name="frame"/>; returns how many.</summary>
        public int Drain(long frame, Func<MirrorPendingCallback, bool> deliver)
        {
            int n = 0;
            int budget = _queue.Count; // the ones queued by a delivery stay for the next frame
            while (budget-- > 0 && _queue.Count > 0 && _queue.Peek().Frame < frame)
            {
                var item = _queue.Dequeue();
                n++;
                if (deliver(item)) Delivered++;
                else Failed++;
            }
            return n;
        }

        public void Clear() => _queue.Clear();
    }

    /// <summary>Slice 4a: the filter's counters by kind (allowed in a scope, let through as structure, blocked).</summary>
    public sealed class MirrorWriteStats
    {
        public readonly long[] Allowed = new long[MirrorWriteRules.KindCount];
        public readonly long[] Structural = new long[MirrorWriteRules.KindCount];
        public readonly long[] Blocked = new long[MirrorWriteRules.KindCount];
        public readonly long[] BlockedWithCallback = new long[MirrorWriteRules.KindCount];
        public readonly long[] AllowedByScope = new long[MirrorWriteRules.ScopeCount];

        /// <summary>Sampled callers of blocked calls ("Type.Method" -> count), at most <see cref="MaxCallers"/> names.</summary>
        public readonly Dictionary<string, long> BlockedCallers = new Dictionary<string, long>();
        public const int MaxCallers = 48;

        public void Count(MirrorWriteKind kind, MirrorWriteVerdict verdict, MirrorWriteScope scopes, bool callback)
        {
            int k = (int)kind;
            switch (verdict)
            {
                case MirrorWriteVerdict.Allow:
                    Allowed[k]++;
                    for (int i = 0; i < MirrorWriteRules.ScopeCount; i++)
                        if (((int)scopes & (1 << i)) != 0) AllowedByScope[i]++;
                    break;
                case MirrorWriteVerdict.Structural:
                    Structural[k]++;
                    break;
                default:
                    Blocked[k]++;
                    if (callback) BlockedWithCallback[k]++;
                    break;
            }
        }

        /// <summary>Whether the n-th blocked call of a kind gets its caller sampled (the first 64, then every 1024th).</summary>
        public bool ShouldSample(MirrorWriteKind kind)
        {
            long n = Blocked[(int)kind];
            return n <= 64 || (n & 1023) == 0;
        }

        public void AddCaller(string name)
        {
            if (BlockedCallers.TryGetValue(name, out long n)) BlockedCallers[name] = n + 1;
            else if (BlockedCallers.Count < MaxCallers) BlockedCallers[name] = 1;
            else BlockedCallers["(other)"] = BlockedCallers.TryGetValue("(other)", out long o) ? o + 1 : 1;
        }

        public long TotalBlocked()
        {
            long n = 0;
            for (int i = 0; i < Blocked.Length; i++) n += Blocked[i];
            return n;
        }

        public void Reset()
        {
            Array.Clear(Allowed, 0, Allowed.Length);
            Array.Clear(Structural, 0, Structural.Length);
            Array.Clear(Blocked, 0, Blocked.Length);
            Array.Clear(BlockedWithCallback, 0, BlockedWithCallback.Length);
            Array.Clear(AllowedByScope, 0, AllowedByScope.Length);
            BlockedCallers.Clear();
        }
    }
}
