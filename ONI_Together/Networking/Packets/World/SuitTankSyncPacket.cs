using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Host -> Client synchronization for equippable suit tanks, jet fuel, lead suit batteries,
	/// and equipment durability (which StorageReconciler intentionally excludes via Equippable filter).
	/// </summary>
	public class SuitTankSyncPacket : IPacket
	{
		public int NetId;
		public byte Fields;
		public int ElementHash;
		public float OxygenMass;
		public float JetFuel;
		public float LeadBattery;
		public float Durability;

		private static readonly FieldInfo DurabilityValueField = AccessTools.Field(typeof(Durability), "durability");
		private static readonly MethodInfo SuitLockerRefreshMeterMethod = AccessTools.Method(typeof(SuitLocker), "RefreshMeter");
		private static readonly MethodInfo JetSuitLockerRefreshMeterMethod = AccessTools.Method(typeof(JetSuitLocker), "RefreshMeter");
		private static readonly MethodInfo LeadSuitLockerRefreshMeterMethod = AccessTools.Method(typeof(LeadSuitLocker), "RefreshMeter");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Fields);
			writer.Write(ElementHash);
			writer.Write(OxygenMass);
			writer.Write(JetFuel);
			writer.Write(LeadBattery);
			writer.Write(Durability);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Fields = reader.ReadByte();
			ElementHash = reader.ReadInt32();
			OxygenMass = reader.ReadSingle();
			JetFuel = reader.ReadSingle();
			LeadBattery = reader.ReadSingle();
			Durability = reader.ReadSingle();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (NetId == 0)
				return;

			// Fields == 0 is a lightweight client -> host resync request (e.g. when StorageItemPacket
			// recreates an Atmo_Suit inside a SuitLocker with 0 kg O2 after it was carried by a dupe).
			if (MultiplayerSession.IsHost)
			{
				if (MultiplayerSession.InActiveSession && Fields == 0)
					SuitTankSyncManager.SendImmediateForNetId(NetId);
				return;
			}

			if (!MultiplayerSession.IsClient || Fields == 0)
				return;

			if (!NetworkIdentityRegistry.TryGetGameObject(NetId, out var go) || go == null || go.IsNullOrDestroyed())
				return;

			SuitTankSyncManager.ClearPendingClientRequest(go);

			try
			{
				var mask = (SuitTankFields)Fields;
				bool tankChanged = false;

				if ((mask & SuitTankFields.Oxygen) != 0 && go.TryGetComponent<SuitTank>(out var suitTank) && suitTank != null)
				{
					ApplySuitOxygen(suitTank, SuitTankDeltaPolicy.ClampNonNegative(OxygenMass), (SimHashes)ElementHash);
					tankChanged = true;
				}

				if ((mask & SuitTankFields.JetFuel) != 0 && go.TryGetComponent<JetSuitTank>(out var jetTank) && jetTank != null)
				{
					jetTank.amount = Mathf.Clamp(SuitTankDeltaPolicy.ClampNonNegative(JetFuel), 0f, JetSuitTank.FUEL_CAPACITY);
					tankChanged = true;
				}

				if ((mask & SuitTankFields.LeadBattery) != 0 && go.TryGetComponent<LeadSuitTank>(out var leadTank) && leadTank != null)
				{
					leadTank.batteryCharge = SuitTankDeltaPolicy.ClampUnit(LeadBattery);
					tankChanged = true;
				}

				if ((mask & SuitTankFields.Durability) != 0 && DurabilityValueField != null && go.TryGetComponent<Durability>(out var dur) && dur != null)
				{
					DurabilityValueField.SetValue(dur, SuitTankDeltaPolicy.ClampUnit(Durability));
				}

				if (tankChanged && go.TryGetComponent<Pickupable>(out var pickupable) && pickupable != null && pickupable.storage != null)
				{
					var holderGo = pickupable.storage.gameObject;
					if (holderGo != null && !holderGo.IsNullOrDestroyed())
					{
						if (holderGo.TryGetComponent<JetSuitLocker>(out var jetLocker) && jetLocker != null)
							JetSuitLockerRefreshMeterMethod?.Invoke(jetLocker, null);
						if (holderGo.TryGetComponent<LeadSuitLocker>(out var leadLocker) && leadLocker != null)
							LeadSuitLockerRefreshMeterMethod?.Invoke(leadLocker, null);
						if (holderGo.TryGetComponent<SuitLocker>(out var suitLocker) && suitLocker != null)
							SuitLockerRefreshMeterMethod?.Invoke(suitLocker, null);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[SuitTankSyncPacket] Apply failed for NetId={NetId}: {ex.Message}");
			}
		}

		private static void ApplySuitOxygen(SuitTank suitTank, float targetMass, SimHashes elementHash)
		{
			var storage = suitTank.storage ?? suitTank.GetComponent<Storage>();
			if (storage == null)
				return;

			Tag elemTag = suitTank.elementTag.IsValid ? suitTank.elementTag : GameTags.Oxygen;
			float currentMass = storage.GetMassAvailable(elemTag);
			if (Mathf.Abs(currentMass - targetMass) < 0.001f)
				return;

			if (targetMass <= 0.0001f)
			{
				if (currentMass > 0f)
					storage.ConsumeIgnoringDisease(elemTag, currentMass);
				return;
			}

			PrimaryElement keeper = null;
			var items = storage.items;
			if (items != null)
			{
				for (int i = items.Count - 1; i >= 0; i--)
				{
					var item = items[i];
					if (item == null || item.IsNullOrDestroyed() || !item.HasTag(elemTag))
						continue;
					if (!item.TryGetComponent<PrimaryElement>(out var itemPe) || itemPe == null)
						continue;

					if (keeper == null)
					{
						keeper = itemPe;
					}
					else
					{
						// Collapse any duplicate gas chunks so GetTankAmount() cannot double-count.
						storage.Remove(item, do_disease_transfer: false);
						if (item.TryGetComponent<NetworkIdentity>(out var dupNid) && dupNid != null)
						{
							if (dupNid.NetId != 0)
								NetworkIdentityRegistry.Unregister(dupNid.NetId, dupNid);
							UnityEngine.Object.DestroyImmediate(dupNid);
						}
						Util.KDestroyGameObject(item);
					}
				}
			}

			if (keeper != null)
			{
				keeper.Mass = targetMass;
				storage.Trigger((int)GameHashes.OnStorageChange, keeper.gameObject);
				storage.OnStorageChange?.Invoke(keeper.gameObject);
				return;
			}

			SimHashes simElem = elementHash != 0 ? elementHash : SimHashes.Oxygen;
			float temp = suitTank.TryGetComponent<PrimaryElement>(out var pe) && pe != null && pe.Temperature > 0f
				? pe.Temperature
				: 293.15f;
			ONI_Together.Patches.World.PickupablePatches.SuppressClientIdentityDepth++;
			try
			{
				var added = storage.AddGasChunk(simElem, targetMass, temp, byte.MaxValue, 0, keep_zero_mass: false, do_disease_transfer: false);
				if (added != null && added.gameObject.TryGetComponent<NetworkIdentity>(out var addedNid) && addedNid != null)
				{
					if (addedNid.NetId != 0)
						NetworkIdentityRegistry.Unregister(addedNid.NetId, addedNid);
					UnityEngine.Object.DestroyImmediate(addedNid);
				}
			}
			finally
			{
				ONI_Together.Patches.World.PickupablePatches.SuppressClientIdentityDepth--;
			}
		}
	}

	public class SuitTankSyncManager : KMonoBehaviour
	{
		public static SuitTankSyncManager Instance { get; private set; }

		private const float SYNC_INTERVAL = 1.0f;

		private struct TrackedSuit
		{
			public GameObject Go;
			public SuitTank SuitTank;
			public JetSuitTank JetTank;
			public LeadSuitTank LeadTank;
			public Durability Durability;
			public bool HasSent;
			public SuitTankSnapshot LastSnapshot;
		}

		private struct PendingClientRequest
		{
			public GameObject Go;
			public float QueuedAt;
		}

		private const float CLIENT_REQUEST_TTL_SECONDS = 5.0f;

		// Keyed by GameObject.GetInstanceID() so suits spawned during save-load (before hosting begins
		// or before sibling NetworkIdentity.OnSpawn runs) are never dropped from tracking.
		private readonly Dictionary<int, TrackedSuit> _tracked = new Dictionary<int, TrackedSuit>();
		private readonly List<int> _deadIds = new List<int>();
		private readonly List<int> _keyScratch = new List<int>();
		private readonly List<PendingClientRequest> _clientPendingRequests = new List<PendingClientRequest>();
		private float _timer;

		public override void OnSpawn()
		{
			base.OnSpawn();
			Instance = this;
		}

		public override void OnCleanUp()
		{
			base.OnCleanUp();
			if (Instance == this)
				Instance = null;
		}

		public static void ResetOnLevelLoad()
		{
			var inst = Instance;
			if (inst == null) return;
			inst._tracked.Clear();
			inst._deadIds.Clear();
			inst._keyScratch.Clear();
			inst._clientPendingRequests.Clear();
			inst._timer = 0f;
		}

		public static void Track(GameObject go)
		{
			var inst = Instance;
			if (inst == null || go == null || go.IsNullOrDestroyed())
				return;

			var suitTank = go.GetComponent<SuitTank>();
			var jetTank = go.GetComponent<JetSuitTank>();
			var leadTank = go.GetComponent<LeadSuitTank>();
			var durability = go.GetComponent<Durability>();
			if (suitTank == null && jetTank == null && leadTank == null && durability == null)
				return;

			if (MultiplayerSession.IsClient)
			{
				// Only queue resync requests for suits spawned live during InGame; initial save-loaded suits
				// are already covered by host SendJoinSnapshot on ClientReadyStatusPacket.
				if (MultiplayerSession.InActiveSession
					&& GameClient.State == ONI_Together.Networking.States.ClientState.InGame)
				{
					for (int i = 0; i < inst._clientPendingRequests.Count; i++)
					{
						if (ReferenceEquals(inst._clientPendingRequests[i].Go, go))
							return;
					}
					inst._clientPendingRequests.Add(new PendingClientRequest { Go = go, QueuedAt = Time.unscaledTime });
				}
				return;
			}

			var nid = go.AddOrGet<NetworkIdentity>();
			if (nid != null && nid.NetId == 0)
				nid.RegisterIdentity();

			int instanceId = go.GetInstanceID();
			if (inst._tracked.ContainsKey(instanceId))
				return;

			inst._tracked[instanceId] = new TrackedSuit
			{
				Go = go,
				SuitTank = suitTank,
				JetTank = jetTank,
				LeadTank = leadTank,
				Durability = durability,
			};
		}

		/// <summary>
		/// Host: immediately pushes suit tank/durability state when a suit is stored into a locker/container
		/// (clients may have recreated the suit via StorageItemPacket at 0 kg O2 after it was carried).
		/// </summary>
		public static void NotifySuitStoredOnHost(GameObject go)
		{
			var inst = Instance;
			if (inst == null || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || go == null || go.IsNullOrDestroyed())
				return;

			Track(go);
			int instanceId = go.GetInstanceID();
			if (!inst._tracked.TryGetValue(instanceId, out var entry))
				return;

			int netId = ResolveSuitNetId(entry.Go);
			if (netId == 0 || !Sample(entry, out var snap, out var elemHash))
				return;

			entry.HasSent = true;
			entry.LastSnapshot = snap;
			inst._tracked[instanceId] = entry;
			PacketSender.SendToAllClients(BuildPacket(netId, snap, elemHash), PacketSendMode.Reliable);
		}

		internal static void SendImmediateForNetId(int netId)
		{
			if (!MultiplayerSession.IsHostInSession || netId == 0)
				return;
			if (!NetworkIdentityRegistry.TryGetGameObject(netId, out var go) || go == null || go.IsNullOrDestroyed())
				return;

			var entry = new TrackedSuit
			{
				Go = go,
				SuitTank = go.GetComponent<SuitTank>(),
				JetTank = go.GetComponent<JetSuitTank>(),
				LeadTank = go.GetComponent<LeadSuitTank>(),
				Durability = go.GetComponent<Durability>(),
			};
			if (!Sample(entry, out var snap, out var elemHash))
				return;

			PacketSender.SendToAllClients(BuildPacket(netId, snap, elemHash), PacketSendMode.Reliable);
		}

		internal static void ClearPendingClientRequest(GameObject go)
		{
			var inst = Instance;
			if (inst == null || go == null || inst._clientPendingRequests.Count == 0)
				return;
			for (int i = inst._clientPendingRequests.Count - 1; i >= 0; i--)
			{
				if (ReferenceEquals(inst._clientPendingRequests[i].Go, go))
					inst._clientPendingRequests.RemoveAt(i);
			}
		}

		private static int ResolveSuitNetId(GameObject go)
		{
			if (go == null || go.IsNullOrDestroyed())
				return 0;
			var nid = go.GetExistingNetIdentity() ?? go.AddOrGet<NetworkIdentity>();
			if (nid != null && nid.NetId == 0)
				nid.RegisterIdentity();
			return nid != null ? nid.NetId : 0;
		}

		private void Update()
		{
			if (Game.Instance == null || !Game.Instance.isSpawned)
				return;

			if (MultiplayerSession.IsClient)
			{
				if (_clientPendingRequests.Count == 0 || !MultiplayerSession.InActiveSession || GameClient.State != ONI_Together.Networking.States.ClientState.InGame)
					return;
				float now = Time.unscaledTime;
				for (int i = _clientPendingRequests.Count - 1; i >= 0; i--)
				{
					var req = _clientPendingRequests[i];
					var go = req.Go;
					if (go == null || go.IsNullOrDestroyed() || (now - req.QueuedAt) > CLIENT_REQUEST_TTL_SECONDS)
					{
						_clientPendingRequests.RemoveAt(i);
						continue;
					}
					var nid = go.GetExistingNetIdentity();
					if (nid != null && nid.NetId != 0)
					{
						PacketSender.SendToHost(new SuitTankSyncPacket { NetId = nid.NetId, Fields = 0 }, PacketSendMode.Reliable);
						_clientPendingRequests.RemoveAt(i);
					}
				}
				return;
			}

			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers)
				return;

			_timer += Time.unscaledDeltaTime;
			if (_timer < SYNC_INTERVAL)
				return;
			_timer = 0f;

			if (_tracked.Count == 0)
				return;

			_deadIds.Clear();
			_keyScratch.Clear();
			foreach (var k in _tracked.Keys)
				_keyScratch.Add(k);

			for (int i = 0; i < _keyScratch.Count; i++)
			{
				int instanceId = _keyScratch[i];
				var entry = _tracked[instanceId];
				if (entry.Go == null || entry.Go.IsNullOrDestroyed())
				{
					_deadIds.Add(instanceId);
					continue;
				}

				int netId = ResolveSuitNetId(entry.Go);
				if (netId == 0)
					continue;

				if (!Sample(entry, out var snap, out var elemHash))
					continue;

				if (!entry.HasSent || SuitTankDeltaPolicy.ShouldSend(entry.LastSnapshot, snap))
				{
					entry.HasSent = true;
					entry.LastSnapshot = snap;
					_tracked[instanceId] = entry;

					PacketSender.SendToAllClients(BuildPacket(netId, snap, elemHash), PacketSendMode.Reliable);
				}
			}

			for (int i = 0; i < _deadIds.Count; i++)
				_tracked.Remove(_deadIds[i]);
			_deadIds.Clear();
			_keyScratch.Clear();
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			var inst = Instance;
			if (inst == null || !MultiplayerSession.IsHostInSession)
				return;

			foreach (var kvp in inst._tracked)
			{
				var entry = kvp.Value;
				if (entry.Go == null || entry.Go.IsNullOrDestroyed())
					continue;
				int netId = ResolveSuitNetId(entry.Go);
				if (netId == 0)
					continue;
				if (!Sample(entry, out var snap, out var elemHash))
					continue;

				PacketSender.SendToPlayer(clientId, BuildPacket(netId, snap, elemHash), PacketSendMode.Reliable);
			}
		}

		private static bool Sample(in TrackedSuit entry, out SuitTankSnapshot snap, out SimHashes elemHash)
		{
			snap = default;
			elemHash = SimHashes.Oxygen;

			if (entry.SuitTank != null)
			{
				snap.Fields |= SuitTankFields.Oxygen;
				snap.OxygenMass = SuitTankDeltaPolicy.ClampNonNegative(entry.SuitTank.GetTankAmount());
				var elem = ElementLoader.FindElementByTag(entry.SuitTank.elementTag);
				if (elem != null)
					elemHash = elem.id;
			}
			if (entry.JetTank != null)
			{
				snap.Fields |= SuitTankFields.JetFuel;
				snap.JetFuel = SuitTankDeltaPolicy.ClampNonNegative(entry.JetTank.amount);
			}
			if (entry.LeadTank != null)
			{
				snap.Fields |= SuitTankFields.LeadBattery;
				snap.LeadBattery = SuitTankDeltaPolicy.ClampUnit(entry.LeadTank.batteryCharge);
			}
			if (entry.Durability != null)
			{
				snap.Fields |= SuitTankFields.Durability;
				snap.Durability = SuitTankDeltaPolicy.ClampUnit(entry.Durability.GetDurability());
			}

			return snap.Fields != SuitTankFields.None;
		}

		private static SuitTankSyncPacket BuildPacket(int netId, in SuitTankSnapshot snap, SimHashes elemHash)
		{
			return new SuitTankSyncPacket
			{
				NetId = netId,
				Fields = (byte)snap.Fields,
				ElementHash = (int)elemHash,
				OxygenMass = snap.OxygenMass,
				JetFuel = snap.JetFuel,
				LeadBattery = snap.LeadBattery,
				Durability = snap.Durability,
			};
		}
	}

	internal static class SuitTankTrackingPatches
	{
		private static void PrepareSuitIdentity(GameObject go)
		{
			if (go == null)
				return;
			if (go.TryGetComponent<SaveLoadRoot>(out var saveRoot) && saveRoot != null)
				ONI_Together.Misc.Utils.TryDeclareOptionalComponent<NetworkIdentity>(saveRoot);
			go.AddOrGet<NetworkIdentity>();
		}

		[HarmonyPatch(typeof(SuitTank), "OnPrefabInit")]
		public static class SuitTank_OnPrefabInit_IdentityPatch
		{
			private static void Postfix(SuitTank __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					PrepareSuitIdentity(__instance.gameObject);
			}
		}

		[HarmonyPatch(typeof(Durability), "OnPrefabInit")]
		public static class Durability_OnPrefabInit_IdentityPatch
		{
			private static void Postfix(Durability __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					PrepareSuitIdentity(__instance.gameObject);
			}
		}

		[HarmonyPatch(typeof(SuitTank), "OnSpawn")]
		public static class SuitTank_OnSpawn_TrackPatch
		{
			private static void Postfix(SuitTank __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					SuitTankSyncManager.Track(__instance.gameObject);
			}
		}

		[HarmonyPatch(typeof(Durability), "OnSpawn")]
		public static class Durability_OnSpawn_TrackPatch
		{
			private static void Postfix(Durability __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					SuitTankSyncManager.Track(__instance.gameObject);
			}
		}

		// SuitLocker.ChargeSuit / JetSuitLocker.FuelSuit / LeadSuitLocker.FillBattery mutate stored suit
		// oxygen, jet fuel, and battery locally on clients (and ChargeSuit creates duplicate oxygen chunks
		// alongside SuitTankSyncPacket). Host SuitTankSyncManager owns all three values and refreshes meters.
		[HarmonyPatch(typeof(SuitLocker), "ChargeSuit", new[] { typeof(float) })]
		public static class SuitLocker_ChargeSuit_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(JetSuitLocker), "FuelSuit", new[] { typeof(float) })]
		public static class JetSuitLocker_FuelSuit_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(LeadSuitLocker), "FillBattery", new[] { typeof(float) })]
		public static class LeadSuitLocker_FillBattery_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}
	}
}
