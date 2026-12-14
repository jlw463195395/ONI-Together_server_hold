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
    /// Patches for Assignable synchronization (Outhouse, Lavatory, Triage Cot, etc.)
    /// </summary>
    [HarmonyPatch(typeof(Assignable), nameof(Assignable.OnSpawn))]
    public static class Assignable_OnSpawn_Patch
    {
        public static void Postfix(Assignable __instance)
        {
	        using var _ = Profiler.Scope();

            var buildingIdentity = __instance.gameObject.AddOrGet<NetworkIdentity>();
            buildingIdentity.RegisterIdentity();
        }
    }

    // Patch the 2-arg overload: 1-arg Assign(IAssignableIdentity) delegates to it, while
    // OwnablesSecondSideScreen (beds/suits/clothing) and BionicSideScreen (boosters) call the 2-arg overload directly!
    [HarmonyPatch(typeof(Assignable), nameof(Assignable.Assign), typeof(IAssignableIdentity), typeof(AssignableSlotInstance))]
	public static class Assignable_Assign_Patch
	{
		public static void Postfix(Assignable __instance, IAssignableIdentity new_assignee, AssignableSlotInstance specificSlotInstance)
		{
			using var _ = Profiler.Scope();

			if (AssignmentPacket.IsApplying) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance == null || __instance.gameObject == null) return;
            if (__instance.IsNullOrDestroyed()) return;

            var buildingIdentity = __instance.gameObject.GetComponent<NetworkIdentity>();
			if (!buildingIdentity)
                return;

            int assigneeNetId = -1;
			string groupId = "";

			if (new_assignee == null)
			{
				assigneeNetId = -1;
            }
            else if (new_assignee is AssignmentGroup group)
			{
				groupId = group.id;
            }
            else if (new_assignee is MinionAssignablesProxy proxy)
			{
                var targetGO = proxy.GetTargetGameObject();
				if (targetGO != null)
				{
                    var minionNetId = targetGO.GetComponent<NetworkIdentity>();
					if (minionNetId != null)
					{
                        assigneeNetId = minionNetId.NetId;
					}
				}
			}
			else if (new_assignee is KMonoBehaviour mb)
			{
                var minionNetId = mb.gameObject.GetComponent<NetworkIdentity>();
				if (minionNetId != null)
				{
                    minionNetId.RegisterIdentity();
					assigneeNetId = minionNetId.NetId;
                }
            }

            var packet = new AssignmentPacket
			{
				BuildingNetId = buildingIdentity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				AssigneeNetId = assigneeNetId,
				GroupId = groupId,
				SlotInstanceId = specificSlotInstance?.ID ?? ""
			};

            if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}
	}

    /// <summary>
    /// Client, while applying the host's AssignmentPacket: the host already checked the assignment preconditions.
    /// Assignable.Assign returns silently when CanAssignTo fails, and the client evaluates them on its own copy of the
    /// duplicant (a triage cot asks for missing hit points or a disease, and effects/health are host-side): the host
    /// gave MedicalCot@415484 to 操作 at 08:37:55, the client logged "Assigned ... to 操作" and kept 农民 (snapshot c366).
    /// </summary>
    [HarmonyPatch(typeof(Assignable), nameof(Assignable.CanAssignTo))]
    public static class Assignable_CanAssignTo_HostAuthorityPatch
    {
        public static bool Prefix(ref bool __result)
        {
            if (!AssignmentPacket.IsApplying || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                return true;
            __result = true;
            return false;
        }
    }

    // Assignable.OnCleanUp unassigns the object it destroys. That is not a player's choice: on a
    // client it fires when the host's packets remove an item, and the host would then unassign
    // its own, living copy.
    [HarmonyPatch(typeof(Assignable), "OnCleanUp")]
    public static class Assignable_OnCleanUp_Patch
    {
        [System.ThreadStatic] internal static bool Active;

        public static void Prefix() => Active = true;

        public static void Finalizer() => Active = false;
    }

    [HarmonyPatch(typeof(Assignable), nameof(Assignable.Unassign))]
	public static class Assignable_Unassign_Patch
	{
		public sealed class State
		{
			public bool WasAssigned;
			public GameObject Wearer;
		}

		public static void Prefix(Assignable __instance, out State __state)
		{
			__state = new State();
			if (__instance == null || __instance.IsNullOrDestroyed())
				return;
			try
			{
				var assignee = __instance.assignee;
				if (assignee == null || assignee.IsNullOrDestroyed())
					return;
				__state.WasAssigned = true;
				if (__instance is Equippable)
				{
					var owner = assignee.GetSoleOwner();
					if (owner != null && !owner.IsNullOrDestroyed())
					{
						var proxy = owner.GetComponent<MinionAssignablesProxy>();
						__state.Wearer = proxy != null ? proxy.GetTargetGameObject() : owner.gameObject;
					}
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[Assignable_Unassign_Patch] Prefix failed: {ex.Message}");
			}
		}

		public static void Postfix(Assignable __instance, State __state)
		{
			using var _ = Profiler.Scope();

			// Unassign() of something nobody had (every destroyed or re-stored suit calls it) changes nothing:
			// sending it anyway made the host unassign its own copy, and log "not found" once it was gone.
			if (__state == null || !__state.WasAssigned) return;
			if (AssignmentPacket.IsApplying || BuildingConfigPacket.IsApplyingPacket) return;
			if (Assignable_OnCleanUp_Patch.Active) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.IsNullOrDestroyed()) return;

			var buildingIdentity = __instance.gameObject.GetComponent<NetworkIdentity>();
			if (buildingIdentity == null || buildingIdentity.NetId == 0)
			{
				// SuitEquipper "Unequip" button unassigns an Equippable whose NetId may be
				// absent on clients; sync via the wearer Duplicant's NetworkIdentity + slot id instead.
				if (__instance is Equippable eq && __state.Wearer != null)
				{
					string slotId = eq.slot != null ? eq.slot.Id : string.Empty;
					SideScreenSyncHelper.SendConfig(__state.Wearer, "SuitEquipperUnequip", 1f, BuildingConfigType.String, slotId);
				}
				return;
			}

			var packet = new AssignmentPacket
			{
				BuildingNetId = buildingIdentity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				AssigneeNetId = -1,
				GroupId = ""
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);

			if (DebugConsole.VerboseEnabled)
				DebugConsole.LogVerbose($"[Assignable_Unassign_Patch] Unassigned {__instance.name}");
		}
	}
}
