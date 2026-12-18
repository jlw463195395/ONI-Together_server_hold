using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc.World;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components.Tools;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Packets.Events;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using ONI_Together.SharedUniverse;
using ONI_Together.UI;
using Shared.Profiling;

namespace ONI_Together.Patches.GamePatches
{

    /// <summary>
    /// General cleanup patch
    /// </summary>
    [HarmonyPatch(typeof(Game), nameof(Game.OnLoadLevel))]
    public class Game_OnLoadLevel_Patch
    {
        public static void Postfix()
        {
            UnityChatBoxUI.DestroyInstance();
            ConduitFlowSyncer.ResetOnLevelLoad();
            SolidConduitSyncer.ResetOnLevelLoad();
            ONI_Together.Patches.World.SolidConduitSyncHelper.ResetOnLevelLoad();
            WorldPinnedResourcesSync.ResetOnLevelLoad();
            WorldStateSyncer.ResetOnLevelLoad();
            WorldUpdatePacket.ResetOnLevelLoad();
            FallingParticlesBatchPacket.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.Tools.Build.BuildCompletePacket.ResetOnLevelLoad();
            CellDeltaSyncer.ResetOnLevelLoad();
            ONI_Together.Networking.Synchronization.SimEdge.ResetOnLevelLoad();
            StorageReconciler.ResetOnLevelLoad();
            ONI_Together.Scripts.Buildings.ClientReceiver_Operational.ResetOnLevelLoad();
            AnimSyncCoordinator.ResetOnLevelLoad();
            AnimResyncRequester.ResetOnLevelLoad();
            LogicStateSyncer.ResetOnLevelLoad();
            ONI_Together.Networking.OxySync.DupeWorldInterest.ResetOnLevelLoad();
            PacketSender.ClearBulkQueues();
            SaveChunkAssembler.Clear();
            ONI_Together.Networking.Trackers.MopTracker.ResetOnLevelLoad();
            ONI_Together.Commands.CommandHost.ResetOnLevelLoad();
            ChunkedPacket.Clear();
            DuplicantChoreBroadcaster.Clear();
            NotificationPacket.ResetOnLevelLoad();
            ScheduleUi.Reset();
            TableOwnerUi.Reset();
            ONI_Together.Patches.World.SideScreen.ReceptacleSideScreenSync.ResetOnLevelLoad();
            ONI_Together.Patches.World.SideScreen.IncubatorPatches_State.ClearAll();
            GameServerHardSync.Reset();
            SaveFileTransferManager.Clear();
            SyncProgressPacket.Clear();
            ONI_Together.Commands.CommandClient.ResetOnLevelLoad();
            ONI_Together.Patches.World.SideScreen.PlayerControlledTogglePatchState.HadPendingToggle.Clear();
            ONI_Together.Networking.OxySync.Components.PlantBranchSync.ResetOnLevelLoad();
            ONI_Together.Networking.OxySync.Components.PlantSyncer.ResetOnLevelLoad();
            InstantiationBatcher.ResetOnLevelLoad();
            WorldUpdateBatcher.ResetOnLevelLoad();
            WorldViewRegistry.ResetOnLevelLoad();
            HomeClaimClient.ResetOnLevelLoad();
            StatusBroadcaster.ResetOnLevelLoad();
            ONI_Together.Patches.Duplicant.SendWhenRegistered.ResetOnLevelLoad();
            DeferredDrops.ResetOnLevelLoad();
            ONI_Together.Patches.World.Buildings.ComplexFabricator_Patches.ResetOnLevelLoad();
            ONI_Together.Networking.OxySync.Components.OxySyncChat.ResetOnLevelLoad();
            ReceptacleOccupantPacket.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.Buildings.RequestOperationalStatePacket.ResetOnLevelLoad();
            ONI_Together.Patches.Duplicant.EffectsPatch.ResetOnLevelLoad();
            ONI_Together.Patches.Navigation.NavigatorExtensions.ResetOnLevelLoad();
            NavigatorPathPacket.ResetOnLevelLoad();
            ONI_Together.Patches.World.WorldDamagePatch.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.Bionics.BionicSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.PrinterceptorSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.ClusterHazardSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.MutantPlantSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.CritterScaleAndSicknessSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.CosmeticsAndUserMenuSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.SuitTankSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.BuildingMeterVisualSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.AttributeLevelsSyncManager.ResetOnLevelLoad();
            ONI_Together.Networking.Packets.World.FogRevealSyncManager.ResetOnLevelLoad();
            ONI_Together.Patches.World.WorldGenPoiBuildingBroadcastPatch.ResetOnLevelLoad();
            ONI_Together.Rockets.StarmapSyncer.ResetOnLevelLoad();
		}
    }

  /// <summary>
  /// Patch Game.Update to run the two batchers if host
  /// </summary>
  [HarmonyPatch(typeof(Game), "Update")]
  public static class GameUpdatePatch
  {
    public static void Postfix()
    {
      using var _ = Profiler.Scope();

      if (MultiplayerSession.IsHost)
      {
        InstantiationBatcher.Update();
        ONI_Together.Networking.Packets.World.AttributeLevelsSyncManager.HostUpdate();
        if (!CellDeltaSyncer.Enabled)
          WorldUpdateBatcher.Update();
      }
    }
  }

  /// <summary>
  /// Patch Game.OnSpawn to handle client reconnection after world load
  /// </summary>
  [HarmonyPatch(typeof(Game), nameof(Game.OnSpawn))]
  public static class GameOnSpawnPatch
  {
    public static void Postfix()
    {
      using var _ = Profiler.Scope();

      DebugConsole.Log($"[GamePatch] Game.OnSpawn fired. ClientState={GameClient.State}, HasCachedConnection={GameClient.HasCachedConnection()}, IsHost={MultiplayerSession.IsHost}, HardSync={GameClient.IsHardSyncInProgress}");

      // Handle client reconnection after world is fully loaded
      // This is triggered AFTER the game world is completely initialized,
      // which is much safer than OnPostSceneLoaded which fires during unload

      // Check if we have cached connection info waiting to reconnect
      // Note: Can't use IsClient here because InSession is false after disconnect
      // Instead check for cached connection and ensure we're not the host
      if (GameClient.HasCachedConnection() && !MultiplayerSession.IsHost)
      {
        DebugConsole.Log("[GamePatch] World fully loaded, reconnecting to host from cache...");
        GameClient.ReconnectFromCache();
      }

      Game.Instance.gameObject.AddComponent<LogicPortManager>();

      MoveToLocationToolSyncer.RegisterNetId(Game.Instance.gameObject);
      ONI_Together.Networking.OxySync.Components.PlantLifecycleSyncer.RegisterNetId(Game.Instance.gameObject);
      ONI_Together.SharedUniverse.PlayerDefaultsState.Instance?.EnsureSnapshotReadyOnMainThread();
    }
  }
}
