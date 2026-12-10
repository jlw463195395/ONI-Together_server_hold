using System.IO;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.Tools.CopySettingsTool;

public class CopySettingsToolPacket : IPacket
{
    private int NetID;
    private int Cell;

    public CopySettingsToolPacket()
    {
    }

    public CopySettingsToolPacket(int netID, int cell)
    {
        using var _ = Profiler.Scope();

        NetID = netID;
        Cell  = cell;
    }

    public void Serialize(BinaryWriter writer)
    {
        using var _ = Profiler.Scope();

        writer.Write(NetID);
        writer.Write(Cell);
    }

    public void Deserialize(BinaryReader reader)
    {
        using var _ = Profiler.Scope();

        NetID = reader.ReadInt32();
        Cell  = reader.ReadInt32();
    }

    public void OnDispatched()
    {
        using var _ = Profiler.Scope();

        if (!Grid.IsValidCell(Cell))
            return;

        NetworkIdentity identity;
        if (!NetworkIdentityRegistry.TryGet(NetID, out identity) 
            || identity.gameObject == null 
            || !identity.TryGetComponent<CopyBuildingSettings>(out var sourceSettings)
            || !identity.TryGetComponent<KPrefabID>(out var sourceId))
            return;

		KPrefabID targetId = CopyBuildingSettings.ResolveTarget(CopyBuildingSettings.ResolveLayer(identity.gameObject), Cell);
        if (targetId == null)
            return;

        // CopySettingsToolPatch sends via SendToAllOtherPeers -> HostBroadcastPacket (which relays this packet to
        // other clients before Host runs OnDispatched, covering unhooked CopySettings handlers). On clients, suppress
        // BuildingConfigPacket echo-back while applying a remote copy; on host, let ApplyCopy emit authoritative updates.
        bool suppressEcho = !MultiplayerSession.IsHost;
        bool wasApplying = BuildingConfigPacket.IsApplyingPacket;
        if (suppressEcho)
            BuildingConfigPacket.IsApplyingPacket = true;
        try
        {
            using (ONI_Together.Commands.ToolScopes.ActiveWorldOf(Cell))
                CopyBuildingSettings.ApplyCopy(targetId, identity.gameObject, sourceId, sourceSettings);
        }
        finally
        {
            if (suppressEcho)
                BuildingConfigPacket.IsApplyingPacket = wasApplying;
        }
        Game.Instance?.userMenu?.Refresh(targetId.gameObject);
    }
}