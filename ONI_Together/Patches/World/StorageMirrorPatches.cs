using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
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
				if (go != null) Util.KDestroyGameObject(go);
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
	}
}
