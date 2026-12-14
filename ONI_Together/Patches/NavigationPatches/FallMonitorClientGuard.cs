using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Patches.Navigation
{
	/// <summary>
	/// Client: the host owns the position of every entity with an <see cref="OxySyncEntityPositionHandler"/>, but the
	/// client's RationalAi still runs FallMonitor on its duplicants (perf audit 2026-12-14, A-F1 / P0-1). Every 33 ms of
	/// game time it judged the smoothed, drawn position: a body crossing a stair block mid-jump was "entombed" and
	/// <c>TryEntombedEscape -> MoveToCell</c> teleported it a cell back; a body between floor and ladder was "falling" and
	/// <c>MountLadder</c> snapped it to each ladder cell. The interpolation pulled it forward again the next frame, and so
	/// on until the snap threshold dragged it 4 cells. Counted as MotionStats.FallMonitorWrites (writes that ran) and
	/// FallMonitorBlocked (writes this guard stopped). Fall, entombed and swim anims and status items come from the host.
	/// </summary>
	internal static class FallMonitorClientGuard
	{
		/// <summary>Block the client writes (A-F1, on). False only counts them (the M1 baseline build).</summary>
		internal static bool Block = true;

		internal static bool IsClientSynced(GameObject go, out int category)
		{
			category = (int)EntitySyncCategory.Other;
			if (go == null || !MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
				return false;
			if (!go.TryGetComponent<OxySyncEntityPositionHandler>(out var handler))
				return false;
			category = (int)handler.SyncCategory;
			return true;
		}

		/// <summary>Prefix result for a method that moves the entity: true lets the original run.</summary>
		internal static bool AllowWrite(GameObject go, bool count = true)
		{
			bool synced = IsClientSynced(go, out int category);
			bool inSession = MultiplayerSession.InActiveSession, host = MultiplayerSession.IsHost;
			if (ClientMotionGuards.BlockLocalMotion(inSession, host, synced, Block))
			{
				if (count) MotionStats.FallMonitorBlocked[category]++;
				return false;
			}
			if (count && ClientMotionGuards.CountLocalMotion(inSession, host, synced, Block))
				MotionStats.FallMonitorWrites[category]++;
			return true;
		}

		/// <summary>Prefix result for a check that would start a recovery (ladder, pole, swim): false skips it, answering no.</summary>
		internal static bool AllowCheck(GameObject go, ref bool result)
		{
			if (!Block || !IsClientSynced(go, out _))
				return true;
			result = false;
			return false;
		}
	}

	/// <summary>The falling / entombed judgement itself: on a client-synced entity it is always "standing".</summary>
	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.UpdateFalling))]
	internal static class FallMonitor_UpdateFalling_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance)
		{
			if (!FallMonitorClientGuard.Block || !FallMonitorClientGuard.IsClientSynced(__instance.gameObject, out _))
				return true;
			__instance.sm.isFalling.Set(false, __instance);
			__instance.sm.isEntombed.Set(false, __instance);
			return false;
		}
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), "MoveToCell")]
	internal static class FallMonitor_MoveToCell_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.TryEntombedEscape))]
	internal static class FallMonitor_TryEntombedEscape_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject, count: false);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.LandFloor))]
	internal static class FallMonitor_LandFloor_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.MountLadder))]
	internal static class FallMonitor_MountLadder_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.MountPole))]
	internal static class FallMonitor_MountPole_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.Swim))]
	internal static class FallMonitor_Swim_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), "TeleportInWorld")]
	internal static class FallMonitor_TeleportInWorld_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject, count: false);
	}

	/// <summary>Recover starts an escape transition (TransitionDriver with its override layers) on the client.</summary>
	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.Recover))]
	internal static class FallMonitor_Recover_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.AttemptInitialRecovery))]
	internal static class FallMonitor_AttemptInitialRecovery_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject, count: false);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.CanRecoverToLadder))]
	internal static class FallMonitor_CanRecoverToLadder_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance, ref bool __result) => FallMonitorClientGuard.AllowCheck(__instance.gameObject, ref __result);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.CanRecoverToPole))]
	internal static class FallMonitor_CanRecoverToPole_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance, ref bool __result) => FallMonitorClientGuard.AllowCheck(__instance.gameObject, ref __result);
	}

	[HarmonyPatch(typeof(FallMonitor.Instance), nameof(FallMonitor.Instance.CanRecoverToSwim))]
	internal static class FallMonitor_CanRecoverToSwim_ClientPatch
	{
		private static bool Prefix(FallMonitor.Instance __instance, ref bool __result) => FallMonitorClientGuard.AllowCheck(__instance.gameObject, ref __result);
	}

	/// <summary>
	/// Any local transition on a client-synced entity (the normal path is already stopped by the AdvancePath patch): it
	/// runs TransitionDriver and its layers (play speed, facing, scene layer, splash, ladder germs) and leaves the
	/// navigator "moving" for good.
	/// </summary>
	[HarmonyPatch(typeof(Navigator), nameof(Navigator.BeginTransition))]
	internal static class Navigator_BeginTransition_ClientPatch
	{
		private static bool Prefix(Navigator __instance) => FallMonitorClientGuard.AllowWrite(__instance.gameObject);
	}
}
