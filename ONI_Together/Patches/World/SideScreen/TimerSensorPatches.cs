using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Handlers;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// Patches for timer and cycle sensors (LogicTimerSensor, LogicTimeOfDaySensor, CritterSensor)
	/// </summary>

	/// <summary>
	/// Sync critter sensor checkbox toggles
	/// </summary>
	[HarmonyPatch(typeof(CritterSensorSideScreen), nameof(CritterSensorSideScreen.ToggleCritters))]
	public static class CritterSensorSideScreen_ToggleCritters_Patch
	{
		public static void Postfix(CritterSensorSideScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.targetSensor == null) return;

			var identity = __instance.targetSensor.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.targetSensor.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("CritterCountCritters"),
				Value = __instance.targetSensor.countCritters ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}
	}

	[HarmonyPatch(typeof(CritterSensorSideScreen), nameof(CritterSensorSideScreen.ToggleEggs))]
	public static class CritterSensorSideScreen_ToggleEggs_Patch
	{
		public static void Postfix(CritterSensorSideScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.targetSensor == null) return;

			var identity = __instance.targetSensor.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.targetSensor.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("CritterCountEggs"),
				Value = __instance.targetSensor.countEggs ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}
	}

	/// <summary>
	/// Sync LogicCritterCountSensor settings via OnCopySettings
	/// </summary>
	[HarmonyPatch(typeof(LogicCritterCountSensor), "OnCopySettings")]
	public static class LogicCritterCountSensor_OnCopySettings_Patch
	{
		public static void Postfix(LogicCritterCountSensor __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance == null) return;

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();
			int cell = Grid.PosToCell(__instance.gameObject);

			SendConfig(identity.NetId, cell, "CritterCountCritters", __instance.countCritters ? 1f : 0f, BuildingConfigType.Boolean);
			SendConfig(identity.NetId, cell, "CritterCountEggs", __instance.countEggs ? 1f : 0f, BuildingConfigType.Boolean);
			SendConfig(identity.NetId, cell, "Threshold", __instance.countThreshold, BuildingConfigType.Float);
			SendConfig(identity.NetId, cell, "ThresholdDirection", __instance.activateOnGreaterThan ? 1f : 0f, BuildingConfigType.Boolean);
		}

		private static void SendConfig(int netId, int cell, string key, float value, BuildingConfigType type)
		{
			var packet = new BuildingConfigPacket
			{
				NetId = netId,
				Cell = cell,
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32(key),
				Value = value,
				ConfigType = type
			};
			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}
	}

	/// <summary>
	/// Sync timer sensor settings via copy/paste
	/// </summary>
	[HarmonyPatch(typeof(LogicTimerSensor), nameof(LogicTimerSensor.OnCopySettings))]
	public static class LogicTimerSensor_OnCopySettings_Patch
	{
		public static void Postfix(LogicTimerSensor __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			// Sync both on and off durations
			var packetOn = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("TimerOnDuration"),
				Value = __instance.onDuration,
				ConfigType = BuildingConfigType.Float
			};
			var packetOff = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("TimerOffDuration"),
				Value = __instance.offDuration,
				ConfigType = BuildingConfigType.Float
			};
			var packetMode = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = TimerSensorExtraHandler.TimerDisplayCyclesModeHash,
				Value = __instance.displayCyclesMode ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost)
			{
				PacketSender.SendToAllClients(packetOn);
				PacketSender.SendToAllClients(packetOff);
				PacketSender.SendToAllClients(packetMode);
			}
			else
			{
				PacketSender.SendToHost(packetOn);
				PacketSender.SendToHost(packetOff);
				PacketSender.SendToHost(packetMode);
			}
		}
	}

	/// <summary>
	/// Sync timer sensor settings via direct slider changes
	/// </summary>
	[HarmonyPatch(typeof(TimerSideScreen), nameof(TimerSideScreen.ChangeSetting))]
	public static class TimerSideScreen_ChangeSetting_Patch
	{
		public static void Postfix(TimerSideScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.targetTimedSwitch == null) return;

			var identity = __instance.targetTimedSwitch.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			// Sync both on and off durations
			var packetOn = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.targetTimedSwitch.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("TimerOnDuration"),
				Value = __instance.targetTimedSwitch.onDuration,
				ConfigType = BuildingConfigType.Float
			};
			var packetOff = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.targetTimedSwitch.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("TimerOffDuration"),
				Value = __instance.targetTimedSwitch.offDuration,
				ConfigType = BuildingConfigType.Float
			};

			if (MultiplayerSession.IsHost)
			{
				PacketSender.SendToAllClients(packetOn);
				PacketSender.SendToAllClients(packetOff);
			}
			else
			{
				PacketSender.SendToHost(packetOn);
				PacketSender.SendToHost(packetOff);
			}
		}
	}

	/// <summary>
	/// Sync LogicTimeOfDaySensor via OnCopySettings (cycle sensor)
	/// </summary>
	[HarmonyPatch(typeof(LogicTimeOfDaySensor), nameof(LogicTimeOfDaySensor.OnCopySettings))]
	public static class LogicTimeOfDaySensor_OnCopySettings_Patch
	{
		public static void Postfix(LogicTimeOfDaySensor __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packetStart = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("StartTime"),
				Value = __instance.startTime,
				ConfigType = BuildingConfigType.Float
			};
			var packetDuration = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("Duration"),
				Value = __instance.duration,
				ConfigType = BuildingConfigType.Float
			};

			if (MultiplayerSession.IsHost)
			{
				PacketSender.SendToAllClients(packetStart);
				PacketSender.SendToAllClients(packetDuration);
			}
			else
			{
				PacketSender.SendToHost(packetStart);
				PacketSender.SendToHost(packetDuration);
			}
		}
	}

	/// <summary>
	/// Sync TimeRangeSideScreen.ChangeSetting (cycle sensor slider changes)
	/// </summary>
	[HarmonyPatch(typeof(TimeRangeSideScreen), nameof(TimeRangeSideScreen.ChangeSetting))]
	public static class TimeRangeSideScreen_ChangeSetting_Patch
	{
		public static void Postfix(TimeRangeSideScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.targetTimedSwitch == null) return;

			var identity = __instance.targetTimedSwitch.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packetStart = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.targetTimedSwitch.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("StartTime"),
				Value = __instance.startTime.value,
				ConfigType = BuildingConfigType.Float
			};
			var packetDuration = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.targetTimedSwitch.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("Duration"),
				Value = __instance.duration.value,
				ConfigType = BuildingConfigType.Float
			};

			if (MultiplayerSession.IsHost)
			{
				PacketSender.SendToAllClients(packetStart);
				PacketSender.SendToAllClients(packetDuration);
			}
			else
			{
				PacketSender.SendToHost(packetStart);
				PacketSender.SendToHost(packetDuration);
			}
		}
	}

	/// <summary>
	/// Handles TimerReset and TimerDisplayCyclesMode on LogicTimerSensor without modifying TimerSensorHandler.cs.
	/// </summary>
	internal sealed class TimerSensorExtraHandler : IBuildingConfigHandler
	{
		internal static readonly int TimerResetHash = Shared.Helpers.DeterministicHash.Hash32("TimerReset");
		internal static readonly int TimerDisplayCyclesModeHash = Shared.Helpers.DeterministicHash.Hash32("TimerDisplayCyclesMode");

		private static readonly int[] Hashes = new int[]
		{
			TimerResetHash,
			TimerDisplayCyclesModeHash,
		};

		public int[] SupportedConfigHashes => Hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			var timerSensor = go.GetComponent<LogicTimerSensor>();
			if (timerSensor == null)
				return false;

			if (packet.ConfigHash == TimerResetHash)
			{
				timerSensor.ResetTimer();
				return true;
			}
			if (packet.ConfigHash == TimerDisplayCyclesModeHash)
			{
				timerSensor.displayCyclesMode = packet.Value > 0.5f;
				return true;
			}
			return false;
		}
	}

	[HarmonyPatch(typeof(BuildingConfigHandlerRegistry), nameof(BuildingConfigHandlerRegistry.Initialize))]
	internal static class TimerSensorExtraHandler_RegisterPatch
	{
		internal static bool Registered;

		public static void Postfix()
		{
			if (Registered)
				return;
			Registered = true;
			BuildingConfigHandlerRegistry.RegisterHandler(new TimerSensorExtraHandler());
		}
	}

	[HarmonyPatch(typeof(BuildingConfigHandlerRegistry), nameof(BuildingConfigHandlerRegistry.Clear))]
	internal static class TimerSensorExtraHandler_ClearPatch
	{
		public static void Postfix()
		{
			TimerSensorExtraHandler_RegisterPatch.Registered = false;
		}
	}

	/// <summary>
	/// Sync TimerSideScreen.ResetTimer button click
	/// </summary>
	[HarmonyPatch(typeof(TimerSideScreen), "ResetTimer")]
	public static class TimerSideScreen_ResetTimer_Patch
	{
		public static void Postfix(TimerSideScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance?.targetTimedSwitch == null) return;

			var identity = __instance.targetTimedSwitch.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.targetTimedSwitch.gameObject),
				ConfigHash = TimerSensorExtraHandler.TimerResetHash,
				Value = 1f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}
	}

	/// <summary>
	/// Sync TimerSideScreen.ToggleMode (seconds vs cycles display mode)
	/// </summary>
	[HarmonyPatch(typeof(TimerSideScreen), "ToggleMode")]
	public static class TimerSideScreen_ToggleMode_Patch
	{
		public static void Postfix(TimerSideScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance?.targetTimedSwitch == null) return;

			var identity = __instance.targetTimedSwitch.gameObject.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.targetTimedSwitch.gameObject),
				ConfigHash = TimerSensorExtraHandler.TimerDisplayCyclesModeHash,
				Value = __instance.targetTimedSwitch.displayCyclesMode ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}
	}

	/// <summary>
	/// Suppress packet storm while TimerSideScreen initializes sliders/inputs for a newly selected sensor.
	/// </summary>
	[HarmonyPatch(typeof(TimerSideScreen), nameof(TimerSideScreen.SetTarget))]
	public static class TimerSideScreen_SetTarget_Patch
	{
		public static void Prefix(out bool __state)
		{
			__state = BuildingConfigPacket.IsApplyingPacket;
			BuildingConfigPacket.IsApplyingPacket = true;
		}

		public static void Finalizer(bool __state)
		{
			BuildingConfigPacket.IsApplyingPacket = __state;
		}
	}

	/// <summary>
	/// Force TimeRangeSideScreen to refresh from component values when SetTarget is called,
	/// while suppressing selection-triggered ChangeSetting packet spam.
	/// </summary>
	[HarmonyPatch(typeof(TimeRangeSideScreen), nameof(TimeRangeSideScreen.SetTarget))]
	public static class TimeRangeSideScreen_SetTarget_Patch
	{
		public static void Prefix(out bool __state)
		{
			__state = BuildingConfigPacket.IsApplyingPacket;
			BuildingConfigPacket.IsApplyingPacket = true;
		}

		public static void Postfix(TimeRangeSideScreen __instance, GameObject target)
		{
			using var _ = Profiler.Scope();

			if (__instance.targetTimedSwitch == null) return;

			bool prev = BuildingConfigPacket.IsApplyingPacket;
			BuildingConfigPacket.IsApplyingPacket = true;
			try
			{
				// Force update sliders from current component values
				__instance.startTime.value = __instance.targetTimedSwitch.startTime;
				__instance.duration.value = __instance.targetTimedSwitch.duration;
				__instance.ChangeSetting();
			}
			finally
			{
				BuildingConfigPacket.IsApplyingPacket = prev;
			}
		}

		public static void Finalizer(bool __state)
		{
			BuildingConfigPacket.IsApplyingPacket = __state;
		}
	}
}
