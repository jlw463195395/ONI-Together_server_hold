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
	/// Host -> Client state of one suit (atmo/jet/lead suit, oxygen mask): tank oxygen, jet fuel, lead suit battery,
	/// durability, and since protocol 31 where the host keeps it (worn by a duplicant, in a storage, loose) with its
	/// prefab and facade, so a client that lost, renumbered or misplaced its copy puts it back (SuitStateApplier).
	/// </summary>
	public class SuitTankSyncPacket : IPacket
	{
		public int NetId;
		public byte Fields;
		public int ElementHash;
		public float OxygenMass;
		public float JetFuel;
		public float LeadBattery;
		/// <summary>Raw Durability.durability (protocol 31; it was GetDurability(), which a worn suit's client counted twice).</summary>
		public float Durability;
		// Protocol 31
		public float TimeEquipped;
		public int PrefabHash;
		public byte LocationKind;
		public int LocationNetId;
		public byte LocationIndex;
		public string FacadeId = string.Empty;

		internal static readonly FieldInfo DurabilityValueField = AccessTools.Field(typeof(Durability), "durability");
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
			writer.Write(TimeEquipped);
			writer.Write(PrefabHash);
			writer.Write(LocationKind);
			writer.Write(LocationNetId);
			writer.Write(LocationIndex);
			writer.Write(FacadeId ?? string.Empty);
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
			TimeEquipped = reader.ReadSingle();
			PrefabHash = reader.ReadInt32();
			LocationKind = reader.ReadByte();
			LocationNetId = reader.ReadInt32();
			LocationIndex = reader.ReadByte();
			FacadeId = reader.ReadString() ?? string.Empty;
		}

		internal SuitLocation Location => new SuitLocation((SuitLocationKind)LocationKind, LocationNetId, LocationIndex);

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

			if (!MultiplayerSession.IsClient || Fields == 0 || !ONI_Together.Misc.Utils.IsInGame())
				return;

			SuitTankSyncManager.NoteHeard(NetId);
			var mask = (SuitTankFields)Fields;
			GameObject go = null;
			// Exists() first: a suit this client lacks is not a failed lookup when the location below recreates it.
			if (NetworkIdentityRegistry.Exists(NetId) && NetworkIdentityRegistry.TryGetGameObject(NetId, out var known) && known != null && !known.IsNullOrDestroyed())
				go = known;
			if ((mask & SuitTankFields.Location) != 0)
				go = SuitStateApplier.Apply(NetId, go, Location, PrefabHash, FacadeId);
			if (go == null || go.IsNullOrDestroyed())
				return;

			SuitTankSyncManager.ClearPendingClientRequest(go);

			try
			{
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
					// GetDurability() of a worn suit subtracts the wear since TimeEquipped: take the host's start time.
					if (!float.IsNaN(TimeEquipped) && !float.IsInfinity(TimeEquipped))
						dur.TimeEquipped = TimeEquipped;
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
			public float LastSentAt;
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

		// Client: when the host last reported each suit. The host reports every suit at least every
		// SuitStateCadence.RefreshSeconds, so a suit a duplicant wears here that it has not reported for
		// PHANTOM_SECONDS is not on the host's duplicant (a replay this client missed) and comes off.
		private const float PHANTOM_SECONDS = 45f;
		private const float PHANTOM_CHECK_SECONDS = 5f;
		private const float HOST_SILENCE_PAUSE_SECONDS = 15f;
		private readonly Dictionary<int, float> _lastHeard = new Dictionary<int, float>();
		private float _phantomTimer;
		private float _inGameSince = -1f;
		private float _lastAnyHeardAt = -1f;
		private int _phantomsRemoved;
		private static int _hostErrors;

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
			inst._lastHeard.Clear();
			inst._phantomTimer = 0f;
			inst._inGameSince = -1f;
			inst._lastAnyHeardAt = -1f;
		}

		internal static void NoteHeard(int netId)
		{
			var inst = Instance;
			if (inst != null && netId != 0)
			{
				float now = Time.unscaledTime;
				inst._lastHeard[netId] = now;
				inst._lastAnyHeardAt = now;
			}
		}

		internal static bool WasRecentlyHeard(int netId, float maxAgeSeconds = PHANTOM_SECONDS)
		{
			var inst = Instance;
			if (inst == null || netId == 0)
				return false;
			return inst._lastHeard.TryGetValue(netId, out float heard) && Time.unscaledTime - heard <= maxAgeSeconds;
		}

		private static bool IsTrackedSuitObject(GameObject go)
		{
			if (go == null || go.IsNullOrDestroyed())
				return false;
			return go.GetComponent<SuitTank>() != null
				|| go.GetComponent<JetSuitTank>() != null
				|| go.GetComponent<LeadSuitTank>() != null
				|| go.GetComponent<Durability>() != null;
		}

		/// <summary>
		/// Clothing: an Equippable of the Outfit slot (vests, custom clothing, pajamas), which has no tank and no
		/// durability. Not every other Equippable is clothing: the Toy slot's balloon is one too, equipped as it spawns
		/// (GetBalloonWorkable) and destroyed by its own unequip callback (EquippableBalloonConfig). Following "any
		/// Equippable" would, by the code paths here (read, not observed in a run), give each balloon a NetId, have
		/// clients create and equip a copy with a timer of its own (SuitLocationPlanner: Create | Equip), and announce
		/// the popped balloon as a loose item in the frame it is destroyed (PushAfterEquipChange).
		/// </summary>
		internal static bool IsClothing(GameObject go)
		{
			if (go == null || go.IsNullOrDestroyed() || !go.TryGetComponent<Equippable>(out var equippable) || equippable == null)
				return false;
			return equippable.slotID == global::TUNING.EQUIPMENT.CLOTHING.SLOT;
		}

		private static string SafeObjectName(GameObject go)
		{
			if (go == null || go.IsNullOrDestroyed())
				return "<destroyed>";
			try { return go.name; }
			catch { return "<destroyed>"; }
		}

		private void CheckPhantomSuits(float now)
		{
			_phantomTimer += Time.unscaledDeltaTime;
			if (_phantomTimer < PHANTOM_CHECK_SECONDS)
				return;
			_phantomTimer = 0f;
			if (_inGameSince < 0f || now - _inGameSince < PHANTOM_SECONDS)
				return;
			// Do not strip suits during a long host freeze / network stall where no suit updates are arriving at all.
			if (_lastAnyHeardAt > 0f && now - _lastAnyHeardAt > HOST_SILENCE_PAUSE_SECONDS)
				return;

			var suitSlot = Db.Get().AssignableSlots.Suit;
			var all = global::Components.Equipment.Items;
			for (int i = 0; i < all.Count; i++)
			{
				var equipment = all[i];
				if (equipment == null || equipment.IsNullOrDestroyed() || equipment.destroyed)
					continue;
				var target = equipment.GetTargetGameObject();
				if (target == null || target.GetComponent<MinionIdentity>() == null)
					continue;
				var worn = equipment.GetAssignable(suitSlot) as Equippable;
				if (worn == null || !worn.isEquipped || !IsTrackedSuitObject(worn.gameObject))
					continue;
				var identity = worn.gameObject.GetExistingNetIdentity();
				if (identity != null && identity.NetId != 0 && _lastHeard.TryGetValue(identity.NetId, out float heard) && now - heard <= PHANTOM_SECONDS)
					continue;
				// Worn suits are left out of the chunk reconciliation, so nothing else would ever remove it. If the host
				// does have it after all, its next state recreates it under the same NetId.
				string suitName = worn.name;
				int suitNetId = identity != null ? identity.NetId : 0;
				if (identity != null && identity.NetId != 0)
					NetworkIdentityRegistry.Unregister(identity.NetId, identity);
				ONI_Together.Misc.Utils.DestroyReplicatedItem(worn.gameObject);
				if (++_phantomsRemoved <= 10 || _phantomsRemoved % 100 == 0)
					DebugConsole.Log($"[SuitTankSyncManager] {target.name} wore {suitName} (NetId {suitNetId}) the host has not reported for {PHANTOM_SECONDS:F0}s; removed (#{_phantomsRemoved})");
			}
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
			bool hasSuitParts = suitTank != null || jetTank != null || leadTank != null || durability != null;
			// Clothing (vests, custom clothing) has no tank and no durability: only where it is gets replicated, and
			// only the host tracks it, from its first equip or unequip on (PushAfterEquipChange -> PushNow).
			if (!Shared.Sync.ClothingSyncRules.Tracks(hasSuitParts, IsClothing(go), MultiplayerSession.IsClient))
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
		public static void NotifySuitStoredOnHost(GameObject go) => PushNow(go);

		/// <summary>
		/// Host: sends this suit's whole state now (values and location), e.g. right after a duplicant put it on or
		/// took it off, so clients do not wait for the next change or the slow refresh.
		/// </summary>
		internal static void PushNow(GameObject go)
		{
			var inst = Instance;
			if (inst == null || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || go == null || go.IsNullOrDestroyed())
				return;

			try
			{
				Track(go);
				int instanceId = go.GetInstanceID();
				if (!inst._tracked.TryGetValue(instanceId, out var entry))
					return;

				int netId = ResolveSuitNetId(entry.Go);
				if (netId == 0 || !Sample(entry, out var snap, out var elemHash) || !SuitStateCadence.Sends(snap.Location.Kind))
					return;

				entry.HasSent = true;
				entry.LastSentAt = Time.unscaledTime;
				entry.LastSnapshot = snap;
				inst._tracked[instanceId] = entry;
				PacketSender.SendToAllClients(BuildPacket(netId, snap, elemHash, entry.Go), PacketSendMode.Reliable);
			}
			catch (Exception ex)
			{
				// Called from postfixes inside the game's own equip code: never let it throw there.
				if (++_hostErrors <= 5 || _hostErrors % 500 == 0)
					DebugConsole.LogWarning($"[SuitTankSyncManager] push of {SafeObjectName(go)} failed (#{_hostErrors}): {ex.Message}");
			}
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
			if (!Sample(entry, out var snap, out var elemHash) || !SuitStateCadence.Sends(snap.Location.Kind))
				return;

			PacketSender.SendToAllClients(BuildPacket(netId, snap, elemHash, go), PacketSendMode.Reliable);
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
				if (!MultiplayerSession.InActiveSession || GameClient.State != ONI_Together.Networking.States.ClientState.InGame)
				{
					_inGameSince = -1f;
					_lastAnyHeardAt = -1f;
					return;
				}
				float now = Time.unscaledTime;
				if (_inGameSince < 0f)
					_inGameSince = now;
				try { CheckPhantomSuits(now); }
				catch (Exception ex) { DebugConsole.LogWarning($"[SuitTankSyncManager] phantom suit check failed: {ex.Message}"); }
				if (_clientPendingRequests.Count == 0)
					return;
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

				try
				{
					int netId = ResolveSuitNetId(entry.Go);
					if (netId == 0)
						continue;

					if (!Sample(entry, out var snap, out var elemHash) || !SuitStateCadence.Sends(snap.Location.Kind))
						continue;

					float now = Time.unscaledTime;
					if (SuitStateCadence.ShouldSend(entry.HasSent, entry.LastSnapshot, snap, entry.LastSentAt, now))
					{
						entry.HasSent = true;
						entry.LastSentAt = now;
						entry.LastSnapshot = snap;
						_tracked[instanceId] = entry;

						PacketSender.SendToAllClients(BuildPacket(netId, snap, elemHash, entry.Go), PacketSendMode.Reliable);
					}
				}
				catch (Exception ex)
				{
					// An exception escaping Update shows ONI's crash screen; one bad suit must not stop the others.
					if (++_hostErrors <= 5 || _hostErrors % 500 == 0)
						DebugConsole.LogWarning($"[SuitTankSyncManager] sampling {SafeObjectName(entry.Go)} failed (#{_hostErrors}): {ex.Message}");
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
				try
				{
					int netId = ResolveSuitNetId(entry.Go);
					if (netId == 0)
						continue;
					if (!Sample(entry, out var snap, out var elemHash) || !SuitStateCadence.Sends(snap.Location.Kind))
						continue;

					PacketSender.SendToPlayer(clientId, BuildPacket(netId, snap, elemHash, entry.Go), PacketSendMode.Reliable);
				}
				catch (Exception ex)
				{
					if (++_hostErrors <= 5 || _hostErrors % 500 == 0)
						DebugConsole.LogWarning($"[SuitTankSyncManager] join snapshot of {SafeObjectName(entry.Go)} failed (#{_hostErrors}): {ex.Message}");
				}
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
				// The stored value and the equip time, as Durability keeps them: GetDurability() of a worn suit
				// already subtracts the wear since TimeEquipped, and the client subtracted it a second time.
				float raw = SuitTankSyncPacket.DurabilityValueField != null && SuitTankSyncPacket.DurabilityValueField.GetValue(entry.Durability) is float stored
					? stored
					: entry.Durability.GetDurability();
				snap.Durability = SuitTankDeltaPolicy.ClampUnit(raw);
				snap.TimeEquipped = entry.Durability.TimeEquipped;
			}

			if (entry.Go != null && entry.Go.GetComponent<Equippable>() != null)
			{
				snap.Location = SuitStateApplier.Describe(entry.Go);
				if (snap.Location.Kind != SuitLocationKind.Unknown)
					snap.Fields |= SuitTankFields.Location;
				string facade = SuitStateApplier.FacadeOf(entry.Go);
				snap.FacadeHash = facade.Length == 0 ? 0 : Shared.Helpers.DeterministicHash.Hash32(facade);
			}

			return snap.Fields != SuitTankFields.None;
		}

		private static SuitTankSyncPacket BuildPacket(int netId, in SuitTankSnapshot snap, SimHashes elemHash, GameObject go)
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
				TimeEquipped = snap.TimeEquipped,
				PrefabHash = go != null && !go.IsNullOrDestroyed() ? go.PrefabID().GetHashCode() : 0,
				LocationKind = (byte)snap.Location.Kind,
				LocationNetId = snap.Location.OwnerNetId,
				LocationIndex = snap.Location.StorageIndex,
				FacadeId = go != null && !go.IsNullOrDestroyed() ? SuitStateApplier.FacadeOf(go) : string.Empty,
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

		// Host: a duplicant put a suit on or took it off outside SuitLocker.EquipTo / UnequipFrom (EquippableWorkable
		// after a manual assignment, a checkpoint without a free locker, the side screen's unequip). No packet carries
		// the equip itself, so the suit's state goes out now. OnEquip runs once the suit hangs under the duplicant's
		// proxy; OnUnequip once it is off (Equipment.Unequip runs before it, with isEquipped still set).
		private static void PushAfterEquipChange(Equippable equippable, bool isUnequip)
		{
			if (!MultiplayerSession.IsHostInSession || equippable == null || equippable.IsNullOrDestroyed() || equippable.destroyed)
				return;
			// A locker call pushes once it is done; a suit being destroyed is removed on clients by its cleanup packet.
			if (SuitLockerEquipPacket.InHostCall > 0 || ONI_Together.Patches.World.SideScreen.Assignable_OnCleanUp_Patch.Active)
				return;
			try
			{
				var go = equippable.gameObject;
				if (go == null || go.IsNullOrDestroyed())
					return;
				// Clothing too (no SuitTank, no Durability): nothing else tells clients a duplicant put it on. CJ's
				// CustomClothing (2026-12-15) was worn on the host, never equipped on the client, and the client's loose
				// copy was then removed by the chunk reconciliation because the host no longer had it in the world.
				// Suits and clothing only: any other Equippable (the Toy slot's balloon) stays as it was before.
				if (go.GetComponent<SuitTank>() == null && go.GetComponent<Durability>() == null && !SuitTankSyncManager.IsClothing(go))
					return;
				SuitTankSyncManager.PushNow(go);
				// Non-locker unequip (checkpoint with no free locker, side-panel unequip) bypasses Storage.MakeWorldActive,
				// so announce the loose suit directly to sync authoritative drop coordinates and mark the chunk dirty.
				if (isUnequip && !equippable.isEquipped && go.TryGetComponent<Pickupable>(out var pickupable) && pickupable != null && pickupable.storage == null)
				{
					var dur = go.GetComponent<Durability>();
					if (dur == null || !dur.IsWornOut())
						ONI_Together.Patches.World.ItemAnnouncements.Announce(pickupable);
				}
			}
			catch (Exception ex) { DebugConsole.LogWarning($"[SuitTankSyncManager] push after equip change failed: {ex.Message}"); }
		}

		[HarmonyPatch(typeof(Equippable), nameof(Equippable.OnEquip))]
		public static class Equippable_OnEquip_PushPatch
		{
			private static void Postfix(Equippable __instance) => PushAfterEquipChange(__instance, isUnequip: false);
		}

		[HarmonyPatch(typeof(Equippable), nameof(Equippable.OnUnequip))]
		public static class Equippable_OnUnequip_PushPatch
		{
			private static void Postfix(Equippable __instance) => PushAfterEquipChange(__instance, isUnequip: true);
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
