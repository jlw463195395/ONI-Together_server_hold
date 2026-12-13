using ONI_Together.DebugTools;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	internal class BulkPacketMonitor : MonoBehaviour
	{
		// 64 Hz polling (every frame at 60-64 FPS) so bulk packets leave with minimal added latency;
		// PacketSender's PacketUpdateRunner handles per-packet-type pacing.
		private const double UpdateIntervalSeconds = 0.0156;
		private double _nextDispatchTime;

		public void LateUpdate()
		{
			if (!MultiplayerSession.InActiveSession)
				return;

			double now = MonotonicClock.Seconds;
			if (now < _nextDispatchTime)
				return;

			_nextDispatchTime = now + UpdateIntervalSeconds;
			PacketSender.DispatchPendingBulkPackets();
		}
	}
}
