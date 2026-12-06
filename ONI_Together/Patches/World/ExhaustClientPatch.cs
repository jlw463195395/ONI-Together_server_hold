using HarmonyLib;
using ONI_Together.Networking;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Prevents clients from locally injecting gas/liquid into vent cells via Exhaust.Sim200ms.
	/// On clients, ConduitFlowSyncer updates conduit contents asynchronously while the host owns
	/// cell simulation (CellDeltaSyncer). Allowing local Exhaust emission causes out-of-phase
	/// double-venting that displaces or deletes thin liquids (such as 700g water on an overpressure
	/// Gas Vent). Draining storage without calling SimMessages keeps vent animations active while
	/// leaving world cell simulation 100% host-authoritative.
	/// </summary>
	[HarmonyPatch(typeof(Exhaust), "UpdateEmission")]
	internal static class ExhaustClientPatch
	{
		private static bool Prefix(Exhaust __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
				return true;

			if (__instance == null || __instance.consumer == null || __instance.storage == null)
				return false;

			if (__instance.consumer.ConsumptionRate == 0f || __instance.storage.items.Count == 0)
				return false;

			int cell = Grid.PosToCell(__instance.transform.GetPosition());
			if (!Grid.IsValidCell(cell) || Grid.Solid[cell])
				return false;

			bool wantLiquid = __instance.consumer.TypeOfConduit == ConduitType.Liquid;
			bool wantGas = __instance.consumer.TypeOfConduit == ConduitType.Gas;
			if (!wantLiquid && !wantGas)
				return false;

			var items = __instance.storage.items;
			for (int i = 0; i < items.Count; i++)
			{
				var item = items[i];
				if (item == null || !item.TryGetComponent<PrimaryElement>(out var pe) || pe == null || pe.Element == null)
					continue;
				if (pe.Mass <= 0f)
					continue;
				if ((wantLiquid && !pe.Element.IsLiquid) || (wantGas && !pe.Element.IsGas))
					continue;

				pe.KeepZeroMassObject = true;
				pe.Mass = 0f;
				if (pe.DiseaseCount > 0)
					pe.ModifyDiseaseCount(-pe.DiseaseCount, "Exhaust.ClientMirror");
				if (__instance.lastElementEmmited != pe.ElementID)
				{
					__instance.lastElementEmmited = pe.ElementID;
					if (pe.Element.substance != null)
						__instance.Trigger(-793429877, (object)pe.Element);
				}
				__instance.recentlyExhausted = true;
				break;
			}

			return false;
		}
	}
}
