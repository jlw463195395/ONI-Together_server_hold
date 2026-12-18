using System.Collections.Generic;
using System.IO;
using ONI_Together.Misc;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.OxySync;
using Shared.Profiling;

namespace ONI_Together.Networking.OxySync.Packets
{
    public class SyncVarBatchPacket : IPacket
    {
        private const int MaxSyncVarsPerBatch = 1024;

        public int NetId;
        public int BehaviourId;
        public int Count;
        public int[] FieldHashes;
        public Variant[] Values;
        public long Timestamp;

        public SyncVarBatchPacket()
        {
            FieldHashes = System.Array.Empty<int>();
            Values = System.Array.Empty<Variant>();
        }

        public SyncVarBatchPacket(int netId, int behaviourId, List<(int Hash, Variant Value)> updates)
        {
            NetId = netId;
            BehaviourId = behaviourId;
            Count = updates.Count;
            FieldHashes = new int[updates.Count];
            Values = new Variant[updates.Count];
            for (int i = 0; i < updates.Count; i++)
            {
                FieldHashes[i] = updates[i].Hash;
                Values[i] = updates[i].Value;
            }
        }

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write(BehaviourId);
            writer.Write(Timestamp);
            writer.Write(Count);
            for (int i = 0; i < Count; i++)
            {
                writer.Write(FieldHashes[i]);
                Values[i].Write(writer);
            }
        }

        public void Deserialize(BinaryReader reader)
        {
            NetId = reader.ReadInt32();
            BehaviourId = reader.ReadInt32();
            Timestamp = reader.ReadInt64();
            Count = reader.ReadInt32();
            if (Count < 0 || Count > MaxSyncVarsPerBatch)
                throw new InvalidDataException($"[SyncVarBatchPacket] Invalid SyncVar count: {Count}");
            FieldHashes = new int[Count];
            Values = new Variant[Count];
            for (int i = 0; i < Count; i++)
            {
                FieldHashes[i] = reader.ReadInt32();
                Values[i] = Variant.Read(reader);
            }
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsHost) return;

            // Protocol 39: spawns ride the event lane (channel 3) while SyncVars stay on channel 0, so a batch can arrive
            // before its entity; it waits briefly instead of being lost.
            if (!SyncVarHold.ResolveOrHold(this, NetId, BehaviourId, out var behaviour))
                return;
            Apply(behaviour);
        }

        internal void Apply(ISyncBehaviour behaviour)
        {
            behaviour.RefreshSyncVars();
            int fieldCount = behaviour.SyncVarCount;
            for (int i = 0; i < Count; i++)
            {
                int hash = FieldHashes[i];
                var val = Values[i];

                for (int j = 0; j < fieldCount; j++)
                {
                    var field = behaviour.GetSyncVar(j);
                    if (field.Hash == hash)
                    {
                        var obj = VariantHelper.VariantToObject(val, field.FieldType);
                        behaviour.ApplySyncVar(hash, obj, Timestamp);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>
    /// Protocol 39, client: SyncVar packets (<see cref="SyncVarBatchPacket"/> and single-field <see cref="SyncVarPacket"/>)
    /// whose entity is not registered yet (its spawn is still on the event lane) wait up to <see cref="HoldSeconds"/> and are
    /// applied once it exists, in arrival order and before any newer packet of the same entity
    /// (<see cref="Shared.OxySync.SyncVarHoldQueue{T}"/>). Both the dispatch and the per-frame retry ask the registry quietly
    /// first, so an entity on the way is not a lookup failure ([Registry] Lookup failed, the failure counter). A packet for a
    /// known entity whose behaviour is missing is not held (no lane race; it would never resolve). Bounded: at most
    /// <see cref="MaxHeld"/> packets.
    /// </summary>
    internal static class SyncVarHold
    {
        public const int MaxHeld = 512;
        public const double HoldSeconds = 2.0;
        private static readonly Shared.OxySync.SyncVarHoldQueue<IPacket> Held = new Shared.OxySync.SyncVarHoldQueue<IPacket>(MaxHeld, HoldSeconds);
        private static readonly System.Func<int, bool> IsKnown = netId => NetworkIdentityRegistry.TryGetQuiet(netId, out _);
        private static readonly System.Func<IPacket, bool> TryApply = TryApplyHeld;

        public static int Count => Held.Count;

        /// <summary>
        /// Dispatch of a SyncVar packet: resolves its behaviour without counting a lookup failure when the entity is not
        /// registered yet. True = <paramref name="behaviour"/> is ready (held packets of the entity were applied first);
        /// false = the packet is held (unknown entity) or dropped (known entity without that behaviour).
        /// </summary>
        public static bool ResolveOrHold(IPacket packet, int netId, int behaviourId, out ISyncBehaviour behaviour)
        {
            if (!NetworkIdentityRegistry.TryGetQuiet(netId, out _)
                && !OxySyncManager.TryGetSyncBehaviour(netId, behaviourId, out _))
            {
                behaviour = null;
                Held.TryHold(packet, netId, entityKnown: false, Shared.Time.MonotonicClock.Seconds);
                return false;
            }
            if (!SyncBehaviourResolver.TryResolve(netId, behaviourId, out behaviour))
                return false;
            if (Held.Count > 0)
                Held.FlushFor(netId, TryApply); // older held packets of this entity first, in arrival order
            return true;
        }

        private static bool TryApplyHeld(IPacket packet)
        {
            switch (packet)
            {
                case SyncVarBatchPacket batch when SyncBehaviourResolver.TryResolve(batch.NetId, batch.BehaviourId, out var b1):
                    batch.Apply(b1);
                    return true;
                case SyncVarPacket single when SyncBehaviourResolver.TryResolve(single.NetId, single.BehaviourId, out var b2):
                    single.Apply(b2);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Client, every frame before new packets: applies what can be applied, drops what waited too long.</summary>
        public static void Tick()
        {
            if (Held.Count == 0) return;
            Held.Tick(Shared.Time.MonotonicClock.Seconds, IsKnown, TryApply);
        }

        public static void Reset() => Held.Clear();

        public static Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["held"] = Held.Count,
            ["heldTotal"] = Held.HeldTotal,
            ["appliedLate"] = Held.AppliedLate,
            ["expired"] = Held.Expired,
            ["overflow"] = Held.Overflow,
            ["quietWaits"] = Held.QuietWaits,
        };
    }
}