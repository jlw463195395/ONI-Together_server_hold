using System;
using System.Collections.Generic;
using System.Diagnostics;
using ONI_Together.DebugTools;
using ONI_Together.SharedUniverse;
using Shared.Sync;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Slice 4a: the central SimMessages write whitelist of a native-mirror client (ClientNativeMirror.Active). Prefixes on
    /// the SimMessages calls that write cells, building / chunk energy or radiation (ClientNativeMirrorPatches) ask
    /// <see cref="Allow"/>. Let through:
    /// <list type="bullet">
    /// <item>calls inside a host scope (<see cref="Enter"/>): host cell data (WorldUpdatePacket, CellChunkResync,
    /// WorldDataPacket chunks, dig completions), LiveWorldSwap (its sync-work phases and the swapped world's cells), the
    /// Slice 4b thermal writes, test probes;</item>
    /// <item>structure: SimCellOccupier spawn / destroy and the Door sim state (structural scopes: replace, displace, dig),
    /// and every ReplaceElement / ReplaceAndDisplaceElement (by message kind); SetCellProperties, ClearCellProperties,
    /// SetInsulation and SetStrength are never filtered.</item>
    /// </list>
    /// Everything else (AddRemoveSubstance, ModifyMass, ConsumeMass, EmitMass, ModifyEnergy, Dig, ...) is dropped: the host's
    /// cell stream brings the result. A dropped call that carries a completion handle has it honoured at the next native frame
    /// (Game.StepTheSim postfix, as the sim would): Game.callbackManager handles go into Game.callbackInfo (released by
    /// World.UpdateCellInfo), mass-consumed handles are released and called with 0 kg, mass-emitted ones are called with
    /// "not emitted" (their owner keeps the handle). No vanilla state machine waits forever.
    /// </summary>
    internal static class ClientSimWriteFilter
    {
        private static readonly int[] Depth = new int[MirrorWriteRules.ScopeCount];
        private static MirrorWriteScope _open;
        private static long _frame;

        internal static readonly MirrorWriteStats Stats = new MirrorWriteStats();
        internal static readonly MirrorCallbackQueue Callbacks = new MirrorCallbackQueue();
        public static long UnbalancedPops, CallbackErrors, StructuralSamples;
        private static readonly Dictionary<string, long> StructuralCallers = new Dictionary<string, long>();

        /// <summary>The scopes open now.</summary>
        public static MirrorWriteScope Open => _open;

        public readonly struct Scope : IDisposable
        {
            private readonly MirrorWriteScope _scope;
            internal Scope(MirrorWriteScope scope) { _scope = scope; }
            public void Dispose() => Pop(_scope);
        }

        /// <summary>using (ClientSimWriteFilter.Enter(MirrorWriteScope.Thermal)) { ... }: one scope bit.</summary>
        public static Scope Enter(MirrorWriteScope scope)
        {
            Push(scope);
            return new Scope(scope);
        }

        /// <summary>Harmony prefix / finalizer pairs use Push / Pop.</summary>
        public static void Push(MirrorWriteScope scope)
        {
            int i = MirrorWriteRules.ScopeIndex(scope);
            if (Depth[i]++ == 0) _open |= scope;
        }

        public static void Pop(MirrorWriteScope scope)
        {
            int i = MirrorWriteRules.ScopeIndex(scope);
            if (Depth[i] <= 0)
            {
                UnbalancedPops++;
                return;
            }
            if (--Depth[i] == 0) _open &= ~scope;
        }

        private static MirrorWriteScope Effective(int cell)
        {
            var scopes = _open;
            if (LiveWorldSwapGuard.IsSwapping)
            {
                if (LiveWorldSwapGuard.InSyncWorkScope)
                    scopes |= MirrorWriteScope.LiveSwap;
                else if (cell >= 0 && Grid.WidthInCells > 0 && LiveWorldSwapGuard.SwappingRect.ContainsCell(cell, Grid.WidthInCells))
                    scopes |= MirrorWriteScope.LiveSwap;
            }
            return scopes;
        }

        /// <summary>A SimMessages prefix: true lets the call run.</summary>
        internal static bool Allow(MirrorWriteKind kind, int cell, int callbackIdx, ushort elementIdx = ushort.MaxValue, float mass = 0f, float temperature = 0f)
        {
            if (!ClientNativeMirror.Active) return true;
            var scopes = Effective(cell);
            var verdict = MirrorWriteRules.Decide(kind, scopes);
            var callback = MirrorWriteRules.CallbackOf(kind, callbackIdx);
            Stats.Count(kind, verdict, scopes, callback != MirrorCallbackKind.None);
            if (verdict == MirrorWriteVerdict.Allow)
                return true;
            if (verdict == MirrorWriteVerdict.Structural)
            {
                // Let through by message kind: which code does it, outside the structural scopes (a review aid).
                if (StructuralSamples < 64 || (Stats.Structural[(int)kind] & 1023) == 0)
                {
                    StructuralSamples++;
                    string name = Caller();
                    StructuralCallers[name] = StructuralCallers.TryGetValue(name, out long n) ? n + 1 : 1;
                }
                return true;
            }
            if (callback != MirrorCallbackKind.None)
            {
                Callbacks.Enqueue(new MirrorPendingCallback
                {
                    Kind = callback,
                    CallbackIdx = callbackIdx,
                    Cell = cell,
                    ElementIdx = elementIdx,
                    Mass = mass,
                    Temperature = temperature,
                    Frame = _frame,
                });
            }
            if (Stats.ShouldSample(kind))
                Stats.AddCaller(MirrorWriteRules.KindName(kind) + " " + Caller());
            return false;
        }

        /// <summary>The first frame below SimMessages and the filter: who made the call.</summary>
        private static string Caller()
        {
            try
            {
                var trace = new StackTrace(2, false);
                for (int i = 0; i < trace.FrameCount && i < 12; i++)
                {
                    var method = trace.GetFrame(i)?.GetMethod();
                    var type = method?.DeclaringType;
                    if (method == null || type == null) continue;
                    // SimMessages itself, the filter and its prefixes, and Harmony's replacement of the patched SimMessages method
                    // (MonoMod: type "DynamicMethodDefinition", method "SimMessages.X_Patch1").
                    if (type == typeof(SimMessages) || type == typeof(ClientSimWriteFilter)
                        || (type.Namespace != null && type.Namespace.StartsWith("ONI_Together.Patches.World", StringComparison.Ordinal) && type.Name.Contains("Mirror"))
                        || type.Name == "DynamicMethodDefinition" || type.Name.StartsWith("DMD<", StringComparison.Ordinal)
                        || method.Name.StartsWith("DMD<", StringComparison.Ordinal) || method.Name.Contains("_Patch"))
                        continue;
                    return (type.DeclaringType != null ? type.DeclaringType.Name + "." : "") + type.Name + "." + method.Name;
                }
            }
            catch
            {
                // diagnostics only
            }
            return "?";
        }

        /// <summary>Game.StepTheSim postfix: the dropped calls' handles from before this native frame.</summary>
        internal static void OnNativeFrame()
        {
            _frame++;
            if (Callbacks.Count > 0)
                Callbacks.Drain(_frame, DeliverAction);
        }

        /// <summary>The mirror was switched off: nothing waits for the next native frame's drain.</summary>
        internal static void FlushCallbacksNow()
        {
            _frame++;
            if (Callbacks.Count > 0)
                Callbacks.Drain(long.MaxValue, DeliverAction);
        }

        private static readonly Func<MirrorPendingCallback, bool> DeliverAction = Deliver;

        private static bool Deliver(MirrorPendingCallback item)
        {
            var game = Game.Instance;
            if (game == null) return false;
            try
            {
                switch (item.Kind)
                {
                    case MirrorCallbackKind.Cell:
                    {
                        var handle = new HandleVector<Game.CallbackInfo>.Handle { index = item.CallbackIdx };
                        if (!game.callbackManager.IsVersionValid(handle) || game.IsManuallyReleasedHandle(handle))
                            return false; // its owner released it already
                        game.callbackInfo.Add(new Klei.CallbackInfo(handle));
                        return true;
                    }
                    case MirrorCallbackKind.MassConsumed:
                    {
                        var handle = new HandleVector<Game.ComplexCallbackInfo<Sim.MassConsumedCallback>>.Handle { index = item.CallbackIdx };
                        if (!game.massConsumedCallbackManager.IsVersionValid(handle)) return false;
                        var info = game.massConsumedCallbackManager.Release(handle, "nativeMirrorBlocked");
                        info.cb?.Invoke(new Sim.MassConsumedCallback
                        {
                            callbackIdx = item.CallbackIdx,
                            elemIdx = item.ElementIdx,
                            diseaseIdx = byte.MaxValue,
                            mass = 0f,
                            temperature = item.Temperature,
                        }, info.callbackData);
                        return true;
                    }
                    case MirrorCallbackKind.MassEmitted:
                    {
                        var handle = new HandleVector<Game.ComplexCallbackInfo<Sim.MassEmittedCallback>>.Handle { index = item.CallbackIdx };
                        if (!game.massEmitCallbackManager.IsVersionValid(handle)) return false;
                        var info = game.massEmitCallbackManager.GetItem(handle);
                        info.cb?.Invoke(new Sim.MassEmittedCallback
                        {
                            callbackIdx = item.CallbackIdx,
                            elemIdx = item.ElementIdx,
                            suceeded = 0,
                            diseaseIdx = byte.MaxValue,
                            mass = item.Mass,
                            temperature = item.Temperature,
                        }, info.callbackData);
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                CallbackErrors++;
                if (CallbackErrors <= 5 || CallbackErrors % 100 == 0)
                    DebugConsole.LogWarning($"[NativeMirror] blocked call's callback ({item.Kind} #{item.CallbackIdx}) failed: {ex.Message}");
            }
            return false;
        }

        internal static void ResetOnLevelLoad()
        {
            Callbacks.Clear();
            Array.Clear(Depth, 0, Depth.Length);
            _open = MirrorWriteScope.None;
        }

        internal static void ResetCounters()
        {
            Stats.Reset();
            StructuralCallers.Clear();
            StructuralSamples = 0;
            UnbalancedPops = CallbackErrors = 0;
            Callbacks.Queued = Callbacks.Delivered = Callbacks.Failed = Callbacks.MaxDepth = 0;
        }

        internal static Dictionary<string, object> Describe()
        {
            Dictionary<string, object> ByKind(long[] counts)
            {
                var d = new Dictionary<string, object>();
                for (int i = 0; i < counts.Length; i++)
                    if (counts[i] != 0) d[MirrorWriteRules.KindName((MirrorWriteKind)i)] = counts[i];
                return d;
            }
            var scopes = new Dictionary<string, object>();
            for (int i = 0; i < MirrorWriteRules.ScopeCount; i++)
                scopes[MirrorWriteRules.ScopeAt(i).ToString()] = Stats.AllowedByScope[i];
            return new Dictionary<string, object>
            {
                ["open"] = _open.ToString(),
                ["allowed"] = ByKind(Stats.Allowed),
                ["structural"] = ByKind(Stats.Structural),
                ["blocked"] = ByKind(Stats.Blocked),
                ["blockedTotal"] = Stats.TotalBlocked(),
                ["blockedWithCallback"] = ByKind(Stats.BlockedWithCallback),
                ["allowedByScope"] = scopes,
                ["callbacksQueued"] = Callbacks.Queued,
                ["callbacksDelivered"] = Callbacks.Delivered,
                ["callbacksFailed"] = Callbacks.Failed,
                ["callbacksPending"] = Callbacks.Count,
                ["callbacksMaxDepth"] = Callbacks.MaxDepth,
                ["callbackErrors"] = CallbackErrors,
                ["unbalancedPops"] = UnbalancedPops,
                ["blockedCallers"] = new Dictionary<string, long>(Stats.BlockedCallers),
                ["structuralCallers"] = new Dictionary<string, long>(StructuralCallers),
            };
        }
    }
}
