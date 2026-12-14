using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Animation;
using ONI_Together.Networking.Packets.World;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;
using static RancherChore;
using static WorkerBase;
using static ClusterTelescope;

namespace ONI_Together.Patches.DuplicantActions
{
	internal class StandardWorker_Patches
	{

		[HarmonyPatch(typeof(StandardWorker), nameof(StandardWorker.StartWork))]
		public class StandardWorker_StartWork_Patch
		{
			// SKIP WORKABLE
			private static Type[] workablesToSkip =
			{
                typeof(DefragmentationZone),
                typeof(LiquidPumpingStation),
				typeof(IceKettleWorkable),
				typeof(Sleepable),
				typeof(Bottler),
				typeof(ClusterTelescopeIdentifyMeteorWorkable),
				typeof(Edible),
				typeof(Pickupable)
            };

			public static void Postfix(StandardWorker __instance, StartWorkInfo start_work_info)
			{
				using var _ = Profiler.Scope();

				if (__instance.IsNullOrDestroyed())
					return;

				if (start_work_info.IsNullOrDestroyed())
					return;

				if (!Utils.IsHostMinion(__instance))
					return;

				foreach (Type workableType in workablesToSkip)
				{
                    if (start_work_info.workable.GetType() == workableType)
                    {
                        // Picking things up is not mirrored with StartWork, so clients receive its multitool laser only.
                        if (start_work_info.workable is Pickupable && __instance.smi is MultitoolController.Instance multitool)
                            PacketSender.SendToAllClients(new MultiToolSyncPacket(__instance, multitool));
                        return;
                    }
                }

				var workableId = start_work_info.workable != null ? start_work_info.workable.GetExistingNetIdentity() : null;
				if (workableId == null || workableId.NetId == 0)
					return;

				// A repair errand's material storage is host only: no client can start work on it (2026-12-15 lookups).
				if (ONI_Together.Networking.Synchronization.StorageReconciler.IsHostOnlyHelper(start_work_info.workable.gameObject))
					return;

                PacketSender.SendToAllClients(new StandardWorker_WorkingState_Packet(__instance, start_work_info.workable, true));
			}

			internal static bool IsSkippedWorkable(Workable workable)
			{
				if (workable == null) return true;
				var type = workable.GetType();
				for (int i = 0; i < workablesToSkip.Length; i++)
					if (workablesToSkip[i] == type) return true;
				return false;
			}
		}

		[HarmonyPatch(typeof(StandardWorker), nameof(StandardWorker.StopWork))]
		public class StandardWorker_StopWork_Patch
		{
			public static void Prefix(StandardWorker __instance)
			{
				using var _ = Profiler.Scope();

				if (__instance.IsNullOrDestroyed())
					return;

				if (!Utils.IsHostMinion(__instance))
					return;

				var workable = __instance.GetWorkable();
				if (workable == null || workable.IsNullOrDestroyed())
					return;

				// Not for the host-only repair material storage either: its start-work is not sent, so there is no bar to hide.
				if (workable is not Edible && workable is not Pickupable
					&& !ONI_Together.Networking.Synchronization.StorageReconciler.IsHostOnlyHelper(workable.gameObject))
				{
					var workableId = workable.GetExistingNetIdentity();
					if (workableId != null && workableId.NetId != 0)
						PacketSender.SendToAllClients(WorkableProgressPacket.CreateHidden(workable), PacketSendMode.ReliableImmediate);
				}

				if (workable.TryGetComponent<ComplexFabricator>(out var fabricator) && fabricator != null && !fabricator.IsNullOrDestroyed())
				{
					var fabId = fabricator.GetExistingNetIdentity();
					if (fabId != null && fabId.NetId != 0)
						PacketSender.SendToAllClients(WorkableProgressPacket.CreateComplexFabricator(fabricator, showProgressBar: false), PacketSendMode.ReliableImmediate);
				}
			}

