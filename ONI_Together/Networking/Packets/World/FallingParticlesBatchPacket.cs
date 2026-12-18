using System.Collections.Generic;
using System.IO;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// Protocol 39 (Slice 2): the falling droplets one client gets in one host frame (FallingParticleCodec), instead of
    /// one FallingObjectPacket per droplet and client. Unreliable while the per-player cell sync runs (they are visual:
    /// the host owns the cell mass); a batch that arrives far behind the newest one is dropped.
    /// </summary>
    public class FallingParticlesBatchPacket : IPacket
    {
        /// <summary>A batch more than this many host frames behind the newest applied one is stale (about 0.5 s).</summary>
        public const uint StaleFrames = 30;

        public uint HostFrame;
        public List<FallingParticle> Particles = new List<FallingParticle>();
        internal int Start, Length = -1;

        private static uint _newestFrame;
        public static long Applied, Stale, Batches;

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();
            int length = Length < 0 ? Particles.Count - Start : Length;
            FallingParticleCodec.Write(writer, HostFrame, Particles, Start, length);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();
            Particles = new List<FallingParticle>();
            HostFrame = FallingParticleCodec.Read(reader, Particles);
            Start = 0;
            Length = Particles.Count;
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();
            if (MultiplayerSession.IsHost) return;
            Batches++;
            if (HostFrame + StaleFrames < _newestFrame)
            {
                Stale++;
                return;
            }
            if (HostFrame > _newestFrame) _newestFrame = HostFrame;
            foreach (var p in Particles)
                if (FallingObjectPacket.ApplyParticle(p.Cell, p.ElementIdx, p.Mass, p.Temperature, p.DiseaseIdx, p.DiseaseCount))
                    Applied++;
        }

        public static void ResetOnLevelLoad()
        {
            _newestFrame = 0;
            FallingParticleBatcher.Reset();
        }
    }

    /// <summary>Host: collects this frame's droplets per client and sends them as batches at the end of the frame.</summary>
    internal static class FallingParticleBatcher
    {
        /// <summary>Unreliable batches stay under the transport's chunking line, like the cell packets.</summary>
        private const int MaxBatchBytes = 960;
        private static readonly Dictionary<ulong, List<FallingParticle>> PerPlayer = new Dictionary<ulong, List<FallingParticle>>();
        private static readonly List<ulong> Empty = new List<ulong>();
        public static long Queued, Packets;

        public static void Add(ulong playerId, FallingParticle particle)
        {
            if (!PerPlayer.TryGetValue(playerId, out var list))
                PerPlayer[playerId] = list = new List<FallingParticle>(16);
            list.Add(particle);
            Queued++;
        }

        /// <summary>SimEdgeBehaviour.LateUpdate on the host.</summary>
        public static void Flush()
        {
            if (PerPlayer.Count == 0) return;
            var mode = Synchronization.CellDeltaSyncer.Enabled ? PacketSendMode.Unreliable : PacketSendMode.Reliable;
            uint frame = Synchronization.SimEdge.HostFrame;
            Empty.Clear();
            foreach (var kv in PerPlayer)
            {
                var list = kv.Value;
                if (list.Count == 0) { Empty.Add(kv.Key); continue; }
                for (int start = 0; start < list.Count;)
                {
                    int take = FallingParticleCodec.TakeBatch(list.Count - start, MaxBatchBytes);
                    // Its own list: a queued send may serialize after this frame's list was cleared.
                    PacketSender.SendToPlayer(kv.Key, new FallingParticlesBatchPacket
                    {
                        HostFrame = frame,
                        Particles = list.GetRange(start, take),
                    }, mode);
                    Packets++;
                    start += take;
                }
                list.Clear();
            }
            foreach (ulong id in Empty)
                PerPlayer.Remove(id);
        }

        public static void Reset() => PerPlayer.Clear();
    }
}
