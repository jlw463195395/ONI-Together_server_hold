using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Tools.Mop;
using Shared.Profiling;

namespace ONI_Together.Patches.ToolPatches.Mop
{
	[HarmonyPatch(typeof(MopTool), "OnDragTool")]
	public static class MoptoolPatch
	{
		public static void Prefix(int cell, int distFromOrigin, out bool __state)
		{
			using var _ = Profiler.Scope();

			__state = false;
			if (!MultiplayerSession.InActiveSession)
				return;

			if (!Grid.IsValidCell(cell))
				return;

			if (MopToolPacket.ProcessingIncoming || CommandGuards.Applying)
				return;

			// Command pipeline: the tool acts locally, the postfix sends the cell with its resulting state.
			if (CommandClient.Routes)
			{
				__state = true;
				CommandGuards.BeginLocalTool();
				return;
			}

			PacketSender.SendToAllOtherPeers(new MopToolPacket { cell = cell, distFromOrigin = distFromOrigin });
		}

		public static void Postfix(int cell, bool __state)
		{
			if (__state)
				CommandClient.Capture(Shared.Commands.PlayerCommandKind.Mop, MopCommandHandler.Header(ToolScopes.CurrentToolPriority()), cell, MopCommandHandler.Core(cell), System.Array.Empty<byte>());
		}

		public static System.Exception Finalizer(System.Exception __exception, bool __state)
		{
			if (__state)
				CommandGuards.EndLocalTool();
			return __exception;
		}
	}

}
