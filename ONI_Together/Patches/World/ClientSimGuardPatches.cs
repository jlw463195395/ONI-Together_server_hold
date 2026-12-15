using HarmonyLib;
using ONI_Together.Networking;
using Shared.Profiling;
using System;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Protocol 26/27 master client-simulation guards: prevents clients from mutating world cells,
	/// building storages, solid rails, or radbolt payloads locally while the host owns cell/storage/entity sync.
	/// </summary>
	internal static class ClientSimGuardPatches
	{
		private static bool IsClientInSession() => MultiplayerSession.IsClientOrLoadingMultiplayer;

		// --- State-machine Update callbacks that mutate world cells/storages even when synced ---

		[HarmonyPatch(typeof(BottleEmptier.StatesInstance), nameof(BottleEmptier.StatesInstance.Emit))]
		internal static class BottleEmptier_Emit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Reactor), "DumpSpentFuel")]
		internal static class Reactor_DumpSpentFuel_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Reactor), "React")]
		internal static class Reactor_React_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Reactor), "Cool")]
		internal static class Reactor_Cool_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Building mass conversion & solid drops (34+ buildings) ---

		[HarmonyPatch(typeof(ElementConverter), "ConvertMass")]
		internal static class ElementConverter_ConvertMass_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ElementDropper), "OnStorageChanged")]
		internal static class ElementDropper_OnStorageChanged_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// Block only the 1-arg TryEmit(PrimaryElement) so 0-arg TryEmit() still updates plasticMeter via UpdatePercentDone.
		[HarmonyPatch(typeof(Polymerizer), "TryEmit", new[] { typeof(PrimaryElement) })]
		internal static class Polymerizer_TryEmit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Conduit phase damage, Thermo Aquatuner/Regulator & pipe spill protection ---

		[HarmonyPatch(typeof(AirConditioner), "UpdateState", new[] { typeof(float) })]
		internal static class AirConditioner_UpdateState_ClientPatch
		{
			private static bool Prefix(AirConditioner __instance)
			{
				if (!IsClientInSession())
					return true;

				if (__instance == null || !__instance.structureTemperature.IsValid())
					return false;

				// Preserve read-only visual tinting, heat FX, and status item updates without mutating
				// conduit flow, storage mass, or structure temperature on clients.
				if (__instance.isLiquidConditioner && __instance.controller != null)
				{
					Element tintElement = null;
					if (__instance.storage != null && __instance.storage.items != null)
					{
						for (int i = 0; i < __instance.storage.items.Count; i++)
						{
							var item = __instance.storage.items[i];
							if (item != null && item.TryGetComponent<PrimaryElement>(out var pe) && pe.Mass > 0f && pe.Element != null && pe.Element.IsLiquid)
							{
								tintElement = pe.Element;
								break;
							}
						}
					}
					if (tintElement == null && Game.Instance?.liquidConduitFlow != null && Grid.IsValidCell(__instance.cooledAirOutputCell))
					{
						var contents = Game.Instance.liquidConduitFlow.GetContents(__instance.cooledAirOutputCell);
						if (contents.mass > 0f)
							tintElement = ElementLoader.FindElementByHash(contents.element);
					}
					if (tintElement != null && __instance.lastElement != tintElement.id)
					{
						GameUtil.TintLiquidSymbolOnBuilding("liquid", __instance.controller, tintElement);
						__instance.lastElement = tintElement.id;
					}
				}

				if (__instance.heatEffect != null)
					__instance.heatEffect.SetHeatBeingProducedValue(__instance.operational != null && __instance.operational.IsActive ? 1f : 0f);

				__instance.UpdateStatus();
				return false;
			}
		}

		[HarmonyPatch(typeof(ConduitTemperatureManager), nameof(ConduitTemperatureManager.Sim200ms))]
		internal static class ConduitTemperatureManager_Sim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Conduit), "OnConduitFrozen")]
		internal static class Conduit_OnConduitFrozen_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(Conduit), "OnConduitBoiling")]
		internal static class Conduit_OnConduitBoiling_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ConduitFlow), "DumpPipeContents")]
		internal static class ConduitFlow_DumpPipeContents_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Work that turns world or pipe contents into items: the host's duplicant works here too ---

		// Mopping. A client starts the host duplicant's work on the Moppable (StandardWorker_WorkingState_Packet), so
		// OnStartWork and Sim200ms ran MopTick here: SimMessages.ConsumeMass on the client's own cells, and the
		// callback bottled whatever element the client had there. Its cells lag the host's (that night the host turned
		// down 10 of the 84 cells of the client's mop drags as "no liquid to mop"), so it could bottle Water / Dirty
		// Water where the host bottled Salt Water / Crude Oil - under the same NetId, because a chunk's NetId comes
		// from its cell and not its element. The host's announcement then finds the NetId taken, and mass and
		// temperature follow the host's by SyncVar. That is the shape of the 5 PrefabMismatch items of snapshot
		// 2026-12-15 (same id, mass and temperature, other element; loose liquid on w4 floor cells a few cells from
		// where the players were building at 17:24-17:37, with the client's five mop drags at 17:27-17:31). Which
		// cells those drags covered is not in the logs, so this is the fitting explanation, not a proven one.
		// Sweepy mops through MopCell as well.
		[HarmonyPatch(typeof(Moppable), nameof(Moppable.MopCell))]
		internal static class Moppable_MopCell_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// "Empty pipe" errand, the same pattern: after 4 s of work EmptyContents takes what this side's copy of the
		// pipe holds and makes a bottle of it. The host's bottle is announced like any other item and the pipe's
		// contents follow ConduitFlowSyncer; OnWorkTick resets the timer itself.
		[HarmonyPatch(typeof(EmptyConduitWorkable), nameof(EmptyConduitWorkable.EmptyContents))]
		internal static class EmptyConduitWorkable_EmptyContents_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// Same errand on a conveyor rail: RemovePickupable would take the mirrored item off the client's rail.
		[HarmonyPatch(typeof(EmptySolidConduitWorkable), nameof(EmptySolidConduitWorkable.EmptyContents))]
		internal static class EmptySolidConduitWorkable_EmptyContents_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Direct grid emitters / consumers / offgassing ---

		[HarmonyPatch(typeof(Sublimates), nameof(Sublimates.Sim200ms))]
		internal static class Sublimates_Sim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SteamTurbine), "Pump")]
		internal static class SteamTurbine_Pump_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SteamTurbine), nameof(SteamTurbine.EnergySim200ms), new[] { typeof(float) })]
		internal static class SteamTurbine_EnergySim200ms_ClientPatch
		{
			private static bool Prefix(SteamTurbine __instance, float dt)
			{
				if (!IsClientInSession())
					return true;
				if (__instance == null)
					return false;

				__instance.CheckConnectionStatus();
				if (__instance.operational != null)
					__instance.operational.SetFlag(Generator.wireConnectedFlag, __instance.CircuitID != ushort.MaxValue);

				// Keep meter fill & red-to-green tint alive on clients purely read-only from synced Grid steam cells
				// without mutating storage, StructureTemperatures, or calling GenerateJoules.
				if (__instance.meter != null)
				{
					if (__instance.operational == null || !__instance.operational.IsOperational)
					{
						__instance.meter.SetPositionPercent(0f);
						__instance.meter.SetSymbolTint(SteamTurbine.TINT_SYMBOL, Color.red);
					}
					else
					{
						// Only the host's active state says the turbine turns: past maxBuildingTemperature it sits in tooHot
						// (and without enough steam in idle) with IsOperational still true, and only IsActive goes false
						// (OperationalStatePacket mirrors it). Steam under the inputs alone would draw a full green bar on
						// an overheated turbine; feeding 0 W lets the bar fall off as the host's average does.
						float estimatedWatts = __instance.operational.IsActive ? EstimateSteamTurbineWatts(__instance, dt) : 0f;
						if (Game.Instance?.accumulators != null && __instance.accumulator.IsValid())
						{
							Game.Instance.accumulators.Accumulate(__instance.accumulator, estimatedWatts * dt);
							float avgRate = Game.Instance.accumulators.GetAverageRate(__instance.accumulator);
							float ratio = __instance.WattageRating > 0f ? Mathf.Clamp01(avgRate / __instance.WattageRating) : 0f;
							__instance.meter.SetPositionPercent(ratio);
							__instance.meter.SetSymbolTint(SteamTurbine.TINT_SYMBOL, Color.Lerp(Color.red, Color.green, ratio));
						}
						else
						{
							float ratio = __instance.WattageRating > 0f ? Mathf.Clamp01(estimatedWatts / __instance.WattageRating) : 0f;
							__instance.meter.SetPositionPercent(ratio);
							__instance.meter.SetSymbolTint(SteamTurbine.TINT_SYMBOL, Color.Lerp(Color.red, Color.green, ratio));
						}
					}
				}

				return false;
			}

			private static float EstimateSteamTurbineWatts(SteamTurbine turbine, float dt)
			{
				var srcCells = turbine.srcCells;
				if (srcCells == null || srcCells.Length == 0 || dt <= 0f)
					return 0f;

				float totalMass = 0f;
				float weightedTemp = 0f;
				int activePorts = 0;
				for (int i = 0; i < srcCells.Length; i++)
				{
					int cell = srcCells[i];
					if (!Grid.IsValidCell(cell) || Grid.Solid[cell])
						continue;
					activePorts++;
					var elem = Grid.Element[cell];
					if (elem == null || elem.id != turbine.srcElem)
						continue;
					float m = Grid.Mass[cell];
					if (m <= 0f)
						continue;
					totalMass += m;
					weightedTemp += m * Grid.Temperature[cell];
				}

				if (activePorts == 0 || totalMass <= 0f)
					return 0f;

				float avgTemp = weightedTemp / totalMass;
				if (avgTemp < turbine.minActiveTemperature)
					return 0f;

				float denom = Mathf.Max(1f, turbine.idealSourceElementTemperature - turbine.outputElementTemperature);
				float tempFactor = Mathf.Clamp01((avgTemp - turbine.outputElementTemperature) / denom);
				float portRatio = (float)activePorts / srcCells.Length;
				float maxPumpMass = turbine.pumpKGRate * portRatio * dt;
				float massFactor = maxPumpMass > 0f ? Mathf.Clamp01(totalMass / maxPumpMass) : 0f;
				return Mathf.Clamp(turbine.WattageRating * tempFactor * portRatio * massFactor, 0f, turbine.WattageRating);
			}
		}

		[HarmonyPatch(typeof(ElementEmitter), "OnSimActivate")]
		internal static class ElementEmitter_OnSimActivate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ElementEmitter), nameof(ElementEmitter.ForceEmit))]
		internal static class ElementEmitter_ForceEmit_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(BuildingElementEmitter), "UpdateSimState")]
		internal static class BuildingElementEmitter_UpdateSimState_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(GeothermalVent), "unsafeSim200ms")]
		internal static class GeothermalVent_UnsafeSim200ms_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ColdBreather), "Exhale")]
		internal static class ColdBreather_Exhale_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(IceKettle.Instance), nameof(IceKettle.Instance.MeltNextBatch))]
		internal static class IceKettle_MeltNextBatch_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Auto-Sweeper, Robo-Miner & Solid Conveyor Rails ---

		[HarmonyPatch(typeof(SolidTransferArm), "Sim")]
		internal static class SolidTransferArm_Sim_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidTransferArm), "OnSpawn")]
		internal static class SolidTransferArm_OnSpawn_ClientPatch
		{
			private static void Postfix(SolidTransferArm __instance)
			{
				if (!IsClientInSession() || __instance == null)
					return;
				if (__instance.TryGetComponent<ChoreDriver>(out var driver))
					driver.enabled = false;
				if (__instance.TryGetComponent<ChoreConsumer>(out var consumer))
					consumer.enabled = false;
			}
		}

		[HarmonyPatch(typeof(AutoMiner), "DoDigTick")]
		internal static class AutoMiner_DoDigTick_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidConduitDispenser), nameof(SolidConduitDispenser.ConduitUpdate), new[] { typeof(float) })]
		internal static class SolidConduitDispenser_ConduitUpdate_ClientPatch
		{
			private static bool Prefix(SolidConduitDispenser __instance)
			{
				if (!IsClientInSession())
					return true;
				if (__instance != null && __instance.operational != null)
					__instance.operational.SetFlag(SolidConduitDispenser.outputConduitFlag, __instance.IsConnected);
				return false;
			}
		}

		[HarmonyPatch(typeof(SolidConduitConsumer), nameof(SolidConduitConsumer.ConduitUpdate), new[] { typeof(float) })]
		internal static class SolidConduitConsumer_ConduitUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(SolidConduitDropper), "Update")]
		internal static class SolidConduitDropper_Update_ClientPatch
		{
			private static bool Prefix(SolidConduitDropper __instance)
			{
				if (!IsClientInSession())
					return true;
				// Keep Conveyor Chute open/closed & consuming animations alive while blocking Storage.DropAll.
				if (__instance != null && __instance.smi != null)
				{
					if (__instance.consumer != null)
						__instance.smi.sm.consuming.Set(__instance.consumer.IsConsuming, __instance.smi, false);
					if (__instance.operational != null)
						__instance.smi.sm.isclosed.Set(!__instance.operational.IsOperational, __instance.smi, false);
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(SolidConduitBridge), nameof(SolidConduitBridge.ConduitUpdate), new[] { typeof(float) })]
		internal static class SolidConduitBridge_ConduitUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- High Energy Particles (Radbolts): block client Nuclear Fallout & local damage/generation ---

		[HarmonyPatch(typeof(HighEnergyParticle.States), nameof(HighEnergyParticle.States.EmitRemainingPayload), new[] { typeof(HighEnergyParticle.StatesInstance) })]
		internal static class HighEnergyParticle_EmitRemainingPayload_ClientPatch
		{
			private static bool Prefix(HighEnergyParticle.StatesInstance smi)
			{
				if (!IsClientInSession())
					return true;
				// Destroy the local particle GameObject cleanly without emitting Nuclear Fallout or RadiationPoisoning.
				if (smi != null && smi.master != null && smi.master.gameObject != null)
					Util.KDestroyGameObject(smi.master.gameObject);
				return false;
			}
		}

		[HarmonyPatch(typeof(HighEnergyParticle), nameof(HighEnergyParticle.MovingUpdate), new[] { typeof(float) })]
		internal static class HighEnergyParticle_MovingUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HighEnergyParticle), nameof(HighEnergyParticle.CheckCollision))]
		internal static class HighEnergyParticle_CheckCollision_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HighEnergyParticleSpawner), "LauncherUpdate", new[] { typeof(float) })]
		internal static class HighEnergyParticleSpawner_LauncherUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HighEnergyParticleRedirector), "LaunchParticle")]
		internal static class HighEnergyParticleRedirector_LaunchParticle_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(ManualHighEnergyParticleSpawner), nameof(ManualHighEnergyParticleSpawner.LauncherUpdate))]
		internal static class ManualHighEnergyParticleSpawner_LauncherUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(DevHEPSpawner), nameof(DevHEPSpawner.LauncherUpdate), new[] { typeof(float) })]
		internal static class DevHEPSpawner_LauncherUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		[HarmonyPatch(typeof(HEPBattery), nameof(HEPBattery.LauncherUpdate), new[] { typeof(HEPBattery.Instance), typeof(float) })]
		internal static class HEPBattery_LauncherUpdate_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}

		// --- Interplanetary Automation Receiver: host LogicStateSyncer owns signal on clients ---

		[HarmonyPatch(typeof(LogicBroadcastReceiver), "SyncWithBroadcast")]
		internal static class LogicBroadcastReceiver_SyncWithBroadcast_ClientPatch
		{
			private static bool Prefix() => !IsClientInSession();
		}
	}

	/// <summary>
	/// P0-6: Post-connect defensive sweep invoked when <see cref="GameClient"/> transitions to <c>InGame</c>.
	/// Zeroes out any C++ Sim consumer/emitter handles (including Geysers) and disables local Auto-Sweeper
	/// fetch drivers that could have registered prior to or during reconnect.
	/// </summary>
	internal static class ClientSimGuardSweep
	{
		internal static void ApplyOnClientInGame()
		{
			if (MultiplayerSession.IsHost || !MultiplayerSession.IsClientOrLoadingMultiplayer)
				return;

			int consumers = 0;
			int emitters = 0;
			int buildingEmitters = 0;
			int arms = 0;

			try
			{
				foreach (var ec in UnityEngine.Object.FindObjectsByType<ElementConsumer>(FindObjectsSortMode.None))
				{
					if (ec == null || !Sim.IsValidHandle(ec.simHandle))
						continue;
					int sampleCell = Grid.PosToCell(ec.transform.GetPosition() + ec.sampleCellOffset);
					SimMessages.SetElementConsumerData(ec.simHandle, sampleCell, 0f);
					consumers++;
				}

				foreach (var em in UnityEngine.Object.FindObjectsByType<ElementEmitter>(FindObjectsSortMode.None))
				{
					if (em == null || !Sim.IsValidHandle(em.simHandle))
						continue;
					int cell = Grid.OffsetCell(
						Grid.PosToCell(em.transform.GetPosition()),
						(int)em.outputElement.outputElementOffset.x,
						(int)em.outputElement.outputElementOffset.y);
					SimMessages.ModifyElementEmitter(em.simHandle, cell, em.emitRange, SimHashes.Vacuum, 0f, 0f, 0f, 0f, byte.MaxValue, 0);
					emitters++;
				}

				foreach (var bem in UnityEngine.Object.FindObjectsByType<BuildingElementEmitter>(FindObjectsSortMode.None))
				{
					if (bem == null || !Sim.IsValidHandle(bem.simHandle))
						continue;
					SimMessages.ModifyElementEmitter(bem.simHandle, 0, 0, SimHashes.Vacuum, 0f, 0f, 0f, 0f, byte.MaxValue, 0);
					buildingEmitters++;
				}

				foreach (var arm in UnityEngine.Object.FindObjectsByType<SolidTransferArm>(FindObjectsSortMode.None))
				{
					if (arm == null)
						continue;
					if (arm.TryGetComponent<ChoreDriver>(out var driver) && driver != null)
						driver.enabled = false;
					if (arm.TryGetComponent<ChoreConsumer>(out var consumer) && consumer != null)
						consumer.enabled = false;
					arms++;
				}

				ONI_Together.DebugTools.DebugConsole.Log(
					$"[ClientSimGuardSweep] Applied on client InGame: consumers={consumers}, emitters(incl.geysers)={emitters}, buildingEmitters={buildingEmitters}, transferArms={arms}");
			}
			catch (Exception ex)
			{
				ONI_Together.DebugTools.DebugConsole.LogWarning($"[ClientSimGuardSweep] Sweep error: {ex.Message}");
			}
		}
	}
}
