using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>Protocol 20, host -> clients: full per-player defaults snapshot (priorities, consumables, proximity, auto-disinfect).</summary>
	public class PlayerDefaultsStatePacket : IPacket
	{
		public PlayerDefaultsSnapshot Snapshot = new PlayerDefaultsSnapshot();

		public void Serialize(BinaryWriter writer) => (Snapshot ?? new PlayerDefaultsSnapshot()).Write(writer);

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Snapshot = PlayerDefaultsSnapshot.Read(reader);
			}
			catch (System.Exception ex)
			{
				Snapshot = null;
				DebugConsole.LogWarning($"[PerPlayer] Dropped malformed player defaults state: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Snapshot == null || MultiplayerSession.IsHost)
				return;
			PlayerDefaultsState.Instance?.ApplyHostSnapshot(Snapshot);
		}
	}

	/// <summary>Protocol 20, client -> host: request updating one player's defaults or policy.</summary>
	public class PlayerDefaultsRequestPacket : IPacket
	{
		public ulong SenderId;
		public string OwnerKey = string.Empty;
		public PlayerDefaultsAction Action;
		public string Key = string.Empty;
		public int IntValue;
		public bool BoolValue;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SenderId);
			writer.Write(OwnerKey ?? string.Empty);
			writer.Write((byte)Action);
			writer.Write(Key ?? string.Empty);
			writer.Write(IntValue);
			writer.Write(BoolValue);
		}

		public void Deserialize(BinaryReader reader)
		{
			SenderId = reader.ReadUInt64();
			OwnerKey = reader.ReadString();
			Action = (PlayerDefaultsAction)reader.ReadByte();
			Key = reader.ReadString();
			IntValue = reader.ReadInt32();
			BoolValue = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			if (WorldPinnedResourceRules.IsWorldPinnedAction(Action))
			{
				WorldPinnedResourcesSync.HandlePacket(this);
				return;
			}
			if (!MultiplayerSession.IsHost)
				return;
			PlayerDefaultsState.Instance?.HandleClientRequest(this);
		}
	}
}
