using HarmonyLib;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Makes critter and gameplay entity spawning host-authoritative (Issue #154):
	/// blocks clients from locally rolling/spawning eggs, hatched babies, grown adults,
	/// butcher drops, and plant seeds, and replicates host-side spawns via SpawnUtils.BroadcastSpawn.
	/// </summary>
	internal static class EntitySpawnSyncPatches
	{
		[ThreadStatic]
		private static int _capturingHostSpawnsDepth;
		[ThreadStatic]
		private static List<GameObject> _capturedSpawns;

		private static void BeginCapture()
		{
			if (_capturingHostSpawnsDepth == 0)
			{
				_capturedSpawns ??= new List<GameObject>(4);
				_capturedSpawns.Clear();
			}
			_capturingHostSpawnsDepth++;
		}

		private static void ReleaseCaptureDepth(bool captured)
		{
			if (!captured)
				return;
			if (_capturingHostSpawnsDepth > 0)
				_capturingHostSpawnsDepth--;
			if (_capturingHostSpawnsDepth == 0)
				_capturedSpawns?.Clear();
		}

		private static void BroadcastCapturedSpawns(bool skipItemPath = false)
		{
			if (_capturingHostSpawnsDepth != 1 || _capturedSpawns == null || _capturedSpawns.Count == 0)
				return;

			for (int i = 0; i < _capturedSpawns.Count; i++)
			{
				var go = _capturedSpawns[i];
				if (go == null || go.IsNullOrDestroyed())
					continue;
				if (go.TryGetComponent<NetworkIdentity>(out var existing) && existing.AnnouncedToClients)
					continue;
				if (skipItemPath)
				{
					bool itemPath = go.GetComponent<Pickupable>() != null && go.GetComponent<CreatureBrain>() == null
						&& go.GetComponent<Health>() == null && go.GetComponent<MinionIdentity>() == null;
					if (itemPath)
						continue;
				}
				SpawnUtils.BroadcastSpawn(go, go.activeSelf);
			}
			_capturedSpawns.Clear();
		}

		private static void NotifyDestroyedOnClients(GameObject go)
		{
			if (!MultiplayerSession.IsHostInSession || go == null)
				return;

			if (go.TryGetComponent<NetworkIdentity>(out var identity) && identity.NetId != 0)
			{
				PacketSender.SendToAllClients(new GroundItemPickedUpPacket { NetId = identity.NetId });
				// A maturing baby is a critter: its OnCleanUp would queue a second removal (CritterRemovedPacket) for the
				// object this packet already removed, which every client then missed (2026-12-14 CritterRemovedPacket lookups).
				// Only when this packet can remove it there (it resolves a Pickupable); otherwise the critter removal stays.
				if (go.GetComponent<Pickupable>() != null)
					identity.RemovalBroadcastSent = true;
			}
		}

		[HarmonyPatch(typeof(Util), nameof(Util.KInstantiate), new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(GameObject), typeof(string), typeof(bool), typeof(int) })]
		internal static class Util_KInstantiate_Capture_Patch
		{
			static void Postfix(GameObject __result)
			{
				if (_capturingHostSpawnsDepth > 0 && __result != null && __result.TryGetComponent<KPrefabID>(out var kpid) && kpid.PrefabTag.Name != "TargetLocator")
					_capturedSpawns?.Add(__result);
			}
		}

		// --- Eggs laid by critters ---

		[HarmonyPatch(typeof(FertilityMonitor.Instance), nameof(FertilityMonitor.Instance.ShowEgg))]
		internal static class FertilityMonitor_ShowEgg_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
			}
		}

		[HarmonyPatch(typeof(FertilityMonitor.Instance), nameof(FertilityMonitor.Instance.LayEgg))]
		internal static class FertilityMonitor_LayEgg_Patch
		{
			static bool Prefix()
			{
				return !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
			}
		}

		// --- Egg hatching into baby critters ---

		[HarmonyPatch(typeof(IncubationMonitor), nameof(IncubationMonitor.DeleteSelf))]
		internal static class IncubationMonitor_DeleteSelf_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(IncubationMonitor), nameof(IncubationMonitor.DropSelfFromStorage))]
		internal static class IncubationMonitor_DropSelfFromStorage_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(IncubationMonitor), nameof(IncubationMonitor.SpawnBaby))]
		internal static class IncubationMonitor_SpawnBaby_Patch
		{
			static bool Prefix(IncubationMonitor.Instance smi, out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession)
					return true;

				if (MultiplayerSession.IsClient)
					return false;

				NotifyDestroyedOnClients(smi?.gameObject);
				BeginCapture();
				__state = true;
				return true;
			}

			static void Postfix(bool __state)
			{
				if (__state)
					BroadcastCapturedSpawns();
			}

			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(IncubationMonitor), nameof(IncubationMonitor.SpawnShell))]
		internal static class IncubationMonitor_SpawnShell_Patch
		{
			static bool Prefix(ref GameObject __result)
			{
				if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient)
				{
					__result = null;
					return false;
				}
				return true;
			}

			static void Postfix(GameObject __result)
			{
				if (MultiplayerSession.IsHostInSession && __result != null && !__result.IsNullOrDestroyed())
					SpawnUtils.BroadcastSpawn(__result, __result.activeSelf);
			}
		}

		[HarmonyPatch(typeof(IncubationMonitor), nameof(IncubationMonitor.SpawnEggInnards))]
		internal static class IncubationMonitor_SpawnEggInnards_Patch
		{
			static bool Prefix(ref GameObject __result)
			{
				if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient)
				{
					__result = null;
					return false;
				}
				return true;
			}

			static void Postfix(GameObject __result)
			{
				if (MultiplayerSession.IsHostInSession && __result != null && !__result.IsNullOrDestroyed())
					SpawnUtils.BroadcastSpawn(__result, __result.activeSelf);
			}
		}

		[HarmonyPatch(typeof(IncubationMonitor), nameof(IncubationMonitor.SpawnGenericEgg))]
		internal static class IncubationMonitor_SpawnGenericEgg_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession)
					return true;

				if (MultiplayerSession.IsClient)
					return false;

				BeginCapture();
				__state = true;
				return true;
			}

			static void Postfix(bool __state)
			{
				if (__state)
					BroadcastCapturedSpawns();
			}

			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		// --- Baby critters maturing into adults ---

		[HarmonyPatch(typeof(BabyMonitor.Instance), nameof(BabyMonitor.Instance.SpawnAdult))]
		internal static class BabyMonitor_SpawnAdult_Patch
		{
			static bool Prefix(BabyMonitor.Instance __instance, out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession)
					return true;

				if (MultiplayerSession.IsClient)
					return false;

				NotifyDestroyedOnClients(__instance?.gameObject);
				BeginCapture();
				__state = true;
				return true;
			}

			static void Postfix(bool __state)
			{
				if (__state)
					BroadcastCapturedSpawns();
			}

			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		// --- Care package contents (printing pod) ---

		// The pod's delivery is a CarePackage object (CarePackageInfo.Deliver; the host sends it as a
		// TelepadEntitySpawnPacket) whose state machine spawns the contents when it opens. Clients ran that too: a
		// critter package printed by the host left a client-only critter next to the host's one, which never reached
		// the client (188, scenario_immigration, SquirrelBaby x1). Only the host spawns the contents; items reach clients
		// through Pickupable.OnSpawn like every host item, critters (which that path skips) are broadcast here.
		[HarmonyPatch(typeof(CarePackage), "SpawnContents")]
		internal static class CarePackage_SpawnContents_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession)
					return true;

				if (MultiplayerSession.IsClient)
					return false;

				BeginCapture();
				__state = true;
				return true;
			}

			static void Postfix(bool __state)
			{
				if (__state)
					BroadcastCapturedSpawns(skipItemPath: true);
			}

			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		// --- Critter butcher drops (meat, eggshell, etc.) ---

		[HarmonyPatch(typeof(Butcherable), nameof(Butcherable.CreateDrops))]
		internal static class Butcherable_CreateDrops_Patch
		{
			static bool Prefix(ref GameObject[] __result, out bool __state)
			{
				__state = false;
				if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient)
				{
					__result = Array.Empty<GameObject>();
					return false;
				}
				if (MultiplayerSession.IsHostInSession)
				{
					PickupablePatches.SuppressSpawnBroadcastDepth++;
					__state = true;
				}
				return true;
			}

			static void Postfix(GameObject[] __result)
			{
				if (!MultiplayerSession.IsHostInSession || __result == null)
					return;

				for (int i = 0; i < __result.Length; i++)
				{
					var drop = __result[i];
					if (drop != null && !drop.IsNullOrDestroyed())
						SpawnUtils.BroadcastSpawn(drop, drop.activeSelf);
				}
			}

			static void Finalizer(bool __state)
			{
				if (__state && PickupablePatches.SuppressSpawnBroadcastDepth > 0)
					PickupablePatches.SuppressSpawnBroadcastDepth--;
			}
		}

		// --- Plant seed drops (including digging up wild plants / buried seeds) ---

		// ProduceSeed returns null on clients, but vanilla callers such as
		// CropPickedInternal and DropSeed assume a non-null result and immediately
		// call EventExtensions.Trigger on it. Skip those callers before they can run.
		[HarmonyPatch(typeof(SeedProducer), nameof(SeedProducer.CropPickedInternal),
			new[] { typeof(WorkerBase), typeof(bool) })]
		internal static class SeedProducer_CropPickedInternal_Patch
		{
			public static bool Prefix()
			{
				if (!MultiplayerSession.InActiveSession)
					return true;

				return !MultiplayerSession.IsClient;
			}
		}

		[HarmonyPatch(typeof(SeedProducer), nameof(SeedProducer.DropSeed))]
		internal static class SeedProducer_DropSeed_Patch
		{
			public static bool Prefix(SeedProducer __instance)
			{
				if (!MultiplayerSession.InActiveSession)
					return true;

				if (!MultiplayerSession.IsClient)
					return true;

				if (__instance != null)
					__instance.droppedSeedAlready = true;

				return false;
			}
		}

		[HarmonyPatch(typeof(SeedProducer), nameof(SeedProducer.ProduceSeed))]
		internal static class SeedProducer_ProduceSeed_Patch
		{
			static bool Prefix(ref GameObject __result, out bool __state)
			{
				__state = false;
				if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient)
				{
					__result = null;
					return false;
				}
				if (MultiplayerSession.IsHostInSession)
				{
					PickupablePatches.SuppressSpawnBroadcastDepth++;
					__state = true;
				}
				return true;
			}

			static void Postfix(GameObject __result)
			{
				if (MultiplayerSession.IsHostInSession && __result != null && !__result.IsNullOrDestroyed())
					SpawnUtils.BroadcastSpawn(__result, __result.activeSelf);
			}

			static void Finalizer(bool __state)
			{
				if (__state && PickupablePatches.SuppressSpawnBroadcastDepth > 0)
					PickupablePatches.SuppressSpawnBroadcastDepth--;
			}
		}

		// --- Plug Slug (Staterpillar) sleeping connector buildings ---

		[HarmonyPatch(typeof(Staterpillar), nameof(Staterpillar.SpawnConnectorBuilding))]
		internal static class Staterpillar_SpawnConnectorBuilding_Patch
		{
			public static bool Prefix()
			{
				return !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
			}
		}

		[HarmonyPatch(typeof(Staterpillar), nameof(Staterpillar.EnableConnector))]
		internal static class Staterpillar_EnableConnector_Patch
		{
			public static bool Prefix(Staterpillar __instance)
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
					return true;

				return __instance != null && __instance.GetConnectorBuilding() != null;
			}
		}

		[HarmonyPatch(typeof(Staterpillar), nameof(Staterpillar.IsConnected))]
		internal static class Staterpillar_IsConnected_Patch
		{
			public static bool Prefix(Staterpillar __instance, ref bool __result)
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
					return true;

				if (__instance == null || __instance.GetConnectorBuilding() == null)
				{
					__result = false;
					return false;
				}
				return true;
			}
		}

		// --- Critter molts, drops, death loot, traps, carnivorous plants, hives, robots & DLC4/DLC5 branches ---

		[HarmonyPatch(typeof(MoltDropperMonitor.Instance), nameof(MoltDropperMonitor.Instance.Drop))]
		internal static class MoltDropperMonitor_Drop_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(ElementDropperMonitor.Instance), nameof(ElementDropperMonitor.Instance.DropElement))]
		internal static class ElementDropperMonitor_DropElement_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(DeathLoot.Instance), nameof(DeathLoot.Instance.CreateLoot))]
		internal static class DeathLoot_CreateLoot_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(TrapTrigger), "OnCreatureOnTrap")]
		internal static class TrapTrigger_OnCreatureOnTrap_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(ReusableTrap.Instance), nameof(ReusableTrap.Instance.Release))]
		internal static class ReusableTrap_Release_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(CritterTrapPlant.StatesInstance), nameof(CritterTrapPlant.StatesInstance.AddGas))]
		internal static class CritterTrapPlant_AddGas_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(CritterTrapPlant.StatesInstance), nameof(CritterTrapPlant.StatesInstance.VentGas))]
		internal static class CritterTrapPlant_VentGas_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(FlytrapConsumptionMonitor.Instance), nameof(FlytrapConsumptionMonitor.Instance.OnPickupableLayerObjectDetected))]
		internal static class FlytrapConsumptionMonitor_Detect_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(BeeHive.StatesInstance), nameof(BeeHive.StatesInstance.SpawnNewBeeFromHive))]
		internal static class BeeHive_SpawnNewBee_ClientPatch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}
			static void Postfix(bool __state) { if (__state) BroadcastCapturedSpawns(); }
			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(BeeHive.StatesInstance), nameof(BeeHive.StatesInstance.SpawnNewLarvaFromHive))]
		internal static class BeeHive_SpawnNewLarva_ClientPatch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}
			static void Postfix(bool __state) { if (__state) BroadcastCapturedSpawns(); }
			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(Klei.AI.CreatureSpawnEvent.StatesInstance), nameof(Klei.AI.CreatureSpawnEvent.StatesInstance.SpawnCreature))]
		internal static class CreatureSpawnEvent_SpawnCreature_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}
			static void Postfix(bool __state) { if (__state) BroadcastCapturedSpawns(); }
			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(BeeMakeHiveStates.Instance), nameof(BeeMakeHiveStates.Instance.BuildHome))]
		internal static class BeeMakeHiveStates_BuildHome_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}

			static void Postfix(bool __state)
			{
				if (__state) BroadcastCapturedSpawns();
			}

			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(SweepBotStation), "MakeNewSweepBot")]
		internal static class SweepBotStation_MakeNewSweepBot_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(RemoteWorkerDock), "MakeNewWorker")]
		internal static class RemoteWorkerDock_MakeNewWorker_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(RemoteWorkerSM), nameof(RemoteWorkerSM.OnSpawn))]
		internal static class RemoteWorkerSM_OnSpawn_SyncPatch
		{
			static void Prefix(RemoteWorkerSM __instance)
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || __instance == null || __instance.HomeDepot != null)
					return;

				RemoteWorkerDock dock = FindDockForWorker(__instance);
				if (dock != null)
				{
					dock.RemoteWorker = __instance;
					__instance.HomeDepot = dock;
				}
			}

			static void Postfix(RemoteWorkerSM __instance)
			{
				if (!MultiplayerSession.IsHostInSession || __instance == null || Game.Instance == null || !Game.Instance.isSpawned)
					return;
				if (__instance.TryGetComponent<NetworkIdentity>(out var existing) && existing.AnnouncedToClients)
					return;
				SpawnUtils.BroadcastSpawn(__instance.gameObject, __instance.gameObject.activeSelf);
			}

			private static RemoteWorkerDock FindDockForWorker(RemoteWorkerSM worker)
			{
				int cell = Grid.PosToCell(worker.gameObject);
				if (Grid.IsValidCell(cell))
				{
					var buildingGo = Grid.Objects[cell, (int)ObjectLayer.Building];
					var directDock = buildingGo != null ? buildingGo.GetComponent<RemoteWorkerDock>() : null;
					if (directDock != null)
						return directDock;
				}

				int worldId = worker.gameObject.GetMyWorldId();
				var docks = global::Components.RemoteWorkerDocks?.GetItems(worldId);
				if (docks == null)
					return null;

				RemoteWorkerDock best = null;
				float bestDistSq = 9f; // within 3 tiles of dock
				Vector3 pos = worker.transform.position;
				for (int i = 0; i < docks.Count; i++)
				{
					var cand = docks[i];
					if (cand == null)
						continue;
					if (cand.RemoteWorker != null && cand.RemoteWorker != worker)
						continue;
					float distSq = (cand.transform.position - pos).sqrMagnitude;
					if (distSq < bestDistSq)
					{
						bestDistSq = distSq;
						best = cand;
					}
				}
				return best;
			}
		}

		// DLC4 Ovagro Vines & DLC5 Sea Trees / Underwater Vents
		[HarmonyPatch(typeof(VineBranch.Instance), nameof(VineBranch.Instance.SpawnHarvestedFruit))]
		internal static class VineBranch_SpawnHarvestedFruit_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(VineBranch.Instance), nameof(VineBranch.Instance.StartSM))]
		internal static class VineBranch_StartSM_ClientLink_Patch
		{
			static void Prefix(VineBranch.Instance __instance)
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || __instance == null)
					return;
				if (__instance.sm.Mother.Get(__instance) != null)
					return;

				int cell = Grid.PosToCell(__instance.gameObject);
				if (!Grid.IsValidCell(cell))
					return;

				// Check left/right first for VineMother (which grows left/right branches), then all 4 neighbors for parent VineBranch.
				int left = Grid.CellLeft(cell);
				int right = Grid.CellRight(cell);
				int above = Grid.CellAbove(cell);
				int below = Grid.CellBelow(cell);
				int[] cardinal = { left, right, below, above };

				for (int i = 0; i < 2; i++)
				{
					var mother = FindSmiAtCell<VineMother.Instance>(cardinal[i]);
					if (mother == null)
						continue;
					__instance.SetupRootInformation(mother);
					int motherCell = Grid.PosToCell(mother.gameObject);
					if (cell == Grid.CellLeft(motherCell) && mother.LeftBranch == null)
						mother.sm.LeftBranch.Set(__instance.gameObject, mother, false);
					else if (cell == Grid.CellRight(motherCell) && mother.RightBranch == null)
						mother.sm.RightBranch.Set(__instance.gameObject, mother, false);
					return;
				}

				for (int i = 0; i < cardinal.Length; i++)
				{
					var parentBranch = FindSmiAtCell<VineBranch.Instance>(cardinal[i]);
					if (parentBranch == null || parentBranch == __instance || parentBranch.sm.Mother.Get(parentBranch) == null)
						continue;
					if (parentBranch.sm.Branch.Get(parentBranch) != null)
						continue;
					__instance.SetupRootInformation(parentBranch);
					parentBranch.sm.Branch.Set(__instance.gameObject, parentBranch, false);
					return;
				}
			}
		}

		[HarmonyPatch(typeof(VineBranch.Instance), nameof(VineBranch.Instance.DestroySelf))]
		internal static class VineBranch_DestroySelf_ClientGuard_Patch
		{
			static bool Prefix(VineBranch.Instance __instance)
			{
				// Prevent unlinked client-spawned VineBranch from immediately destroying itself when Mother has not linked yet.
				if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient && __instance != null
					&& __instance.sm.Mother.Get(__instance) == null
					&& !__instance.sm.MarkedForDeath.Get(__instance))
				{
					return false;
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(SeaTreeBranch.Instance), nameof(SeaTreeBranch.Instance.StartSM))]
		internal static class SeaTreeBranch_StartSM_ClientLink_Patch
		{
			static void Prefix(SeaTreeBranch.Instance __instance)
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || __instance == null)
					return;
				if (__instance.sm.Root.Get(__instance) != null)
					return;

				int cell = Grid.PosToCell(__instance.gameObject);
				if (!Grid.IsValidCell(cell))
					return;

				// SeaTreeRoot grows upward from cell below; subsequent branches attach to prior branches in cardinal neighbors.
				int[] neighbors = { Grid.CellBelow(cell), Grid.CellLeft(cell), Grid.CellRight(cell), Grid.CellAbove(cell) };
				for (int i = 0; i < neighbors.Length; i++)
				{
					var root = FindSmiAtCell<SeaTreeRoot.Instance>(neighbors[i]);
					if (root == null)
						continue;
					__instance.SetupRootInformation(root);
					if (root.Branch == null)
						root.sm.Branch.Set(__instance.gameObject, root, false);
					return;
				}

				for (int i = 0; i < neighbors.Length; i++)
				{
					var prevBranch = FindSmiAtCell<SeaTreeBranch.Instance>(neighbors[i]);
					if (prevBranch == null || prevBranch == __instance || prevBranch.sm.Root.Get(prevBranch) == null)
						continue;
					if (prevBranch.sm.Branch.Get(prevBranch) != null)
						continue;
					__instance.SetupFromPreviousBranchInformation(prevBranch);
					prevBranch.sm.Branch.Set(__instance.gameObject, prevBranch, false);
					return;
				}
			}
		}

		[HarmonyPatch(typeof(SeaTreeBranch.Instance), nameof(SeaTreeBranch.Instance.DestroySelf))]
		internal static class SeaTreeBranch_DestroySelf_ClientGuard_Patch
		{
			static bool Prefix(SeaTreeBranch.Instance __instance)
			{
				// Prevent unlinked client-spawned SeaTreeBranch from immediately dying in earlyDeathHandler before Root links.
				if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient && __instance != null
					&& __instance.sm.Root.Get(__instance) == null
					&& !__instance.sm.MarkedForDeath.Get(__instance))
				{
					return false;
				}
				return true;
			}
		}

		private static T FindSmiAtCell<T>(int cell) where T : StateMachine.Instance
		{
			if (!Grid.IsValidCell(cell))
				return null;
			var go = Grid.Objects[cell, (int)ObjectLayer.Building];
			var smi = go != null ? go.GetSMI<T>() : null;
			if (smi != null)
				return smi;
			var plantGo = Grid.Objects[cell, (int)ObjectLayer.Plants];
			return plantGo != null ? plantGo.GetSMI<T>() : null;
		}
		[HarmonyPatch(typeof(VineMother.Instance), nameof(VineMother.Instance.AttemptToSpawnBranches))]
		internal static class VineMother_AttemptToSpawnBranches_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}
			static void Postfix(bool __state) { if (__state) BroadcastCapturedSpawns(); }
			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(VineBranch.Instance), nameof(VineBranch.Instance.AttemptToSpawnBranch))]
		internal static class VineBranch_AttemptToSpawnBranch_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}
			static void Postfix(bool __state) { if (__state) BroadcastCapturedSpawns(); }
			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(SeaTreeRoot.Instance), nameof(SeaTreeRoot.Instance.AttemptToSpawnBranches))]
		internal static class SeaTreeRoot_AttemptToSpawnBranches_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}
			static void Postfix(bool __state) { if (__state) BroadcastCapturedSpawns(); }
			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(SeaTreeBranch.Instance), nameof(SeaTreeBranch.Instance.AttemptToSpawnBranch))]
		internal static class SeaTreeBranch_AttemptToSpawnBranch_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}
			static void Postfix(bool __state) { if (__state) BroadcastCapturedSpawns(); }
			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(SeaTreeBranch.Instance), nameof(SeaTreeBranch.Instance.SpawnCritter))]
		internal static class SeaTreeBranch_SpawnCritter_Patch
		{
			static bool Prefix(out bool __state)
			{
				__state = false;
				if (!MultiplayerSession.InActiveSession) return true;
				if (MultiplayerSession.IsClient) return false;
				BeginCapture();
				__state = true;
				return true;
			}
			static void Postfix(bool __state) { if (__state) BroadcastCapturedSpawns(); }
			static void Finalizer(bool __state) => ReleaseCaptureDepth(__state);
		}

		[HarmonyPatch(typeof(UnderwaterVent.Instance), nameof(UnderwaterVent.Instance.SpawnSolidDebri))]
		internal static class UnderwaterVent_SpawnSolidDebri_ClientPatch
		{
			static bool Prefix() => !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
		}
	}
}
