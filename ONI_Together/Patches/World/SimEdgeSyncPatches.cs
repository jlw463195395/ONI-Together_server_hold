using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Synchronization;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Phase 1 Sim-Edge source-clock hooks (2026-12-18), host only and no wire change:
	/// <list type="bullet">
	/// <item>gas/liquid ConduitFlow.Sim200ms: the same tick-edge test as the solid rails (SolidConduitSyncPatches), so
	/// pipe contents go out on the call that moved them;</item>
	/// <item>LogicCircuitManager.PropagateSignals: runs once per 0.1 s logic tick (and after a circuit rebuild), so
	/// discrete automation changes go out on the tick they happen in, not on the next 1 s sample.</item>
	/// </list>
	/// Both postfixes also run when WorldTimelineSimPatches skips or filters the original for paused worlds.
	/// </summary>
	internal static class SimEdgeSyncPatches
	{
		[HarmonyPatch(typeof(ConduitFlow), nameof(ConduitFlow.Sim200ms))]
		internal static class ConduitFlow_Sim200ms_SyncPatch
		{
			private static void Prefix(ConduitFlow __instance, float dt, out bool __state)
			{
				__state = __instance != null
					&& HighTickSettings.ConduitSimEdge
					&& MultiplayerSession.IsHostInSession
					&& Shared.Sync.SimEdgeRules.ConduitWillTick(__instance.elapsedTime, dt);
			}

			private static void Postfix(ConduitFlow __instance, bool __state)
			{
				if (__state)
					ConduitFlowSyncer.Instance?.OnHostConduitTick(__instance);
			}
		}

		[HarmonyPatch(typeof(LogicCircuitManager), "PropagateSignals")]
		internal static class LogicCircuitManager_PropagateSignals_SyncPatch
		{
			private static void Postfix()
			{
				if (HighTickSettings.LogicTickSync && MultiplayerSession.IsHostInSession)
					LogicStateSyncer.Instance?.OnHostLogicTick();
			}
		}
	}
}
