using HarmonyLib;
using ONI_Together.Networking;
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
}
