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

            if (!SyncBehaviourResolver.TryResolve(NetId, BehaviourId, out var behaviour))
            {
                // Protocol 39: spawns ride the event lane (channel 3) while SyncVars stay on channel 0, so a batch can
                // arrive before its entity; it waits briefly instead of being lost.
                SyncVarHold.TryHold(this);
                return;
            }
            if (SyncVarHold.Count > 0)
                SyncVarHold.FlushFor(NetId); // older held batches of this entity first, in arrival order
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
    /// Protocol 39, client: SyncVar batches whose entity is not known yet (its spawn is still on the event lane) wait up
    /// to <see cref="HoldSeconds"/> and are applied once it exists, in arrival order and before any newer batch of the
    /// same entity. A batch for a known entity whose behaviour is missing is not held (no lane race; it would never
    /// resolve). Bounded: at most <see cref="MaxHeld"/> batches.
    /// </summary>
    internal static class SyncVarHold
    {
        public const int MaxHeld = 512;
        public const double HoldSeconds = 2.0;
        private static readonly List<(SyncVarBatchPacket Packet, double Since)> Held = new List<(SyncVarBatchPacket, double)>();
        public static long HeldTotal, AppliedLate, Expired, Overflow;

        public static int Count => Held.Count;

        public static void TryHold(SyncVarBatchPacket packet)
        {
            if (NetworkIdentityRegistry.TryGetQuiet(packet.NetId, out _))
                return;
            if (Held.Count >= MaxHeld)
            {
                Overflow++;
                return;
            }
            Held.Add((packet, Shared.Time.MonotonicClock.Seconds));
            HeldTotal++;
        }

        public static void FlushFor(int netId)
        {
            for (int i = 0; i < Held.Count;)
            {
                var p = Held[i].Packet;
                if (p.NetId != netId) { i++; continue; }
                Held.RemoveAt(i);
                if (SyncBehaviourResolver.TryResolve(p.NetId, p.BehaviourId, out var behaviour))
                {
                    p.Apply(behaviour);
                    AppliedLate++;
                }
            }
        }

        /// <summary>Client, every frame before new packets: applies what can be applied, drops what waited too long.</summary>
        public static void Tick()
        {
            if (Held.Count == 0) return;
            double now = Shared.Time.MonotonicClock.Seconds;
            for (int i = 0; i < Held.Count;)
            {
                var (p, since) = Held[i];
                if (SyncBehaviourResolver.TryResolve(p.NetId, p.BehaviourId, out var behaviour))
                {
                    Held.RemoveAt(i);
                    p.Apply(behaviour);
                    AppliedLate++;
                    continue;
                }
                if (now - since > HoldSeconds)
                {
                    Held.RemoveAt(i);
                    Expired++;
                    continue;
                }
                i++;
            }
        }

        public static void Reset() => Held.Clear();

        public static Dictionary<string, object> Describe() => new Dictionary<string, object>
        {
            ["held"] = Held.Count,
            ["heldTotal"] = HeldTotal,
            ["appliedLate"] = AppliedLate,
            ["expired"] = Expired,
            ["overflow"] = Overflow,
        };
    }
}