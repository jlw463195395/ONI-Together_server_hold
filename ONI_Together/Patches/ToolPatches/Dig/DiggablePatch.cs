using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Tools.Dig;
using Shared.Profiling;

namespace ONI_Together.Patches.ToolPatches.Dig
{
	[HarmonyPatch(typeof(Diggable), "OnSpawn")]
	public static class Diggable_OnSpawn_Patch
	{
		public static void Postfix(Diggable __instance)
		{
			using var _ = Profiler.Scope();

			if (__instance == null)
				return;

			// Eagerly register deterministic DigPlacer NetId on both host and client so
			// StandardWorker_WorkingState_Packet and WorkableProgressPacket resolve immediately.
			if (MultiplayerSession.InActiveSession)
			{
				var identity = __instance.gameObject.AddOrGet<ONI_Together.Networking.Components.NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
			}

			if (!MultiplayerSession.IsHostInSession)
				return;

			// Constructable.PlaceDiggables spawns BuildDig diggers directly on the host once materials arrive
			// (bypassing DigTool.PlaceDig). Clients never finish local fetchLists, so broadcast the dig marker
			// immediately so clients share the deterministic DigPlacer NetId and show dig animations/progress.
			if (__instance.choreTypeIdHash != Db.Get().ChoreTypes.BuildDig.IdHash)
				return;

			int cell = Grid.PosToCell(__instance);
			if (!Grid.IsValidCell(cell))
				return;

			var priority = __instance.TryGetComponent<Prioritizable>(out var p)
				? p.GetMasterPriority()
				: new PrioritySetting(PriorityScreen.PriorityClass.basic, 5);

			PacketSender.SendToAllClients(new DiggablePacket(cell, 0, priority));
		}
	}

	[HarmonyPatch(typeof(Diggable), "OnStopWork")]
	public static class DiggablePatch
	{
		public static void Prefix(Diggable __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;

			int cell = __instance.GetCell();

			if (!Grid.IsValidCell(cell))
				return;

			// OnStopWork also runs when a duplicant abandons the dig. Only a dig that removed
			// the tile may tell clients to destroy it, otherwise they get a hole the host lacks.
			if (Grid.Solid[cell])
				return;

			var packet = new DigCompletePacket
			{
				Cell = cell,
				Mass = Grid.Mass[cell],
				Temperature = Grid.Temperature[cell],
				ElementIdx = Grid.ElementIdx[cell],
				DiseaseIdx = Grid.DiseaseIdx[cell],
				DiseaseCount = Grid.DiseaseCount[cell]
			};

			PacketSender.SendToAllClients(packet);
		}
	}

	[HarmonyPatch(typeof(Diggable), nameof(Diggable.GetConversationTopic))]
	public static class Diggable_GetConversationTopic_Patch
	{
		public static bool Prefix(Diggable __instance, ref string __result)
		{
			using var _ = Profiler.Scope();

			if (__instance.originalDigElement != null)
				return true;

			__result = null;
			return false;
		}
	}
}
