using UnityEngine;
using ONI_Together.DebugTools;
using ONI_Together.Patches.World;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles GeoTuner (Geyser Tuner) buildings: the future geyser picked in the side screen (both directions),
	/// and, on clients only, the host's assigned geyser, research-worked flag and expiration timer
	/// (see <see cref="GeoTunerStateSyncPatches"/>).
	/// </summary>
	public class GeoTunerHandler : IBuildingConfigHandler
	{
		private static readonly int FutureGeyserHash = Shared.Helpers.DeterministicHash.Hash32("GeoTunerGeyser");

		private static readonly int[] _hashes = new int[]
		{
			FutureGeyserHash,
			GeoTunerStateSyncPatches.AssignedGeyserHash,
			GeoTunerStateSyncPatches.WorkedHash,
			GeoTunerStateSyncPatches.TimerHash,
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			var geoTuner = go.GetSMI<GeoTuner.Instance>();
			if (geoTuner == null) return false;

			if (packet.ConfigHash == FutureGeyserHash)
			{
				geoTuner.AssignFutureGeyser(FindGeyser(geoTuner, (int)packet.Value));
				return true;
			}

			// Host-only state: never take it from a client.
			if (!MultiplayerSession.IsClient)
				return packet.ConfigHash == GeoTunerStateSyncPatches.AssignedGeyserHash
					|| packet.ConfigHash == GeoTunerStateSyncPatches.WorkedHash
					|| packet.ConfigHash == GeoTunerStateSyncPatches.TimerHash;

			try
			{
				if (packet.ConfigHash == GeoTunerStateSyncPatches.AssignedGeyserHash)
				{
					var geyser = FindGeyser(geoTuner, (int)packet.Value);
					if (geoTuner.GetAssignedGeyser() != geyser)
						geoTuner.AssignGeyser(geyser);
					return true;
				}
				if (packet.ConfigHash == GeoTunerStateSyncPatches.WorkedHash)
				{
					geoTuner.sm.hasBeenWorkedByResearcher.Set(packet.Value > 0.5f, geoTuner);
					return true;
				}
				if (packet.ConfigHash == GeoTunerStateSyncPatches.TimerHash)
				{
					geoTuner.sm.expirationTimer.Set(Mathf.Max(0f, packet.Value), geoTuner);
					return true;
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[GeoTunerHandler] Applying host geotuner state on {go.name} failed: {ex.Message}");
				return true;
			}
			return false;
		}

		private static Geyser FindGeyser(GeoTuner.Instance geoTuner, int geyserCell)
		{
			if (geyserCell < 0 || !Grid.IsValidCell(geyserCell))
				return null;
			foreach (var geyser in global::Components.Geysers.GetItems(geoTuner.GetMyWorldId()))
			{
				if (geyser != null && Grid.PosToCell(geyser.gameObject) == geyserCell)
					return geyser;
			}
			return null;
		}
	}
}
