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
		public sealed class CallState
		{
			public GameObject Suit;
			public bool Began;
		}

		public static void Prefix(SuitLocker __instance, out CallState __state)
		{
			__state = new CallState();
			try
			{
				var outfit = __instance != null && !__instance.IsNullOrDestroyed() ? __instance.GetStoredOutfit() : null;
				__state.Suit = outfit != null ? outfit.gameObject : null;
				SuitLockerEquipPacket.BeginHostCall();
				__state.Began = true;
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SuitLocker_EquipTo_Patch] Prefix failed: {ex.Message}");
			}
		}

		public static void Postfix(SuitLocker __instance, Equipment equipment, CallState __state)
		{
			if (__state == null || __state.Suit == null || !MultiplayerSession.IsHostInSession) return;
			SuitLockerEquipPacket.Send(__instance, equipment, true, __state.Suit);
			SuitTankSyncManager.PushNow(__state.Suit);
		}

		public static void Finalizer(CallState __state)
		{
			if (__state != null && __state.Began)
				SuitLockerEquipPacket.EndHostCall();
		}
	}

	[HarmonyPatch(typeof(SuitLocker), nameof(SuitLocker.UnequipFrom))]
	public static class SuitLocker_UnequipFrom_Patch
	{
		public sealed class CallState
		{
			public GameObject Suit;
			public bool Began;
		}

		public static void Prefix(Equipment equipment, out CallState __state)
		{
			__state = new CallState();
			try
			{
				var suit = equipment != null && !equipment.IsNullOrDestroyed() ? equipment.GetAssignable(Db.Get().AssignableSlots.Suit) : null;
				__state.Suit = suit != null ? suit.gameObject : null;
				SuitLockerEquipPacket.BeginHostCall();
				__state.Began = true;
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SuitLocker_UnequipFrom_Patch] Prefix failed: {ex.Message}");
			}
		}

		public static void Postfix(SuitLocker __instance, Equipment equipment, CallState __state)
		{
			if (__state == null || __state.Suit == null || !MultiplayerSession.IsHostInSession) return;
			SuitLockerEquipPacket.Send(__instance, equipment, false, __state.Suit);
			// A worn-out suit is being destroyed (its cleanup packet removes it); a returned one is in the locker.
			if (!__state.Suit.IsNullOrDestroyed() && __state.Suit.TryGetComponent<Pickupable>(out var pickupable) && pickupable.storage != null)
				SuitTankSyncManager.PushNow(__state.Suit);
		}

		public static void Finalizer(CallState __state)
		{
			if (__state != null && __state.Began)
				SuitLockerEquipPacket.EndHostCall();
		}
	}

	// Lockers are addressed by NetId (suit state, storage packets); give every one its deterministic id at spawn.
	[HarmonyPatch(typeof(SuitLocker), "OnSpawn")]
	public static class SuitLocker_OnSpawn_IdentityPatch
	{
		public static void Postfix(SuitLocker __instance)
		{
			if (__instance == null || __instance.IsNullOrDestroyed() || __instance.destroyed)
				return;
			try
			{
				__instance.gameObject.GetNetIdentity();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SuitLocker_OnSpawn_IdentityPatch] failed: {ex.Message}");
			}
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
