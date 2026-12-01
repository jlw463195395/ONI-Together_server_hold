using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Core
{
	/// <summary>
	/// Sent by the host right before it reloads an earlier Quick SL checkpoint save.
	/// Clients stay on the loading overlay and auto-reconnect once the host comes back up,
	/// downloading and loading the rolled-back checkpoint instead of dropping to the main menu.
	/// </summary>
	public class HostReloadingPacket : IPacket, IPriorityPacket, IAllowedWithoutWorldPacket
	{
		public string Message = string.Empty;

		public HostReloadingPacket() { }

		public HostReloadingPacket(string message)
		{
			Message = message ?? string.Empty;
		}

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Message ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			Message = reader.ReadString();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			DebugConsole.Log($"[QuickSL] Received HostReloadingPacket: {Message}");
			GameClient.BeginHostReloadWait(Message);
		}
	}
}
