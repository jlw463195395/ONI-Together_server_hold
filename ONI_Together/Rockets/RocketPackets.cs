using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Rockets;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Rocket assembly: client -> host (Request: a side-screen call the client did not run), host -> all clients (Applied:
	/// the host ran the game's method, replay it; Refused: to the requester). See <see cref="RocketAssemblySync"/>.
	/// </summary>
	public class RocketModuleOpPacket : IPacket
	{
		public RocketModuleOp Op = new RocketModuleOp();

		public void Serialize(BinaryWriter writer) => (Op ?? new RocketModuleOp()).Write(writer);

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Op = RocketModuleOp.Read(reader);
			}
			catch (System.Exception ex)
			{
				Op = null;
				DebugConsole.LogWarning($"[Rockets] Dropped malformed module op: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Op == null || !MultiplayerSession.InActiveSession)
				return;
			RocketAssemblySync.OnPacket(Op);
		}
	}

	/// <summary>
	/// Host -> clients: Clustercraft states (NetId, name, hex, status, pad, modules, interior). <see cref="Roster"/> is the
	/// full list a client gets when it reports Ready; otherwise the crafts whose assembly changed. Clients take the host's
	/// NetIds and name and record what differs (<see cref="RocketCraftStateSync"/>).
	/// </summary>
	public class RocketCraftStatePacket : IPacket
	{
		public bool Roster;
		public List<CraftState> Crafts = new List<CraftState>();

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Roster);
			CraftState.WriteList(writer, Crafts ?? new List<CraftState>());
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Roster = reader.ReadBoolean();
				Crafts = CraftState.ReadList(reader);
			}
			catch (System.Exception ex)
			{
				Crafts = null;
				DebugConsole.LogWarning($"[Rockets] Dropped malformed craft states: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Crafts == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			RocketCraftStateSync.OnStates(this);
		}
	}

	/// <summary>
	/// Host -> clients: the host created (or destroyed) a rocket interior world. Clients create exactly this world, with the
	/// host's id and grid offset, for the habitat of the craft <see cref="CraftNetId"/> (door at <see cref="DoorCell"/>).
	/// </summary>
	public class RocketInteriorWorldPacket : IPacket
	{
		public bool Created;
		public int CraftNetId;
		public int DoorCell = -1;
		public InteriorWorldSpec Spec;
		private bool _valid = true;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Created);
			writer.Write(CraftNetId);
			writer.Write(DoorCell);
			Spec.Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Created = reader.ReadBoolean();
				CraftNetId = reader.ReadInt32();
				DoorCell = reader.ReadInt32();
				Spec = InteriorWorldSpec.Read(reader);
			}
			catch (System.Exception ex)
			{
				_valid = false;
				DebugConsole.LogWarning($"[Rockets] Dropped malformed interior world announcement: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_valid || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			RocketInteriorSync.OnAnnouncement(this);
		}
	}
}
