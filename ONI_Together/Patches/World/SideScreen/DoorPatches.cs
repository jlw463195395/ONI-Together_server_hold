using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// Patches for door state synchronization
	/// </summary>

	/// <summary>
	/// Sync door state changes (Open/Close/Auto)
	/// </summary>
	///

	///DO NOT PATCH "Door" DIRECTLY !!

	//[HarmonyPatch(typeof(Door), "QueueStateChange")]
	public static class Door_QueueStateChange_Patch
	{
		public static void Postfix(Door __instance, Door.ControlState nextState)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			SideScreenSyncHelper.SyncDoorState(__instance.gameObject, nextState);
		}
		public static void ExecutePatch()
		{
			using var _ = Profiler.Scope();

			var m_TargetMethod = AccessTools.Method("Door, Assembly-CSharp:QueueStateChange");
			var m_Postfix = AccessTools.Method(typeof(Door_QueueStateChange_Patch), "Postfix");
			MultiplayerMod.Harmony.Patch(m_TargetMethod, null, new HarmonyMethod(m_Postfix));
		}
	}

	/// <summary>
	/// Syncs door state completion from host to clients so pending task icons and
	/// local chores on clients are cleared when a duplicant finishes toggling the door.
	/// </summary>
	public static class Door_OnCompleteWork_Patch
	{
		public static void Postfix(Door __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHostInSession)
				return;
			if (__instance == null || __instance.IsNullOrDestroyed())
				return;

			SideScreenSyncHelper.SyncDoorStateComplete(__instance.gameObject, __instance.CurrentState);
		}

		public static void ExecutePatch()
		{
			using var _ = Profiler.Scope();

			var m_TargetMethod = AccessTools.Method("Door, Assembly-CSharp:OnCompleteWork");
			var m_Postfix = AccessTools.Method(typeof(Door_OnCompleteWork_Patch), "Postfix");
			if (m_TargetMethod != null && m_Postfix != null)
				MultiplayerMod.Harmony.Patch(m_TargetMethod, null, new HarmonyMethod(m_Postfix));
		}
	}

	/// <summary>
	/// Prevents the door melt check from destroying doors on clients.
	/// In singleplayer, Door.Sim200ms checks if the door's cells are still solid
	/// and destroys the door if they're not (e.g., melted by extreme heat).
	/// On clients, the sim cell state is synced from the host and may arrive before
	/// the door chore completes (open/close), causing false-positive melt destruction.
	/// This patch forces do_melt_check to false on clients, preventing the issue.
	/// </summary>
	public static class Door_Sim200ms_Patch
	{
		public static void Prefix(Door __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost && MultiplayerSession.InActiveSession)
			{
				__instance.do_melt_check = false;
			}
		}

		public static void ExecutePatch()
		{
			using var _ = Profiler.Scope();

			var m_Target = AccessTools.Method("Door, Assembly-CSharp:Sim200ms");
			var m_Prefix = AccessTools.Method(typeof(Door_Sim200ms_Patch), "Prefix");
			MultiplayerMod.Harmony.Patch(m_Target, new HarmonyMethod(m_Prefix));
		}
	}

	/// <summary>
	/// Syncs dynamic door open/closed transitions (duplicant passage, automation signal, initial seal)
	/// from host to clients so ManualPressureDoor / PressureDoor sim cells and waterproof flags match.
	/// </summary>
	public static class Door_SetWorldState_Patch
	{
		private static readonly Dictionary<int, bool> LastSentOpenByNetId = new Dictionary<int, bool>();

		public static void ForgetNetId(int netId)
		{
			if (netId != 0)
				LastSentOpenByNetId.Remove(netId);
		}

		public static void ClearCache() => LastSentOpenByNetId.Clear();

		public static void Postfix(Door __instance, bool updateSim)
		{
			using var _ = Profiler.Scope();

			if (!updateSim || !MultiplayerSession.IsHostInSession)
				return;
			if (__instance == null || __instance.IsNullOrDestroyed())
				return;
			HotCellSourcePatches.OnDoorWorldState(__instance); // Slice 3a: door cells + ring are Critical hot cells

			int netId = __instance.GetNetId();
			if (netId == 0)
				return;

			bool isOpen = __instance.IsOpen();
			if (LastSentOpenByNetId.TryGetValue(netId, out bool prev) && prev == isOpen)
				return;

			LastSentOpenByNetId[netId] = isOpen;
			SideScreenSyncHelper.SyncDoorOpenState(__instance.gameObject, isOpen);
		}

		public static void ExecutePatch()
		{
			using var _ = Profiler.Scope();

			var m_TargetMethod = AccessTools.Method("Door, Assembly-CSharp:SetWorldState", new[] { typeof(bool) });
			var m_Postfix = AccessTools.Method(typeof(Door_SetWorldState_Patch), nameof(Postfix));
			// Slice 4a: on a native-mirror client the door's sim state (Door.SetSimState: a dig and a displace whose
			// OnSimDoorOpened / OnSimDoorClosed callbacks the door waits for) is a structural write (ClientSimWriteFilter).
			var m_Prefix = AccessTools.Method(typeof(ClientNativeMirrorPatches), nameof(ClientNativeMirrorPatches.DoorStatePrefix));
			var m_Finalizer = AccessTools.Method(typeof(ClientNativeMirrorPatches), nameof(ClientNativeMirrorPatches.DoorStateFinalizer));
			if (m_TargetMethod != null && m_Postfix != null)
				MultiplayerMod.Harmony.Patch(m_TargetMethod,
					prefix: m_Prefix != null ? new HarmonyMethod(m_Prefix) : null,
					postfix: new HarmonyMethod(m_Postfix),
					finalizer: m_Finalizer != null ? new HarmonyMethod(m_Finalizer) : null);
		}
	}

	/// <summary>
	/// Keeps full Door.OnCleanUp running on clients (clearing Grid.HasDoor, Grid.Foundation,
	/// Grid.FakeFloor, Sim cell properties, navgrid, and base.OnCleanUp) while replacing only
	/// SimMessages.ReplaceAndDisplaceElement with a debris-free Vacuum ModifyCell on clients.
	/// Also refreshes RoomProber AFTER Grid.HasDoor and Grid.Foundation are cleared so room
	/// cavities release immediately when a door is deconstructed.
	/// </summary>
	public static class Door_OnCleanUp_Patch
	{
		public static void ClientSafeReplaceDoorCell(
			int gameCell,
			SimHashes new_element,
			CellElementEvent cell_event,
			float mass,
			float temperature,
			byte disease_idx,
			int disease_count,
			int callbackIdx)
		{
			if (!MultiplayerSession.IsHost && MultiplayerSession.InActiveSession)
			{
				if (Grid.IsValidCell(gameCell))
				{
					ushort vacuumIdx = ElementLoader.GetElementIndex(SimHashes.Vacuum);
					SimMessages.ModifyCell(gameCell, vacuumIdx, 0f, 0f, byte.MaxValue, 0, SimMessages.ReplaceType.Replace);
				}
				return;
			}

			SimMessages.ReplaceAndDisplaceElement(gameCell, new_element, cell_event, mass, temperature, disease_idx, disease_count, callbackIdx);
		}

		public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
		{
			var replacement = AccessTools.Method(typeof(Door_OnCleanUp_Patch), nameof(ClientSafeReplaceDoorCell));
			bool patched = false;
			foreach (var instruction in instructions)
			{
				if ((instruction.opcode == OpCodes.Call || instruction.opcode == OpCodes.Callvirt)
					&& instruction.operand is MethodInfo mi
					&& mi.DeclaringType == typeof(SimMessages)
					&& mi.Name == nameof(SimMessages.ReplaceAndDisplaceElement)
					&& mi.GetParameters().Length == 8
					&& replacement != null)
				{
					patched = true;
					yield return new CodeInstruction(OpCodes.Call, replacement);
					continue;
				}
				yield return instruction;
			}
			if (!patched)
				DebugConsole.LogWarning("[Door_OnCleanUp_Patch] Could not find SimMessages.ReplaceAndDisplaceElement call in Door.OnCleanUp");
		}

		public static void Postfix(Door __instance)
		{
			using var _ = Profiler.Scope();

			if (__instance == null)
				return;

			var identity = __instance.gameObject != null ? __instance.gameObject.GetExistingNetIdentity() : null;
			if (identity != null)
				Door_SetWorldState_Patch.ForgetNetId(identity.NetId);

			// BuildingComplete.OnCleanUp often runs before Door.OnCleanUp, when Grid.HasDoor and
			// Grid.Foundation were still true. Notify RoomProber now that Door.OnCleanUp cleared them.
			if (__instance.building == null || Game.Instance?.roomProber == null)
				return;

			var cells = __instance.building.PlacementCells;
			if (cells == null)
				return;

			for (int i = 0; i < cells.Length; i++)
			{
				int cell = cells[i];
				if (Grid.IsValidCell(cell))
					Game.Instance.roomProber.SolidChangedEvent(cell, ignoreDoors: false);
			}
		}

		public static void ExecutePatch()
		{
			using var _ = Profiler.Scope();

			var m_Target = AccessTools.Method("Door, Assembly-CSharp:OnCleanUp");
			var m_Transpiler = AccessTools.Method(typeof(Door_OnCleanUp_Patch), nameof(Transpiler));
			var m_Postfix = AccessTools.Method(typeof(Door_OnCleanUp_Patch), nameof(Postfix));
			if (m_Target != null)
				MultiplayerMod.Harmony.Patch(m_Target, postfix: new HarmonyMethod(m_Postfix), transpiler: new HarmonyMethod(m_Transpiler));
		}
	}

	/// <summary>
	/// Syncs SealedDoorSideScreen ("Unseal Door" / Door.OrderUnseal) across peers.
	/// Patched via AccessTools in Db_Patches to avoid static-init ordering issues on typeof(Door).
	/// </summary>
	public static class Door_OrderUnseal_Patch
	{
		public static void Postfix(Door __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
				return;

			SideScreenSyncHelper.SendConfig(__instance.gameObject, "DoorOrderUnseal", 1f, BuildingConfigType.Float);
		}

		public static void ExecutePatch()
		{
			using var _ = Profiler.Scope();

			var m_Target = AccessTools.Method("Door, Assembly-CSharp:OrderUnseal");
			var m_Postfix = AccessTools.Method(typeof(Door_OrderUnseal_Patch), nameof(Postfix));
			if (m_Target != null && m_Postfix != null)
				MultiplayerMod.Harmony.Patch(m_Target, postfix: new HarmonyMethod(m_Postfix));
		}
	}
}
