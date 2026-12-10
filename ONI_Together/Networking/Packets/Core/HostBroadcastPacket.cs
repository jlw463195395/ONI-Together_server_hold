using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using System.IO;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Core
{
	/// <summary>
	/// used by clients to broadcast a packet to all other clients via the host
	/// </summary>
	internal class HostBroadcastPacket : IPacket, IAllowedWithoutWorldPacket
	{
		private static readonly System.Text.UTF8Encoding SafeUtf8 = new System.Text.UTF8Encoding(false, false);

		public HostBroadcastPacket() { }
		public HostBroadcastPacket(IPacket innerPacket, ulong sender)
		{
			using var _ = Profiler.Scope();

			InnerPacketId = PacketRegistry.GetPacketId(innerPacket);
			using var ms = new MemoryStream();
			using var writer = new BinaryWriter(ms, SafeUtf8, true);
			innerPacket.Serialize(writer);
			writer.Flush();
			InnerPacketData = ms.ToArray();
			SenderId = sender;
		}


		int InnerPacketId;
		public ulong SenderId;
		byte[] InnerPacketData;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(InnerPacketId);
			writer.Write(SenderId);
			var data = InnerPacketData ?? System.Array.Empty<byte>();
			writer.Write(data.Length);
			writer.Write(data);
		}
		private const int MaxInnerPacketBytes = 8 * 1024 * 1024;

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			InnerPacketId = reader.ReadInt32();
			SenderId = reader.ReadUInt64();
			int dataLength = reader.ReadInt32();
			if (dataLength < 0 || dataLength > MaxInnerPacketBytes)
			{
				InnerPacketData = null;
				return;
			}
			var bytes = reader.ReadBytes(dataLength);
			InnerPacketData = bytes.Length == dataLength ? bytes : null;
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!PacketRegistry.HasRegisteredPacket(InnerPacketId))
			{
				DebugConsole.LogWarning("[HostBroadcastPacket] unknown inner packet id found, cannot rebroadcast: "+InnerPacketId);
				return;
			}
			if (InnerPacketData == null)
				return;
			var innerPacket = PacketRegistry.Create(InnerPacketId);
			try
			{
				using var ms = new MemoryStream(InnerPacketData);
				using var reader = new BinaryReader(ms, SafeUtf8);
				innerPacket.Deserialize(reader);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[HostBroadcastPacket] Failed to deserialize inner packet {InnerPacketId}: {ex.Message}");
				return;
			}
			if (!PacketHandler.CanDispatch(innerPacket))
				return;
			if (DebugConsole.VerboseEnabled)
				DebugConsole.LogVerbose("[HostBroadcastPacket] received packet of type " + innerPacket.GetType().Name + ", dispatching");
			//this packet should only be sent by clients to the host
			if (MultiplayerSession.IsHost)
			{
				// Relay to other clients BEFORE executing locally so primary packets (e.g. ScheduleDelete)
				// arrive before any secondary follow-up packets emitted by OnDispatched().
				PacketSender.SendToAllExcluding(innerPacket, [MultiplayerSession.HostUserID, SenderId]);
				string outer = NetworkIdentityRegistry.DispatchContext;
				NetworkIdentityRegistry.DispatchContext = innerPacket.GetType().Name;
				try
				{
					innerPacket.OnDispatched();
				}
				finally
				{
					NetworkIdentityRegistry.DispatchContext = outer;
				}
			}
		}

	}
}
