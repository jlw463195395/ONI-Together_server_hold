using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.ServerMode;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World
{
	public class TcpFallbackRequestPacket : IPacket, IPriorityPacket, IAllowedWithoutWorldPacket
	{
		public ulong Requester;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(Requester);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			Requester = reader.ReadUInt64();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
				return;

			ulong requester = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : Requester;
			DedicatedDiagnostics.GetPeerEndpointAndRtt(requester, out string ip, out int rttMs);
			string actor = DedicatedDiagnostics.FormatActor(requester);
			DebugConsole.LogWarning($"[TcpFallback] Client {actor} ip={ip} rttMs={rttMs} requested UDP fallback for save transfer");
			SaveFileRequestPacket.SendSaveFileViaUdp(requester);
		}
	}
}
