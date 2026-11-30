using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Rockets;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Host -> clients: Clustercraft flights (<see cref="CraftFlightState"/>). <see cref="Roster"/> is every craft, sent when
	/// a client reports Ready; otherwise the crafts that changed (at once) or that fly (progress every 2 s).
	/// </summary>
	public class RocketFlightStatePacket : IPacket
	{
		public bool Roster;
		public List<CraftFlightState> Crafts = new List<CraftFlightState>();

		public void Serialize(BinaryWriter writer) => CraftFlightStateList.Write(writer, Roster, Crafts ?? new List<CraftFlightState>());

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Crafts = CraftFlightStateList.Read(reader, out Roster);
			}
			catch (System.Exception ex)
			{
				Crafts = null;
				DebugConsole.LogWarning($"[Rockets] Dropped malformed flight states: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Crafts == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			RocketFlightSync.OnStates(this);
		}
	}

	/// <summary>Flight actions: client -> host Request; host -> requester Applied / Refused (<see cref="RocketFlightOps"/>).</summary>
	public class RocketFlightOpPacket : IPacket
	{
		public RocketFlightOp Op = new RocketFlightOp();

		public void Serialize(BinaryWriter writer) => (Op ?? new RocketFlightOp()).Write(writer);

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Op = RocketFlightOp.Read(reader);
			}
			catch (System.Exception ex)
			{
				Op = null;
				DebugConsole.LogWarning($"[Rockets] Dropped malformed flight op: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Op == null || !MultiplayerSession.InActiveSession)
				return;
			RocketFlightOps.OnPacket(Op);
		}
	}

	/// <summary>Host -> clients: starmap fog of war (reveal points per hex, discovered worlds); full on Ready, then changes.</summary>
	public class ClusterFogPacket : IPacket
	{
		public FogUpdate Update = new FogUpdate();

		public void Serialize(BinaryWriter writer) => (Update ?? new FogUpdate()).Write(writer);

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Update = FogUpdate.Read(reader);
			}
			catch (System.Exception ex)
			{
				Update = null;
				DebugConsole.LogWarning($"[Rockets] Dropped malformed fog update: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Update == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			SpaceStateSync.OnFog(Update);
		}
	}

	/// <summary>Host -> clients: every space POI (capacity, artifact charge) and every starmap hex inventory.</summary>
	public class SpaceStatePacket : IPacket
	{
		public SpaceStateUpdate Update = new SpaceStateUpdate();

		public void Serialize(BinaryWriter writer) => (Update ?? new SpaceStateUpdate()).Write(writer);

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Update = SpaceStateUpdate.Read(reader);
			}
			catch (System.Exception ex)
			{
				Update = null;
				DebugConsole.LogWarning($"[Rockets] Dropped malformed space state: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Update == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			SpaceStateSync.OnSpace(Update);
		}
	}
}
