namespace ONI_Together.Networking.Packets.Architecture
{
	/// <summary>
	/// Slice 2 (protocol 39): marker for discrete world events (a dig, build or deconstruction completed, an entity
	/// spawned or removed, an automation state). Sent reliably, they ride their own ordered lane (LiteNetLib channel 3,
	/// see PacketSendMode.EventLane), so neither the bulk lane nor the state traffic of channel 0 (chunk resync repairs,
	/// SyncVar batches) can hold them back. Other transports ignore the lane.
	/// </summary>
	public interface IEventLanePacket
	{
	}
}
