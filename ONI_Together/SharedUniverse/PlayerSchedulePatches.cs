using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Social;
using UnityEngine;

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
			public static bool Prefix(MinionIdentity minion, out bool __state)
			{
				__state = false;
				if (minion == null)
					return true;

				// On clients, spawning a replicated minion must NEVER bounce a ScheduleAssignmentPacket
				// back to the host (which would pull newly claimed/printed dupes back into Schedule 0).
				bool isClient = MultiplayerSession.IsClient && MultiplayerSession.InActiveSession;
				if (isClient && !ScheduleAssignmentPacket.IsApplying)
				{
					ScheduleAssignmentPacket.IsApplying = true;
					__state = true;
				}

				var state = PlayerScheduleState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				var dupe = minion.GetComponent<Schedulable>();
				if (dupe == null || dupe.GetSchedule() != null)
					return true;
				if (minion.model == GameTags.Minions.Models.Bionic)
				{
					// Vanilla creates a single global unowned Bionic schedule on the first bionic dupe.
					// Keep clients on schedules[0] locally until the host's ScheduleAddPacket + ScheduleAssignmentPacket
					// arrive; on the host, create/reuse an owner-tagged 72-block Bionic schedule per player.
					if (isClient)
					{
						var schedules = ScheduleManager.Instance?.schedules;
						if (schedules != null && schedules.Count > 0)
							state.Move(dupe, schedules[0], broadcast: false);
						return false;
					}
					if (state.IsAuthority)
					{
						var bionic = state.GetOrCreateBionicSchedule(PerPlayerOwnership.OwnerOf(minion.gameObject));
						if (bionic != null)
						{
							state.Move(dupe, bionic, broadcast: true);
							return false;
						}
					}
					return true;
				}
				var home = state.HomeScheduleOf(PerPlayerOwnership.OwnerOf(minion.gameObject));
				if (home == null)
				{
					if (isClient)
					{
						var schedules = ScheduleManager.Instance?.schedules;
						if (schedules != null && schedules.Count > 0)
							state.Move(dupe, schedules[0], broadcast: false);
						return false;
					}
					return true;
				}
				state.Move(dupe, home, broadcast: state.IsAuthority);
				return false;
			}

			public static void Finalizer(bool __state)
			{
				if (__state)
					ScheduleAssignmentPacket.IsApplying = false;
			}
		}

		/// <summary>Vanilla moves a deleted schedule's duplicants to the first schedule; per player they go to their owner's home schedule.</summary>
		[HarmonyPatch(typeof(ScheduleManager), nameof(ScheduleManager.DeleteSchedule))]
		internal static class ScheduleManager_DeleteSchedule_Patch
		{
			public struct DeleteState
			{
				public List<Schedulable> Dupes;
				public bool PrevApplying;
				public bool Suppressed;
			}

			public static void Prefix(Schedule schedule, out DeleteState __state)
			{
				__state = default;
				if (schedule == null)
					return;
				// Suppress vanilla's intermediate schedules[0].Assign(dupe) broadcasts on EVERY peer so clients
				// never bounce ScheduleAssignmentPacket(0) back to the host and override the final home schedule.
				__state.PrevApplying = ScheduleAssignmentPacket.IsApplying;
				ScheduleAssignmentPacket.IsApplying = true;
				__state.Suppressed = true;
				if (!PlayerScheduleState.Active)
					return;
				__state.Dupes = new List<Schedulable>();
				foreach (var r in schedule.GetAssigned())
					if (r?.Get() != null)
						__state.Dupes.Add(r.Get());
			}

			public static void Postfix(Schedule schedule, DeleteState __state)
			{
				var state = PlayerScheduleState.Instance;
				var manager = ScheduleManager.Instance;
				if (__state.Dupes == null || state == null || manager == null || manager.schedules.Contains(schedule))
					return;
				state.SetOwnerLocal(schedule, null, refresh: false);
				Schedule fallback = manager.schedules.Count > 0 ? manager.schedules[0] : null;
				foreach (var dupe in __state.Dupes)
				{
					if (dupe == null) continue;
					var home = state.HomeScheduleOf(PerPlayerOwnership.OwnerOf(dupe.gameObject)) ?? fallback;
					if (home == null) continue;
					if (state.IsAuthority && MultiplayerSession.InActiveSession)
					{
						// Temporarily lift suppression to broadcast ONLY the final authoritative target.
						bool saved = ScheduleAssignmentPacket.IsApplying;
						ScheduleAssignmentPacket.IsApplying = false;
						try
						{
							if (dupe.GetSchedule() != home)
							{
								state.Move(dupe, home, broadcast: true);
							}
							else
							{
								int netId = dupe.GetNetId();
								int idx = home.GetScheduleIndex();
								if (netId != 0 && idx != -1)
									PacketSender.SendToAllOtherPeers(new ScheduleAssignmentPacket { NetId = netId, ScheduleIndex = idx });
							}
						}
						finally
						{
							ScheduleAssignmentPacket.IsApplying = saved;
						}
					}
					else
					{
						state.Move(dupe, home, broadcast: false);
					}
				}
				ScheduleUi.Refresh();
			}

			public static void Finalizer(DeleteState __state)
			{
				if (__state.Suppressed)
					ScheduleAssignmentPacket.IsApplying = __state.PrevApplying;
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
			private static bool _pendingRebuild;
			private static Coroutine _rebuildCoroutine;
			private static ScheduleScreen _rebuildOwner;

			internal static void Reset()
			{
				_pendingRebuild = false;
				_rebuildCoroutine = null;
				_rebuildOwner = null;
			}

			internal static void FlushIfPending(ScheduleScreen screen)
			{
				if (!_pendingRebuild || screen == null || !screen.gameObject.activeInHierarchy || ScheduleManager.Instance == null)
					return;
				if (HasActiveRenameInput(screen))
					return;
				_pendingRebuild = false;
				_rebuildCoroutine = null;
				_rebuildOwner = null;
				screen.OnSchedulesChanged(ScheduleManager.Instance.schedules);
			}

			internal static bool HasActiveRenameInput(ScheduleScreen screen)
			{
				if (screen == null || !screen.gameObject.activeInHierarchy || screen.scheduleEntries == null)
					return false;
				for (int i = 0; i < screen.scheduleEntries.Count; i++)
				{
					var entry = screen.scheduleEntries[i];
					var inputGo = entry != null ? entry.GetNameInputField() : null;
					if (inputGo != null && inputGo.activeInHierarchy)
						return true;
				}
				return false;
			}

			public static bool Prefix(ScheduleScreen __instance)
			{
				if (!HasActiveRenameInput(__instance))
					return true;

				_pendingRebuild = true;
				if (_rebuildOwner != __instance || _rebuildOwner == null || !_rebuildOwner.gameObject.activeInHierarchy)
					_rebuildCoroutine = null;
				if (_rebuildCoroutine == null && __instance.gameObject.activeInHierarchy)
				{
					_rebuildOwner = __instance;
					_rebuildCoroutine = __instance.StartCoroutine(DeferredRebuild(__instance));
				}
				return false;
			}

			private static IEnumerator DeferredRebuild(ScheduleScreen screen)
			{
				while (screen != null && screen.gameObject.activeInHierarchy && HasActiveRenameInput(screen))
					yield return null;

				_rebuildCoroutine = null;
				_rebuildOwner = null;
				if (_pendingRebuild && screen != null && screen.gameObject.activeInHierarchy && ScheduleManager.Instance != null)
				{
					_pendingRebuild = false;
					screen.OnSchedulesChanged(ScheduleManager.Instance.schedules);
				}
			}

			public static void Postfix() => ScheduleUi.Refresh();
		}

		[HarmonyPatch(typeof(ScheduleScreen), "OnShow")]
		internal static class ScheduleScreen_OnShow_Patch
		{
			public static void Postfix(ScheduleScreen __instance, bool show)
			{
				if (show)
				{
					ScheduleScreen_OnSchedulesChanged_Patch.FlushIfPending(__instance);
					ScheduleUi.Refresh();
				}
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
