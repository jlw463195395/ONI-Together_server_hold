using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using System.IO;
using Shared.Profiling;
using UnityEngine;
using static ColonyDiagnostic;

namespace ONI_Together.Networking.Packets.Events
{
	/// <summary>
	/// Host -> clients: the latest result of one colony diagnostic of one world (ColonyDiagnostic_Patches).
	/// Wire format (protocol 18): world id (int32), diagnostic id (string), opinion (int32), message (string),
	/// target entity NetId (int32, 0 if none) for click-through camera focus.
	/// </summary>
	internal class DiagnosticPacket : IPacket
	{
		public int WorldId;
		public string DiagnosticId;
		public DiagnosticResult.Opinion DiagnosticOpinion;
		public string DiagnosticMsg;
		public int TargetNetId;

		public DiagnosticPacket(int worldId, string diagnosticId, DiagnosticResult diagnosticResult)
		{
			using var _ = Profiler.Scope();

			WorldId = worldId;
			DiagnosticId = diagnosticId ?? string.Empty;
			DiagnosticOpinion = diagnosticResult.opinion;
			DiagnosticMsg = diagnosticResult.Message ?? string.Empty;
			var targetGo = diagnosticResult.clickThroughTarget?.second;
			var netId = targetGo != null ? targetGo.GetExistingNetIdentity() : null;
			TargetNetId = netId != null ? netId.NetId : 0;
		}

		public DiagnosticPacket() { }

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			WorldId = reader.ReadInt32();
			DiagnosticId = reader.ReadString();
			DiagnosticOpinion = (DiagnosticResult.Opinion)reader.ReadInt32();
			DiagnosticMsg = reader.ReadString();
			TargetNetId = reader.ReadInt32();
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(WorldId);
			writer.Write(DiagnosticId ?? string.Empty);
			writer.Write((int)DiagnosticOpinion);
			writer.Write(DiagnosticMsg ?? string.Empty);
			writer.Write(TargetNetId);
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
			var result = new DiagnosticResult(opinion, DiagnosticMsg);
			// DiagnosticResult's constructor ignores its clickThroughTarget parameter; assign the field directly.
			if (TargetNetId != 0 && NetworkIdentityRegistry.TryGet(TargetNetId, out var id) && id != null)
				result.clickThroughTarget = new global::Tuple<Vector3, GameObject>(id.transform.position, id.gameObject);
			return result;
		}
	}
}
