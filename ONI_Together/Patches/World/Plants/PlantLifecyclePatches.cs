using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World.Plants
{
	[HarmonyPatch]
	internal static class PlantLifecyclePatches
	{
		/// <summary>
		/// Patch SingleEntityReceptacle.OnDepositObject instead of PlantablePlot.SpawnOccupyingObject:
		/// SpawnOccupyingObject runs BEFORE ConfigureOccupyingObject (RegisterWithPlant -> SetHarvestWhenReady)
		/// and BEFORE PositionOccupyingObject() moves the plant from the farm tile cell to its final cell (+1 row).
		/// Suppressing BuildingConfigPacket during deposit prevents premature plot-cell HarvestWhenReady packets,
		/// and re-deriving the plant's deterministic NetId at its final cell before BroadcastSpawn eliminates
		/// the +1978 cell offset mismatch.
		/// </summary>
		[HarmonyPatch(typeof(SingleEntityReceptacle), "OnDepositObject")]
		private static class SingleEntityReceptacle_OnDepositObject_Patch
		{
			private static void Prefix(SingleEntityReceptacle __instance, out (bool Guarded, bool PrevApplying) __state)
			{
				__state = default;
				if (__instance is not PlantablePlot)
					return;
				__state = (true, BuildingConfigPacket.IsApplyingPacket);
				BuildingConfigPacket.IsApplyingPacket = true;
			}

			private static void Postfix(SingleEntityReceptacle __instance)
			{
				using var _ = Profiler.Scope();

				if (__instance is not PlantablePlot plot)
					return;
				if (!MultiplayerSession.IsHostInSession)
					return;
				if (!PlantLifecycleSyncer.CanBroadcast || PlantLifecycleSyncer.IsApplyingState)
					return;

				var occupant = plot.Occupant;
				if (occupant == null || occupant.GetComponent<EntityPreview>() != null)
					return;
				if (!occupant.TryGetComponent<KPrefabID>(out var kpid) || kpid == null)
					return;
				if (occupant.GetComponent<Growing>() == null && !kpid.HasTag(GameTags.Plant))
					return;

				// PositionOccupyingObject() has now placed the plant at its final cell; refresh its deterministic NetId
				// if it was previously registered at the plot's tile cell during SpawnOccupyingObject -> SetActive(true).
				if (occupant.TryGetComponent<NetworkIdentity>(out var identity) && identity != null)
				{
					int finalDetId = occupant.GetComponent<Workable>() != null
						? NetIdHelper.GetDeterministicWorkableId(occupant)
						: NetIdHelper.GetDeterministicEntityId(occupant);
					if (finalDetId != 0 && identity.NetId != finalDetId)
						identity.OverrideNetId(finalDetId);
				}

				PlantLifecycleSyncer.Instance?.BroadcastSpawn(occupant, plot);
			}

			private static void Finalizer((bool Guarded, bool PrevApplying) __state)
			{
				if (__state.Guarded)
					BuildingConfigPacket.IsApplyingPacket = __state.PrevApplying;
			}
		}

		// Prevent client-side environmental plant deaths / uproots from diverging from host
		// (e.g. Nature Reserve wild plant count mismatch). Host is authoritative via PlantLifecycleSyncer.RpcRemovePlant.
		[HarmonyPatch(typeof(TemperatureVulnerable), nameof(TemperatureVulnerable.SlicedSim1000ms))]
		private static class TemperatureVulnerable_ClientSuppress_Patch
		{
			private static bool Prefix(TemperatureVulnerable __instance) =>
				!MultiplayerSession.IsClient || __instance == null || __instance.GetComponent<Uprootable>() == null;
		}

		[HarmonyPatch(typeof(PressureVulnerable), nameof(PressureVulnerable.SlicedSim1000ms))]
		private static class PressureVulnerable_ClientSuppress_Patch
		{
			private static bool Prefix(PressureVulnerable __instance) =>
				!MultiplayerSession.IsClient || __instance == null || __instance.GetComponent<Uprootable>() == null;
		}

		[HarmonyPatch(typeof(DrowningMonitor), nameof(DrowningMonitor.CheckDrowning))]
		private static class DrowningMonitor_PlantClientSuppress_Patch
		{
			private static bool Prefix(DrowningMonitor __instance) =>
				!MultiplayerSession.IsClient || __instance == null || __instance.GetComponent<Uprootable>() == null;
		}

		[HarmonyPatch(typeof(UprootedMonitor), nameof(UprootedMonitor.OnGroundChanged))]
		private static class UprootedMonitor_ClientSuppress_Patch
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		// Protocol 30 P0-4: Make WiltCondition 100% host-authoritative on clients so none of the 14 IWiltCause
		// monitors (EntombVulnerable, IlluminationVulnerable, RadiationVulnerable, SubmersionMonitor,
		// PollinationMonitor, PlantBranch, SeaTreeBranch, VineBranch, etc.) can locally fight PlantSyncer.
		[HarmonyPatch(typeof(WiltCondition), "SetCondition")]
		private static class WiltCondition_SetCondition_ClientSuppress_Patch
		{
			private static bool Prefix(WiltCondition __instance) =>
				!MultiplayerSession.IsClient || !MultiplayerSession.InActiveSession || PlantSyncer.IsApplyingWilt || __instance == null || !__instance.isSpawned;
		}

		[HarmonyPatch(typeof(WiltCondition), "CheckShouldWilt")]
		private static class WiltCondition_CheckShouldWilt_ClientSuppress_Patch
		{
			private static bool Prefix(WiltCondition __instance) =>
				!MultiplayerSession.IsClient || !MultiplayerSession.InActiveSession || PlantSyncer.IsApplyingWilt || __instance == null || !__instance.isSpawned;
		}

		[HarmonyPatch(typeof(WiltCondition), "Wilt")]
		private static class WiltCondition_Wilt_ClientSuppress_Patch
		{
			private static bool Prefix(WiltCondition __instance) =>
				!MultiplayerSession.IsClient || !MultiplayerSession.InActiveSession || PlantSyncer.IsApplyingWilt || __instance == null || !__instance.isSpawned;
		}

		[HarmonyPatch(typeof(WiltCondition), "Recover")]
		private static class WiltCondition_Recover_ClientSuppress_Patch
		{
			private static bool Prefix(WiltCondition __instance) =>
				!MultiplayerSession.IsClient || !MultiplayerSession.InActiveSession || PlantSyncer.IsApplyingWilt || __instance == null || !__instance.isSpawned;
		}

		[HarmonyPatch(typeof(Growing), nameof(Growing.OnSpawn))]
		private static class Growing_OnSpawn_Patch
		{
			private static void Postfix(Growing __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession)
					return;
				if (!PlantLifecycleSyncer.CanBroadcast)
					return;
				if (PlantLifecycleSyncer.IsApplyingState || __instance == null)
					return;
				// Branches are reported with their trunk, planted tree or wild (PlantBranchSync).
				if (!__instance.IsWildPlanted() && !PlantBranchSync.IsBranch(__instance.gameObject))
					return;

				PlantLifecycleSyncer.Instance?.BroadcastSpawn(__instance);
			}
		}

		[HarmonyPatch(typeof(PlantableSeed), nameof(PlantableSeed.TryPlant))]
		private static class PlantableSeed_TryPlant_Patch
		{
			private struct State
			{
				public bool TrackHostWildDecor;
				/// <summary>TryPlant's own conditions hold: it is about to instantiate the plant.</summary>
				public bool WillPlant;
				public int Cell;
				public Tag PlantId;
			}

			private static bool Prefix(PlantableSeed __instance, bool allow_plant_from_storage, out State __state)
			{
				__state = default;
				if (!MultiplayerSession.InActiveSession)
					return true;

				// Wild self-planting / Pip planting is host-authoritative.
				if (MultiplayerSession.IsClient)
					return false;

				if (__instance != null && PlantLifecycleSyncer.CanBroadcast && !PlantLifecycleSyncer.IsApplyingState)
				{
					int cell = Grid.PosToCell(__instance.gameObject);
					if (Grid.IsValidCell(cell) && __instance.PlantID.IsValid)
					{
						bool willPlant = false;
						try
						{
							willPlant = (allow_plant_from_storage || !__instance.gameObject.HasTag(GameTags.Stored))
								&& __instance.TestSuitableGround(cell);
						}
						catch (System.Exception ex)
						{
							ONI_Together.DebugTools.DebugConsole.LogWarning($"[PlantLifecycle] TryPlant ground check failed: {ex.Message}");
						}
						__state = new State
						{
							TrackHostWildDecor = true,
							WillPlant = willPlant,
							Cell = cell,
							PlantId = __instance.PlantID,
						};
					}
				}
				return true;
			}

			private static void Postfix(State __state)
			{
				if (!__state.TrackHostWildDecor || !Grid.IsValidCell(__state.Cell))
					return;

				// Crops with Growing are already broadcast by Growing.OnSpawn; broadcast non-Growing decor plants here.
				try
				{
					if (TryBroadcastPlanted(__state) != Shared.Sync.PlantedDecorLookup.NotThereYet)
						return;
				}
				catch (System.Exception ex)
				{
					// Inside the game's own TryPlant (a seed's timer, a Pip's planting): never let the announce throw there.
					ONI_Together.DebugTools.DebugConsole.LogWarning($"[PlantLifecycle] decor plant announce failed: {ex.Message}");
					return;
				}

				// TryPlant only instantiates and activates the plant: it enters Grid.Objects in its own OnSpawn, after
				// this postfix. Looking once, right here, never found it, so a wild decor plant (Mirth Leaf, Bluff
				// Briar: no Growing) that a seed or a Pip planted was never announced: on 2026-12-15 the client had
				// no LeafyPlant at two cells the host had one, got "already absent" for each of its 19 removals, and
				// every AnimSync / SyncVar / ClientRpc for it missed the registry (~1,280 lookup failures).
				// Only when TryPlant really planted: it is also called for seeds that cannot take root where they lie.
				if (!__state.WillPlant)
					return;
				try
				{
					if (Game.Instance != null)
						Game.Instance.StartCoroutine(BroadcastWhenSpawned(__state));
				}
				catch (System.Exception ex)
				{
					ONI_Together.DebugTools.DebugConsole.LogWarning($"[PlantLifecycle] deferred decor plant announce failed to start: {ex.Message}");
				}
			}

			private static Shared.Sync.PlantedDecorLookup TryBroadcastPlanted(State state)
			{
				ObjectLayer[] layers = { ObjectLayer.Plants, ObjectLayer.Building };
				foreach (var layer in layers)
				{
					var obj = Grid.Objects[state.Cell, (int)layer];
					if (obj == null || obj.GetComponent<EntityPreview>() != null)
						continue;
					if (!obj.TryGetComponent<KPrefabID>(out var kpid) || kpid == null || kpid.PrefabTag != state.PlantId)
						continue;
					// A crop: Growing.OnSpawn announces it.
					if (obj.GetComponent<Growing>() != null)
						return Shared.Sync.PlantedDecorLookup.AnnouncedElsewhere;
					PlantLifecycleSyncer.Instance?.BroadcastSpawn(obj, null);
					return Shared.Sync.PlantedDecorLookup.Announced;
				}
				return Shared.Sync.PlantedDecorLookup.NotThereYet;
			}

			private static System.Collections.IEnumerator BroadcastWhenSpawned(State state)
			{
				for (int frame = 0; frame < Shared.Sync.PlantedDecorRules.MaxWaitFrames; frame++)
				{
					yield return null;
					bool done;
					try
					{
						done = !MultiplayerSession.IsHostInSession
							|| !PlantLifecycleSyncer.CanBroadcast
							|| !Grid.IsValidCell(state.Cell)
							|| !Shared.Sync.PlantedDecorRules.KeepWaiting(TryBroadcastPlanted(state));
					}
					catch (System.Exception ex)
					{
						ONI_Together.DebugTools.DebugConsole.LogWarning($"[PlantLifecycle] deferred decor plant announce failed: {ex.Message}");
						done = true;
					}
					if (done)
						yield break;
				}
			}
		}

		[HarmonyPatch(typeof(KPrefabID), nameof(KPrefabID.OnCleanUp))]
		private static class KPrefabID_OnCleanUp_Patch
		{
			private static void Prefix(KPrefabID __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession)
					return;
				if (!PlantLifecycleSyncer.CanBroadcast)
					return;
				if (PlantLifecycleSyncer.IsApplyingState || __instance == null)
					return;
				if (__instance.GetComponent<EntityPreview>() != null)
					return;
				if (__instance.GetComponent<Growing>() == null && !__instance.HasTag(GameTags.Plant))
					return;

				PlantLifecycleSyncer.Instance?.BroadcastRemove(__instance.gameObject);
			}
		}
	}
}
