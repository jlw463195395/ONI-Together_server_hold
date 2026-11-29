using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Social;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>Host -> one client once it reported Ready: the shared universe's homes, their owners and state.</summary>
	public class SharedUniverseInfoPacket : IPacket
	{
		public UniverseInfo Info = new UniverseInfo();

		public void Serialize(BinaryWriter writer)
		{
			(Info ?? new UniverseInfo()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Info = UniverseInfo.Read(reader);
			}
			catch (System.Exception ex)
			{
				Info = null;
				DebugConsole.LogWarning($"[SharedUniverse] Dropped malformed universe info: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Info == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			HomeClaimClient.OnInfo(Info);
		}
	}

	/// <summary>
	/// Client -> host: claim a home world, with the starting duplicants the player picked or "random" (the host rolls them).
	/// <see cref="PlayerKey"/> is the sender's own key, only used to address the answer when the host does not know the
	/// connection; the host claims for the key it bound at the handshake.
	/// </summary>
	public class HomeClaimRequestPacket : IPacket
	{
		public ulong SenderId;
		public string PlayerKey = string.Empty;
		public int RequestId;
		public int WorldId = -1;
		public bool RandomCrew = true;
		public List<ImmigrantOptionEntry> Crew = new List<ImmigrantOptionEntry>();

		/// <summary>False when the crew block could not be read; the host answers InvalidCrew.</summary>
		public bool WellFormed { get; private set; } = true;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SenderId);
			writer.Write(PlayerKey ?? string.Empty);
			writer.Write(RequestId);
			writer.Write(WorldId);
			writer.Write(RandomCrew);
			int count = Crew == null ? 0 : System.Math.Min(Crew.Count, HomeClaimRules.MaxCrewOnWire);
			writer.Write(count);
			for (int i = 0; i < count; i++)
				Crew[i].Serialize(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			SenderId = reader.ReadUInt64();
			PlayerKey = reader.ReadString();
			RequestId = reader.ReadInt32();
			WorldId = reader.ReadInt32();
			RandomCrew = reader.ReadBoolean();
			Crew = new List<ImmigrantOptionEntry>();
			WellFormed = true;
			try
			{
				int count = reader.ReadInt32();
				if (count < 0 || count > HomeClaimRules.MaxCrewOnWire)
				{
					WellFormed = false;
					return;
				}
				for (int i = 0; i < count; i++)
					Crew.Add(ImmigrantOptionEntry.Deserialize(reader));
			}
			catch (System.Exception ex)
			{
				WellFormed = false;
				DebugConsole.LogWarning($"[SharedUniverse] Claim request #{RequestId} from {SenderId}: unreadable crew ({ex.Message}).");
			}
		}

		public void OnDispatched()
		{
			if (!MultiplayerSession.IsHost)
				return;
			HomeClaimService.OnRequest(this);
		}
	}

	/// <summary>Host -> all clients: the answer to one claim plus the universe afterwards. Printed duplicants arrive as
	/// TelepadEntitySpawnPacket (MinionDeliverPatch), exactly like a printing-pod delivery.</summary>
	public class HomeClaimResultPacket : IPacket
	{
		public ClaimResultData Result = new ClaimResultData();

		public void Serialize(BinaryWriter writer)
		{
			(Result ?? new ClaimResultData()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Result = ClaimResultData.Read(reader);
			}
			catch (System.Exception ex)
			{
				Result = null;
				DebugConsole.LogWarning($"[SharedUniverse] Dropped malformed claim result: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Result == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			HomeClaimClient.OnResult(Result);
		}
	}
}
