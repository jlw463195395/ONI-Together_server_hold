using UnityEngine;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles LogicAlarm (Automated Notifier) buildings.
	/// </summary>
	public class AlarmHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = new int[]
		{
			// New hash names (from side screen patches)
			Shared.Helpers.DeterministicHash.Hash32("AlarmName"),
			Shared.Helpers.DeterministicHash.Hash32("AlarmTooltip"),
			Shared.Helpers.DeterministicHash.Hash32("AlarmPause"),
			Shared.Helpers.DeterministicHash.Hash32("AlarmZoom"),
			Shared.Helpers.DeterministicHash.Hash32("AlarmType"),
			// Legacy hash names (from OnCopySettings patch)
			Shared.Helpers.DeterministicHash.Hash32("AlarmNotificationName"),
			Shared.Helpers.DeterministicHash.Hash32("AlarmNotificationTooltip"),
			Shared.Helpers.DeterministicHash.Hash32("AlarmNotificationType"),
			Shared.Helpers.DeterministicHash.Hash32("AlarmPauseOnNotify"),
			Shared.Helpers.DeterministicHash.Hash32("AlarmZoomOnNotify"),
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			var alarm = go.GetComponent<LogicAlarm>();
			if (alarm == null) return false;

			int hash = packet.ConfigHash;

			// Name (both old and new hash)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("AlarmName") || hash == Shared.Helpers.DeterministicHash.Hash32("AlarmNotificationName"))
			{
				if (packet.ConfigType == BuildingConfigType.String && !string.IsNullOrEmpty(packet.StringValue))
				{
					alarm.notificationName = packet.StringValue;
					alarm.UpdateNotification(true);
					//DebugConsole.Log($"[AlarmHandler] Set notificationName='{packet.StringValue}' on {go.name}");
					return true;
				}
			}

			// Tooltip (both old and new hash)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("AlarmTooltip") || hash == Shared.Helpers.DeterministicHash.Hash32("AlarmNotificationTooltip"))
			{
				if (packet.ConfigType == BuildingConfigType.String)
				{
					alarm.notificationTooltip = packet.StringValue ?? "";
					alarm.UpdateNotification(true);
					//DebugConsole.Log($"[AlarmHandler] Set notificationTooltip='{packet.StringValue}' on {go.name}");
					return true;
				}
			}

			// Pause (both old and new hash)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("AlarmPause") || hash == Shared.Helpers.DeterministicHash.Hash32("AlarmPauseOnNotify"))
			{
				alarm.pauseOnNotify = packet.Value > 0.5f;
				alarm.UpdateNotification(true);
				//DebugConsole.Log($"[AlarmHandler] Set pauseOnNotify={alarm.pauseOnNotify} on {go.name}");
				return true;
			}

			// Zoom (both old and new hash)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("AlarmZoom") || hash == Shared.Helpers.DeterministicHash.Hash32("AlarmZoomOnNotify"))
			{
				alarm.zoomOnNotify = packet.Value > 0.5f;
				alarm.UpdateNotification(true);
				//DebugConsole.Log($"[AlarmHandler] Set zoomOnNotify={alarm.zoomOnNotify} on {go.name}");
				return true;
			}

			// Type (both old and new hash)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("AlarmType") || hash == Shared.Helpers.DeterministicHash.Hash32("AlarmNotificationType"))
			{
				alarm.notificationType = (NotificationType)(int)packet.Value;
				alarm.UpdateNotification(true);
				//DebugConsole.Log($"[AlarmHandler] Set notificationType={alarm.notificationType} on {go.name}");
				return true;
			}

			return false;
		}
	}
}
