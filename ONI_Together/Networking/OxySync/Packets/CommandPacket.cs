using System.IO;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.OxySync;
using Shared.Profiling;

namespace ONI_Together.Networking.OxySync.Packets
{
    public class CommandPacket : IPacket
    {
        private const int MaxArgsBytes = 4 * 1024 * 1024;

        public int NetId;
        public int BehaviourId;
        public int MethodHash;
        public byte[] Args;

        public CommandPacket()
        {
            Args = System.Array.Empty<byte>();
        }

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write(BehaviourId);
            writer.Write(MethodHash);
            var args = Args ?? System.Array.Empty<byte>();
            writer.Write(args.Length);
            writer.Write(args);
        }

        public void Deserialize(BinaryReader reader)
        {
            NetId = reader.ReadInt32();
            BehaviourId = reader.ReadInt32();
            MethodHash = reader.ReadInt32();
            int len = reader.ReadInt32();
            if (len < 0 || len > MaxArgsBytes)
                throw new InvalidDataException($"[CommandPacket] Invalid args length: {len}");
            Args = reader.ReadBytes(len);
            if (Args.Length != len)
                throw new EndOfStreamException($"[CommandPacket] Truncated args: expected {len}, got {Args.Length}");
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (!MultiplayerSession.IsHost) return;

            if (!SyncBehaviourResolver.TryResolve(NetId, BehaviourId, out var behaviour))
            {
                Shared.Sync.EntitySyncCounters.CommandsUnresolved++;
                Shared.Sync.EntitySyncCounters.RecordTarget(Shared.Sync.EntitySyncCounters.CommandTargets, NetId, "(unresolved)");
                return;
            }

            // netstats "commandTargets": which object each NetId's commands reached (play-test lead: unanswered requests).
            Shared.Sync.EntitySyncCounters.RecordTarget(Shared.Sync.EntitySyncCounters.CommandTargets, NetId,
                $"{behaviour.UnderlyingType?.Name} on {(behaviour.GameObject != null ? behaviour.GameObject.name : "?")}");
            behaviour.InvokeCommand(MethodHash, Args);
        }
    }
}