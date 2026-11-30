using HarmonyLib;
using ONI_Together.Networking;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// M6 per-player research hooks. Every patch is a no-op in global mode (<see cref="PlayerResearchState.Active"/> false).
	/// Station scopes: the methods below run with vanilla's active research swapped for the station world's owner's
	/// (<see cref="ResearchScope"/>); the finalizers always close the scope.
	/// </summary>
	internal static class PlayerResearchPatches
	{
		internal static void Open(Component station, out bool scoped) => scoped = station != null && ResearchScope.Enter(station.gameObject);

		internal static void Close(bool scoped)
		{
			if (scoped)
				ResearchScope.Exit();
		}

		// ---- station scopes ---------------------------------------------------------------------------

		[HarmonyPatch(typeof(ResearchCenter), "ConvertMassToResearchPoints")]
		internal static class ResearchCenter_ConvertMass_Patch
		{
			public static void Prefix(ResearchCenter __instance, out bool __state) => Open(__instance, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		[HarmonyPatch(typeof(ResearchCenter), "UpdateWorkingState")]
		internal static class ResearchCenter_UpdateWorkingState_Patch
		{
			public static void Prefix(ResearchCenter __instance, out bool __state) => Open(__instance, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		[HarmonyPatch(typeof(ResearchCenter), nameof(ResearchCenter.GetPercentComplete))]
		internal static class ResearchCenter_GetPercentComplete_Patch
		{
			public static void Prefix(ResearchCenter __instance, out bool __state) => Open(__instance, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		[HarmonyPatch(typeof(ResearchCenter), nameof(ResearchCenter.GetStatusString))]
		internal static class ResearchCenter_GetStatusString_Patch
		{
			public static void Prefix(ResearchCenter __instance, out bool __state) => Open(__instance, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		[HarmonyPatch(typeof(NuclearResearchCenterWorkable), "OnWorkTick")]
		internal static class NuclearWorkable_OnWorkTick_Patch
		{
			public static void Prefix(NuclearResearchCenterWorkable __instance, out bool __state) => Open(__instance, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		[HarmonyPatch(typeof(NuclearResearchCenterWorkable), nameof(NuclearResearchCenterWorkable.GetPercentComplete))]
		internal static class NuclearWorkable_GetPercentComplete_Patch
		{
			public static void Prefix(NuclearResearchCenterWorkable __instance, out bool __state) => Open(__instance, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		[HarmonyPatch(typeof(NuclearResearchCenter.States), "IsResearchSelected")]
		internal static class NuclearStates_IsResearchSelected_Patch
		{
			public static void Prefix(NuclearResearchCenter.StatesInstance smi, out bool __state) => Open(smi?.master, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		[HarmonyPatch(typeof(NuclearResearchCenter.States), "IsResearchApplicable")]
		internal static class NuclearStates_IsResearchApplicable_Patch
		{
			public static void Prefix(NuclearResearchCenter.StatesInstance smi, out bool __state) => Open(smi?.master, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		[HarmonyPatch(typeof(NuclearResearchCenter.States), "UpdateNoResearchSelectedStatusItem")]
		internal static class NuclearStates_UpdateStatus_Patch
		{
			public static void Prefix(NuclearResearchCenter.StatesInstance smi, out bool __state) => Open(smi?.master, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		/// <summary>A data bank (orbital research) adds its point where it appears.</summary>
		[HarmonyPatch(typeof(ResearchPointObject), "OnSpawn")]
		internal static class ResearchPointObject_OnSpawn_Patch
		{
			public static void Prefix(ResearchPointObject __instance, out bool __state) => Open(__instance, out __state);
			public static void Finalizer(bool __state) => Close(__state);
		}

		// ---- points and queue -------------------------------------------------------------------------

		/// <summary>Points go to the scope's owner (the station's world), else the default owner; clients wait for the host.</summary>
		[HarmonyPatch(typeof(Research), nameof(Research.AddResearchPoints))]
		internal static class Research_AddResearchPoints_Patch
		{
			public static bool Prefix(Research __instance, string researchTypeID, float points)
			{
				var state = PlayerResearchState.Instance;
				if (state == null || __instance.UseGlobalPointInventory || !state.IsPerPlayer)
					return true;
				if (!state.IsAuthority)
					return false;
				state.AddPoints(ResearchScope.CurrentOwner ?? state.DisplayOwner(), researchTypeID, points);
				return false;
			}
		}

		/// <summary>
		/// Debug instant-build mode completes the clicked queue by adding points until vanilla's queue is empty; a client
		/// adds none (the host owns progress) and would loop forever. The host completes the local player's queue, bounded.
		/// </summary>
		[HarmonyPatch(typeof(Research), nameof(Research.CompleteQueue))]
		internal static class Research_CompleteQueue_Patch
		{
			public static bool Prefix()
			{
				var state = PlayerResearchState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				if (!state.IsAuthority)
					return false;
				string owner = state.DisplayOwner();
				for (int guard = 0; guard < 256; guard++)
				{
					var ti = state.ActiveInstanceOf(owner);
					if (ti == null)
						break;
					foreach (var cost in new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string, float>>(ti.tech.costsByResearchTypeID))
						state.AddPoints(owner, cost.Key, cost.Value);
				}
				return false;
			}
		}

		/// <summary>The local research screen (or vanilla's own queue logic) changed vanilla's queue: that is the local player's choice.</summary>
		[HarmonyPatch(typeof(Research), nameof(Research.SetActiveResearch))]
		internal static class Research_SetActiveResearch_Patch
		{
			public static void Postfix(Research __instance)
			{
				var state = PlayerResearchState.Instance;
				if (state == null || PlayerResearchState.ApplyingMirror || !__instance.isSpawned || !state.IsPerPlayer)
					return;
				ResearchScope.OnVanillaActiveChanged(__instance.activeResearch);
				state.OnLocalSelection(__instance.GetTargetResearch()?.tech?.Id);
			}
		}

		[HarmonyPatch(typeof(TechInstance), nameof(TechInstance.Purchased))]
		internal static class TechInstance_Purchased_Patch
		{
			public static void Postfix(TechInstance __instance)
			{
				var state = PlayerResearchState.Instance;
				if (state != null && state.IsResolved && state.Model.Mode == Shared.SharedUniverse.ResearchMode.PerPlayer)
					state.OnTechCompleted(__instance?.tech);
			}
		}

		// ---- screen -----------------------------------------------------------------------------------

		[HarmonyPatch(typeof(ResearchScreen), "OnShow")]
		internal static class ResearchScreen_OnShow_Patch
		{
			public static void Postfix(bool show)
			{
				if (show)
					ResearchUi.Refresh();
			}
		}
	}
}
