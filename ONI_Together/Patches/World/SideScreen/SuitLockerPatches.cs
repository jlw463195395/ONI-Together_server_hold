using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// Patches for Suit Locker (atmo suit, jet suit lockers) synchronization.
	/// </summary>

	// A dupe takes its suit from a locker or returns it through the checkpoint reactables, which only
	// run on the host. Tell the clients which suit moved; nothing inside the call is sent on its own
	// (Storage.Drop's world announcement included), and the suit's whole state follows right after.
	[HarmonyPatch(typeof(SuitLocker), nameof(SuitLocker.EquipTo))]
	public static class SuitLocker_EquipTo_Patch
	{
		public static void Prefix(SuitLocker __instance, out GameObject __state)
		{
			var outfit = __instance.GetStoredOutfit();
			__state = outfit != null ? outfit.gameObject : null;
			SuitLockerEquipPacket.BeginHostCall();
		}

		public static void Postfix(SuitLocker __instance, Equipment equipment, GameObject __state)
		{
			if (__state == null || !MultiplayerSession.IsHostInSession) return;
			SuitLockerEquipPacket.Send(__instance, equipment, true, __state);
			SuitTankSyncManager.PushNow(__state);
		}

		public static void Finalizer() => SuitLockerEquipPacket.EndHostCall();
	}

	[HarmonyPatch(typeof(SuitLocker), nameof(SuitLocker.UnequipFrom))]
	public static class SuitLocker_UnequipFrom_Patch
	{
		public static void Prefix(Equipment equipment, out GameObject __state)
		{
			var suit = equipment != null ? equipment.GetAssignable(Db.Get().AssignableSlots.Suit) : null;
			__state = suit != null ? suit.gameObject : null;
			SuitLockerEquipPacket.BeginHostCall();
		}

		public static void Postfix(SuitLocker __instance, Equipment equipment, GameObject __state)
		{
			if (__state == null || !MultiplayerSession.IsHostInSession) return;
			SuitLockerEquipPacket.Send(__instance, equipment, false, __state);
			// A worn-out suit is being destroyed (its cleanup packet removes it); a returned one is in the locker.
			if (!__state.IsNullOrDestroyed() && __state.TryGetComponent<Pickupable>(out var pickupable) && pickupable.storage != null)
				SuitTankSyncManager.PushNow(__state);
		}

		public static void Finalizer() => SuitLockerEquipPacket.EndHostCall();
	}

	// Lockers are addressed by NetId (suit state, storage packets); give every one its deterministic id at spawn.
	[HarmonyPatch(typeof(SuitLocker), "OnSpawn")]
	public static class SuitLocker_OnSpawn_IdentityPatch
	{
		public static void Postfix(SuitLocker __instance)
		{
			if (__instance != null && !__instance.IsNullOrDestroyed())
				__instance.gameObject.GetNetIdentity();
		}
	}

	[HarmonyPatch(typeof(SuitLocker), nameof(SuitLocker.ConfigRequestSuit))]
	public static class SuitLocker_ConfigRequestSuit_Patch
	{
		public static void Postfix(SuitLocker __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("SuitLockerRequestSuit"),
				Value = 1f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);

			DebugConsole.Log($"[SuitLocker_ConfigRequestSuit_Patch] Synced ConfigRequestSuit on {__instance.name}");
		}
	}

	[HarmonyPatch(typeof(SuitLocker), nameof(SuitLocker.ConfigNoSuit))]
	public static class SuitLocker_ConfigNoSuit_Patch
	{
		public static void Postfix(SuitLocker __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("SuitLockerNoSuit"),
				Value = 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);

			DebugConsole.Log($"[SuitLocker_ConfigNoSuit_Patch] Synced ConfigNoSuit on {__instance.name}");
		}
	}

	[HarmonyPatch(typeof(SuitLocker), nameof(SuitLocker.DropSuit))]
	public static class SuitLocker_DropSuit_Patch
	{
		public static void Postfix(SuitLocker __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("SuitLockerDropSuit"),
				Value = 1f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);

			DebugConsole.Log($"[SuitLocker_DropSuit_Patch] Synced DropSuit on {__instance.name}");
		}
	}
}
