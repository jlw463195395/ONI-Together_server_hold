using LiteNetLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Overlay;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using System;

namespace ONI_Together.Networking.Transport.Lan
{
    public class LiteNetLibPacketSender : TransportPacketSender
    {
        public override bool SendPacket(object conn, IPacket packet, PacketSendMode sendType = PacketSendMode.ReliableImmediate)
        {
            if (conn is not NetPeer peer || peer.ConnectionState != ConnectionState.Connected)
                return false;

            return SendSerializedPacket(conn, packet, PacketSender.SerializePacketForSending(packet), sendType);
        }

        public override bool SendSerializedPacket(object conn, IPacket packet, byte[] bytes, PacketSendMode sendType = PacketSendMode.ReliableImmediate)
        {
            using var _ = Profiler.Scope();

            if (conn is not NetPeer peer)
                return false;

            if (peer.ConnectionState != ConnectionState.Connected)
                return false;

            // A large priority packet (a save chunk) is split into ChunkedPackets below, which
            // do not carry the marker interface; the flag on the send mode does.
            if (packet is IPriorityPacket)
                sendType |= PacketSendMode.Priority;
            // Protocol 39: world events keep their lane through chunking too (the chunks carry no marker).
            if (packet is IEventLanePacket)
                sendType |= PacketSendMode.EventLane;

            return SendChunkedIfNeeded(peer, bytes, packet, sendType, SendRaw);
        }

        public override bool SendRawBytes(object conn, byte[] bytes, PacketSendMode sendType = PacketSendMode.Reliable)
        {
            if (conn is not NetPeer peer || peer.ConnectionState != ConnectionState.Connected)
                return false;

            return SendRawChunkedIfNeeded(peer, bytes, sendType, SendRawPayload);
        }

        private bool SendRawPayload(object conn, byte[] bytes, PacketSendMode sendType)
        {
            if (conn is not NetPeer peer || peer.ConnectionState != ConnectionState.Connected)
                return false;

            DeliveryMethod deliveryMethod = (sendType & PacketSendMode.Reliable) != 0 && (sendType & PacketSendMode.NoDelay) == 0
                ? DeliveryMethod.ReliableOrdered
                : DeliveryMethod.Unreliable;
            byte channel = ResolveChannel(sendType, null);
            try
            {
                peer.Send(bytes, channel, deliveryMethod);
                return true;
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[LiteNetLibPacketSender] Failed to send raw replay bytes ({bytes.Length} bytes): " + ex.Message);
                return false;
            }
        }

        private bool SendRaw(object conn, byte[] bytes, IPacket packet, PacketSendMode sendType)
        {
            if (conn is not NetPeer peer)
                return false;

            if (peer.ConnectionState != ConnectionState.Connected)
                return false;

            DeliveryMethod deliveryMethod = ConvertSendType(sendType, packet);
            byte channel = ResolveChannel(sendType, packet);

            try
            {
                peer.Send(bytes, channel, deliveryMethod);

                PacketTracker.TrackSent(new PacketTracker.PacketTrackData
                {
                    packet = packet,
                    size = bytes.Length
                });

                NetIdActivityTracker.RecordOutgoing(packet, bytes.Length);

                return true;
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[LiteNetLibPacketSender] Failed to send packet {packet.GetType().Name} ({bytes.Length} bytes): " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// LiteNetLib orders reliable packets per channel, so a second channel is a lane the
        /// world stream cannot block. Both server and client open four (ChannelsCount = 4): 0 world state, 1 control,
        /// 2 bulk transfer, 3 world events (protocol 39).
        /// Unreliable sends ignore the channel number; they never queue behind reliable
        /// traffic anyway.
        /// </summary>
        private const byte DefaultChannel = 0;
        private const byte PriorityChannel = 1;
        private const byte BulkTransferChannel = 2;
        private const byte EventChannel = 3;

        private static byte ResolveChannel(PacketSendMode sendType, IPacket packet)
        {
            if ((sendType & PacketSendMode.BulkTransfer) != 0)
                return BulkTransferChannel;
            if (IsPriority(sendType, packet))
                return PriorityChannel;
            if ((sendType & PacketSendMode.EventLane) != 0 || packet is IEventLanePacket)
                return EventChannel;
            return DefaultChannel;
        }

        private static bool IsPriority(PacketSendMode sendType, IPacket packet)
        {
            return (sendType & PacketSendMode.Priority) != 0 || packet is IPriorityPacket;
        }

        private static DeliveryMethod ConvertSendType(PacketSendMode sendType, IPacket packet)
        {
            if (packet is ILatencySensitivePacket || (sendType & PacketSendMode.NoDelay) != 0)
                return DeliveryMethod.Unreliable;

            if ((sendType & PacketSendMode.Reliable) != 0)
                return DeliveryMethod.ReliableOrdered;

            return DeliveryMethod.Unreliable;
        }
    }
}
