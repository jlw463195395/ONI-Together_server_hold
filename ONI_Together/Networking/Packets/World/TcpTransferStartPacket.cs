using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc.World;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Transfer;
using ONI_Together.Networking.Transport.External;
using ONI_Together.Networking.Transport.Lan;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World
{
	public class TcpTransferStartPacket : IPacket, IPriorityPacket, IAllowedWithoutWorldPacket
	{
		public int TcpPort;
		public string FileName;
		public int FileSize;
		public ulong ClientId;
		public string Token;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(TcpPort);
			writer.Write(FileName);
			writer.Write(FileSize);
			writer.Write(ClientId);
			writer.Write(Token ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			TcpPort = reader.ReadInt32();
			FileName = reader.ReadString();
			FileSize = reader.ReadInt32();
			ClientId = reader.ReadUInt64();
			Token = reader.ReadString();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			string hostIp = Configuration.Instance.Client.LanSettings.Ip;
			int targetTcpPort = TcpPort;

			// Direct custom transports know the host address the client actually
			// joined with, which is more reliable than the LAN setting.
			if (NetworkConfig.TransportClient is ExternalTransportClient externalClient && externalClient.SupportsFileTransfer)
			{
				string providedHost = externalClient.GetFileTransferHost();
				if (!string.IsNullOrWhiteSpace(providedHost))
					hostIp = providedHost;
			}
			else if (NetworkConfig.TransportClient is LiteNetLibClient)
			{
				// Connect TCP (UDP port + 1) to the exact remote host/IP that won UDP connection,
				// so multi-endpoint (LAN/Tailscale/Public-IP) and NAT port-forwarding work cleanly.
				if (!string.IsNullOrWhiteSpace(LiteNetLibClient.ConnectedRemoteHost))
					hostIp = LiteNetLibClient.ConnectedRemoteHost;
				else if (LiteNetLibClient.ServerPeer?.Address != null)
				{
					var addr = LiteNetLibClient.ServerPeer.Address;
					hostIp = (addr.IsIPv4MappedToIPv6 ? addr.MapToIPv4() : addr).ToString();
				}
				else if (!string.IsNullOrWhiteSpace(MultiplayerSession.ServerIp))
				{
					var parsed = Shared.Networking.EndpointListParser.Parse(MultiplayerSession.ServerIp, MultiplayerSession.ServerPort);
					hostIp = parsed.Count > 0 ? parsed[0].Host : MultiplayerSession.ServerIp;
				}

				if (LiteNetLibClient.ConnectedUdpPort > 0 && LiteNetLibClient.ConnectedUdpPort < ushort.MaxValue)
					targetTcpPort = LiteNetLibClient.ConnectedUdpPort + 1;
			}

			DebugConsole.Log($"[TcpTransferStart] Starting TCP download from {hostIp}:{targetTcpPort} (server advertised {TcpPort}), file '{FileName}' ({FileSize} bytes), clientId={ClientId}");

			MultiplayerOverlay.ShowTransferStatus("Connecting for save download...");

			TcpFileTransferClient.Download(hostIp, targetTcpPort, ClientId, Token,
				(fileName, data) =>
				{
					DebugConsole.Log($"[TcpTransferStart] TCP download complete: '{fileName}' ({data.Length} bytes)");
					var worldSave = new WorldSave(fileName, data);
					SaveHelper.RequestWorldLoad(worldSave);
				},
				(error) =>
				{
					if (MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
						return;

					DebugConsole.LogWarning($"[TcpTransferStart] TCP download failed: {error}. Requesting UDP fallback.");
					MultiplayerOverlay.ShowTransferStatus("TCP connection failed. Downloading save via UDP...");

					var fallback = new TcpFallbackRequestPacket { Requester = ClientId };
					PacketSender.SendToHost(fallback);
				});
		}
	}
}
