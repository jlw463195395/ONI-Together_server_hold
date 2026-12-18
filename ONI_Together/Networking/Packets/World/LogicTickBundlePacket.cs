using System.Collections.Generic;
using System.IO;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// Slice 3c (protocol 39, 2026-12-18): host -> one client, once per host frame that had logic changes: every host logic
    /// tick of that frame (LogicCircuitManager.PropagateSignals) with the senders whose output changed in it, each tick
    /// tagged with its host tick number (LogicTickBundleCodec). A keyframe is the host's whole sender table, sent when the
    /// client becomes ready (or bundle mode is switched on). Reliable and ordered on the event lane (ch3): the client
    /// replays the ticks in order (LogicTickBundleSync.OnBundle). The host encodes the body once per frame
    /// (<see cref="Encode"/>), so a queued send never sees a later frame's lists.
    /// </summary>
    public class LogicTickBundlePacket : IPacket, IEventLanePacket
    {
        /// <summary>Host: the encoded body.</summary>
        internal byte[] Body;

        public bool Keyframe;
        public List<LogicTickSpan> Ticks = new List<LogicTickSpan>();
        public List<LogicTickEntry> Entries = new List<LogicTickEntry>();

        internal static LogicTickBundlePacket Encode(bool keyframe, IReadOnlyList<LogicTickSpan> ticks, IReadOnlyList<LogicTickEntry> entries)
        {
            using var ms = new MemoryStream(16 + entries.Count * 3);
            using (var w = new BinaryWriter(ms))
                LogicTickBundleCodec.Write(w, keyframe, ticks, entries);
            return new LogicTickBundlePacket { Keyframe = keyframe, Body = ms.ToArray() };
        }

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();
            if (Body != null)
                writer.Write(Body);
            else
                LogicTickBundleCodec.Write(writer, Keyframe, Ticks, Entries);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();
            Ticks = new List<LogicTickSpan>();
            Entries = new List<LogicTickEntry>();
            Keyframe = LogicTickBundleCodec.Read(reader, Ticks, Entries);
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();
            if (MultiplayerSession.IsHost) return;
            Synchronization.LogicTickBundleSync.OnBundle(this);
        }
    }
}
