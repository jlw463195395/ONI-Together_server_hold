using HarmonyLib;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Social;
using System.Collections.Generic;
using Shared.Profiling;

namespace ONI_Together.Patches.Social
{
	// Sync assignments (Minion -> Schedule)
	[HarmonyPatch(typeof(Schedule), "Assign")]
	public static class ScheduleAssignPatch
	{
		public static void Postfix(Schedule __instance, Schedulable schedulable)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession) return;
			if (ScheduleAssignmentPacket.IsApplying || ScheduleDeletePacket.IsApplying) return;

			var identity = schedulable != null ? schedulable.GetComponent<NetworkIdentity>() : null;
			int netId = identity != null ? identity.NetId : 0;
			if (netId == 0)
			{
				// Newly spawned duplicants (especially Bionics via MinionStartingStats.Deliver / HomeClaimService)
				// trigger Schedule.Assign before NetworkIdentity.OnSpawn registers them. Defer until NetId != 0.
				if (MultiplayerSession.IsHost && identity != null)
				{
					var targetDupe = schedulable;
					ONI_Together.Patches.Duplicant.SendWhenRegistered.Schedule(identity, "schedule:assign", () =>
					{
						if (targetDupe == null) return;
						var currentSchedule = targetDupe.GetSchedule();
						int currentIndex = currentSchedule != null ? currentSchedule.GetScheduleIndex() : -1;
						if (currentIndex != -1 && identity.NetId != 0)
						{
							PacketSender.SendToAllClients(new ScheduleAssignmentPacket
							{
								NetId = identity.NetId,
								ScheduleIndex = currentIndex
							});
						}
					});
				}
				return;
			}

			int index = __instance.GetScheduleIndex();
			if (index != -1)
			{
				var packet = new ScheduleAssignmentPacket
				{
					NetId = netId,
					ScheduleIndex = index
				};

				PacketSender.SendToAllOtherPeers(packet);
			}
		}
	}

	[HarmonyPatch(typeof(Schedule), "ShiftTimetable")]
	public static class Schedule_ShiftTimetable_Patch
	{
		static void Postfix(Schedule __instance, bool up, int timetableToShiftIdx, bool __result)
		{
			using var _ = Profiler.Scope();

			if (!__result)
				return;

			if (!MultiplayerSession.InActiveSession)
				return;

			if (ScheduleRowPacket.IsApplying)
				return;

			int scheduleIndex = __instance.GetScheduleIndex();
			if (scheduleIndex == -1)
				return;

			ScheduleRowPacket packet = new ScheduleRowPacket()
			{
				ScheduleIndex = scheduleIndex,
				Action = up ? ScheduleRowPacket.RowAction.SHIFT_UP : ScheduleRowPacket.RowAction.SHIFT_DOWN,
				TimetableToIndex = timetableToShiftIdx
			};
			PacketSender.SendToAllOtherPeers(packet);
		}
	}

    [HarmonyPatch(typeof(Schedule), "RotateBlocks")]
    public static class Schedule_RotateBlocks_Patch
    {
        static void Postfix(Schedule __instance, bool directionLeft, int timetableToRotateIdx)
        {
	        using var _ = Profiler.Scope();

            if (!MultiplayerSession.InActiveSession)
                return;

            if (ScheduleRowPacket.IsApplying)
                return;

            int scheduleIndex = __instance.GetScheduleIndex();
            if (scheduleIndex == -1)
                return;

            ScheduleRowPacket packet = new ScheduleRowPacket()
            {
                ScheduleIndex = scheduleIndex,
                Action = directionLeft ? ScheduleRowPacket.RowAction.ROTATE_LEFT : ScheduleRowPacket.RowAction.ROTATE_RIGHT,
                TimetableToIndex = timetableToRotateIdx
            };
            PacketSender.SendToAllOtherPeers(packet);
        }
    }
}
