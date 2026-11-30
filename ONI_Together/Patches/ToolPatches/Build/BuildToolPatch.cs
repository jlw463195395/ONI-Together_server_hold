using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Tools.Build;
using System;
using System.Collections.Generic;
using System.Linq;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.ToolPatches.Build
{
    [HarmonyPatch(typeof(BuildTool), nameof(BuildTool.TryBuild))]
    public static class BuildToolPatch
    {
        static void Prefix(BuildTool __instance, int cell, out bool __state)
        {
            using var _ = Profiler.Scope();

            // TryBuild returns at once when the drag stays on the cell it last built at.
            __state = __instance != null && __instance.lastDragCell == cell && __instance.buildingOrientation == __instance.lastDragOrientation;
            try
            {
                var def = __instance.def;
                if (def != null)
                {
                    DebugConsole.Log($"[BuildTool] Attempting to build: {def.PrefabID} at cell {cell}");
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[BuildToolPatch.Prefix] {ex}");
            }
        }

        static void Postfix(BuildTool __instance, int cell, bool __state)
        {
            using var _ = Profiler.Scope();

            try
            {
                if (!MultiplayerSession.InActiveSession || __instance == null)
                    return;

                var def = __instance.def;
                var selectedElements = __instance.selectedElements;
                var orientation = __instance.GetBuildingOrientation;

                if (def == null || selectedElements == null)
                    return;

                GameObject obj = Grid.Objects[cell, (int) def.ObjectLayer];
                if (obj != null)
                {
                    DebugConsole.Log($"[BuildTool] Successfully placed {def.PrefabID} at cell {cell}");
                }
                else
                {
                    // It might be a ghost/preview, so we still send the packet!
                    DebugConsole.Log($"[BuildTool] Placed intention/ghost for {def.PrefabID} at cell {cell}");
                }

                bool instantBuild = DebugHandler.InstantBuildMode || (Game.Instance.SandboxModeActive && SandboxToolParameterMenu.instance.settings.InstantBuild);
                if (CommandGuards.Applying)
                    return;
                if (CommandClient.Routes)
                {
                    if (__state || __instance.lastDragCell != cell)
                        return; // TryBuild did nothing for this cell
                    var order = new SiteOrder
                    {
                        PrefabId = def.PrefabID,
                        Orientation = orientation,
                        Materials = selectedElements.Select(t => t.ToString()).ToList(),
                        Facade = string.IsNullOrEmpty(__instance.facadeID) ? "DEFAULT_FACADE" : __instance.facadeID,
                        Priority = PlanScreen.Instance != null ? PlanScreen.Instance.GetBuildingPriority() : ToolScopes.CurrentToolPriority(),
                        Instant = instantBuild,
                    };
                    CommandClient.Capture(Shared.Commands.PlayerCommandKind.Build, System.Array.Empty<byte>(), cell, BuildCommandHandler.Core(def, cell), order.ToBytes());
                    return;
                }
                var packet = new BuildPacket(
                    def.PrefabID,
                    cell,
                    orientation,
                    selectedElements,
                    def.ObjectLayer,
                    instantBuild
                );

                PacketSender.SendToAllOtherPeers(packet);
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[BuildToolPatch.Postfix] {ex}");
            }
        }
    }
}