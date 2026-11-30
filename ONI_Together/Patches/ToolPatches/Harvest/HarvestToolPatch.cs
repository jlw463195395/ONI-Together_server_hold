using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Tools.Harvest;
using Shared.Profiling;

namespace ONI_Together.Patches.ToolPatches.Harvest;

[HarmonyPatch(typeof(HarvestTool), nameof(HarvestTool.OnDragTool))]
public class HarvestToolPatch
{
    private static void Prefix(out bool __state)
    {
        // Command pipeline: the vanilla tool acts locally, the postfix sends the cell with its resulting state.
        __state = MultiplayerSession.InActiveSession && !HarvestToolPacket.ProcessingIncoming && CommandClient.Routes;
        if (__state)
            CommandGuards.BeginLocalTool();
    }

    private static void Postfix(int cell, int distFromOrigin, bool __state)
    {
        using var _ = Profiler.Scope();

        if (!MultiplayerSession.InActiveSession)
            return;

        if (HarvestToolPacket.ProcessingIncoming || CommandGuards.Applying)
            return;

        if (__state)
        {
            CommandClient.Capture(Shared.Commands.PlayerCommandKind.Harvest, HarvestCommandHandler.Header(), cell, HarvestCommandHandler.Core(cell), System.Array.Empty<byte>());
            return;
        }

        PacketSender.SendToAllOtherPeers(new HarvestToolPacket { cell = cell, distFromOrigin = distFromOrigin });
    }

    private static System.Exception Finalizer(System.Exception __exception, bool __state)
    {
        if (__state)
            CommandGuards.EndLocalTool();
        return __exception;
    }
}