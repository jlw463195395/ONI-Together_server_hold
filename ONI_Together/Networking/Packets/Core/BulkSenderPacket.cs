using Epic.OnlineServices.P2P;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.DuplicantActions;
using Steamworks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Core
{
	internal class BulkSenderPacket : IPacket, IAllowedWithoutWorldPacket
	{
		public BulkSenderPacket() { }
		public BulkSenderPacket(int packetId, List<byte[]> innerData)
		{
			using var _ = Profiler.Scope();

			InnerPacketId = packetId;
			SerializedInnerPackets = innerData;
		}

		private const int MaxInnerPackets = 4096;
		private const int MaxInnerPacketBytes = 2 * 1024 * 1024;
		private static readonly Encoding Utf8NoBom = new UTF8Encoding(false, false);

		public int InnerPacketId;
		public List<byte[]> SerializedInnerPackets = [];

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(InnerPacketId);
			int packetCount = SerializedInnerPackets.Count;
			writer.Write(packetCount);
			for (int i = 0; i < packetCount; i++)
			{
				var serializedPacket = SerializedInnerPackets[i];
				writer.Write(serializedPacket.Length);
				writer.Write(serializedPacket);
			}
		}
		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			InnerPacketId = reader.ReadInt32();
			int packetCount = reader.ReadInt32();
			if (packetCount < 0 || packetCount > MaxInnerPackets)
			{
				SerializedInnerPackets = new List<byte[]>(0);
				return;
			}
			SerializedInnerPackets = new List<byte[]>(packetCount);
			for (int i = 0; i < packetCount; i++)
			{
				int packetDataLength = reader.ReadInt32();
				if (packetDataLength < 0 || packetDataLength > MaxInnerPacketBytes)
					return;
				var packetData = reader.ReadBytes(packetDataLength);
				SerializedInnerPackets.Add(packetData);
			}
		}
		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!PacketRegistry.HasRegisteredPacket(InnerPacketId))
			{
				DebugConsole.LogWarning("[BulkSenderPacket] unknown inner packet id found, cannot unpack: " + InnerPacketId);
				return;
			}

			using var ms = new MemoryStream(256);
			using var reader = new BinaryReader(ms, Utf8NoBom, leaveOpen: true);
			for (int i = 0; i < SerializedInnerPackets.Count; i++)
			{
				var packetData = SerializedInnerPackets[i];
				try
				{
					var innerPacket = PacketRegistry.Create(InnerPacketId);
					ms.Position = 0;
					ms.SetLength(0);
					ms.Write(packetData, 0, packetData.Length);
					ms.Position = 0;
					innerPacket.Deserialize(reader);
					// Inner packets bypass HandleIncoming, so the no-world gate is applied here too.
					if (PacketHandler.ShouldDispatchWithoutWorld(innerPacket))
					{
						string outer = NetworkIdentityRegistry.DispatchContext;
						NetworkIdentityRegistry.DispatchContext = innerPacket.GetType().Name;
						try { innerPacket.OnDispatched(); }
						finally { NetworkIdentityRegistry.DispatchContext = outer; }
					}
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[BulkSenderPacket] Failed to dispatch inner packet {InnerPacketId}: {ex.Message}");
				}
			}
		}
	}
}
