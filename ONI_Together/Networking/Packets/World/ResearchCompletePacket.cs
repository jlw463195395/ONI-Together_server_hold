using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using System;
using System.IO;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Sent when research completes on the host to sync the completion to clients.
	/// </summary>
	public class ResearchCompletePacket : IPacket
	{
		public string TechId;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(TechId ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			TechId = reader.ReadString();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost) return;
			if (Research.Instance == null) return;
			if (string.IsNullOrEmpty(TechId)) return;

			var tech = Db.Get().Techs.TryGet(TechId);
			if (tech == null) return;

			var techInstance = Research.Instance.GetOrAdd(tech);
			if (techInstance == null || techInstance.IsComplete()) return;

			try
			{
				// Mark as complete (Purchased triggers the unlocks)
				techInstance.Purchased();

				DebugConsole.Log($"[ResearchCompletePacket] Completed research: {tech.Name}");

				// Trigger the game event to notify all listeners (PlanScreen, etc.)
				// This is what normally happens when research completes on host
				try
				{
					Game.Instance?.Trigger((int)GameHashes.ResearchComplete, tech);
				}
				catch (Exception ex) { DebugConsole.LogError($"[ResearchCompletePacket] Error triggering ResearchComplete: {ex}"); }

				// Refresh the research screen if open
				try
				{
					object researchScreen = null;
					if (ManagementMenu.Instance != null)
					{
						researchScreen = HarmonyLib.Traverse.Create(ManagementMenu.Instance)
							.Field("researchScreen")
							.GetValue();
					}

					if (researchScreen != null && Research.Instance != null)
					{
						// OnActiveResearchChanged expects the research queue as its event data; null made it throw
						// on every completed research (play test with friends).
						HarmonyLib.Traverse.Create(researchScreen)
							.Method("OnActiveResearchChanged", new Type[] { typeof(object) })
							.GetValue(new object[] { Research.Instance.GetResearchQueue() });
					}
				}
				catch (Exception ex) { DebugConsole.LogWarning($"[ResearchCompletePacket] Could not refresh the research screen: {ex.GetBaseException().Message}"); }
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ResearchCompletePacket] Failed to complete research: {ex}");
			}
		}
	}
}
