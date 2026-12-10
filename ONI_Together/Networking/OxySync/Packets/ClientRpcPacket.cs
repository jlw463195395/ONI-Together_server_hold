using System.IO;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.OxySync;
using Shared.Profiling;

namespace ONI_Together.Networking.OxySync.Packets
{
    public class ClientRpcPacket : IPacket
    {
        private const int MaxArgsBytes = 4 * 1024 * 1024;

        public int NetId;
        public int BehaviourId;
        public int MethodHash;
        public byte[] Args;
        public ulong TargetPlayerId;

        public ClientRpcPacket()
        {
            Args = System.Array.Empty<byte>();
            TargetPlayerId = ulong.MaxValue;
        }

        public void Serialize(BinaryWriter writer)
        {
            writer.Write(NetId);
            writer.Write(BehaviourId);
            writer.Write(MethodHash);
            var args = Args ?? System.Array.Empty<byte>();
            writer.Write(args.Length);
            writer.Write(args);
            writer.Write(TargetPlayerId);
        }

        public void Deserialize(BinaryReader reader)
        {
            NetId = reader.ReadInt32();
            BehaviourId = reader.ReadInt32();
            MethodHash = reader.ReadInt32();
            int len = reader.ReadInt32();
            if (len < 0 || len > MaxArgsBytes)
                throw new InvalidDataException($"[ClientRpcPacket] Invalid args length: {len}");
            Args = reader.ReadBytes(len);
            if (Args.Length != len)
                throw new EndOfStreamException($"[ClientRpcPacket] Truncated args: expected {len}, got {Args.Length}");
            TargetPlayerId = reader.ReadUInt64();
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsHost) return;

            if (TargetPlayerId != ulong.MaxValue && TargetPlayerId != MultiplayerSession.LocalUserID)
                return;

            if (!SyncBehaviourResolver.TryResolve(NetId, BehaviourId, out var behaviour))
                return;

            // A target id marks a [TargetRpc] (NetworkBehaviour.CallTargetRpc), registered apart from the [ClientRpc]s.
            // Looking it up among the ClientRpcs found nothing, so no TargetRpc ever ran on a client: position resync
            // replies (TargetRpcReceiveFullState) and the chat history were dropped, and a stale entity was re-requested
            // every 0.5 s forever (play test 1: ~7 CommandPacket/s up, ~8 ClientRpcPacket/s down).
            if (TargetPlayerId != ulong.MaxValue)
                behaviour.InvokeTargetRpc(MethodHash, Args);
            else
                behaviour.InvokeClientRpc(MethodHash, Args);
        }
    }
}