			public static void Postfix(StandardWorker __instance)
			{
				using var _ = Profiler.Scope();

				if (__instance.IsNullOrDestroyed())
					return;

				if (!Utils.IsHostMinion(__instance))
					return;

				PacketSender.SendToAllClients(new StandardWorker_WorkingState_Packet(__instance,null, false));
			}
		}

		/// <summary>
		/// StandardWorker.Work invokes CompleteWork() directly on normal completion without calling StopWork().
		/// Broadcast WorkableProgressPacket.CreateHidden BEFORE Workable.CompleteWork resets workTimeRemaining
		/// so clients hide progress bars cleanly and receive PercentComplete == 1.0f.
		/// </summary>
		[HarmonyPatch(typeof(StandardWorker), nameof(StandardWorker.CompleteWork))]
		public class StandardWorker_CompleteWork_Patch
		{
			public static void Prefix(StandardWorker __instance)
			{
				using var _ = Profiler.Scope();

				if (__instance.IsNullOrDestroyed() || !Utils.IsHostMinion(__instance))
					return;

				var workable = __instance.GetWorkable();
				if (workable == null || workable.IsNullOrDestroyed())
					return;

				// Not for the host-only repair material storage either: its start-work is not sent, so there is no bar to hide.
				if (workable is not Edible && workable is not Pickupable
					&& !ONI_Together.Networking.Synchronization.StorageReconciler.IsHostOnlyHelper(workable.gameObject))
				{
					var workableId = workable.GetExistingNetIdentity();
					if (workableId != null && workableId.NetId != 0)
						PacketSender.SendToAllClients(WorkableProgressPacket.CreateHidden(workable), PacketSendMode.ReliableImmediate);
				}

				if (workable.TryGetComponent<ComplexFabricator>(out var fabricator) && fabricator != null && !fabricator.IsNullOrDestroyed())
				{
					var fabId = fabricator.GetExistingNetIdentity();
					if (fabId != null && fabId.NetId != 0)
						PacketSender.SendToAllClients(WorkableProgressPacket.CreateComplexFabricator(fabricator, showProgressBar: false), PacketSendMode.ReliableImmediate);
				}
			}

			public static void Postfix(StandardWorker __instance)
			{
				using var _ = Profiler.Scope();

				if (__instance.IsNullOrDestroyed() || !Utils.IsHostMinion(__instance))
					return;

				// CompleteWork goes through InternalStopWork rather than StopWork, so broadcast stop explicitly
				// to clear client multitool lasers and work poses immediately on completion.
				PacketSender.SendToAllClients(new StandardWorker_WorkingState_Packet(__instance, null, false));
			}
		}

		/// <summary>
		/// Host: sends currently working duplicants' active workable / multitool states to a newly ready
		/// or hard-synced client so in-progress work lasers and poses converge on the first frame.
		/// </summary>
		internal static void SendActiveWorkersSnapshotToPlayer(ulong playerId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;
			var minions = global::Components.LiveMinionIdentities?.Items;
			if (minions == null)
				return;

			for (int i = 0; i < minions.Count; i++)
			{
				var minion = minions[i];
				if (minion == null || minion.gameObject == null || !minion.TryGetComponent<StandardWorker>(out var worker) || worker == null)
					continue;
				if (worker.state != StandardWorker.State.Working)
					continue;
				var workable = worker.GetWorkable();
				if (workable == null || workable.IsNullOrDestroyed())
					continue;

				if (workable is Pickupable)
				{
					if (worker.smi is MultitoolController.Instance mt)
						PacketSender.SendToPlayer(playerId, new MultiToolSyncPacket(worker, mt));
					continue;
				}

				if (StandardWorker_StartWork_Patch.IsSkippedWorkable(workable))
					continue;

				var workableId = workable.GetExistingNetIdentity();
				if (workableId == null || workableId.NetId == 0)
					continue;

				PacketSender.SendToPlayer(playerId, new StandardWorker_WorkingState_Packet(worker, workable, true));
			}
		}
	}
}
