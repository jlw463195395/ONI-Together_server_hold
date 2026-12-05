using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools.CopySettingsTool;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.ToolPatches.CopySettings;

// Patch OnDragComplete (where vanilla actually executes CopyBuildingSettings.ApplyCopy once per unique target)
// rather than OnDragTool. During client local ApplyCopy, suppress redundant BuildingConfigPacket emissions
// (such as PlantablePlot.OnCopySettings calling CancelActiveRequest + CreateOrder) so they never race against
// and cancel the authoritative CopySettingsToolPacket on the host.
[HarmonyPatch(typeof(CopySettingsTool), "OnDragComplete")]
public class CopySettingsToolPatch
{
    internal static bool IsClientCopyInProgress;

    public struct CopyState
    {
        public int SourceNetId;
        public List<int> TargetCells;
        public bool SuppressConfig;
        public bool WasApplyingConfig;
    }

    private static void Prefix(CopySettingsTool __instance, out CopyState __state)
    {
        __state = default;
        if (!MultiplayerSession.InActiveSession || __instance == null)
            return;

        GameObject src = __instance.sourceGameObject;
        if (src == null)
            return;

        NetworkIdentity identity = src.GetExistingNetIdentity();
        if (identity == null || identity.NetId == 0)
            return;

        var targets = __instance.targets;
        if (targets == null || targets.Count == 0)
            return;

        var cells = new List<int>(targets.Count);
        var seen = new HashSet<int>();
        foreach (var target in targets.Values)
        {
            if (target == null || target.gameObject == null || target.gameObject == src)
                continue;
            int cell = Grid.PosToCell(target.gameObject);
            if (Grid.IsValidCell(cell) && seen.Add(cell))
                cells.Add(cell);
        }

        if (cells.Count == 0)
            return;

        __state.SourceNetId = identity.NetId;
        __state.TargetCells = cells;

        if (!MultiplayerSession.IsHost)
        {
            __state.SuppressConfig = true;
            __state.WasApplyingConfig = BuildingConfigPacket.IsApplyingPacket;
            BuildingConfigPacket.IsApplyingPacket = true;
            IsClientCopyInProgress = true;
        }
    }

    private static void Finalizer(CopyState __state)
    {
        using var _ = Profiler.Scope();

        if (__state.SuppressConfig)
        {
            BuildingConfigPacket.IsApplyingPacket = __state.WasApplyingConfig;
            IsClientCopyInProgress = false;
        }

        if (__state.SourceNetId == 0 || __state.TargetCells == null || !MultiplayerSession.InActiveSession)
            return;

        for (int i = 0; i < __state.TargetCells.Count; i++)
        {
            PacketSender.SendToAllOtherPeers(new CopySettingsToolPacket(__state.SourceNetId, __state.TargetCells[i]));
        }
    }
}