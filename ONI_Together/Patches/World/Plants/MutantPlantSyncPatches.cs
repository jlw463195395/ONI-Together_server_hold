using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using System;

namespace ONI_Together.Patches.World.Plants
{
	/// <summary>
	/// Client suppression and host authoritative synchronization for MutantPlant,
	/// SeedProducer mutations, GeneticAnalysisStationWorkable, and PlantSubSpeciesCatalog.
	/// </summary>
	internal static class MutantPlantSyncPatches
	{
		// --- Client suppressions ---

		[HarmonyPatch(typeof(SeedProducer), nameof(SeedProducer.RollForMutation))]
		public static class SeedProducer_RollForMutation_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(MutantPlant), nameof(MutantPlant.Mutate))]
		public static class MutantPlant_Mutate_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GeneticAnalysisStationWorkable), nameof(GeneticAnalysisStationWorkable.IdentifyMutant))]
		public static class GeneticAnalysisStationWorkable_IdentifyMutant_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		// --- Host MutantPlant state broadcasts ---

		[HarmonyPatch(typeof(MutantPlant), "OnSpawn")]
		public static class MutantPlant_OnSpawn_Patch
		{
			static void Postfix(MutantPlant __instance)
			{
				using var _ = Profiler.Scope();
				if (__instance == null || __instance.IsOriginal)
					return;

				if (MultiplayerSession.IsClient)
				{
					// Record initial mutation signature so subsequent packets won't re-run ApplyMutations/CreateFXObject
					if (__instance.MutationIDs != null && __instance.MutationIDs.Count > 0)
						MutantPlantSyncManager.MarkMutationAppliedIfNew(__instance.GetInstanceID(), string.Join("|", __instance.MutationIDs));
					return;
				}

				if (MultiplayerSession.IsHostInSession)
					MutantPlantSyncManager.BroadcastPlantState(__instance);
			}
		}

		[HarmonyPatch(typeof(MutantPlant), nameof(MutantPlant.Analyze))]
		public static class MutantPlant_Analyze_Patch
		{
			static void Postfix(MutantPlant __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && !MutantPlantStatePacket.IsApplying && __instance != null)
					MutantPlantSyncManager.BroadcastPlantState(__instance);
			}
		}

		[HarmonyPatch(typeof(MutantPlant), nameof(MutantPlant.SetSubSpecies))]
		public static class MutantPlant_SetSubSpecies_Patch
		{
			static void Postfix(MutantPlant __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && !MutantPlantStatePacket.IsApplying
					&& __instance != null && __instance.isSpawned && !__instance.IsOriginal)
				{
					MutantPlantSyncManager.BroadcastPlantState(__instance);
				}
			}
		}

		[HarmonyPatch(typeof(MutantPlant), nameof(MutantPlant.CopyMutationsTo))]
		public static class MutantPlant_CopyMutationsTo_Patch
		{
			static void Postfix(MutantPlant target)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && !MutantPlantStatePacket.IsApplying
					&& target != null && target.isSpawned && !target.IsOriginal)
				{
					MutantPlantSyncManager.BroadcastPlantState(target);
				}
			}
		}

		// --- Host PlantSubSpeciesCatalog broadcasts ---

		[HarmonyPatch(typeof(PlantSubSpeciesCatalog), nameof(PlantSubSpeciesCatalog.DiscoverSubSpecies))]
		public static class PlantSubSpeciesCatalog_DiscoverSubSpecies_Patch
		{
			static void Postfix(PlantSubSpeciesCatalog.SubSpeciesInfo newSubSpeciesInfo)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || PlantSubSpeciesCatalogPacket.IsApplying)
					return;
				if (!newSubSpeciesInfo.IsValid || newSubSpeciesInfo.IsOriginal)
					return;

				PacketSender.SendToAllClients(new PlantSubSpeciesCatalogPacket
				{
					Mode = (byte)PlantCatalogSyncMode.Discover,
					Entries = new[]
					{
						new PlantSubSpeciesCatalogPacket.CatalogEntry
						{
							SpeciesTag = newSubSpeciesInfo.speciesID.Name,
							SubSpeciesTag = newSubSpeciesInfo.ID.Name,
							MutationIDs = newSubSpeciesInfo.mutationIDs != null ? newSubSpeciesInfo.mutationIDs.ToArray() : Array.Empty<string>(),
						},
					},
					IdentifiedSubSpecies = Array.Empty<string>(),
				});
			}
		}

		[HarmonyPatch(typeof(PlantSubSpeciesCatalog), nameof(PlantSubSpeciesCatalog.IdentifySubSpecies))]
		public static class PlantSubSpeciesCatalog_IdentifySubSpecies_Patch
		{
			static void Postfix(Tag subSpeciesID)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || PlantSubSpeciesCatalogPacket.IsApplying)
					return;
				if (!subSpeciesID.IsValid)
					return;

				PacketSender.SendToAllClients(new PlantSubSpeciesCatalogPacket
				{
					Mode = (byte)PlantCatalogSyncMode.Identify,
					Entries = Array.Empty<PlantSubSpeciesCatalogPacket.CatalogEntry>(),
					IdentifiedSubSpecies = new[] { subSpeciesID.Name },
				});
			}
		}
	}
}
