using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using System.IO;
using Shared.Profiling;
using static ColonyDiagnostic;

namespace ONI_Together.Networking.Packets.Events
{
	/// <summary>
	/// Host -> clients: the latest result of one colony diagnostic of one world (ColonyDiagnostic_Patches).
	/// Wire format (protocol 10): world id (int32), diagnostic id (string, ColonyDiagnostic.id, e.g.
	/// "IdleDiagnostic" or "ChoreGroupDiagnostic_Dig"), opinion (int32), message (string).
	/// Protocol 9 sent no world and keyed by class name, so every world's result overwrote the others on clients.
	/// </summary>
	internal class DiagnosticPacket : IPacket
	{
		public int WorldId;
		public string DiagnosticId;
		public DiagnosticResult.Opinion DiagnosticOpinion;
		public string DiagnosticMsg;

		public DiagnosticPacket(int worldId, string diagnosticId, DiagnosticResult diagnosticResult)
		{
			using var _ = Profiler.Scope();

			WorldId = worldId;
			DiagnosticId = diagnosticId ?? string.Empty;
			DiagnosticOpinion = diagnosticResult.opinion;
			DiagnosticMsg = diagnosticResult.Message ?? string.Empty;
		}

		public DiagnosticPacket() { }

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			WorldId = reader.ReadInt32();
			DiagnosticId = reader.ReadString();
			DiagnosticOpinion = (DiagnosticResult.Opinion)reader.ReadInt32();
			DiagnosticMsg = reader.ReadString();
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(WorldId);
			writer.Write(DiagnosticId ?? string.Empty);
			writer.Write((int)DiagnosticOpinion);
			writer.Write(DiagnosticMsg ?? string.Empty);
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsClient)
				return;

			ColonyDiagnostic_Patches.OnPacketReceived(this);
		}

		public DiagnosticResult ToResult()
		{
			using var _ = Profiler.Scope();

			// ColonyDiagnosticScreen asserts on Unset.
			var opinion = DiagnosticOpinion == DiagnosticResult.Opinion.Unset ? DiagnosticResult.Opinion.Normal : DiagnosticOpinion;
			return new DiagnosticResult(opinion, DiagnosticMsg);
		}
	}
}
