using System;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.States;
using ONI_Together.Networking.Synchronization;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
	[HarmonyPatch(typeof(FallingWater), "AddParticle", new System.Type[] { typeof(int), typeof(ushort), typeof(float), typeof(float), typeof(byte), typeof(int), typeof(bool), typeof(bool), typeof(bool), typeof(bool) })]
	public static class FallingWaterPatch
	{
		public static bool Prefix(
				int cell,
				ushort elementIdx,
				float base_mass,
				float temperature,
				byte disease_idx,
				int base_disease_count,
				bool skip_sound,
				bool skip_decor,
				bool debug_track,
				bool disable_randomness)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession) return true;

			if (FallingObjectPacket.IsApplying) return true; // Allow packet application

			if (MultiplayerSession.IsHost)
			{
				// Host: Allow, and send visual droplet only to clients currently viewing this world.
				// Sync liquid/solid droplets down to 5 g so micro bead locks & vent droplets replicate cleanly.
				// Protocol 39: collected per client and frame, sent as FallingParticlesBatchPacket at the end of the frame.
				if (base_mass > 0.005f && Grid.IsValidCell(cell) && elementIdx < ElementLoader.elements.Count)
				{
					int worldId = Grid.WorldIdx[cell];
					bool built = false;
					var particle = default(Shared.Sync.FallingParticle);
					var syncer = ONI_Together.Networking.Components.WorldStateSyncer.Instance;
					foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
					{
						if (player == null || player.PlayerId == MultiplayerSession.HostUserID || !player.ProtocolVerified || player.readyState != ClientReadyState.Ready)
							continue;
						int activeWorld = WorldViewRegistry.GetActiveWorld(player.PlayerId);
						if (worldId != byte.MaxValue && activeWorld >= 0 && activeWorld != worldId)
							continue;
						if (syncer != null && !syncer.IsCellInPlayerViewport(player.PlayerId, cell))
							continue;
						if (!built)
						{
							particle = new Shared.Sync.FallingParticle
							{
								Cell = cell,
								ElementIdx = elementIdx,
								Mass = base_mass,
								Temperature = temperature,
								DiseaseIdx = disease_idx,
								DiseaseCount = base_disease_count,
								IsLiquid = ElementLoader.elements[elementIdx].IsLiquid,
							};
							built = true;
						}
						FallingParticleBatcher.Add(player.PlayerId, particle);
					}
				}
				return true;
			}
			else
			{
				// Client: Suppress local creation to avoid desync/duplication
				return false;
			}
		}
	}

	[HarmonyPatch(typeof(FallingWater), "AddToSim")]
	internal static class FallingWater_AddToSim_Patch
	{
		private delegate void RemoveParticleDelegate(FallingWater instance, int particleIdx, ref int num_particles);
		private static readonly RemoveParticleDelegate RemoveParticleFn = CreateRemoveParticleDelegate();

		private static RemoveParticleDelegate CreateRemoveParticleDelegate()
		{
			var method = AccessTools.Method(typeof(FallingWater), "RemoveParticle", new[] { typeof(int), typeof(int).MakeByRefType() });
			return method != null
				? (RemoveParticleDelegate)Delegate.CreateDelegate(typeof(RemoveParticleDelegate), method)
				: null;
		}

		private static bool Prefix(FallingWater __instance, int cell, int particleIdx, ref int num_particles)
		{
			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
				return true;

			// In multiplayer, falling droplets on clients are always visual only regardless of local
			// client config flags: the host owns cell mass, so calling SimMessages.AddRemoveSubstance
			// locally would double-deposit mass or displace thin liquids (e.g. 700g vent water).
			if (RemoveParticleFn != null)
			{
				RemoveParticleFn(__instance, particleIdx, ref num_particles);
				return false;
			}

			return true;
		}
	}
}
