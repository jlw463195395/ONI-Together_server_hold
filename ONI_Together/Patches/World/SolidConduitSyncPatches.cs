using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using Shared.Profiling;
using Shared.Sync;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Shared state tracking items currently riding on SolidConduitFlow rails and host-side solid rail
	/// transfer frames (SolidConduitDispenser / SolidConduitBridge / LimitValve / ElementFilter).
	/// </summary>
	public static class SolidConduitSyncHelper
	{
		/// <summary>
		/// Host-only recursion counter active while SolidConduitDispenser, SolidConduitBridge (incl. SolidLogicValve
		/// and SolidLimitValve), or a solid ElementFilter splits/moves an item onto or across solid conveyor rails.
		/// </summary>
		public static int InSolidConduitTransferDepth;

		private static readonly HashSet<Pickupable> OnRailPickupables = new HashSet<Pickupable>();

		internal static void MarkOnRail(Pickupable item)
		{
			if (item != null)
				OnRailPickupables.Add(item);
		}

		internal static void UnmarkOnRail(Pickupable item)
		{
			if (item != null)
				OnRailPickupables.Remove(item);
		}

		public static void ResetOnLevelLoad()
		{
			InSolidConduitTransferDepth = 0;
			OnRailPickupables.Clear();
		}

		/// <summary>
		/// True when <paramref name="item"/> is currently riding inside SolidConduitFlow (either explicitly tracked
		/// or carrying GameTags.Stored with storage == null, which in vanilla ONI is set exclusively by
		/// SolidConduitFlow.AddPickupable / SetContents via GameHashes.OnStore + BoxedBools.True).
		/// </summary>
		public static bool IsOnSolidConduit(Pickupable item)
		{
			if (item == null)
				return false;
			if (OnRailPickupables.Contains(item))
				return true;
			return item.storage == null
				&& item.KPrefabID != null
				&& item.KPrefabID.HasTag(GameTags.Stored);
		}
	}

	/// <summary>
	/// Comprehensive SolidConduitFlow multiplayer patches:
	/// - Skips client-side SolidConduitFlow.Sim200ms so clients follow SolidConduitSyncer cleanly without fighting.
	/// - Drives SolidConduitSyncer on the exact host frame SolidConduitFlow advances a 1.0 s step.
	/// - Suppresses ghost ground-item spawns/announcements during host rail loading/splitting/bridging/filtering,
	///   and cleanly removes previously-announced items on clients when Mass &lt;= 20 kg enters a rail directly.
	/// - Announces real floor drops on host when rails are deconstructed or emptied via Empty Pipe tool, while
	///   blocking client local floor drops of mirrored rail visuals.
	/// - Strips NetworkIdentity from save-deserialized rail items on clients so they can never collide with live
	///   NetworkIdentityRegistry packets.
	/// - Guards ElementFilter.OnConduitTick (all conduit types) and SolidConduitInbox / SolidConduitOutbox local
	///   animation clobbering on clients.
	/// </summary>
	internal static class SolidConduitSyncPatches
	{
		private static bool IsClientInSession() => MultiplayerSession.IsClientOrLoadingMultiplayer;

		[HarmonyPatch(typeof(SolidConduitFlow), nameof(SolidConduitFlow.Sim200ms), new[] { typeof(float) })]
		internal static class SolidConduitFlow_Sim200ms_SyncPatch
		{
			[HarmonyPriority(Priority.First)]
			private static bool Prefix(SolidConduitFlow __instance, float dt, out bool __state)
			{
				__state = MultiplayerSession.IsHostInSession
					&& __instance != null
					&& dt > 0f
					&& (__instance.elapsedTime + dt) >= 1f;
				if (IsClientInSession())
					return false;
				return true;
			}

			private static void Postfix(SolidConduitFlow __instance, bool __state)
			{
				if (__state && __instance != null && MultiplayerSession.IsHostInSession)
					SolidConduitSyncer.Instance?.OnHostSolidConduitTick(__instance);
			}
		}

		[HarmonyPatch(typeof(SolidConduitFlow), nameof(SolidConduitFlow.AddPickupable), new[] { typeof(int), typeof(Pickupable) })]
		internal static class SolidConduitFlow_AddPickupable_Patch
		{
			private static void Postfix(SolidConduitFlow __instance, int cell_idx, Pickupable pickupable)
			{
				using var _ = Profiler.Scope();
				if (__instance == null || pickupable == null || !Grid.IsValidCell(cell_idx))
					return;

				var contents = __instance.GetContents(cell_idx);
				if (!contents.pickupableHandle.IsValid() || __instance.GetPickupable(contents.pickupableHandle) != pickupable)
					return;

				SolidConduitSyncHelper.MarkOnRail(pickupable);

				if (!MultiplayerSession.IsHostInSession)
					return;

				var identity = pickupable.GetExistingNetIdentity();
				if (identity != null && SolidConduitSyncRules.ShouldDestroyOldTrackedItemOnRailEntry(
					identity.NetId, identity.AnnouncedToClients, identity.RemovalBroadcastSent))
				{
					identity.RemovalBroadcastSent = true;
					PacketSender.SendToAllClients(new GroundItemPickedUpPacket { NetId = identity.NetId });
					EntityReconciler.MarkChanged(cell_idx);
				}
			}
		}

		[HarmonyPatch(typeof(SolidConduitFlow), nameof(SolidConduitFlow.SetContents), new[] { typeof(int), typeof(Pickupable) })]
		internal static class SolidConduitFlow_SetContents_Patch
		{
			private static void Postfix(Pickupable pickupable)
			{
				if (pickupable != null)
					SolidConduitSyncHelper.MarkOnRail(pickupable);
			}
		}

		[HarmonyPatch(typeof(SolidConduitFlow), nameof(SolidConduitFlow.RemovePickupable), new[] { typeof(int) })]
		internal static class SolidConduitFlow_RemovePickupable_Patch
		{
			private static void Postfix(Pickupable __result)
			{
				if (__result != null)
					SolidConduitSyncHelper.UnmarkOnRail(__result);
			}
		}

		[HarmonyPatch(typeof(SolidConduitFlow), "DumpPipeContents", new[] { typeof(int) })]
		internal static class SolidConduitFlow_DumpPipeContents_Patch
		{
			private static bool Prefix(SolidConduitFlow __instance, int cell, out Pickupable __state)
			{
				__state = null;
				if (IsClientInSession())
				{
					SolidConduitSyncer.ClearCellOnClient(cell);
					return false;
				}

				if (MultiplayerSession.IsHostInSession && __instance != null && Grid.IsValidCell(cell))
				{
					var contents = __instance.GetContents(cell);
					if (contents.pickupableHandle.IsValid())
						__state = __instance.GetPickupable(contents.pickupableHandle);
				}
				return true;
			}

			private static void Postfix(Pickupable __state)
			{
				if (!MultiplayerSession.IsHostInSession || __state == null)
					return;
				if (__state.gameObject == null || __state.gameObject.IsNullOrDestroyed())
					return;
				if (__state.storage == null && !SolidConduitSyncHelper.IsOnSolidConduit(__state))
					ItemAnnouncements.Announce(__state, ignoreRailTransferGuard: true);
			}
		}

		[HarmonyPatch(typeof(SolidConduitFlow), "DumpPickupable", new[] { typeof(Pickupable) })]
		internal static class SolidConduitFlow_DumpPickupable_Patch
		{
			private static void Postfix(Pickupable pickupable)
			{
				if (!MultiplayerSession.IsHostInSession || pickupable == null)
					return;
				if (pickupable.gameObject == null || pickupable.gameObject.IsNullOrDestroyed())
					return;
				if (pickupable.storage == null && !SolidConduitSyncHelper.IsOnSolidConduit(pickupable))
					ItemAnnouncements.Announce(pickupable, ignoreRailTransferGuard: true);
			}
		}

		[HarmonyPatch(typeof(EmptySolidConduitWorkable), nameof(EmptySolidConduitWorkable.EmptyContents))]
		internal static class EmptySolidConduitWorkable_EmptyContents_HostAnnouncePatch
		{
			private static void Prefix(EmptySolidConduitWorkable __instance, out Pickupable __state)
			{
				__state = null;
				if (!MultiplayerSession.IsHostInSession || __instance == null || Game.Instance?.solidConduitFlow == null)
					return;

				int cell = Grid.PosToCell(__instance.transform.GetPosition());
				if (!Grid.IsValidCell(cell))
					return;

				var flow = Game.Instance.solidConduitFlow;
				var contents = flow.GetContents(cell);
				if (contents.pickupableHandle.IsValid())
					__state = flow.GetPickupable(contents.pickupableHandle);
			}

			private static void Postfix(Pickupable __state)
			{
				if (!MultiplayerSession.IsHostInSession || __state == null)
					return;
				if (__state.gameObject == null || __state.gameObject.IsNullOrDestroyed())
					return;
				if (__state.storage == null && !SolidConduitSyncHelper.IsOnSolidConduit(__state))
					ItemAnnouncements.Announce(__state, ignoreRailTransferGuard: true);
			}
		}

		[HarmonyPatch(typeof(SolidConduitSerializer), nameof(SolidConduitSerializer.Deserialize), new[] { typeof(IReader) })]
		internal static class SolidConduitSerializer_Deserialize_Patch
		{
			private static void Postfix()
			{
				try
				{
					var flow = Game.Instance?.solidConduitFlow;
					if (flow == null)
						return;

					var cells = flow.GetSOAInfo()?.Cells;
					if (cells == null)
						return;

					bool stripClientIds = IsClientInSession();
					for (int i = 0; i < cells.Count; i++)
					{
						var contents = flow.GetContents(cells[i]);
						if (!contents.pickupableHandle.IsValid())
							continue;
						var p = flow.GetPickupable(contents.pickupableHandle);
						if (p == null)
							continue;

						SolidConduitSyncHelper.MarkOnRail(p);
						if (stripClientIds)
							SolidConduitSyncer.StripNetworkIdentity(p.gameObject);
					}
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[SolidConduitSerializer_Deserialize_Patch] {ex.Message}");
				}
			}
		}

		// --- Host transfer depth wrappers (suppress spurious loose SpawnPrefabPacket during rail Take/Add) ---

		[HarmonyPatch(typeof(SolidConduitDispenser), nameof(SolidConduitDispenser.ConduitUpdate), new[] { typeof(float) })]
		internal static class SolidConduitDispenser_ConduitUpdate_HostTransferPatch
		{
			private static void Prefix(out bool __state)
			{
				__state = MultiplayerSession.IsHostInSession;
				if (__state)
					SolidConduitSyncHelper.InSolidConduitTransferDepth++;
			}

			private static void Finalizer(bool __state)
			{
				if (__state && SolidConduitSyncHelper.InSolidConduitTransferDepth > 0)
					SolidConduitSyncHelper.InSolidConduitTransferDepth--;
			}
		}

		[HarmonyPatch(typeof(SolidConduitBridge), nameof(SolidConduitBridge.ConduitUpdate), new[] { typeof(float) })]
		internal static class SolidConduitBridge_ConduitUpdate_HostTransferPatch
		{
			private static void Prefix(out bool __state)
			{
				__state = MultiplayerSession.IsHostInSession;
				if (__state)
					SolidConduitSyncHelper.InSolidConduitTransferDepth++;
			}

			private static void Finalizer(bool __state)
			{
				if (__state && SolidConduitSyncHelper.InSolidConduitTransferDepth > 0)
					SolidConduitSyncHelper.InSolidConduitTransferDepth--;
			}
		}

		// Covers SolidFilter, GasFilter, and LiquidFilter:
		// - On clients: keeps blocked-status indicator updated while blocking local flow transfer & operational fighting.
		// - On host (solid filter only): wraps RemovePickupable/AddPickupable in InSolidConduitTransferDepth.
		[HarmonyPatch(typeof(ElementFilter), "OnConduitTick", new[] { typeof(float) })]
		internal static class ElementFilter_OnConduitTick_SyncPatch
		{
			private static bool Prefix(ElementFilter __instance, out bool __state)
			{
				__state = false;
				if (IsClientInSession())
				{
					if (__instance != null)
						__instance.UpdateConduitBlockedStatus();
					return false;
				}

				if (MultiplayerSession.IsHostInSession && __instance != null && __instance.portInfo.conduitType == ConduitType.Solid)
				{
					SolidConduitSyncHelper.InSolidConduitTransferDepth++;
					__state = true;
				}
				return true;
			}

			private static void Finalizer(bool __state)
			{
				if (__state && SolidConduitSyncHelper.InSolidConduitTransferDepth > 0)
					SolidConduitSyncHelper.InSolidConduitTransferDepth--;
			}
		}

		// --- Client solid-conduit building animation guards (prevent fighting AnimSyncCoordinator / Operational sync) ---

		[HarmonyPatch(typeof(SolidConduitInbox), nameof(SolidConduitInbox.Sim1000ms), new[] { typeof(float) })]
		internal static class SolidConduitInbox_Sim1000ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidConduitOutbox), "UpdateConsuming")]
		internal static class SolidConduitOutbox_UpdateConsuming_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}
	}
}
