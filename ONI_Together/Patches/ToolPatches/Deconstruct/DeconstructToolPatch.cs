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
		public static void Prefix(out bool __state)
		{
			// Command pipeline: the vanilla tool acts locally, the postfix sends the cell with its resulting state.
			__state = MultiplayerSession.InActiveSession && !DeconstructPacket.ProcessingIncoming && CommandClient.Routes;
			if (__state)
				CommandGuards.BeginLocalTool();
		}

		public static void Postfix(int cell, int distFromOrigin, bool __state)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession)
				return;

			//prevent recursion
			if (DeconstructPacket.ProcessingIncoming || CommandGuards.Applying)
				return;
			if (__state)
			{
				CommandClient.Capture(Shared.Commands.PlayerCommandKind.Deconstruct, DeconstructCommandHandler.Header(), cell, DeconstructCommandHandler.Core(cell), System.Array.Empty<byte>());
				return;
			}
			PacketSender.SendToAllOtherPeers(new DeconstructPacket() { cell = cell, distFromOrigin = distFromOrigin });
		}

		public static System.Exception Finalizer(System.Exception __exception, bool __state)
		{
			if (__state)
				CommandGuards.EndLocalTool();
			return __exception;
		}
	}
}
