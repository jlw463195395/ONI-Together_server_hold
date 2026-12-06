using UnityEngine;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles IUserControlledCapacity buildings (reservoirs, storages).
	/// </summary>
	public class CapacityHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = new int[]
		{
			Shared.Helpers.DeterministicHash.Hash32("Capacity"),
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			if (packet.ConfigHash != Shared.Helpers.DeterministicHash.Hash32("Capacity")) return false;

			var capacityControl = go.GetComponent<IUserControlledCapacity>() ?? go.GetSMI<IUserControlledCapacity>();
			if (capacityControl == null) return false;

			capacityControl.UserMaxCapacity = packet.Value;
			if (capacityControl is ONI_Together.SharedUniverse.PodMailbox mailBox)
			{
				ONI_Together.SharedUniverse.PodMailPatches.RefreshActiveCapacityScreen(mailBox);
				ONI_Together.SharedUniverse.PodMailSideScreen.RefreshOpen();
			}
			//DebugConsole.Log($"[CapacityHandler] Set UserMaxCapacity={packet.Value} on {go.name}");
			return true;
		}
	}
}
