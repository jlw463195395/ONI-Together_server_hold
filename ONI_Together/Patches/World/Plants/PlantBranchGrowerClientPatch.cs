using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using Shared.Sync;

namespace ONI_Together.Patches.World.Plants
{
	/// <summary>
	/// Clients do not grow branches (Arbor tree, Bonbon tree) by themselves: every branch comes from the host, in the slot
	/// the host's trunk grew it in (PlantBranchSync, applied with PlantBranchGrower.Instance.SpawnBranchAtIndex, which this
	/// patch leaves alone). SpawnRandomBranch is the trunk's only way to grow one (GrowBranchUpdate every 4 s while growing
	/// branches, WorldGenUpdate every render tick after a worldgen spawn); on a client it picked its own random slots at its
	/// own times, under its own NetIds. Returning false also sends a client's trunk out of the worldgen state at once.
	/// </summary>
	[HarmonyPatch(typeof(PlantBranchGrower.Instance), nameof(PlantBranchGrower.Instance.SpawnRandomBranch))]
	internal static class PlantBranchGrowerClientPatch
	{
		private static bool Prefix(ref bool __result)
		{
			if (PlantBranchSlots.MayGrowLocally(MultiplayerSession.IsClient))
				return true;
			__result = false;
			return false;
		}
	}

	/// <summary>
	/// Host: broadcast every PlantBranchGrower branch right when spawned (covers Bonbon SpaceTreeBranch,
	/// which implements IManageGrowingStates without a Growing component and thus never hits Growing.OnSpawn).
	/// </summary>
	[HarmonyPatch(typeof(PlantBranchGrower.Instance), nameof(PlantBranchGrower.Instance.SpawnBranchAtIndex))]
	internal static class PlantBranchGrower_SpawnBranchAtIndex_HostPatch
	{
		private static void Postfix(PlantBranch.Instance __result)
		{
			if (!MultiplayerSession.IsHostInSession || __result == null || __result.gameObject == null)
				return;
			if (!PlantLifecycleSyncer.CanBroadcast || PlantLifecycleSyncer.IsApplyingState)
				return;
			// Branches with Growing are already broadcast by Growing_OnSpawn_Patch; SpaceTreeBranch has no Growing.
			if (__result.gameObject.GetComponent<Growing>() != null)
				return;
			PlantLifecycleSyncer.Instance?.BroadcastSpawn(__result.gameObject);
		}
	}
}
