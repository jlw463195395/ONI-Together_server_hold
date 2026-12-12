using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using System;
using Shared.Profiling;

namespace ONI_Together.Patches
{
	[HarmonyPatch(typeof(SpeedControlScreen))]
	public static class SpeedControlScreen_SendSpeedPacketPatch
	{
		public static bool IsSyncing = false;

		[HarmonyPatch("OnPrefabInit")]
		[HarmonyPostfix]
		public static void OnPrefabInit_Postfix(SpeedControlScreen __instance)
		{
			if (!__instance.TryGetComponent<GameSpeedSyncer>(out _))
				__instance.gameObject.AddComponent<GameSpeedSyncer>();
		}

		[HarmonyPatch("SetSpeed")]
		[HarmonyPostfix]
		public static void SetSpeed_Postfix(int Speed)
		{
			using var _ = Profiler.Scope();

			try
			{
				if (IsSyncing) return;
				if (!MultiplayerSession.InActiveSession) return;
				if (MultiplayerSession.IsClient && GameClient.State != Networking.States.ClientState.InGame) return;
				// ONI calls SetSpeed during save load (and players can pick a speed while paused):
				// never let a SetSpeed call while paused unpause the server.
				if (SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused) return;

				GameSpeedSyncer.Instance?.RequestSetSpeed(Speed);
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[SpeedControlPatch.SetSpeed_Postfix] {ex}");
			}
		}

		[HarmonyPatch(nameof(SpeedControlScreen.TogglePause))]
		[HarmonyPrefix]
		[HarmonyPriority(Priority.First)]
		public static bool TogglePause_Prefix()
		{
			try
			{
				if (ONI_Together.SharedUniverse.WorldTimelineService.TryInterceptSpacebarToggle())
					return false;
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[SpeedControlPatch.TogglePause_Prefix] {ex}");
			}
			return true;
		}

		[HarmonyPatch(nameof(SpeedControlScreen.TogglePause))]
		[HarmonyPostfix]
		public static void TogglePause_Postfix(bool __runOriginal)
		{
			if (!__runOriginal) return;
			using var _ = Profiler.Scope();

			try
			{
				if (IsSyncing) return;
				if (!MultiplayerSession.InActiveSession) return;
				if (MultiplayerSession.IsClient && GameClient.State != Networking.States.ClientState.InGame) return;

				// Original TogglePause has already run. Determine the resulting state.
				var newState = SpeedControlScreen.Instance.IsPaused
					? (int)GameSpeedSyncer.SpeedState.Paused
					: SpeedControlScreen.Instance.GetSpeed();

				GameSpeedSyncer.Instance?.RequestSetSpeed(newState);
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[SpeedControlPatch.TogglePause_Postfix] {ex}");
			}
		}
	}
}
