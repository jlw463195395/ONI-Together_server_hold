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
		public static void Prefix(out bool __state)
		{
			// Command pipeline: the vanilla tool acts locally, the postfix sends the cell with its resulting state.
			__state = MultiplayerSession.InActiveSession && !CancelPacket.ProcessingIncoming && CommandClient.Routes;
			if (__state)
				CommandGuards.BeginLocalTool();
		}

		public static void Postfix(int cell, int distFromOrigin, bool __state)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession)
				return;

			//prevent recursion
			if (CancelPacket.ProcessingIncoming || CommandGuards.Applying)
				return;
			if (__state)
			{
				CommandClient.Capture(Shared.Commands.PlayerCommandKind.Cancel, CancelCommandHandler.Header(), cell, CancelCommandHandler.Core(cell), System.Array.Empty<byte>());
				return;
			}
			PacketSender.SendToAllOtherPeers(new CancelPacket() { cell = cell, distFromOrigin = distFromOrigin });
		}

		public static System.Exception Finalizer(System.Exception __exception, bool __state)
		{
			if (__state)
				CommandGuards.EndLocalTool();
			return __exception;
		}
	}
}
