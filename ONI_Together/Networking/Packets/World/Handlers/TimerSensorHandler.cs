using UnityEngine;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles LogicTimerSensor and LogicTimeOfDaySensor buildings.
	/// </summary>
	public class TimerSensorHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = new int[]
		{
			Shared.Helpers.DeterministicHash.Hash32("TimerOnDuration"),
			Shared.Helpers.DeterministicHash.Hash32("TimerOffDuration"),
			Shared.Helpers.DeterministicHash.Hash32("StartTime"),
			Shared.Helpers.DeterministicHash.Hash32("Duration"),
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			int hash = packet.ConfigHash;

			// Handle LogicTimerSensor
			var timerSensor = go.GetComponent<LogicTimerSensor>();
			if (timerSensor != null)
			{
				if (hash == Shared.Helpers.DeterministicHash.Hash32("TimerOnDuration"))
				{
					timerSensor.onDuration = packet.Value;
					//DebugConsole.Log($"[TimerSensorHandler] Set onDuration={packet.Value} on {go.name}");
					return true;
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("TimerOffDuration"))
				{
					timerSensor.offDuration = packet.Value;
					//DebugConsole.Log($"[TimerSensorHandler] Set offDuration={packet.Value} on {go.name}");
					return true;
				}
			}

			// Handle LogicTimeOfDaySensor (Cycle Sensor)
			var cycleSensor = go.GetComponent<LogicTimeOfDaySensor>();
			if (cycleSensor != null)
			{
				if (hash == Shared.Helpers.DeterministicHash.Hash32("StartTime"))
				{
					cycleSensor.startTime = packet.Value;
					//DebugConsole.Log($"[TimerSensorHandler] Set startTime={packet.Value} on {go.name}");
					return true;
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("Duration"))
				{
					cycleSensor.duration = packet.Value;
					//DebugConsole.Log($"[TimerSensorHandler] Set duration={packet.Value} on {go.name}");
					return true;
				}
			}

			return false;
		}
	}
}
