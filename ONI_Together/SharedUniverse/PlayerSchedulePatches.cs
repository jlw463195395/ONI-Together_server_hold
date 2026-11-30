using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Social;

namespace ONI_Together.SharedUniverse
{
	/// <summary>M6 per-player schedule hooks; all no-ops in shared mode except the owner bookkeeping of new schedules.</summary>
	internal static class PlayerSchedulePatches
	{
		/// <summary>A new duplicant joins the home schedule of its world's owner (vanilla: the first schedule). Bionics keep
		/// vanilla's bionic default schedule. Every peer decides the same, so a client keeps its choice local.</summary>
		[HarmonyPatch(typeof(ScheduleManager), "OnAddDupe")]
		internal static class ScheduleManager_OnAddDupe_Patch
		{
			public static bool Prefix(MinionIdentity minion)
			{
				var state = PlayerScheduleState.Instance;
				if (state == null || minion == null || !state.IsPerPlayer)
					return true;
				var dupe = minion.GetComponent<Schedulable>();
				if (dupe == null || dupe.GetSchedule() != null)
					return true;
				if (minion.model == GameTags.Minions.Models.Bionic)
				{
					// Vanilla creates a Bionic default schedule on the first bionic dupe; if a client does
					// that locally before the host's ScheduleAddPacket arrives, both peers broadcast it and
					// swap schedule indices. Keep the bionic dupe on schedules[0] locally until the host's
					// ScheduleAddPacket + ScheduleAssignmentPacket arrive.
					if (MultiplayerSession.IsClient && MultiplayerSession.InActiveSession)
					{
						var schedules = ScheduleManager.Instance?.schedules;
						if (schedules != null && schedules.Count > 0)
							state.Move(dupe, schedules[0], broadcast: false);
						return false;
					}
					return true;
				}
				var home = state.HomeScheduleOf(PerPlayerOwnership.OwnerOf(minion.gameObject));
				if (home == null)
					return true;
				state.Move(dupe, home, broadcast: state.IsAuthority);
				return false;
			}
		}

		/// <summary>Vanilla moves a deleted schedule's duplicants to the first schedule; per player they go to their owner's home schedule.</summary>
		[HarmonyPatch(typeof(ScheduleManager), nameof(ScheduleManager.DeleteSchedule))]
		internal static class ScheduleManager_DeleteSchedule_Patch
		{
			public static void Prefix(Schedule schedule, out List<Schedulable> __state)
			{
				__state = null;
				if (schedule == null || !PlayerScheduleState.Active)
					return;
				__state = new List<Schedulable>();
				foreach (var r in schedule.GetAssigned())
					if (r?.Get() != null)
						__state.Add(r.Get());
			}

			public static void Postfix(Schedule schedule, List<Schedulable> __state)
			{
				var state = PlayerScheduleState.Instance;
				var manager = ScheduleManager.Instance;
				if (__state == null || state == null || manager == null || manager.schedules.Contains(schedule))
					return;
				state.SetOwnerLocal(schedule, null, refresh: false);
				foreach (var dupe in __state)
				{
					var home = state.HomeScheduleOf(PerPlayerOwnership.OwnerOf(dupe.gameObject));
					if (home != null)
						state.Move(dupe, home, broadcast: false);
				}
				ScheduleUi.Refresh();
			}
		}

		[HarmonyPatch(typeof(ScheduleManager), "OnSpawn")]
		internal static class ScheduleManager_OnSpawn_Patch
		{
			public static void Postfix() => _ = PlayerScheduleState.Instance?.IsPerPlayer;
		}

		[HarmonyPatch(typeof(ScheduleManager), nameof(ScheduleManager.Sim33ms))]
		internal static class ScheduleManager_Sim33ms_Patch
		{
			public static void Postfix() => PlayerScheduleState.Instance?.HostTick();
		}

		// ---- screen -----------------------------------------------------------------------------------

		[HarmonyPatch(typeof(ScheduleScreen), "OnSpawn")]
		internal static class ScheduleScreen_OnSpawn_Patch
		{
			public static void Postfix() => ScheduleUi.Refresh();
		}

		[HarmonyPatch(typeof(ScheduleScreen), "OnSchedulesChanged")]
		internal static class ScheduleScreen_OnSchedulesChanged_Patch
		{
			public static void Postfix() => ScheduleUi.Refresh();
		}

		[HarmonyPatch(typeof(ScheduleScreen), "OnShow")]
		internal static class ScheduleScreen_OnShow_Patch
		{
			public static void Postfix(bool show)
			{
				if (show)
					ScheduleUi.Refresh();
			}
		}

		[HarmonyPatch(typeof(ScheduleScreen), "OnAddScheduleClick")]
		internal static class ScheduleScreen_OnAddScheduleClick_Patch
		{
			public static void Prefix() => ScheduleUi.BeginScreenCreate(null);
			public static void Finalizer() => ScheduleUi.EndScreenCreate();
		}

		[HarmonyPatch(typeof(ScheduleScreenEntry), "DuplicateSchedule")]
		internal static class ScheduleScreenEntry_DuplicateSchedule_Patch
		{
			public static void Prefix(ScheduleScreenEntry __instance) => ScheduleUi.BeginScreenCreate(PlayerScheduleState.Instance?.OwnerOf(__instance?.schedule));
			public static void Finalizer() => ScheduleUi.EndScreenCreate();
		}
	}
}
