using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools;
using Shared.Profiling;

namespace ONI_Together.Patches.ToolPatches.Cancel
{
	// Choke-point for "cancel an unfinished building":
	//   - CancelTool drag → Trigger(GameHashes.Cancel) → Constructable.OnCancel(object)
	//   - Right-click "Cancel build" → same trigger
	//   - Any scripted / single-click cancel → same method
	// Method is private, so match by name string (Harmony accepts it).
	[HarmonyPatch(typeof(Constructable), "OnCancel")]
	public static class ConstructableCancelPatch
	{
		private static int _lastFrame = -1;
		private static readonly System.Collections.Generic.HashSet<int> _sentThisFrame = new System.Collections.Generic.HashSet<int>();

		public static void Postfix(Constructable __instance)
		{
			using var _ = Profiler.Scope();

			try
			{
				if (__instance == null) return;
				if (ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(__instance.gameObject)) return;
				if (!MultiplayerSession.InActiveSession) return;
				if (BuildingActionPacket.ProcessingIncoming) return;
				// Drag path already syncs via CancelPacket; skip here to avoid double-send.
				if (DragToolPacket.ProcessingIncoming) return;

				var identity = __instance.GetComponent<NetworkIdentity>();
				if (identity == null || identity.NetId == 0) return;
				if (CommandGuards.Applying || CommandGuards.InLocalTool) return;

				int frame = UnityEngine.Time.frameCount;
				if (frame != _lastFrame)
				{
					_lastFrame = frame;
					_sentThisFrame.Clear();
				}
				if (!_sentThisFrame.Add(__instance.GetInstanceID()))
					return;
				if (CommandClient.Routes)
				{
					BuildingActionCommandHandler.Send(__instance.gameObject, identity.NetId, BuildingActionKind.CancelConstruct);
					return;
				}

				PacketSender.SendToAllOtherPeers(new BuildingActionPacket
				{
					NetId = identity.NetId,
					Action = BuildingActionKind.CancelConstruct,
				});
				DebugConsole.Log($"[BuildingAction] send NetId={identity.NetId} kind=CancelConstruct src=ConstructCancelPatch");
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[ConstructableCancelPatch] Exception: {ex}");
			}
		}
	}
}
