using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Interfaces.Networking;
using Shared.Profiling;
using System.IO;
using UnityEngine;

namespace ONI_Together.Networking.Packets.DuplicantActions
{
	// Immediate (non-bulkable) so pick-up / put-down ordering stays strictly FIFO relative to
	// immediate StorageItemPacket and SpawnPrefabPacket (prevents delayed carry-start packets from
	// re-hiding a critter that was already released at a nearby CritterDropOff).
	public class DuplicantCarryItemPacket : IPacket
	{
		public int NetId;
		public int PickupableNetId;
		public string AnimFileName;
		public int ItemPrefabHash;
		public bool IsCarrying;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(PickupableNetId);
			writer.Write(AnimFileName ?? string.Empty);
			writer.Write(ItemPrefabHash);
			writer.Write(IsCarrying);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			PickupableNetId = reader.ReadInt32();
			AnimFileName = reader.ReadString();
			ItemPrefabHash = reader.ReadInt32();
			IsCarrying = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (MultiplayerSession.IsHost)
				return;

			if (IsCarrying)
				HandlePickUp();
			else
				HandlePutDown();
		}

		private const string PROXY_NAME_SUFFIX = "_CarriedItem";

		private void HandlePickUp()
		{
			if (!NetworkIdentityRegistry.TryGetComponent<KBatchedAnimController>(NetId, out var dupeAnim))
			{
				DebugConsole.LogWarning($"[DuplicantCarryItemPacket] Dupe KBatchedAnimController {NetId} not found");
				return;
			}

			if (string.IsNullOrEmpty(AnimFileName))
			{
				DebugConsole.LogWarning($"[DuplicantCarryItemPacket] Empty anim file name for dupe {NetId}");
				return;
			}

			string proxyName = $"{NetId}_{PickupableNetId}{PROXY_NAME_SUFFIX}";

			// Remove any existing carried item proxy for this dupe
			CleanupExistingProxy(dupeAnim.transform);

			var kanim = ResolveAnim(AnimFileName);
			if (kanim == null)
			{
				DebugConsole.LogWarning($"[DuplicantCarryItemPacket] Anim file not found: {AnimFileName}");
				return;
			}

			//DebugConsole.Log($"[DuplicantCarryItemPacket] Creating carry proxy: dupe={NetId} anim={AnimFileName} prefabHash={ItemPrefabHash}");

			// Create inactive so KBatchedAnimController.Awake() doesn't fire before AnimFiles is set
			var proxy = new GameObject(proxyName);
			proxy.SetActive(false);
			proxy.transform.SetParent(dupeAnim.transform, false);
			proxy.transform.localPosition = Vector3.zero;

			var animData = kanim.GetData();

			var animCtrl = proxy.AddComponent<KBatchedAnimController>();
			animCtrl.AnimFiles = new[] { kanim };

			if (animData != null && animData.animCount > 0)
			{
				var firstAnim = animData.GetAnim(0);
				//DebugConsole.Log($"[DuplicantCarryItemPacket] Playing anim: {firstAnim.name} (index 0 of {animData.animCount})");
				animCtrl.initialAnim = firstAnim.name.ToString();
			}
			else
			{
				DebugConsole.LogWarning($"[DuplicantCarryItemPacket] No animations found in kanim: {AnimFileName}");
			}

			var tracker = proxy.AddComponent<KBatchedAnimTracker>();
			tracker.symbol = new HashedString("snapTo_chest");
			tracker.useTargetPoint = false;
			tracker.fadeOut = false;
			tracker.forceAlwaysVisible = true;

			proxy.SetActive(true);

			if (animData != null && animData.animCount > 0)
			{
				var firstAnim = animData.GetAnim(0);
				animCtrl.Play(firstAnim.hash, KAnim.PlayMode.Loop);
			}

			// If a dupe picked up a wrangled living critter, hide the real critter on clients
			// while the carry proxy is shown on the dupe's back (instead of destroying it).
			// Exists first: an ordinary item is destroyed on clients when carried (the proxy shows it), so its NetId is
			// usually gone; only a living critter is still here (this lookup was most DuplicantCarryItemPacket failures).
			if (PickupableNetId != 0 &&
				NetworkIdentityRegistry.Exists(PickupableNetId) &&
				NetworkIdentityRegistry.TryGet(PickupableNetId, out var carriedIdentity) &&
				carriedIdentity != null &&
				IsLivingCritter(carriedIdentity.gameObject))
			{
				if (carriedIdentity.TryGetComponent<Baggable>(out var baggable) && baggable != null)
					baggable.SetVisible(false);
				carriedIdentity.gameObject.SetActive(false);
			}
		}

