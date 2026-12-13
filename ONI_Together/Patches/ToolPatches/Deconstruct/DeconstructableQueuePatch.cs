using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools;
using ONI_Together.Networking.Packets.Tools.Deconstruct;
using Shared.Profiling;

namespace ONI_Together.Patches.ToolPatches.Deconstruct
{
	// All "mark for deconstruction" paths funnel through QueueDeconstruction:
	//   - DeconstructTool drag → gameObject.Trigger(GameHashes.Deconstruct) → OnDeconstruct → QueueDeconstruction
	//   - Right-click / user-menu "Deconstruct" button → OnDeconstruct(object) → QueueDeconstruction
	//   - Single-click-context and any scripted trigger → same hash → same path
	// Hooking this one method catches drag + single-click + menu in one place,
	// which the existing DeconstructToolPatch (OnDragTool only) missed.
	[HarmonyPatch(typeof(Deconstructable), nameof(Deconstructable.QueueDeconstruction), new System.Type[] { typeof(bool) })]
	public static class DeconstructableQueuePatch
	{
		public static void Prefix(Deconstructable __instance, out bool __state)
		{
			__state = __instance != null && !__instance.IsMarkedForDeconstruction();
		}

		public static void Postfix(Deconstructable __instance, bool userTriggered, bool __state)
		{
			using var _ = Profiler.Scope();

			try
			{
				if (!__state || __instance == null || !__instance.IsMarkedForDeconstruction()) return;
				if (!MultiplayerSession.InActiveSession) return;
				if (BuildingActionPacket.ProcessingIncoming) return;
				if (ONI_Together.Patches.World.ReconstructablePatches.SuppressDeconstructBroadcast) return;
				// Drag path already has its own sync via DeconstructPacket; don't double-send.
				// This patch exists specifically for non-drag entry points.
				if (DragToolPacket.ProcessingIncoming) return;
				if (!userTriggered) return; // only sync user intent; load/rehydrate calls userTriggered=false

				var identity = __instance.GetComponent<NetworkIdentity>();
				if (identity == null || identity.NetId == 0) return;
				if (CommandGuards.Applying || CommandGuards.InLocalTool) return;
				if (CommandClient.Routes)
				{
					BuildingActionCommandHandler.Send(__instance.gameObject, identity.NetId, BuildingActionKind.QueueDeconstruct);
					return;
				}

				PacketSender.SendToAllOtherPeers(new BuildingActionPacket
				{
					NetId = identity.NetId,
					Action = BuildingActionKind.QueueDeconstruct,
				});
				DebugConsole.Log($"[BuildingAction] send NetId={identity.NetId} kind=QueueDeconstruct src=QueuePatch");
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[DeconstructableQueuePatch] Exception: {ex}");
			}
		}
	}
}
