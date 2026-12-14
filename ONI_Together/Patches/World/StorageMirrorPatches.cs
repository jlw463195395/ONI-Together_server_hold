using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// StorageReconciler's hooks: the list of live storages, the host's "this chunk changed" marks, and the client-local
	/// paths that would create stored items under NetIds of their own (found in the 188 entity journal and in the game code).
	/// </summary>
	[HarmonyPatch]
	internal static class StorageMirrorPatches
	{
		private static readonly List<Storage> StorageIndexScratch = new List<Storage>(4);

		private static byte ResolveStorageIndex(Storage storage)
		{
			if (storage == null || storage.gameObject == null) return 0;
			StorageIndexScratch.Clear();
			storage.gameObject.GetComponents(StorageIndexScratch);
			int idx = StorageIndexScratch.IndexOf(storage);
			StorageIndexScratch.Clear();
			return idx > 0 && idx <= byte.MaxValue ? (byte)idx : (byte)0;
		}

		internal static void BroadcastMergedItemState(Storage storage, GameObject itemGo, PrimaryElement pe, bool hidePopups)
		{
			if (storage == null || itemGo == null || pe == null || pe.Mass <= 0f) return;
			if (storage.GetComponent<MinionIdentity>() != null) return;
			var storageIdentity = storage.GetExistingNetIdentity() ?? storage.GetNetIdentity();
			if (storageIdentity == null || storageIdentity.NetId == 0) return;
			var itemIdentity = itemGo.GetExistingNetIdentity();
			if (itemIdentity == null || itemIdentity.NetId == 0) return;

			PacketSender.SendToAllClients(new StorageItemPacket
			{
				NetId = itemIdentity.NetId,
				StorageNetId = storageIdentity.NetId,
				StorageIndex = ResolveStorageIndex(storage),
				FxPrefix = Storage.FXPrefix.Delivered,
				DoDiseaseTransfer = false,
				ConsumedPrefabHash = itemGo.PrefabID().GetHashCode(),
				ConsumedAmount = pe.Mass,
				CanCreateOnClient = true,
				HidePopups = hidePopups,
				IsElement = PickupablePatches.IsElementResource(itemGo, pe),
				Temperature = pe.Temperature,
				DiseaseIndex = pe.DiseaseIdx,
				DiseaseCount = pe.DiseaseCount,
			});
		}

		[HarmonyPatch(typeof(Storage), "OnSpawn")]
		[HarmonyPostfix]
		private static void Spawned(Storage __instance)
		{
			if (__instance == null) return;
			var go = __instance.gameObject;
			// Ensure every building (complete & construction site), receptacle, and geyser storage shares
			// the same deterministic NetId on both host and client. Without this, non-animated building
			// storages (e.g. HydroponicFarm, WaterPurifier, AlgaeHabitat) receive a lazy NetworkIdentity
			// on the host via StorageStorePatch while remaining unregistered on clients, causing
			// StorageReconciler chunk backoffs and cascading SyncVar/PendingPickup misses.
			if (go != null
				&& go.GetComponent<EntityPreview>() == null
				&& go.GetComponent<MinionIdentity>() == null
				&& go.GetComponent<Equippable>() == null
				&& go.GetComponent<LiquidPumpingStation>() == null
				&& (go.GetComponent<Building>() != null
					|| go.GetComponent<SingleEntityReceptacle>() != null
					|| go.HasTag(GameTags.GeyserFeature)))
			{
				var identity = go.AddOrGet<ONI_Together.Networking.Components.NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
			}
			StorageReconciler.Track(__instance);
		}

		[HarmonyPatch(typeof(Storage), "OnCleanUp")]
		[HarmonyPrefix]
		private static void CleanedUp(Storage __instance) => StorageReconciler.Untrack(__instance);

		/// <summary>Host: a store or a removal changes the chunk's storage digest (mass-only changes are found by the map walk).</summary>
		[HarmonyPatch(typeof(Storage), nameof(Storage.Store), new[] { typeof(GameObject), typeof(bool), typeof(bool), typeof(bool), typeof(bool) })]
		[HarmonyPostfix]
		private static void Stored(Storage __instance)
		{
			if (MultiplayerSession.IsHostInSession && __instance != null) EntityReconciler.MarkChanged(Grid.PosToCell(__instance));
		}

		[HarmonyPatch(typeof(Storage), nameof(Storage.Remove))]
		[HarmonyPostfix]
		private static void Removed(Storage __instance)
		{
			if (MultiplayerSession.IsHostInSession && __instance != null) EntityReconciler.MarkChanged(Grid.PosToCell(__instance));
		}

		/// <summary>
		/// Storage.TryTransferPartialChunkByMerge mutates source and destination stored chunks in place,
		/// bypassing Store/Remove/EntitySplitter.Split. Block locally on clients; on host mark both
		/// storage cells dirty in EntityReconciler and push updated mass/temp/disease immediately.
		/// </summary>
		[HarmonyPatch(typeof(Storage), "TryTransferPartialChunkByMerge",
			new[] { typeof(Storage), typeof(GameObject), typeof(PrimaryElement), typeof(float), typeof(bool), typeof(bool) })]
		[HarmonyPrefix]
		private static bool TryTransferPartialChunkByMergePrefix(ref bool __result)
		{
			if (MultiplayerSession.IsClient
				&& MultiplayerSession.InActiveSession
				&& StorageReconciler.BlockLocalCreation
				&& StorageReconciler.Applying <= 0)
			{
				__result = false;
				return false;
			}
			return true;
		}

		[HarmonyPatch(typeof(Storage), "TryTransferPartialChunkByMerge",
			new[] { typeof(Storage), typeof(GameObject), typeof(PrimaryElement), typeof(float), typeof(bool), typeof(bool) })]
		[HarmonyPostfix]
		private static void TryTransferPartialChunkByMergePostfix(
			Storage __instance,
			Storage dest_storage,
			GameObject source_go,
			PrimaryElement source_pe,
			bool hide_popups,
			bool __result)
		{
			if (!MultiplayerSession.IsHostInSession || !__result)
				return;

			if (__instance != null)
				EntityReconciler.MarkChanged(Grid.PosToCell(__instance));
			if (dest_storage != null)
				EntityReconciler.MarkChanged(Grid.PosToCell(dest_storage));

			if (ONI_Together.SharedUniverse.PodMailService.MovingItems > 0)
				return;

			// Sync the reduced source chunk silently (no spurious "+delivered" PopFX).
			if (__instance != null && source_go != null && !source_go.IsNullOrDestroyed() && source_pe != null)
				BroadcastMergedItemState(__instance, source_go, source_pe, hidePopups: true);

			// Sync the absorbing destination chunk in dest_storage.
			if (dest_storage != null && source_pe != null && dest_storage.items != null)
			{
				SimHashes elementId = source_pe.ElementID;
				for (int i = 0; i < dest_storage.items.Count; i++)
				{
					var destGo = dest_storage.items[i];
					if (destGo == null || destGo.IsNullOrDestroyed()) continue;
					if (destGo.TryGetComponent<PrimaryElement>(out var destPe) && destPe.ElementID == elementId)
					{
						BroadcastMergedItemState(dest_storage, destGo, destPe, hide_popups);
						break;
					}
				}
			}
		}

		/// <summary>
		/// Client: a construction site the host finished (BuildCompletePacket) would drop the materials it holds here now that
		/// clients keep them; the host consumed them (Constructable.OnCompleteWork). A cancelled site's drop is announced by
		/// the host (SpawnPrefabPacket), which recreates or moves them.
		/// </summary>
		[HarmonyPatch(typeof(Storage), "OnQueueDestroyObject")]
		[HarmonyPrefix]
		private static void SiteMaterialsGo(Storage __instance)
		{
			if (!MultiplayerSession.IsClient || __instance == null || __instance.items.Count == 0 || __instance.GetComponent<Constructable>() == null) return;
			var items = new List<GameObject>(__instance.items);
			__instance.items.Clear();
			foreach (var go in items)
				if (go != null) ONI_Together.Misc.Utils.DestroyReplicatedItem(go);
		}

		/// <summary>The mirror stores the host's items as they are; merging them into a local stack would lose a NetId.</summary>
		[HarmonyPatch(typeof(Pickupable), nameof(Pickupable.TryAbsorb))]
		[HarmonyPrefix]
		private static bool NoAbsorbWhileMirroring(ref bool __result)
		{
			if (StorageReconciler.Applying <= 0) return true;
			__result = false;
			return false;
		}

		/// <summary>
		/// Client: unoperated fabricators (Kiln, Smoker, Food Dehydrator, Rubber Maker, Chlorinator, Data Miner, Uranium
		/// Centrifuge) advance their orders in Sim200ms here too and would spawn the products locally; the host's arrive.
		/// </summary>
		[HarmonyPatch(typeof(ComplexFabricator), "SpawnOrderProduct")]
		[HarmonyPrefix]
		private static bool NoLocalProducts(ComplexFabricator __instance, ref List<GameObject> __result)
		{
			if (!MultiplayerSession.IsClient || !MultiplayerSession.InActiveSession) return true;
			// Storage reconciliation off (synccfg storage=0 on the host): the client makes its own products, as before.
			if (!StorageReconciler.BlockLocalCreation) return true;
			__result = new List<GameObject>();
			StorageReconciler.LocalProductsBlocked++;
			return false;
		}
	}

	/// <summary>Client: no new stored element chunks from local building logic (see StorageReconciler.ShouldBlockLocalCreate).</summary>
	[HarmonyPatch]
	internal static class StorageLocalChunkPatch
	{
		[HarmonyTargetMethods]
		private static IEnumerable<MethodBase> TargetMethods()
		{
			yield return AccessTools.Method(typeof(Storage), nameof(Storage.AddOre));
			yield return AccessTools.Method(typeof(Storage), nameof(Storage.AddLiquid));
			yield return AccessTools.Method(typeof(Storage), nameof(Storage.AddGasChunk));
		}

		[HarmonyPrefix]
		private static bool Prefix(Storage __instance, SimHashes element, ref PrimaryElement __result)
		{
			try
			{
				if (!StorageReconciler.ShouldBlockLocalCreate(__instance, element)) return true;
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[StorageLocalChunkPatch] {ex.Message}");
				return true;
			}
			__result = null;
			return false;
		}

		[HarmonyPostfix]
		private static void Postfix(Storage __instance, PrimaryElement __result, float mass)
		{
			// When AddLiquid/AddOre/AddGasChunk merges into an existing stored chunk (e.g. HydroponicFarm
			// Ethanol refill), Storage.Store is NOT called; mark the chunk dirty so clients reconcile promptly.
			if (!MultiplayerSession.IsHostInSession || __instance == null || __result == null)
				return;
			EntityReconciler.MarkChanged(Grid.PosToCell(__instance));
			try
			{
				PushSuitChunk(__instance, __result, mass);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[StorageLocalChunkPatch] suit chunk push: {ex.Message}");
			}
		}

		/// <summary>
		/// Host: suit storages are left out of StorageReconciler (Equippable holders) and SuitTankSyncPacket carries the
		/// tank gas only, so the CO2 a suited duplicant breathes into the suit (OxygenBreather.Sim200ms, AddGasChunk
		/// merging into the chunk every 0.02 kg) never reached clients: all 6 worn Atmo Suits showed 0.02 kg there
		/// against 0.28-0.76 kg on the host (2026-12-15). Push the grown chunk as the mass update clients already apply.
		/// </summary>
		private static void PushSuitChunk(Storage storage, PrimaryElement chunk, float addedMass)
		{
			var holder = storage.gameObject;
			if (holder == null || holder.GetComponent<Equippable>() == null)
				return;
			var chunkGo = chunk.gameObject;
			if (chunkGo == null || chunkGo.IsNullOrDestroyed())
				return;
			bool isTankElement = false;
			if (holder.TryGetComponent<SuitTank>(out var tank) && tank != null)
			{
				Tag tankTag = tank.elementTag.IsValid ? tank.elementTag : GameTags.Oxygen;
				isTankElement = chunkGo.HasTag(tankTag);
			}
			if (!Shared.Sync.SuitStorageRules.ShouldPushMergedChunk(true, isTankElement, chunk.Mass, addedMass))
				return;
			StorageMirrorPatches.BroadcastMergedItemState(storage, chunkGo, chunk, hidePopups: true);
		}
	}
}
