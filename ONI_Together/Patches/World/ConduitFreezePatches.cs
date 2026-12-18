using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Synchronization;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Slice 3b (2026-12-18): frozen gas and liquid pipes on clients (ConduitClientFreeze) and the host's helpers for it.
	/// <list type="bullet">
	/// <item>ConduitFlow.Sim200ms, client: skipped while frozen; ConduitClientFreeze advances elapsedTime and runs the conduit
	/// updaters on the 1 s tick. Priority.Last, so WorldTimelineSimPatches has already taken paused worlds' updaters out
	/// (and puts them back in its finalizer). Host: marks the flow as ticking for ConduitFlowSyncer.EnqueueImmediate.</item>
	/// <item>ConduitFlow.AddElement / both RemoveElement overloads, client while frozen: dry runs (vanilla's result, nothing
	/// written). Every pipe write the game makes outside the host packets comes from a conduit updater (bridges, valves,
	/// overflow / priority valves, the conductive bridge, vents' consumers); consumers, dispensers, filters, the empty-pipe
	/// errand and the Morb maker are already blocked on clients.</item>
	/// <item>ConduitSensor / AirConditioner spawn: the host's fine-threshold cells (ConduitFineCellRegistry).</item>
	/// </list>
	/// </summary>
	internal static class ConduitFreezePatches
	{
		[HarmonyPatch(typeof(ConduitFlow), nameof(ConduitFlow.Sim200ms))]
		internal static class ConduitFlow_Sim200ms_FreezePatch
		{
			[HarmonyPriority(Priority.Last)]
			private static bool Prefix(ConduitFlow __instance, float dt, out int __state)
			{
				__state = 0;
				if (__instance == null)
					return true;
				if (MultiplayerSession.IsHostInSession)
				{
					if (HighTickSettings.ConduitSimEdge && Shared.Sync.SimEdgeRules.ConduitWillTick(__instance.elapsedTime, dt))
					{
						var game = Game.Instance;
						__state = game == null ? 0
							: ReferenceEquals(__instance, game.gasConduitFlow) ? ConduitFlowSyncer.CONDUIT_MASK_GAS
							: ReferenceEquals(__instance, game.liquidConduitFlow) ? ConduitFlowSyncer.CONDUIT_MASK_LIQUID : 0;
						ConduitFlowSyncer.HostTickFlowMask |= __state;
					}
					return true;
				}
				if (!ConduitClientFreeze.ShouldFreeze(__instance))
					return true;
				ConduitClientFreeze.FrozenSim200ms(__instance, dt);
				return false;
			}

			private static void Finalizer(int __state)
			{
				if (__state != 0)
					ConduitFlowSyncer.HostTickFlowMask &= ~__state;
			}
		}

		[HarmonyPatch(typeof(ConduitFlow), nameof(ConduitFlow.AddElement))]
		internal static class ConduitFlow_AddElement_FreezePatch
		{
			[HarmonyPriority(Priority.First)]
			private static bool Prefix(ConduitFlow __instance, int cell_idx, SimHashes element, float mass, ref float __result)
			{
				if (!ConduitClientFreeze.ShouldFreeze(__instance))
					return true;
				__result = ConduitClientFreeze.DryAdd(__instance, cell_idx, element, mass);
				return false;
			}
		}

		[HarmonyPatch(typeof(ConduitFlow), nameof(ConduitFlow.RemoveElement), new[] { typeof(int), typeof(float) })]
		internal static class ConduitFlow_RemoveElementCell_FreezePatch
		{
			[HarmonyPriority(Priority.First)]
			private static bool Prefix(ConduitFlow __instance, int cell, float delta, ref ConduitFlow.ConduitContents __result)
			{
				if (!ConduitClientFreeze.ShouldFreeze(__instance))
					return true;
				__result = Grid.IsValidCell(cell)
					? ConduitClientFreeze.DryRemove(__instance, __instance.GetConduit(cell), delta)
					: ConduitFlow.ConduitContents.Empty;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConduitFlow), nameof(ConduitFlow.RemoveElement), new[] { typeof(ConduitFlow.Conduit), typeof(float) })]
		internal static class ConduitFlow_RemoveElementConduit_FreezePatch
		{
			[HarmonyPriority(Priority.First)]
			private static bool Prefix(ConduitFlow __instance, ConduitFlow.Conduit conduit, float delta, ref ConduitFlow.ConduitContents __result)
			{
				if (!ConduitClientFreeze.ShouldFreeze(__instance))
					return true;
				__result = ConduitClientFreeze.DryRemove(__instance, conduit, delta);
				return false;
			}
		}

		/// <summary>
		/// A pipe built or removed anywhere rebuilds SOAInfo and resets every conduit's flow info; the host does not resend
		/// unchanged cells, so a frozen client puts its last host flow info back (ConduitFlowSyncer.RestoreFlowInfoAfterRebuild).
		/// </summary>
		[HarmonyPatch(typeof(ConduitFlow), "OnUtilityNetworksRebuilt")]
		internal static class ConduitFlow_OnUtilityNetworksRebuilt_FreezePatch
		{
			private static void Postfix(ConduitFlow __instance)
			{
				if (ConduitClientFreeze.ShouldFreeze(__instance))
					ConduitFlowSyncer.Instance?.RestoreFlowInfoAfterRebuild(__instance);
			}
		}

		[HarmonyPatch(typeof(ConduitSensor), "OnSpawn")]
		internal static class ConduitSensor_OnSpawn_FinePatch
		{
			private static void Postfix(ConduitSensor __instance)
			{
				if (__instance is ConduitTemperatureSensor)
					ConduitFineCellRegistry.Register(__instance);
			}
		}

		[HarmonyPatch(typeof(ConduitSensor), "OnCleanUp")]
		internal static class ConduitSensor_OnCleanUp_FinePatch
		{
			private static void Postfix(ConduitSensor __instance)
			{
				if (__instance is ConduitTemperatureSensor)
					ConduitFineCellRegistry.Unregister(__instance);
			}
		}

		[HarmonyPatch(typeof(AirConditioner), "OnSpawn")]
		internal static class AirConditioner_OnSpawn_FinePatch
		{
			private static void Postfix(AirConditioner __instance)
			{
				ConduitFineCellRegistry.Register(__instance);
			}
		}

		/// <summary>
		/// Slice 4 (Slice 3 review): the unregister that matches AirConditioner_OnSpawn_FinePatch. AirConditioner has no
		/// OnCleanUp of its own (U60, decompiled): [HarmonyPatch(typeof(AirConditioner), "OnCleanUp")] would resolve to the
		/// inherited KMonoBehaviour.OnCleanUp and patch every component's cleanup. Its building's cleanup runs it instead
		/// (a prefix: the AirConditioner component may already be destroyed by the postfix).
		/// </summary>
		[HarmonyPatch(typeof(BuildingComplete), nameof(BuildingComplete.OnCleanUp))]
		internal static class AirConditioner_CleanUp_FinePatch
		{
			private static void Prefix(BuildingComplete __instance)
			{
				if (ConduitFineCellRegistry.SourceCount == 0 || __instance == null) return;
				if (__instance.TryGetComponent<AirConditioner>(out var conditioner))
					ConduitFineCellRegistry.Unregister(conditioner);
			}
		}
	}
}
