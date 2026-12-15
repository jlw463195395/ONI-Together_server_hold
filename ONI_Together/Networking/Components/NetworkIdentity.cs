using KSerialization;
using ONI_Together.DebugTools;
using System;
using System.IO;
using Shared.Profiling;

namespace ONI_Together.Networking.Components
{
	[SerializationConfig(MemberSerialization.OptIn)]
	public class NetworkIdentity : KMonoBehaviour
	{
		/// <summary>
		/// Fired whenever an instance transitions from an unassigned/old NetId to a new non-zero NetId
		/// via <see cref="RegisterIdentity"/> or <see cref="OverrideNetId"/>.
		/// </summary>
		public static event Action<NetworkIdentity, int, int> OnNetIdChanged;

		[Serialize]
		public int NetId = 0;

		[SkipSaveFileSerialization]
		private bool IsRegistered = false;

		/// <summary>
		/// Host-only runtime flag: true when this entity existed at world load (so clients loaded it from save)
		/// or has been explicitly announced to clients via spawn/storage sync. Prevents bogus removal broadcasts
		/// for internal/unannounced storage splits.
		/// </summary>
		[SkipSaveFileSerialization]
		public bool AnnouncedToClients = false;

		/// <summary>Host-only runtime flag: suppresses a redundant Pickupable.OnSpawn broadcast right after an explicit spawn packet.</summary>
		[SkipSaveFileSerialization]
		public bool SuppressNextOnSpawnBroadcast = false;

		/// <summary>Host-only runtime flag: prevents emitting both PickupItemPacket and GroundItemPickedUpPacket for the same removal.</summary>
		[SkipSaveFileSerialization]
		public bool RemovalBroadcastSent = false;

		public override void OnSpawn()
		{
			using var _ = Profiler.Scope();

			base.OnSpawn();
			RegisterIdentity();
		}

		public void RegisterIdentity()
		{
			using var _ = Profiler.Scope();

			if (IsRegistered)
				return;

			int oldNetId = NetId;

			if (Grid.WidthInCells == 0)
			{
				// DebugConsole.LogWarning($"[NetworkIdentity] Skipping registration for {gameObject.name} - Grid not ready");
				return;
			}

			// Preview/UI duplicants (Printing Pod / CharacterContainer / DGSM cards) have
			// addToIdentityList == false and never exist as world entities on clients.
			if (TryGetComponent<MinionIdentity>(out var previewMinion) && !previewMinion.addToIdentityList)
				return;

			// Try to handle deterministic ID for buildings first
			if (NetId == 0)
			{
				if (TryGetComponent<Building>(out var building))
				{
					int detId = NetIdHelper.GetDeterministicBuildingId(gameObject);
					if (detId != 0)
					{
						NetId = detId;
					}
				}
				else if (TryGetComponent<MinionIdentity>(out var minionComp)
					|| (TryGetComponent<KPrefabID>(out var kpid) && (kpid.HasTag(GameTags.BaseMinion) || kpid.HasTag(GameTags.Creature)))
					|| TryGetComponent<CreatureBrain>(out var brainComp)
					|| GetComponent<RemoteWorker>() != null
					|| GetComponent<RemoteWorkerSM>() != null
					|| GetComponent<RoverModifiers>() != null)
				{
					// Minions, Creatures, RemoteWorkers, and Rovers must ALWAYS receive unique random NetIds to prevent collisions/overwrites!
					NetId = 0;
				}
				else if(TryGetComponent<Workable>(out var workable))
				{
					int detId = NetIdHelper.GetDeterministicWorkableId(gameObject);
					if (detId != 0)
					{
						NetId = detId;
					}
				}
				else if (GetComponent<CancellableMove>() != null)
				{
					// MovePickupablePlacer has no Building/Workable/PrimaryElement; derive a cell-deterministic NetId
					// so host and client share the same NetId when changing priority (e.g. Yellow Alert !!) on the move marker.
					int cell = Grid.PosToCell(gameObject);
					if (Grid.IsValidCell(cell))
					{
						NetId = cell.GetHashCode() ^ Shared.Helpers.DeterministicHash.Hash32("MovePickupablePlacer") ^ ((int)ObjectLayer.MovePlacer).GetHashCode();
					}
				}
				else
				{
					int detId = NetIdHelper.GetDeterministicEntityId(gameObject);
					if (detId != 0)
					{
						NetId = detId;
					}
				}
				//DebugConsole.Log($"[NetworkIdentity] Generated Deterministic NetId {NetId} for {gameObject.name}");
			}

			if (NetId == 0)
			{
				NetId = NetworkIdentityRegistry.Register(this);
				//DebugConsole.Log($"[NetworkIdentity] Generated Random NetId {NetId} for {gameObject.name}");
			}
			else
			{
				// Only during save load (or live single-world swap respawn): repair legacy saves where
				// two buildings share one NetId (e.g. LiquidConduit + GasConduit in one cell). Never silently re-key
				// another building live mid-session, which would desync from the remote side.
				bool isSwapSpawn = ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsSpawningSwapObject(gameObject);
				bool isLoadPhase = oldNetId != 0 && (Game.Instance == null || !Game.Instance.isSpawned || isSwapSpawn);
				bool claimedSlotDirectly = false;
				if (isLoadPhase && NetworkIdentityRegistry.TryGetOtherLiveHolder(NetId, this, out var holder) && GetComponent<Building>() != null)
				{
					int ownId = NetIdHelper.GetDeterministicBuildingId(gameObject);
					if (ownId == NetId)
					{
						int holderOwn = holder.GetComponent<Building>() != null ? NetIdHelper.GetDeterministicBuildingId(holder.gameObject) : 0;
						if (holderOwn != 0 && holderOwn != NetId && !NetworkIdentityRegistry.TryGetOtherLiveHolder(holderOwn, holder, out var existingHolder))
						{
							DebugConsole.Log($"[NetworkIdentity] {holder.gameObject.name} held NetId {NetId} of {gameObject.name}; moving it to its own {holderOwn}");
							holder.OverrideNetId(holderOwn);
							// Claim the slot directly so a 3rd shadowed object promoted during Unregister cannot steal it from its rightful owner.
							NetworkIdentityRegistry.ClaimSlot(this, NetId);
							claimedSlotDirectly = true;
						}
					}
					else if (ownId != 0 && !NetworkIdentityRegistry.TryGetOtherLiveHolder(ownId, this, out var existingOwn))
					{
						DebugConsole.Log($"[NetworkIdentity] {gameObject.name} shared NetId {NetId} with another live object; using its own {ownId}");
						NetId = ownId;
					}
				}
				if (!claimedSlotDirectly)
					NetworkIdentityRegistry.RegisterExisting(this, NetId);
				// DebugConsole.Log($"[NetworkIdentity] Registered Existing NetId {NetId} for {gameObject.name}");
			}
			IsRegistered = true;
			if (Game.Instance == null || !Game.Instance.isSpawned || !MultiplayerSession.InActiveSession
				|| ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsSpawningSwapObject(gameObject))
				AnnouncedToClients = true;

			if (NetId != 0 && NetId != oldNetId)
				OnNetIdChanged?.Invoke(this, oldNetId, NetId);
		}

