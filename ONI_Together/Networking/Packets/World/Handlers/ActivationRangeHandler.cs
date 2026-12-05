using UnityEngine;
using HarmonyLib;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles IActivationRangeTarget buildings (SmartReservoir, BatterySmart, MassageTable).
	/// </summary>
	public class ActivationRangeHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = new int[]
		{
			Shared.Helpers.DeterministicHash.Hash32("Activate"),
			Shared.Helpers.DeterministicHash.Hash32("Deactivate"),
			Shared.Helpers.DeterministicHash.Hash32("SmartReservoirActivate"),
			Shared.Helpers.DeterministicHash.Hash32("SmartReservoirDeactivate"),
			Shared.Helpers.DeterministicHash.Hash32("MassageTableActivate"),
			Shared.Helpers.DeterministicHash.Hash32("MassageTableDeactivate"),
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			var activationRange = go.GetComponent<IActivationRangeTarget>();
			if (activationRange == null) return false;

			int hash = packet.ConfigHash;

			// Handle SmartReservoir specific hashes
			if (hash == Shared.Helpers.DeterministicHash.Hash32("SmartReservoirActivate"))
			{
				activationRange.ActivateValue = packet.Value;
				//DebugConsole.Log($"[ActivationRangeHandler] Set SmartReservoir ActivateValue={packet.Value}");
				return true;
			}
			if (hash == Shared.Helpers.DeterministicHash.Hash32("SmartReservoirDeactivate"))
			{
				activationRange.DeactivateValue = packet.Value;
				//DebugConsole.Log($"[ActivationRangeHandler] Set SmartReservoir DeactivateValue={packet.Value}");
				return true;
			}

			// Handle MassageTable specific hashes
			if (hash == Shared.Helpers.DeterministicHash.Hash32("MassageTableActivate"))
			{
				activationRange.ActivateValue = packet.Value;
				//DebugConsole.Log($"[ActivationRangeHandler] Set MassageTable ActivateValue={packet.Value}");
				return true;
			}
			if (hash == Shared.Helpers.DeterministicHash.Hash32("MassageTableDeactivate"))
			{
				activationRange.DeactivateValue = packet.Value;
				//DebugConsole.Log($"[ActivationRangeHandler] Set MassageTable DeactivateValue={packet.Value}");
				return true;
			}

			// Handle generic hashes (e.g., Smart Battery)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("Activate"))
			{
				activationRange.ActivateValue = packet.Value;
				//DebugConsole.Log($"[ActivationRangeHandler] Set ActivateValue={packet.Value}");
				return true;
			}
			if (hash == Shared.Helpers.DeterministicHash.Hash32("Deactivate"))
			{
				activationRange.DeactivateValue = packet.Value;
				//DebugConsole.Log($"[ActivationRangeHandler] Set DeactivateValue={packet.Value}");
				return true;
			}

			return false;
		}
	}
}
