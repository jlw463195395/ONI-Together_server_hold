using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Tools.Cancel;
using ONI_Together.Networking.Packets.Tools.Deconstruct;
using Shared.Profiling;

namespace ONI_Together.Patches.ToolPatches.Deconstruct
{
	[HarmonyPatch(typeof(DeconstructTool), nameof(DeconstructTool.OnDragTool))]
	public static class DeconstructToolPatch
	{
		public struct DragState
		{
			public bool Guarded;
			public bool RouteCommand;
		}

		public static void Prefix(out DragState __state)
		{
			// Command pipeline (client) OR legacy host drag: suppress duplicate BuildingActionPacket/PrioritizeStatePacket
			// triggered per-layer by DeconstructTool.DeconstructCell while the drag packet covers the cell.
			bool active = MultiplayerSession.InActiveSession && !DeconstructPacket.ProcessingIncoming && !CommandGuards.Applying;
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
			if (DeconstructPacket.ProcessingIncoming || CommandGuards.Applying)
				return;
			if (__state.RouteCommand)
			{
				CommandClient.Capture(Shared.Commands.PlayerCommandKind.Deconstruct, DeconstructCommandHandler.Header(), cell, System.Array.Empty<byte>());
				return;
			}
			PacketSender.SendToAllOtherPeers(new DeconstructPacket() { cell = cell, distFromOrigin = distFromOrigin });
		}

		public static System.Exception Finalizer(System.Exception __exception, DragState __state)
		{
			if (__state.Guarded)
				CommandGuards.EndLocalTool();
			return __exception;
		}
	}
}
