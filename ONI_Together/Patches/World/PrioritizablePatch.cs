using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Tools;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.Tools.Dig;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
	[HarmonyPatch(typeof(Prioritizable), "SetMasterPriority")]
	public static class PrioritizablePatch
	{
		public static void Postfix(Prioritizable __instance, PrioritySetting priority)
		{
			using var _ = Profiler.Scope();

			if (PrioritizeStatePacket.IsApplying) return;
			if (DragToolPacket.ProcessingIncoming) return;
			if (DiggablePacket.ProcessingIncoming) return;
			if (UtilityBuildPacket.ProcessingIncoming) return;
			if (CommandGuards.Applying || CommandGuards.InLocalTool) return;
			if (PlantLifecycleSyncer.IsApplyingState) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (MultiplayerSession.IsClient && GameClient.State != ONI_Together.Networking.States.ClientState.InGame) return;
			if (__instance == null || __instance.gameObject == null) return;

			if (!__instance.isSpawned) return;

			// Find or register NetId
			var identity = __instance.gameObject.GetNetIdentity();
			int netId = identity != null ? identity.NetId : 0;
			int cell = Grid.PosToCell(__instance.gameObject);

			var packet = new PrioritizeStatePacket();
			packet.Priorities.Add(new PrioritizeStatePacket.PriorityData
			{
				NetId = netId,
				Cell = cell,
				PriorityClass = (int)priority.priority_class,
				PriorityValue = priority.priority_value
			});

			if (MultiplayerSession.IsHost)
				PacketSender.SendToAllClients(packet);
			else
				PacketSender.SendToHost(packet);
		}
	}
}
