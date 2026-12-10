using HarmonyLib;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Scripts.Creatures;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.Critters
{
	internal class RoverPatches
	{
		[HarmonyPatch(typeof(BaseRoverConfig), nameof(BaseRoverConfig.BaseRover))]
		public static class BaseRoverConfig_BaseRover_Patch
		{
			public static void Postfix(GameObject __result)
			{
				using var _ = Profiler.Scope();

				if (__result == null)
					return;

				__result.AddOrGet<NetworkIdentity>();
				__result.AddOrGet<OxySyncEntityPositionHandler>();
				__result.AddOrGet<AnimStateSyncer>();
				__result.AddOrGet<CreatureMultiplayerInitializer>();
			}
		}

		[HarmonyPatch(typeof(BaseRoverConfig), nameof(BaseRoverConfig.OnSpawn))]
		public static class BaseRoverConfig_OnSpawn_Patch
		{
			public static void Postfix(GameObject inst)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession || inst == null)
					return;
				if (Game.Instance == null || !Game.Instance.isSpawned || GameServerHardSync.IsHardSyncInProgress || SpawnPrefabPacket.ProcessingIncoming)
					return;

				var identity = inst.AddOrGet<NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
				if (identity.NetId == 0 || identity.AnnouncedToClients)
					return;

				identity.AnnouncedToClients = true;
				var prefabTag = inst.PrefabID();
				PacketSender.SendToAllClients(new SpawnPrefabPacket(
					identity.NetId,
					prefabTag.GetHashCode(),
					inst.transform.position,
					prefabTag.Name));
			}
		}

		[HarmonyPatch(typeof(MorbRoverMaker.Instance), nameof(MorbRoverMaker.Instance.SpawnRover))]
		public static class MorbRoverMaker_SpawnRover_Patch
		{
			public static bool Prefix()
			{
				using var _ = Profiler.Scope();

				// The host sends runtime rover creation through BaseRoverConfig_OnSpawn_Patch.
				return !MultiplayerSession.IsClient;
			}
		}
	}
}
