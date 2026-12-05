using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World.Plants
{
	[HarmonyPatch]
	internal static class PlantLifecyclePatches
	{
		[HarmonyPatch(typeof(PlantablePlot), nameof(PlantablePlot.SpawnOccupyingObject))]
		private static class PlantablePlot_SpawnOccupyingObject_Patch
		{
			private static void Postfix(PlantablePlot __instance, GameObject __result)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession)
					return;
				if (!PlantLifecycleSyncer.CanBroadcast)
					return;
				if (__result == null || PlantLifecycleSyncer.IsApplyingState)
					return;
				if (__result.GetComponent<EntityPreview>() != null)
					return;
				if (!__result.TryGetComponent<KPrefabID>(out var kpid) || kpid == null)
					return;
				if (__result.GetComponent<Growing>() == null && !kpid.HasTag(GameTags.Plant))
					return;

				PlantLifecycleSyncer.Instance?.BroadcastSpawn(__result, __instance);
			}
		}

		[HarmonyPatch(typeof(Growing), nameof(Growing.OnSpawn))]
		private static class Growing_OnSpawn_Patch
		{
			private static void Postfix(Growing __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession)
					return;
				if (!PlantLifecycleSyncer.CanBroadcast)
					return;
				if (PlantLifecycleSyncer.IsApplyingState || __instance == null)
					return;
				// Branches are reported with their trunk, planted tree or wild (PlantBranchSync).
				if (!__instance.IsWildPlanted() && !PlantBranchSync.IsBranch(__instance.gameObject))
					return;

				PlantLifecycleSyncer.Instance?.BroadcastSpawn(__instance);
			}
		}

		[HarmonyPatch(typeof(PlantableSeed), nameof(PlantableSeed.TryPlant))]
		private static class PlantableSeed_TryPlant_Patch
		{
			private struct State
			{
				public bool TrackHostWildDecor;
				public int Cell;
				public Tag PlantId;
			}

			private static bool Prefix(PlantableSeed __instance, out State __state)
			{
				__state = default;
				if (!MultiplayerSession.InActiveSession)
					return true;

				// Wild self-planting / Pip planting is host-authoritative.
				if (MultiplayerSession.IsClient)
					return false;

				if (__instance != null && PlantLifecycleSyncer.CanBroadcast && !PlantLifecycleSyncer.IsApplyingState)
				{
					int cell = Grid.PosToCell(__instance.gameObject);
					if (Grid.IsValidCell(cell) && __instance.PlantID.IsValid)
					{
						__state = new State
						{
							TrackHostWildDecor = true,
							Cell = cell,
							PlantId = __instance.PlantID,
						};
					}
				}
				return true;
			}

			private static void Postfix(State __state)
			{
				if (!__state.TrackHostWildDecor || !Grid.IsValidCell(__state.Cell))
					return;

				// Crops with Growing are already broadcast by Growing.OnSpawn; broadcast non-Growing decor plants here.
				ObjectLayer[] layers = { ObjectLayer.Plants, ObjectLayer.Building };
				foreach (var layer in layers)
				{
					var obj = Grid.Objects[__state.Cell, (int)layer];
					if (obj == null || obj.GetComponent<Growing>() != null || obj.GetComponent<EntityPreview>() != null)
						continue;
					if (obj.TryGetComponent<KPrefabID>(out var kpid) && kpid != null && kpid.PrefabTag == __state.PlantId)
					{
						PlantLifecycleSyncer.Instance?.BroadcastSpawn(obj, null);
						return;
					}
				}
			}
		}

		[HarmonyPatch(typeof(KPrefabID), nameof(KPrefabID.OnCleanUp))]
		private static class KPrefabID_OnCleanUp_Patch
		{
			private static void Prefix(KPrefabID __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession)
					return;
				if (!PlantLifecycleSyncer.CanBroadcast)
					return;
				if (PlantLifecycleSyncer.IsApplyingState || __instance == null)
					return;
				if (__instance.GetComponent<EntityPreview>() != null)
					return;
				if (__instance.GetComponent<Growing>() == null && !__instance.HasTag(GameTags.Plant))
					return;

				PlantLifecycleSyncer.Instance?.BroadcastRemove(__instance.gameObject);
			}
		}
	}
}
