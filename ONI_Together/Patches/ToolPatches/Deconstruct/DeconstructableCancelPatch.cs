using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools;
using Shared.Profiling;

namespace ONI_Together.Patches.ToolPatches.Deconstruct
{
	// Choke-point for "undo a pending deconstruction order":
	//   - CancelTool drag → Trigger(GameHashes.Cancel) → OnCancel(object) → CancelDeconstruction
	//   - User-menu "Cancel deconstruct" button → OnDeconstruct(object) w/ chore!=null → CancelDeconstruction
	//   - Single-click / scripted cancel → same method
	// The existing CancelToolPatch only covered drag.
	[HarmonyPatch(typeof(Deconstructable), nameof(Deconstructable.CancelDeconstruction))]
	public static class DeconstructableCancelPatch
	{
		// Only a real change is an action: Constructable.OnSpawn calls CancelDeconstruction on the tile a replacement
		// site stands on whether or not it was marked.
		public static void Prefix(Deconstructable __instance, out bool __state)
		{
			__state = __instance != null && __instance.IsMarkedForDeconstruction();
		}

		public static void Postfix(Deconstructable __instance, bool __state)
		{
			using var _ = Profiler.Scope();

			if (!__state) return;
			try
			{
				if (!MultiplayerSession.InActiveSession) return;
				if (BuildingActionPacket.ProcessingIncoming) return;
				if (ONI_Together.Patches.World.ReconstructablePatches.SuppressDeconstructBroadcast) return;
				// Drag path already syncs via CancelPacket; skip here to avoid double-send.
				if (DragToolPacket.ProcessingIncoming) return;

				var identity = __instance.GetComponent<NetworkIdentity>();
				if (identity == null || identity.NetId == 0) return;
				if (CommandGuards.Applying || CommandGuards.InLocalTool) return;
				if (CommandClient.Routes)
				{
					BuildingActionCommandHandler.Send(__instance.gameObject, identity.NetId, BuildingActionKind.CancelDeconstruct);
					return;
				}

				PacketSender.SendToAllOtherPeers(new BuildingActionPacket
				{
					NetId = identity.NetId,
					Action = BuildingActionKind.CancelDeconstruct,
				});
				DebugConsole.Log($"[BuildingAction] send NetId={identity.NetId} kind=CancelDeconstruct src=CancelPatch");
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[DeconstructableCancelPatch] Exception: {ex}");
			}
		}
	}
}
