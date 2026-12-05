using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Patches.ToolPatches.CopySettings;
using Shared.Profiling;

namespace ONI_Together.Patches.World.SideScreen
{
    /// <summary>
    /// Patches for SingleEntityReceptacle synchronization (planters, incubators selecting items)
    /// </summary>
    [HarmonyPatch(typeof(SingleEntityReceptacle), nameof(SingleEntityReceptacle.OnSpawn))]
    public static class SingleEntityReceptacle_OnSpawn_Patch
    {
        public static void Postfix(SingleEntityReceptacle __instance)
        {
	        using var _ = Profiler.Scope();

            var receptacleIdentity = __instance.gameObject.AddOrGet<NetworkIdentity>();
            receptacleIdentity.RegisterIdentity();
        }
    }

    [HarmonyPatch(typeof(SingleEntityReceptacle), nameof(SingleEntityReceptacle.CreateOrder))]
	public static class SingleEntityReceptacle_CreateOrder_Patch
	{
		public static bool Prefix(SingleEntityReceptacle __instance, Tag entityTag, Tag additionalFilterTag)
		{
			if (!MultiplayerSession.InActiveSession) return true;
			if (MultiplayerSession.IsHost) return true;
			// Keep client's requestedEntityTag in sync (needed by CopyBuildingSettings / PlantablePlot.OnCopySettings
			// and side screens) while skipping local fetch chore creation on clients.
			if (__instance != null)
			{
				__instance.requestedEntityTag = entityTag;
				__instance.requestedEntityAdditionalFilterTag = additionalFilterTag;
				if (!entityTag.IsValid)
					__instance.SetPreview(Tag.Invalid);
			}
			return false;
		}

		public static void Postfix(SingleEntityReceptacle __instance, Tag entityTag, Tag additionalFilterTag)
		{
			using var _ = Profiler.Scope();

            if (BuildingConfigPacket.IsApplyingPacket || CopySettingsToolPatch.IsClientCopyInProgress) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.IsNullOrDestroyed()) return;
			if (!MultiplayerSession.IsHost && !entityTag.IsValid) return;

            var identity = __instance.gameObject.GetComponent<NetworkIdentity>();
			if (!identity)
				return;

            var packetEntity = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("ReceptacleEntityTag"),
				Value = 0,
				ConfigType = BuildingConfigType.String,
				StringValue = entityTag.IsValid ? entityTag.Name : ""
			};

            var packetFilter = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("ReceptacleFilterTag"),
				Value = 0,
				ConfigType = BuildingConfigType.String,
				StringValue = additionalFilterTag.IsValid ? additionalFilterTag.Name : ""
			};

            if (MultiplayerSession.IsHost)
			{
				PacketSender.SendToAllClients(packetEntity);
				PacketSender.SendToAllClients(packetFilter);
			}
			else
			{
				PacketSender.SendToHost(packetEntity);
				PacketSender.SendToHost(packetFilter);
			}
        }
    }

	[HarmonyPatch(typeof(SingleEntityReceptacle), nameof(SingleEntityReceptacle.CancelActiveRequest))]
	public static class SingleEntityReceptacle_CancelActiveRequest_Patch
	{
		public static bool Prefix(SingleEntityReceptacle __instance)
		{
			if (!MultiplayerSession.InActiveSession) return true;
			if (MultiplayerSession.IsHost) return true;
			if (__instance != null)
			{
				__instance.requestedEntityTag = Tag.Invalid;
				__instance.requestedEntityAdditionalFilterTag = Tag.Invalid;
				__instance.SetPreview(Tag.Invalid);
			}
			return false; // Client: skip fetch chore cancellation, let host handle it
		}

		public static void Postfix(SingleEntityReceptacle __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket || CopySettingsToolPatch.IsClientCopyInProgress) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.IsNullOrDestroyed()) return;

            var identity = __instance.gameObject.GetComponent<NetworkIdentity>();
			if (!identity)
				return;

            var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("ReceptacleCancelRequest"),
				Value = 1f,
				ConfigType = BuildingConfigType.Float
			};

            if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
        }
    }
}
