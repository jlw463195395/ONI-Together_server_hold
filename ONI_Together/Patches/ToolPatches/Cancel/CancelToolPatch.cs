using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Tools;
using ONI_Together.Networking.Packets.Tools.Cancel;
using Shared.Profiling;

namespace ONI_Together.Patches.ToolPatches.Cancel
{
	[HarmonyPatch(typeof(CancelTool), nameof(CancelTool.OnDragTool))]
	public static class CancelToolPatch
	{
		public struct DragState
		{
			public bool Guarded;
			public bool RouteCommand;
		}

		public static void Prefix(out DragState __state)
		{
			// Command pipeline (client) OR legacy host drag: suppress duplicate BuildingActionPacket
			// triggered per-layer by CancelTool.OnDragTool while the drag packet covers the cell.
			bool active = MultiplayerSession.InActiveSession && !CancelPacket.ProcessingIncoming && !CommandGuards.Applying;
			__state = new DragState
			{
				Guarded = active,
				RouteCommand = active && CommandClient.Routes,
			};
			if (__state.Guarded)
				CommandGuards.BeginLocalTool();
		}

		public static void Postfix(int cell, int distFromOrigin, DragState __state)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession)
				return;

			//prevent recursion
			if (CancelPacket.ProcessingIncoming || CommandGuards.Applying)
				return;
			if (__state.RouteCommand)
			{
				CommandClient.Capture(Shared.Commands.PlayerCommandKind.Cancel, CancelCommandHandler.Header(), cell, System.Array.Empty<byte>());
				return;
			}
			PacketSender.SendToAllOtherPeers(new CancelPacket() { cell = cell, distFromOrigin = distFromOrigin });
		}

		public static System.Exception Finalizer(System.Exception __exception, DragState __state)
		{
			if (__state.Guarded)
				CommandGuards.EndLocalTool();
			return __exception;
		}
	}
}
