using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using Shared.Sync;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	internal static class IncubatorPatches_State
	{
		internal static int StoreBabyDepth;
		private static readonly Dictionary<int, (float Incubation, bool HasSongBuff, float NextCheckTime)> LastSynced =
			new Dictionary<int, (float, bool, float)>();

		internal static void CheckAndBroadcast(EggIncubator incubator)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers)
				return;
			if (incubator == null || incubator.IsNullOrDestroyed())
				return;
			var occ = incubator.Occupant;
			if (occ == null || occ.IsNullOrDestroyed() || !occ.HasTag(GameTags.Egg))
				return;

			var smi = occ.GetSMI<IncubationMonitor.Instance>();
			if (smi == null || smi.incubation == null)
				return;

			int id = incubator.GetInstanceID();
			float now = Time.unscaledTime;
			float val = smi.incubation.value;
			bool hasSong = smi.HasSongBuff();

			bool hadPrev = LastSynced.TryGetValue(id, out var prev);
			if (hadPrev && prev.HasSongBuff == hasSong && now < prev.NextCheckTime)
				return;

			if (!ReceptacleSyncRules.ShouldBroadcastIncubatorState(hadPrev, prev.Incubation, prev.HasSongBuff, val, hasSong))
			{
				LastSynced[id] = (prev.Incubation, prev.HasSongBuff, now + 3f);
				return;
			}

			LastSynced[id] = (val, hasSong, now + 3f);
			ReceptacleOccupantPacket.BroadcastIncubatorState(incubator);
		}

		internal static void Forget(EggIncubator incubator)
		{
			if (incubator != null)
				LastSynced.Remove(incubator.GetInstanceID());
		}

		internal static void ClearAll() => LastSynced.Clear();
	}

	/// <summary>
	/// Patches for EggIncubator and IncubatorSideScreen synchronization.
	/// </summary>
	[HarmonyPatch(typeof(EggIncubator), nameof(EggIncubator.OnCopySettings))]
	public static class EggIncubator_OnCopySettings_Patch
	{
		public static void Postfix(EggIncubator __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket || ReceptacleOccupantPacket.IsApplying) return;
			if (!MultiplayerSession.InActiveSession) return;

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("IncubatorAutoReplace"),
				Value = __instance.autoReplaceEntity ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}
	}

	/// <summary>
	/// Client: EggIncubator.OnOperationalChanged drops storage whenever occupyingObject == null.
	/// Suppress on clients so transient operational updates never dump eggs onto the floor.
	/// </summary>
	[HarmonyPatch(typeof(EggIncubator), "OnOperationalChanged")]
	public static class EggIncubator_OnOperationalChanged_ClientPatch
	{
		public static bool Prefix() => !MultiplayerSession.IsClient;
	}

	/// <summary>
	/// Client: prevent transient StorageReconciler updates from falsely clearing the incubator occupant.
	/// Host broadcasts authoritative Clear packets via SingleEntityReceptacle_ClearOccupant_Patch.
	/// </summary>
	[HarmonyPatch(typeof(EggIncubator), "OnStorageChange")]
	public static class EggIncubator_OnStorageChange_ClientPatch
	{
		public static bool Prefix() => !MultiplayerSession.IsClient || ReceptacleOccupantPacket.IsApplying;
	}

	/// <summary>
	/// Client: never create local EggSing chores (host-authoritative).
	/// </summary>
	[HarmonyPatch(typeof(EggIncubator), "UpdateChore")]
	public static class EggIncubator_UpdateChore_ClientPatch
	{
		public static bool Prefix() => !MultiplayerSession.IsClient;
	}

	/// <summary>
	/// Client: EggIncubator overrides OrderRemoveOccupant without calling base; redirect to host.
	/// </summary>
	[HarmonyPatch(typeof(EggIncubator), nameof(EggIncubator.OrderRemoveOccupant))]
	public static class EggIncubator_OrderRemoveOccupant_ClientPatch
	{
		public static bool Prefix(EggIncubator __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || ReceptacleOccupantPacket.IsApplying)
				return true;

			SingleEntityReceptacle_OrderRemoveOccupant_Patch.SendClientRemoveRequest(__instance);
			return false;
		}
	}

	/// <summary>
	/// Host: when an egg hatches inside an EggIncubator, broadcast the hatched baby's spawn FIRST
	/// (so clients have the baby under host's NetId) and then broadcast StoreBaby.
	/// </summary>
	[HarmonyPatch(typeof(EggIncubator), nameof(EggIncubator.StoreBaby))]
	public static class EggIncubator_StoreBaby_Patch
	{
		public static bool Prefix(GameObject baby, out bool __state)
		{
			__state = false;
			if (MultiplayerSession.IsClient && !ReceptacleOccupantPacket.IsApplying)
				return false;

			// Broadcast baby creature spawn BEFORE EggIncubator.StoreBaby calls storage.Store(baby)
			// so the reliable ordered channel always creates the active baby on clients before
			// ReceptacleOccupantPacket(StoreBaby) binds it inside the incubator, and StorageStorePatch
			// never runs ahead of SpawnPrefabPacket.
			if (MultiplayerSession.IsHostInSession && baby != null && !baby.IsNullOrDestroyed())
			{
				if (!baby.TryGetComponent<NetworkIdentity>(out var existing) || !existing.AnnouncedToClients)
					SpawnUtils.BroadcastSpawn(baby, isActive: true);
			}

			IncubatorPatches_State.StoreBabyDepth++;
			__state = true;
			return true;
		}

		public static void Postfix(EggIncubator __instance, GameObject baby, bool __state)
		{
			using var _ = Profiler.Scope();
			if (!__state || !MultiplayerSession.IsHostInSession || __instance == null || baby == null || baby.IsNullOrDestroyed())
				return;

			if (!baby.TryGetComponent<NetworkIdentity>(out var existing) || !existing.AnnouncedToClients)
				SpawnUtils.BroadcastSpawn(baby, isActive: true);

			ReceptacleOccupantPacket.BroadcastStoreBaby(__instance, baby);
		}

		public static void Finalizer(bool __state)
		{
			if (__state && IncubatorPatches_State.StoreBabyDepth > 0)
				IncubatorPatches_State.StoreBabyDepth--;
		}
	}

	/// <summary>
	/// Host: when a rancher finishes lullabying an egg, sync the "EggSong" buff and incubation progress immediately.
	/// </summary>
	[HarmonyPatch(typeof(EggIncubatorWorkable), "OnCompleteWork")]
	public static class EggIncubatorWorkable_OnCompleteWork_Patch
	{
		public static void Postfix(EggIncubatorWorkable __instance)
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsHostInSession || __instance == null)
				return;
			var incubator = __instance.GetComponent<EggIncubator>();
			if (incubator != null && incubator.Occupant != null)
				ReceptacleOccupantPacket.BroadcastIncubatorState(incubator);
		}
	}

	[HarmonyPatch(typeof(EggIncubator), nameof(EggIncubator.Sim1000ms))]
	public static class EggIncubator_Sim1000ms_Patch
	{
		public static void Postfix(EggIncubator __instance)
		{
			IncubatorPatches_State.CheckAndBroadcast(__instance);
		}
	}

	[HarmonyPatch(typeof(EggIncubator), "OnCleanUp")]
	public static class EggIncubator_OnCleanUp_Patch
	{
		public static void Prefix(EggIncubator __instance)
		{
			IncubatorPatches_State.Forget(__instance);
		}
	}

	[HarmonyPatch(typeof(IncubatorSideScreen), nameof(IncubatorSideScreen.SetTarget))]
	public static class IncubatorSideScreen_SetTarget_Patch
	{
		public static void Postfix(IncubatorSideScreen __instance, GameObject target)
		{
			using var _ = Profiler.Scope();

			if (target == null) return;

			var incubator = target.GetComponent<EggIncubator>();
			if (incubator == null) return;

			var originalOnClick = __instance.continuousToggle.onClick;

			__instance.continuousToggle.onClick = delegate
			{
				originalOnClick?.Invoke();

				if (BuildingConfigPacket.IsApplyingPacket || ReceptacleOccupantPacket.IsApplying) return;
				if (!MultiplayerSession.InActiveSession) return;

				var identity = incubator.gameObject.AddOrGet<NetworkIdentity>();
				identity.RegisterIdentity();

				var packet = new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(incubator.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32("IncubatorAutoReplace"),
					Value = incubator.autoReplaceEntity ? 1f : 0f,
					ConfigType = BuildingConfigType.Boolean
				};

				if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
				else PacketSender.SendToHost(packet);
			};
		}
	}
}
