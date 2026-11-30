using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Tools.Dig;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Around the local player's DigTool.OnDragTool (uproot the cell's plants if that layer is on, then PlaceDig) while
	/// the command pipeline is on: the legacy side paths stay quiet (the priority of an existing dig marker,
	/// PrioritizablePatch), and the uproots of the drag travel with the dig command (<see cref="DigCommandHandler.Data"/>)
	/// instead of a Setting command per plant, which also closed the dig batch every time.
	/// </summary>
	[HarmonyPatch(typeof(DigTool), "OnDragTool")]
	internal static class DigToolCommandScopePatch
	{
		public static void Prefix(out bool __state)
		{
			__state = MultiplayerSession.InActiveSession && !DiggablePacket.ProcessingIncoming && CommandClient.Routes && DigTool.Instance != null;
			if (!__state)
				return;
			CommandGuards.BeginLocalTool();
			DigCommandHandler.BeginLocalDrag(DigTool.Instance.IsActiveLayer(ToolParameterMenu.FILTERLAYERS.UPROOTPLANTS));
		}

		public static System.Exception Finalizer(System.Exception __exception, bool __state)
		{
			if (__state)
			{
				DigCommandHandler.EndLocalDrag();
				CommandGuards.EndLocalTool();
			}
			return __exception;
		}
	}
}
