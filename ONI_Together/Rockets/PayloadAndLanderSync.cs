using HarmonyLib;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.States;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Rockets;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Synchronizes RailGunPayload entities (interplanetary launcher shots, orbital cargo pods, and rocket debris):
	/// route, starmap hex, landing X coordinate, storage contents, and host-authoritative drop-all emptying.
	/// </summary>
	[SkipSaveFileSerialization]
	[FixedInterestGroup]
	public class PayloadSyncer : NetworkBehaviour, ISim200ms
	{
		private const int Reliable = (int)PacketSendMode.Reliable;

		[SyncVar(SendMode = Reliable)]
		private bool _launched;

		[SyncVar(SendMode = Reliable)]
		private float _takeoffVelocity;

		[SyncVar(SendMode = Reliable)]
		private int _fromR = PayloadRouteRules.NoHex;

		[SyncVar(SendMode = Reliable)]
		private int _fromQ = PayloadRouteRules.NoHex;

		[SyncVar(SendMode = Reliable)]
		private int _toR = PayloadRouteRules.NoHex;

		[SyncVar(SendMode = Reliable)]
		private int _toQ = PayloadRouteRules.NoHex;

		[SyncVar(SendMode = Reliable)]
		private int _hexR = PayloadRouteRules.NoHex;

		[SyncVar(SendMode = Reliable)]
		private int _hexQ = PayloadRouteRules.NoHex;

		[SyncVar(SendMode = Reliable)]
		private float _landX = -1f;

		[SyncVar(SendMode = Reliable)]
		private byte[] _contents;

#pragma warning disable CS0649
		[MyCmpGet] private Pickupable pickupable;
		[MyCmpGet] private Storage storage;
		[MyCmpGet] private ClusterGridEntity entity;
		[MyCmpGet] private ClusterDestinationSelector selector;
		[MyCmpGet] private DropAllWorkable workable;
#pragma warning restore CS0649

		private bool askedHost;
		private bool routeTaken;
		private (AxialI from, AxialI to, bool launched, float takeoffVelocity)? hostRoute;
		private byte[] appliedContents;
		private bool changed = true;
		private readonly List<GameObject> held = new List<GameObject>();
		private int storageChangeHandle = -1;
		private int droppedAllHandle = -1;

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			if (!MultiplayerSession.IsClient)
				return;
			if (pickupable != null && !Grid.IsValidCell(Grid.PosToCell(transform.GetPosition())))
				pickupable.deleteOffGrid = false;
		}

		public void HostRoute(AxialI from, AxialI to, bool launched, float takeoffVelocity)
			=> hostRoute = (from, to, launched, PayloadRouteRules.SanitizeTakeoffVelocity(takeoffVelocity));

		public override void OnSpawn()
		{
			var identity = gameObject.AddOrGet<NetworkIdentity>();
			if (identity.NetId == 0)
				identity.RegisterIdentity();
			if (MultiplayerSession.IsClient && pickupable != null && !Grid.IsValidCell(Grid.PosToCell(transform.GetPosition())))
				pickupable.deleteOffGrid = false;
			InterestGroup = -1;
			base.OnSpawn();
			if (storage != null)
				storageChangeHandle = storage.Subscribe((int)GameHashes.OnStorageChange, _ => changed = true);
			droppedAllHandle = Subscribe((int)GameHashes.DroppedAll, OnDroppedAll);
		}

		public override void OnCleanUp()
		{
			if (storage != null)
				storage.Unsubscribe(ref storageChangeHandle);
			Unsubscribe(ref droppedAllHandle);

			if (MultiplayerSession.IsClient && storage != null && storage.items != null)
			{
				foreach (var item in storage.items.ToList())
				{
					if (item != null)
						Utils.DestroyReplicatedItem(item);
				}
			}
			base.OnCleanUp();
		}

		public void Sim200ms(float dt)
		{
			if (!inSession)
				return;
			var smi = gameObject.GetSMI<RailGunPayload.StatesInstance>();
			if (smi == null || !smi.IsRunning())
				return;

			if (isServer)
			{
				ReadHost(smi);
				return;
			}
			if (GameClient.State != ClientState.InGame)
				return;
			if (!askedHost)
			{
				askedHost = true;
				CallCommand(nameof(CmdResend));
			}
			Follow(smi);
		}

		[Command]
		private void CmdResend() => MarkAllDirty();

		public void RequestEmpty()
		{
			if (isSpawned)
				CallCommand(nameof(CmdEmpty), true);
		}

		[Command]
		private void CmdEmpty(bool on)
		{
			var smi = gameObject.GetSMI<RailGunPayload.StatesInstance>();
			if (smi == null || !smi.IsInsideState(smi.sm.grounded) || workable == null)
				return;
			bool ordered = workable.Chore != null;
			if (on != ordered)
				workable.DropAll();
		}

		private void OnDroppedAll(object _)
		{
			if (!isServer || !inSession)
				return;
			for (int i = 0; i < held.Count; i++)
			{
				var go = held[i];
				if (go != null && go.TryGetComponent<Pickupable>(out var item) && item != null && item.storage == null)
					SpawnUtils.BroadcastResourceSpawn(go);
			}
			held.Clear();
		}

		private void ReadHost(RailGunPayload.StatesInstance smi)
		{
			if (hostRoute.HasValue)
			{
				var route = hostRoute.Value;
				hostRoute = null;
				_launched = route.launched;
				_takeoffVelocity = route.takeoffVelocity;
				_fromR = route.from.r;
				_fromQ = route.from.q;
				_toR = route.to.r;
				_toQ = route.to.q;
				_landX = -1f;
			}

			if (entity != null && (smi.IsInsideState(smi.sm.takeoff) || smi.IsInsideState(smi.sm.travel)))
			{
				_hexR = entity.Location.r;
				_hexQ = entity.Location.q;
			}
			else
			{
				if (_landX < 0f && smi.IsInsideState(smi.sm.landing))
					_landX = transform.GetPosition().x;
				if (smi.IsInsideState(smi.sm.grounded))
				{
					_launched = false;
					_fromR = PayloadRouteRules.NoHex;
					_fromQ = PayloadRouteRules.NoHex;
					_toR = PayloadRouteRules.NoHex;
					_toQ = PayloadRouteRules.NoHex;
				}
				_hexR = PayloadRouteRules.NoHex;
				_hexQ = PayloadRouteRules.NoHex;
			}

			if (!changed || storage == null)
				return;
			changed = false;
			_contents = BuildingUtils.EncodeStorageToBytes(storage);
			held.Clear();
			if (storage.items != null)
				held.AddRange(storage.items);
		}

		private void Follow(RailGunPayload.StatesInstance smi)
		{
			bool isGrounded = smi.IsInsideState(smi.sm.grounded);
			if (PayloadRouteRules.ShouldClientStartRoute(routeTaken, _toR, _toQ, _landX, isGrounded))
			{
				routeTaken = true;
				var from = new AxialI(_fromR, _fromQ);
				var to = new AxialI(_toR, _toQ);
				if (_launched)
				{
					smi.takeoffVelocity = _takeoffVelocity;
					smi.Launch(from, to);
				}
				else
				{
					smi.Travel(from, to);
				}
			}
			else if (isGrounded && !PayloadRouteRules.HasValidHex(_toR, _toQ))
			{
				routeTaken = false;
			}

			if (entity != null && smi.IsInsideState(smi.sm.travel))
			{
				var hex = entity.Location;
				if (PayloadRouteRules.HasValidHex(_hexR, _hexQ))
					hex = new AxialI(_hexR, _hexQ);
				else if (_landX >= 0f && selector != null)
					hex = selector.GetDestination();

				if (entity.Location != hex)
					entity.Location = hex;
			}
			else if (smi.IsInsideState(smi.sm.landing.landing))
			{
				var pos = transform.GetPosition();
				if (PayloadRouteRules.ShouldSnapLandX(pos.x, _landX))
					transform.SetPosition(new Vector3(_landX, pos.y, pos.z));
			}

			if (_contents == null || storage == null || ReferenceEquals(_contents, appliedContents))
				return;
			bool same = appliedContents != null && _contents.SequenceEqual(appliedContents);
			appliedContents = _contents;
			if (same)
				return;

			BuildingUtils.RebuildStorageFromBytes(storage, _contents);
			if (!Grid.IsValidCell(Grid.PosToCell(transform.GetPosition())))
				storage.SetContentsDeleteOffGrid(false);
		}
	}

	/// <summary>
	/// Synchronizes Pioneer and Scout JettisonableCargoModule held landers/rovers and host-directed FinalDeploy
	/// so clients deploy matching landers (with host NetIds and Pioneer duplicant handoff) at the exact cell.
	/// </summary>
	[SkipSaveFileSerialization]
	[FixedInterestGroup]
	public class LanderDeploySyncer : NetworkBehaviour, ISim200ms
	{
		private const int Reliable = (int)PacketSendMode.Reliable;

		private bool clientMayDeploy;
		private bool askedHost;
		private int deployingDupe;

		[SyncVar(SendMode = Reliable)]
		private int _lander;

		[SyncVar(SendMode = Reliable)]
		private int _rover;

		[SyncVar(SendMode = Reliable)]
		private int _element;

		[SyncVar(SendMode = Reliable)]
		private int _deployLander;

		[SyncVar(SendMode = Reliable)]
		private int _deployDupe;

		[SyncVar(SendMode = Reliable)]
		private int _deployCell = -1;

		[SyncVar(SendMode = Reliable)]
		private bool _hostState;

		public static bool HostDeploying { get; private set; }
		public bool ClientMayDeploy => clientMayDeploy;

		private JettisonableCargoModule.StatesInstance Cargo => gameObject.GetSMI<JettisonableCargoModule.StatesInstance>();

		public override void OnSpawn()
		{
			var identity = gameObject.AddOrGet<NetworkIdentity>();
			if (identity.NetId == 0)
				identity.RegisterIdentity();
			InterestGroup = -1;
			base.OnSpawn();
		}

		public void Sim200ms(float dt)
		{
			if (!inSession)
				return;
			var cargo = Cargo;
			if (cargo == null)
				return;

			if (isServer)
			{
				HostState(cargo);
				return;
			}
			if (GameClient.State != ClientState.InGame)
				return;
			if (!askedHost)
			{
				askedHost = true;
				CallCommand(nameof(CmdResend));
			}
			if (!_hostState)
				return;

			if (_deployCell >= 0)
				FollowDeploy(cargo);
			else if (_lander != 0)
				FollowCargo(cargo);
		}

		[Command]
		private void CmdResend() => MarkAllDirty();

		public void HostLoadsDupe(MinionIdentity dupe)
		{
			if (dupe != null)
				deployingDupe = dupe.GetNetId();
		}

		public static void HostDeployStarts() => HostDeploying = MultiplayerSession.IsHostInSession;
		public static void HostDeployEnds() => HostDeploying = false;

		public void HostDeployed(JettisonableCargoModule.StatesInstance cargo, GameObject lander)
		{
			if (cargo == null || lander == null)
				return;
			int dupeNetId = lander.TryGetComponent<MinionStorage>(out _) ? deployingDupe : 0;
			var landerNid = lander.AddOrGet<NetworkIdentity>();
			if (landerNid.NetId == 0)
				landerNid.RegisterIdentity();

			_deployLander = landerNid.NetId;
			_deployDupe = dupeNetId;
			_deployCell = cargo.landerPlacementCell;
			_lander = 0;
			_rover = 0;
		}

		private void HostState(JettisonableCargoModule.StatesInstance cargo)
		{
			_hostState = true;
			if (cargo.landerContainer == null)
				return;

			var lander = cargo.landerContainer.FindFirst(cargo.def.landerPrefabID);
			if (lander == null)
			{
				_lander = 0;
				_rover = 0;
				return;
			}

			var landerNid = lander.AddOrGet<NetworkIdentity>();
			if (landerNid.NetId == 0)
				landerNid.RegisterIdentity();
			_lander = landerNid.NetId;

			if (lander.TryGetComponent<PrimaryElement>(out var pe) && pe != null)
				_element = (int)pe.ElementID;

			var rover = cargo.landerContainer.FindFirst(ScoutRoverConfig.ID);
			if (rover != null)
			{
				var roverNid = rover.AddOrGet<NetworkIdentity>();
				if (roverNid.NetId == 0)
					roverNid.RegisterIdentity();
				_rover = roverNid.NetId;
			}
			else
			{
				_rover = 0;
			}
			_deployCell = -1;
		}

		private void FollowDeploy(JettisonableCargoModule.StatesInstance cargo)
		{
			var storage = cargo.landerContainer;
			if (storage == null || !Grid.IsValidCell(_deployCell))
				return;

			GameObject lander = null;
			for (int i = 0; i < storage.items.Count; i++)
			{
				var item = storage.items[i];
				if (item != null && item.PrefabID() == cargo.def.landerPrefabID
					&& item.TryGetExistingNetIdentity(out var identity) && identity.NetId == _deployLander)
				{
					lander = item;
					break;
				}
			}
			if (lander == null)
				return;

			bool removed = false;
			for (int i = storage.items.Count - 1; i >= 0; i--)
			{
				var item = storage.items[i];
				if (item != null && item != lander && item.PrefabID() != ScoutRoverConfig.ID)
				{
					item.DeleteObject();
					removed = true;
				}
			}
			if (removed)
				return;

			if (lander.TryGetComponent<MinionStorage>(out var crew) && crew.GetStoredMinionInfo().Count == 0 && _deployDupe != 0)
			{
				if (NetworkIdentityRegistry.TryGetComponent<MinionIdentity>(_deployDupe, out var dupe) && dupe != null)
					crew.SerializeMinion(dupe.gameObject);
				else
					DebugConsole.LogWarning($"[LanderDeploySyncer] Missing dupe #{_deployDupe} for lander #{_deployLander}");
			}

			cargo.landerPlacementCell = _deployCell;
			clientMayDeploy = true;
			try
			{
				cargo.FinalDeploy();
			}
			finally
			{
				clientMayDeploy = false;
			}
			cargo.GoTo(cargo.sm.not_grounded.empty);
		}

		private void FollowCargo(JettisonableCargoModule.StatesInstance cargo)
		{
			var storage = cargo.landerContainer;
			if (storage == null)
				return;

			bool hasLander = false;
			bool hasRover = _rover == 0;
			bool removed = false;

			for (int i = storage.items.Count - 1; i >= 0; i--)
			{
				var item = storage.items[i];
				if (item == null)
					continue;
				var prefab = item.PrefabID();
				if (prefab != cargo.def.landerPrefabID && prefab != ScoutRoverConfig.ID)
					continue;
				bool hasId = item.TryGetExistingNetIdentity(out var identity);
				if (prefab == cargo.def.landerPrefabID && hasId && identity.NetId == _lander)
				{
					hasLander = true;
					continue;
				}
				if (prefab == ScoutRoverConfig.ID && _rover != 0 && hasId && identity.NetId == _rover)
				{
					hasRover = true;
					continue;
				}
				item.DeleteObject();
				removed = true;
			}
			if (removed)
				return;

			if (!hasLander)
				Make(storage, cargo.def.landerPrefabID, _lander, (SimHashes)_element);
			if (!hasRover)
				Make(storage, ScoutRoverConfig.ID, _rover, SimHashes.Void);
		}

		private void Make(Storage storage, Tag prefab, int netId, SimHashes element)
		{
			if (netId == 0)
				return;
			if (NetworkIdentityRegistry.TryGetGameObject(netId, out var existing) && existing != null)
			{
				if (existing.PrefabID() != prefab || existing.HasTag(GameTags.Stored))
					return;
				storage.Store(existing, true);
				return;
			}

			var prefabGo = Assets.GetPrefab(prefab);
			if (prefabGo == null)
				return;

			var go = Util.KInstantiate(prefabGo, transform.GetPosition());
			if (go.TryGetComponent<Pickupable>(out var pickup) && pickup != null
				&& !Grid.IsValidCell(Grid.PosToCell(transform.GetPosition())))
			{
				pickup.deleteOffGrid = false;
			}
			var identity = go.AddOrGet<NetworkIdentity>();
			identity.NetId = netId;
			if (element != SimHashes.Void && go.TryGetComponent<PrimaryElement>(out var pe) && pe != null)
				pe.SetElement(element, addTags: false);
			go.SetActive(true);
			identity.OverrideNetId(netId);
			storage.Store(go, true);
		}
	}

	internal static class PayloadAndLanderPatches
	{
		[HarmonyPatch(typeof(DebrisPayloadConfig), nameof(DebrisPayloadConfig.CreatePrefab))]
		public static class DebrisPayloadConfig_CreatePrefab_Patch
		{
			public static void Postfix(GameObject __result)
			{
				if (__result != null)
					__result.AddOrGet<PayloadSyncer>();
			}
		}

		[HarmonyPatch(typeof(RailGunPayloadConfig), nameof(RailGunPayloadConfig.CreatePrefab))]
		public static class RailGunPayloadConfig_CreatePrefab_Patch
		{
			public static void Postfix(GameObject __result)
			{
				if (__result != null)
					__result.AddOrGet<PayloadSyncer>();
			}
		}

		[HarmonyPatch(typeof(RailGunPayload.StatesInstance), nameof(RailGunPayload.StatesInstance.Travel), new[] { typeof(AxialI), typeof(AxialI) })]
		public static class RailGunPayload_Travel_Patch
		{
			public static void Postfix(RailGunPayload.StatesInstance __instance, AxialI source, AxialI destination)
			{
				if (MultiplayerSession.IsHostInSession && __instance != null && __instance.gameObject != null
					&& __instance.gameObject.TryGetComponent<PayloadSyncer>(out var payload))
				{
					payload.HostRoute(source, destination, false, 0f);
				}
			}
		}

		[HarmonyPatch(typeof(RailGunPayload.StatesInstance), nameof(RailGunPayload.StatesInstance.Launch), new[] { typeof(AxialI), typeof(AxialI) })]
		public static class RailGunPayload_Launch_Patch
		{
			public static void Postfix(RailGunPayload.StatesInstance __instance, AxialI source, AxialI destination)
			{
				if (MultiplayerSession.IsHostInSession && __instance != null && __instance.gameObject != null
					&& __instance.gameObject.TryGetComponent<PayloadSyncer>(out var payload))
				{
					payload.HostRoute(source, destination, true, __instance.takeoffVelocity);
				}
			}
		}

		[HarmonyPatch(typeof(DropAllWorkable), nameof(DropAllWorkable.DropAll))]
		public static class DropAllWorkable_Payload_DropAll_Patch
		{
			public static bool Prefix(DropAllWorkable __instance)
			{
				if (!MultiplayerSession.IsClient || __instance == null || !__instance.TryGetComponent<PayloadSyncer>(out var payload))
					return true;
				payload.RequestEmpty();
				return false;
			}
		}

		[HarmonyPatch(typeof(MinionStorage), nameof(MinionStorage.SerializeMinion), new[] { typeof(GameObject) })]
		public static class MinionStorage_SerializeMinion_PioneerTrackPatch
		{
			public static void Prefix(MinionStorage __instance, GameObject minion)
			{
				if (!MultiplayerSession.IsHostInSession || __instance == null || minion == null)
					return;
				if (!minion.TryGetComponent<MinionIdentity>(out var identity) || identity == null)
					return;
				if (__instance.TryGetComponent<Pickupable>(out var p) && p != null && p.storage != null
					&& p.storage.gameObject != null && p.storage.gameObject.TryGetComponent<LanderDeploySyncer>(out var syncer))
				{
					syncer.HostLoadsDupe(identity);
				}
			}
		}
	}
}
