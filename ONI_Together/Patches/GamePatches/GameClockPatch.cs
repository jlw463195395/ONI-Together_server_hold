using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using System;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.GamePatches
{
	[HarmonyPatch(typeof(GameClock))]
	public static class GameClockPatch
	{
		public static bool allowAddTimeForSetTime = false;

		private static float _lastSentTime = 0f;
		private static int _lastCycle = -1;

		[HarmonyPatch(nameof(GameClock.OnPrefabInit))]
		[HarmonyPostfix]
		public static void OnPrefabInit_Postfix(GameClock __instance)
		{
			_lastSentTime = __instance.GetTime();
			_lastCycle = __instance.GetCycle();
			GameServerHardSync.ResetCycleCounter();
			ONI_Together.Networking.Synchronization.ClientClockSync.Reset();

			// Attach OxySync time sync component directly to GameClock
			if (!__instance.TryGetComponent<GameTimeSyncer>(out var gtsc))
				__instance.gameObject.AddComponent<GameTimeSyncer>();
        }

		[HarmonyPatch(nameof(GameClock.OnDeserialized))]
		[HarmonyPostfix]
		public static void OnDeserialized_Postfix(GameClock __instance)
		{
            // Save loaded
            _lastSentTime = __instance.GetTime();
            _lastCycle = __instance.GetCycle();
            GameServerHardSync.ResetCycleCounter();
        }

		// Clients advance time locally and the host's samples steer it (ClientClockSync, perf/motion A-F8): the clock
		// runs 0.5-1.5x to close an error and stands still only while the host itself sends nothing (SetTime's own
		// AddTime is never adjusted).
		[HarmonyPatch(nameof(GameClock.AddTime))]
		[HarmonyPrefix]
		public static bool AddTime_Prefix(GameClock __instance, ref float dt)
		{
			if (allowAddTimeForSetTime || !MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
				return true;
			dt = ONI_Together.Networking.Synchronization.ClientClockSync.Spend(__instance, dt);
			return dt > 0f;
		}

		// Host logic: send WorldCyclePacket every 1s and trigger HardSync at cycle start
		[HarmonyPatch(nameof(GameClock.AddTime))]
		[HarmonyPostfix]
		public static void AddTime_Postfix(GameClock __instance, float dt)
		{
			using var _ = Profiler.Scope();

			try
			{
				if (!MultiplayerSession.InActiveSession)
					return;

				ONI_Together.SharedUniverse.WorldClockService.RefreshActive();
				if (!MultiplayerSession.IsHost)
				{
					// Clients advance every running planet's clock with the steered dt between the host's 2 s snapshots.
					// Skip during ClientClockSync forward snaps (allowAddTimeForSetTime) so hot-join catch-up jumps
					// never double-advance per-planet ActiveSeconds (authoritative WorldTimelineStatePacket aligns them).
					if (!allowAddTimeForSetTime)
					{
						ONI_Together.SharedUniverse.WorldTimelineState.Instance?.ClientTickClock(dt);
						ONI_Together.SharedUniverse.WorldClockService.DispatchWorldEvents();
					}
					return;
				}

				ONI_Together.SharedUniverse.WorldTimelineState.Instance?.HostTickClock(dt);
				ONI_Together.SharedUniverse.WorldClockService.DispatchWorldEvents();

				float currentTime = __instance.GetTime();
				int currentCycle = __instance.GetCycle();
				bool cycleChanged = currentCycle != _lastCycle;

				// 1. Broadcast world time every 0.2s (dedicated high-tick) / 1s (listen)
				// and immediately on cycle transitions.
				float broadcastInterval = ONI_Together.Networking.Synchronization.HighTickSettings.UseDedicatedHighTickProfile
					? ONI_Together.Networking.Synchronization.HighTickSettings.DedicatedClockSyncIntervalSeconds
					: 1f;
				if (cycleChanged || Mathf.Abs(currentTime - _lastSentTime) >= broadcastInterval)
				{
					_lastSentTime = currentTime;
					float cycleTime = __instance.GetTimeSinceStartOfCycle();

					GameTimeSyncer.Instance?.BroadcastTime(currentCycle, cycleTime);

					if (MultiplayerSession.HasRemotePlayers)
					{
						PacketSender.SendToAllClients(new ONI_Together.Networking.Packets.World.WorldCyclePacket
						{
							Cycle = currentCycle,
							CycleTime = cycleTime
						}, cycleChanged ? PacketSendMode.Reliable : PacketSendMode.Unreliable);
					}
				}

				// 2. Trigger HardSync at the configured cycle interval
				if (cycleChanged)
				{
					_lastCycle = currentCycle;

					GameServerHardSync.hardSyncDoneThisCycle = false;

					int interval = Configuration.Instance.Host.Server.GetHardSyncCycleInterval();
					DebugConsole.Log($"[HardSync] New cycle detected ({currentCycle}) — auto hard sync interval: {interval} cycle(s).");

					GameServerHardSync.NotifyCycleStarted();
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[GameClockPatch.AddTime_Postfix] {ex}");
			}
		}
	}
}