		private static KAnimFile ResolveAnim(string name)
		{
			if (string.IsNullOrEmpty(name))
				return null;

			var anim = Assets.GetAnim(name);
			if (anim != null)
				return anim;

			// Try with _kanim suffix
			if (!name.EndsWith("_kanim"))
				return Assets.GetAnim(name + "_kanim");

			// Try without _kanim suffix
			return Assets.GetAnim(name.Substring(0, name.Length - 6));
		}

		private void HandlePutDown()
		{
			if (!NetworkIdentityRegistry.TryGet(NetId, out var netIdentity))
			{
				DebugConsole.LogWarning($"[DuplicantCarryItemPacket] Dupe {NetId} not found for put-down");
				return;
			}

			string proxyName = $"{NetId}_{PickupableNetId}{PROXY_NAME_SUFFIX}";
			var proxy = netIdentity.transform.Find(proxyName);
			if (proxy != null)
			{
				Object.Destroy(proxy.gameObject);
			}
			else if (PickupableNetId != 0)
			{
				// Fallback: split items (e.g. food portions) are picked up with PickupableNetId=0 and may later
				// acquire a NetId before put-down; clear any unmatched zero-id carry proxy on this duplicant.
				var zeroProxy = netIdentity.transform.Find($"{NetId}_0{PROXY_NAME_SUFFIX}");
				if (zeroProxy != null)
					Object.Destroy(zeroProxy.gameObject);
			}

			// Always sweep carry proxies when PickupableNetId is 0, or when putting down a critter whose NetId
			// was preserved even though the dupe's storage became empty.
			if (PickupableNetId == 0)
				CleanupExistingProxy(netIdentity.transform);

			// Restore a carried living critter right at the dupe's position when put down/delivered.
			// Exists first: an ordinary item is destroyed on clients when carried (the proxy shows it), so its NetId is
			// usually gone; only a living critter is still here (this lookup was most DuplicantCarryItemPacket failures).
			if (PickupableNetId != 0 &&
				NetworkIdentityRegistry.Exists(PickupableNetId) &&
				NetworkIdentityRegistry.TryGet(PickupableNetId, out var carriedIdentity) &&
				carriedIdentity != null &&
				IsLivingCritter(carriedIdentity.gameObject))
			{
				CleanupExistingProxy(netIdentity.transform);
				ONI_Together.Networking.OxySync.Components.OxySyncEntityPositionHandler.RestoreLivingCritterVisual(
					carriedIdentity.gameObject,
					netIdentity.transform.position,
					freeWrangled: false);
			}
		}

		private static bool IsLivingCritter(GameObject go)
		{
			return go != null && (go.TryGetComponent<CreatureBrain>(out _) || go.TryGetComponent<Baggable>(out _));
		}

		private static void CleanupExistingProxy(Transform dupeTransform)
		{
			for (int i = dupeTransform.childCount - 1; i >= 0; i--)
			{
				var child = dupeTransform.GetChild(i);
				if (child.name.EndsWith(PROXY_NAME_SUFFIX))
					Object.Destroy(child.gameObject);
			}
		}
	}
}
