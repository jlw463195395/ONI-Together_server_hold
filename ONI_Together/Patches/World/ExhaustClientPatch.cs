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

	/// <summary>
	/// Symmetric counterpart to <see cref="ExhaustClientPatch"/>: prevents clients from locally
	/// consuming world gases/liquids via ElementConsumer (GasPump, GasMiniPump, LiquidPump, etc.).
	/// Without this, GasVent emissions are suppressed on clients while GasPump still drains 500 g/s
	/// out of client rooms (emptying sealed Hydrogen chambers and thin liquid locks).
	/// </summary>
	[HarmonyPatch(typeof(ElementConsumer), "UpdateSimData")]
	internal static class ElementConsumer_UpdateSimData_ClientPatch
	{
		private static bool Prefix(ElementConsumer __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
				return true;
			if (__instance == null || !Sim.IsValidHandle(__instance.simHandle))
				return false;

			int sampleCell = Grid.PosToCell(__instance.transform.GetPosition() + __instance.sampleCellOffset);
			SimMessages.SetElementConsumerData(__instance.simHandle, sampleCell, 0f);
			return false;
		}
	}

	/// <summary>
	/// Client conduit consumers/dispensers must not drain building storages or pipe networks locally:
	/// pipes are synced by ConduitFlowSyncer and storages by StorageSyncer/StorageReconciler.
	/// Exhaust (Gas/Liquid Vents) keeps ConduitConsumer enabled so ExhaustClientPatch can drive vent animations.
	/// </summary>
	[HarmonyPatch(typeof(ConduitDispenser), "Dispense", new[] { typeof(float) })]
	internal static class ConduitDispenser_ReservoirClientPatch
	{
		private static bool Prefix(ConduitDispenser __instance)
		{
			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
				return true;

			if (__instance != null)
			{
				if (__instance.operational != null)
					__instance.operational.SetFlag(ConduitDispenser.outputConduitFlag, __instance.IsConnected);
				__instance.empty = __instance.storage == null || __instance.storage.items.Count == 0;
				var flow = __instance.GetConduitManager();
				if (flow != null && Grid.IsValidCell(__instance.utilityCell))
				{
					var contents = flow.GetContents(__instance.utilityCell);
					float maxMass = __instance.conduitType == ConduitType.Gas ? 1f : 10f;
					__instance.blocked = contents.mass >= maxMass;
				}
			}

			return false;
		}
	}

	[HarmonyPatch(typeof(ConduitConsumer), "Consume", new[] { typeof(float), typeof(ConduitFlow) })]
	internal static class ConduitConsumer_ReservoirClientPatch
	{
		private static bool Prefix(ConduitConsumer __instance, ConduitFlow conduit_mgr)
		{
			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
				return true;
			if (__instance != null && __instance.GetComponent<Exhaust>() != null)
				return true;

			if (__instance != null && conduit_mgr != null)
			{
				if (__instance.building != null && __instance.building.Def != null && __instance.building.Def.CanMove)
					__instance.utilityCell = __instance.GetInputCell(conduit_mgr.conduitType);
				bool connected = __instance.IsConnected;
				__instance.IsSatisfied = connected && Grid.IsValidCell(__instance.utilityCell) && conduit_mgr.GetContents(__instance.utilityCell).mass > 0f;
				__instance.consumedLastTick = false;
			}

			return false;
		}
	}
}
