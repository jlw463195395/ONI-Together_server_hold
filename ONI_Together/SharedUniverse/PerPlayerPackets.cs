using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>M6, host -> clients: research mode, every player's target and the points of the techs being researched.</summary>
	public class PlayerResearchStatePacket : IPacket
	{
		public PlayerResearchSnapshot Snapshot = new PlayerResearchSnapshot();

		public void Serialize(BinaryWriter writer) => (Snapshot ?? new PlayerResearchSnapshot()).Write(writer);

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Snapshot = PlayerResearchSnapshot.Read(reader);
			}
			catch (System.Exception ex)
			{
				Snapshot = null;
				DebugConsole.LogWarning($"[PerPlayer] Dropped malformed research state: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Snapshot == null || MultiplayerSession.IsHost)
				return;
			PlayerResearchState.Instance?.ApplyHost(Snapshot);
		}
	}

	/// <summary>
	/// M6, client -> host: set (or with an empty tech clear) a research target. <see cref="ForKey"/> empty = the sender's own
	/// queue (the key bound to <see cref="SenderId"/>); anyone may set anyone's queue (ownership is not a permission).
	/// </summary>
	public class PlayerResearchRequestPacket : IPacket
	{
		public ulong SenderId;
		public string ForKey = string.Empty;
		public string TechId = string.Empty;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SenderId);
			writer.Write(ForKey ?? string.Empty);
			writer.Write(TechId ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			SenderId = reader.ReadUInt64();
			ForKey = reader.ReadString();
			TechId = reader.ReadString();
		}

		public void OnDispatched()
		{
			if (!MultiplayerSession.IsHost)
				return;
			var state = PlayerResearchState.Instance;
			if (state == null)
				return;
			string owner;
			if (ForKey == PerPlayerCommands.UnownedWord)
				owner = ResearchRouting.Unowned;
			else if (!string.IsNullOrEmpty(ForKey))
			{
				if (!PlayerResearchModel.TryOwner(ForKey, out owner))
				{
					DebugConsole.LogWarning($"[PerPlayer] Research request from {SenderId} for a malformed key ignored.");
					return;
				}
			}
			else if (!PlayerIdentityService.TryGetPlayerKey(SenderId, out owner))
			{
				DebugConsole.LogWarning($"[PerPlayer] Research request from unknown connection {SenderId} ignored.");
				return;
			}
			string result = state.SetTargetFor(owner, TechId);
			DebugConsole.Log($"[PerPlayer] Research request from {SenderId}: {PlayerResearchState.Describe(owner)} -> '{TechId}': {result}");
		}
	}

	/// <summary>
	/// M6, any peer -> others: schedule owners. The host sends the full list to a client that became ready and after it
	/// created or migrated schedules; a peer that changes one owner sends a partial list.
	/// </summary>
	public class ScheduleOwnershipPacket : IPacket
	{
		public ScheduleOwnershipSnapshot Snapshot = new ScheduleOwnershipSnapshot();

		public void Serialize(BinaryWriter writer) => (Snapshot ?? new ScheduleOwnershipSnapshot()).Write(writer);

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Snapshot = ScheduleOwnershipSnapshot.Read(reader);
			}
			catch (System.Exception ex)
			{
				Snapshot = null;
				DebugConsole.LogWarning($"[PerPlayer] Dropped malformed schedule owners: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Snapshot == null)
				return;
			PlayerScheduleState.Instance?.ApplyRemote(Snapshot);
		}
	}
}
