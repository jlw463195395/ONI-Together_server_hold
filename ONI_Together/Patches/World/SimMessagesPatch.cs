using HarmonyLib;
using ONI_Together.Misc.World;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
	[HarmonyPatch(typeof(SimMessages), nameof(SimMessages.ModifyCell))]
	public static class SimMessagesPatch
	{
		[HarmonyPrefix]
		public static void Prefix(
				int gameCell,
				ushort elementIdx,
				float temperature,
				float mass,
				byte disease_idx,
				int disease_count,
				ref SimMessages.ReplaceType replace_type,
				bool do_vertical_solid_displacement,
				int callbackIdx
		)
		{
			using var _ = Profiler.Scope();

			// Protocol 38 (Layer 1): Clients must never locally displace ambient gas/liquid into adjacent
			// cells when building tiles (SimCellOccupier.OnSpawn) or closing airlocks (Door.SetSimState).
			// Downgrading ReplaceAndDisplace -> Replace preserves the tile/door cell's solid element and
			// completion callback while preventing clients from shoving stale/phantom gas into vacuum rooms;
			// any real host displacement arrives authoritatively via CellDeltaSyncer.
			if (MultiplayerSession.IsClientOrLoadingMultiplayer)
			{
				if (replace_type == SimMessages.ReplaceType.ReplaceAndDisplace)
					replace_type = SimMessages.ReplaceType.Replace;
				return;
			}

			if (!MultiplayerSession.IsHost || !Grid.IsValidCell(gameCell)) return;

			// M5 CellDeltaSyncer scans the post-Sim grid authoritatively per player.
			// Forwarding raw SimMessages.ModifyCell calls into the legacy 10s WorldUpdateBatcher
			// replays stale states and — worse — converts additive AddRemoveSubstance(ReplaceType.None)
			// calls (e.g. GasVent overpressure tricks with 700g water) into destructive Replace overwrites.
			if (CellDeltaSyncer.Enabled) return;
			if (replace_type == SimMessages.ReplaceType.None || mass < 0f) return;

			// Enqueue update to batcher (legacy mode only)
			WorldUpdateBatcher.Queue(new WorldUpdatePacket.CellUpdate
			{
				Cell = gameCell,
				ElementIdx = elementIdx,
				Temperature = temperature,
				Mass = mass,
				DiseaseIdx = disease_idx,
				DiseaseCount = disease_count
			});
		}
	}
}
