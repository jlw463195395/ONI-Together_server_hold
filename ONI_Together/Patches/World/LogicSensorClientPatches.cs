using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Sync;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Client anti-fight guards for automated logic sensors, timers, counters, delay gates,
	/// space scanners, and overheat damage triggers.
	///
	/// Design: Sim200ms on environmental sensors (Temp/Pressure/Light/Disease/Radiation/Critter)
	/// is deliberately left running so client SideScreen live readings stay populated from the
	/// synced grid, while Switch.SetState / Switch.Toggle mutations on automated sensor subclasses
	/// are blocked unless replaying an authoritative LogicStatePacket or BuildingConfigPacket.
	/// Manual player switches (LogicSwitch, CircuitSwitch, Gantry, ObjectDispenser) remain unaffected.
	/// </summary>
	internal static class LogicSensorClientPatches
	{
		internal static bool IsAutoLogicSensor(Switch sw)
		{
			return sw != null && LogicSwitchFilterPolicy.IsAutoLogicSensorTypeName(sw.GetType().Name);
		}

		private static bool AllowClientSwitchMutation(Switch sw)
		{
			if (!MultiplayerSession.IsClient)
				return true;
			if (LogicStateSyncer.IsApplyingPacket || BuildingConfigPacket.IsApplyingPacket)
				return true;
			return !IsAutoLogicSensor(sw);
		}

		[HarmonyPatch(typeof(Switch), "SetState", new[] { typeof(bool) })]
		public static class Switch_SetState_ClientGuard
		{
			private static bool Prefix(Switch __instance) => AllowClientSwitchMutation(__instance);
		}

		[HarmonyPatch(typeof(Switch), "Toggle")]
		public static class Switch_Toggle_ClientGuard
		{
			private static bool Prefix(Switch __instance) => AllowClientSwitchMutation(__instance);
		}

		[HarmonyPatch(typeof(LogicTimerSensor), nameof(LogicTimerSensor.Sim33ms), new[] { typeof(float) })]
		public static class LogicTimerSensor_Sim33ms_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient || LogicStateSyncer.IsApplyingPacket;
		}

		// Clients do not run full CircuitManager power draw simulation, so Sim200ms overwrites
		// host-synced LogicWattageSensor.currentWattage back to 0W every 200ms unless suppressed.
		[HarmonyPatch(typeof(LogicWattageSensor), nameof(LogicWattageSensor.Sim200ms), new[] { typeof(float) })]
		public static class LogicWattageSensor_Sim200ms_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient || LogicStateSyncer.IsApplyingPacket;
		}

		[HarmonyPatch(typeof(LogicCounter), nameof(LogicCounter.OnLogicValueChanged), new[] { typeof(object) })]
		public static class LogicCounter_OnLogicValueChanged_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient || LogicStateSyncer.IsApplyingPacket;
		}

		[HarmonyPatch(typeof(LogicCounter), nameof(LogicCounter.LogicTick))]
		public static class LogicCounter_LogicTick_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient || LogicStateSyncer.IsApplyingPacket;
		}

		[HarmonyPatch(typeof(LogicGateBuffer), nameof(LogicGateBuffer.onLogicTick))]
		public static class LogicGateBuffer_OnLogicTick_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient || LogicStateSyncer.IsApplyingPacket;
		}

		[HarmonyPatch(typeof(LogicGateBuffer), "GetCustomValue", new[] { typeof(int), typeof(int) })]
		public static class LogicGateBuffer_GetCustomValue_ClientGuard
		{
			private static bool Prefix(LogicGateBuffer __instance, ref int __result)
			{
				if (!MultiplayerSession.IsClient || LogicStateSyncer.IsApplyingPacket)
					return true;
				__result = __instance != null ? __instance.outputValueOne : 0;
				return false;
			}
		}

		[HarmonyPatch(typeof(LogicGateFilter), nameof(LogicGateFilter.onLogicTick))]
		public static class LogicGateFilter_OnLogicTick_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient || LogicStateSyncer.IsApplyingPacket;
		}

		[HarmonyPatch(typeof(LogicGateFilter), "GetCustomValue", new[] { typeof(int), typeof(int) })]
		public static class LogicGateFilter_GetCustomValue_ClientGuard
		{
			private static bool Prefix(LogicGateFilter __instance, ref int __result)
			{
				if (!MultiplayerSession.IsClient || LogicStateSyncer.IsApplyingPacket)
					return true;
				__result = __instance != null ? __instance.outputValueOne : 0;
				return false;
			}
		}

		[HarmonyPatch(typeof(CometDetector.Instance), nameof(CometDetector.Instance.ScanSky), new[] { typeof(bool) })]
		public static class CometDetector_ScanSky_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(ClusterCometDetector.Instance), nameof(ClusterCometDetector.Instance.ScanSky), new[] { typeof(bool) })]
		public static class ClusterCometDetector_ScanSky_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		// Overheatable triggers GameHashes.DoBuildingDamage every 7.5s on client while BuildingHP.DoDamage
		// is host-authoritative; suppress local client overheat damage triggers to avoid spurious churn.
		[HarmonyPatch(typeof(Overheatable.StatesInstance), nameof(Overheatable.StatesInstance.TryDoOverheatDamage))]
		public static class Overheatable_TryDoOverheatDamage_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}
	}
}
