using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools.Dig;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.ToolPatches.Dig
{
    [HarmonyPatch(typeof(DigTool), nameof(DigTool.PlaceDig))]
    public static class DigTool_PlaceDig_Patch
    {
        public static void Postfix(int cell, int animationDelay)
        {
            using var _ = Profiler.Scope();

            if (!MultiplayerSession.InActiveSession)
            {
                DebugConsole.LogWarning("[PlaceDig Patch] Skipped: MultiplayerSession.InSession is false");
                return;
            }

            if (MultiplayerSession.IsClient)
                WorldStateSyncer.RecentLocalDigs.Mark(cell, Time.unscaledTime);

            if (DiggablePacket.ProcessingIncoming || CommandGuards.Applying)
                return;

            if (CommandClient.Routes)
            {
                CommandClient.Capture(Shared.Commands.PlayerCommandKind.Dig, DigCommandHandler.Header(), cell,
                    DigCommandHandler.Core(cell), DigCommandHandler.Data(animationDelay, ToolScopes.CurrentToolPriority()));
                return;
            }

            PacketSender.SendToAllOtherPeers(new DiggablePacket(cell, animationDelay));
        }
    }
}