		public void ClearNetId()
		{
			int oldNetId = NetId;
			if (oldNetId != 0)
				NetworkIdentityRegistry.RemoveFromShadow(oldNetId, this);
			NetId = 0;
			IsRegistered = false;
			if (oldNetId != 0)
				OnNetIdChanged?.Invoke(this, oldNetId, 0);
		}

		/// <summary>
		/// This will be primarily used when the host spawns in an object and the client and host need to sync the netid
		/// </summary>
		/// <param name="netIdOverride"></param>
		public void OverrideNetId(int netIdOverride)
		{
			using var _ = Profiler.Scope();

			int oldNetId = NetId;

			// Unregister old NetId only if this component still owns that registry slot
			if (NetId != 0 && NetId != netIdOverride)
				NetworkIdentityRegistry.Unregister(NetId, this);

			// Override internal value
			NetId = netIdOverride;

			// Re-register with new NetId
			NetworkIdentityRegistry.RegisterOverride(this, netIdOverride);
			IsRegistered = true;

			if (NetId != oldNetId)
				OnNetIdChanged?.Invoke(this, oldNetId, NetId);

			//DebugConsole.Log($"[NetworkIdentity] Overridden NetId. New NetId = {NetId} for {gameObject.name}");
		}


		public override void OnCleanUp()
		{
			using var _ = Profiler.Scope();

			if (NetId != 0
				&& !RemovalBroadcastSent
				&& MultiplayerSession.IsHostInSession
				&& MultiplayerSession.SessionHasPlayers
				&& !App.IsExiting
				&& !Game.IsQuitting()
				&& !GameServerHardSync.IsHardSyncInProgress
				&& !ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsTrackedSwapObject(gameObject)
				&& (GetComponent<CreatureBrain>() != null
					|| GetComponent<RemoteWorker>() != null
					|| GetComponent<RemoteWorkerSM>() != null
					|| GetComponent<RoverModifiers>() != null
					|| (TryGetComponent<KPrefabID>(out var kpid) && kpid.HasTag(GameTags.Creature))))
			{
				ONI_Together.Networking.Synchronization.CritterRemovalSync.QueueHostRemoval(NetId);
			}

			RemoteProgressRegistry.Clear(NetId);
			NetworkIdentityRegistry.Unregister(NetId, this);
			//DebugConsole.Log($"[NetworkIdentity] Unregistered NetId {NetId} for {gameObject.name}");
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			RemoteProgressRegistry.Clear(NetId);
			NetworkIdentityRegistry.Unregister(NetId, this);
			base.OnForcedCleanUp();
		}
	}
}
