using HarmonyLib;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.States;
using ONI_Together.Patches.World;
using ONI_Together.Patches.World.SideScreen;
using ONI_Together.Scripts.Creatures;
using Shared;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	public enum ReceptacleOccupantAction : byte
	{
		Deposit = 0,
		StoreBaby = 1,
		Clear = 2,
		IncubatorState = 3,
		RequestRemove = 4,
		RequestSnapshot = 5,
	}

	/// <summary>
	/// Authoritative synchronization for non-plant SingleEntityReceptacle occupants
	/// (EggIncubator eggs and hatched babies, ItemPedestal, OrnamentReceptacle, etc.).
	/// PlantablePlot remains owned by PlantLifecycleSyncer.
	/// </summary>
	public class ReceptacleOccupantPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public ReceptacleOccupantAction Action;
		public ulong RequesterId;
		public int ReceptacleNetId;
		public int Cell = Grid.InvalidCell;
		public int OccupantNetId;
		public string OccupantPrefabName = string.Empty;
		public float Mass;
		public float Temperature;
		public byte DiseaseIndex = byte.MaxValue;
		public int DiseaseCount;
		public string RequestedEntityTag = string.Empty;
		public string RequestedFilterTag = string.Empty;
		public bool AutoReplaceEntity;
		public float IncubationValue = -1f;
		public bool HasSongBuff;

		private static Game _subscribedGame;

		private static readonly FieldInfo OccupyObjectRefField =
			AccessTools.Field(typeof(SingleEntityReceptacle), "occupyObjectRef");
		private static readonly FieldInfo StorageField =
			AccessTools.Field(typeof(SingleEntityReceptacle), "storage");
		private static readonly MethodInfo PositionOccupyingObjectMethod =
			AccessTools.Method(typeof(SingleEntityReceptacle), "PositionOccupyingObject");
		private static readonly MethodInfo SubscribeToOccupantMethod =
			AccessTools.Method(typeof(SingleEntityReceptacle), "SubscribeToOccupant");
		private static readonly MethodInfo UnsubscribeFromOccupantMethod =
			AccessTools.Method(typeof(SingleEntityReceptacle), "UnsubscribeFromOccupant");
		private static readonly MethodInfo UpdateActiveMethod =
			AccessTools.Method(typeof(SingleEntityReceptacle), "UpdateActive");
		private static readonly MethodInfo UpdateStatusItemNoArgMethod =
			AccessTools.Method(typeof(SingleEntityReceptacle), "UpdateStatusItem", Type.EmptyTypes);
		private static readonly MethodInfo TriggerOperationalSignalMethod =
			AccessTools.Method(typeof(SingleEntityReceptacle), "TriggerReceptacleOperationalSignal");
		private static readonly MethodInfo EggIncubatorUpdateProgressMethod =
			AccessTools.Method(typeof(EggIncubator), "UpdateProgress");
		private static readonly FieldInfo EggIncubatorTrackerField =
			AccessTools.Field(typeof(EggIncubator), "tracker");
		private static readonly MethodInfo OrnamentRefreshDecorTagMethod =
			AccessTools.Method(typeof(OrnamentReceptacle), "RefreshDecorTag");
		private static readonly FieldInfo MovingOrnamentTrackerField =
			AccessTools.Field(typeof(MovingOrnamentReceptacle), "occupyingTracker");
		private static readonly FieldInfo MovingOrnamentAnimLinkField =
			AccessTools.Field(typeof(MovingOrnamentReceptacle), "animLink");
		private static readonly FieldInfo ArtifactModuleCraftField =
			AccessTools.Field(typeof(ArtifactModule), "craft");

		private static readonly ObjectLayer[] FallbackLayers =
		{
			ObjectLayer.Building,
			ObjectLayer.FoundationTile,
			ObjectLayer.AttachableBuilding,
			ObjectLayer.Backwall,
		};

		internal static bool IsSupportedReceptacle(SingleEntityReceptacle receptacle)
		{
			if (receptacle == null || receptacle.IsNullOrDestroyed())
				return false;
			if (receptacle is PlantablePlot || receptacle is SpecialCargoBayClusterReceptacle)
				return false;
			return true;
		}

		internal static void ResetOnLevelLoad()
		{
			_subscribedGame = null;
		}

		internal static void RequestAllWhenInGame()
		{
			var game = Game.Instance;
			if (game == null || game == _subscribedGame)
				return;

			_subscribedGame = game;
			game.Subscribe(MP_HASHES.GameClient_OnConnectedInGame, _ =>
			{
				if (MultiplayerSession.IsClient && MultiplayerSession.InActiveSession)
				{
					PacketSender.SendToHost(new ReceptacleOccupantPacket
					{
						Action = ReceptacleOccupantAction.RequestSnapshot,
						RequesterId = MultiplayerSession.LocalUserID,
						Cell = Grid.InvalidCell,
					});
				}
			});
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write((byte)Action);
			writer.Write(RequesterId);
			writer.Write(ReceptacleNetId);
			writer.Write(Cell);
			writer.Write(OccupantNetId);
			writer.Write(OccupantPrefabName ?? string.Empty);
			writer.Write(Mass);
			writer.Write(Temperature);
			writer.Write(DiseaseIndex);
			writer.Write(DiseaseCount);
			writer.Write(RequestedEntityTag ?? string.Empty);
			writer.Write(RequestedFilterTag ?? string.Empty);
			writer.Write(AutoReplaceEntity);
			writer.Write(IncubationValue);
			writer.Write(HasSongBuff);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			Action = (ReceptacleOccupantAction)reader.ReadByte();
			RequesterId = reader.ReadUInt64();
			ReceptacleNetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			OccupantNetId = reader.ReadInt32();
			OccupantPrefabName = reader.ReadString();
			Mass = reader.ReadSingle();
			Temperature = reader.ReadSingle();
			DiseaseIndex = reader.ReadByte();
			DiseaseCount = reader.ReadInt32();
			RequestedEntityTag = reader.ReadString();
			RequestedFilterTag = reader.ReadString();
			AutoReplaceEntity = reader.ReadBoolean();
			IncubationValue = reader.ReadSingle();
			HasSongBuff = reader.ReadBoolean();
		}

		internal static ReceptacleOccupantPacket BuildSnapshotPacket(
			SingleEntityReceptacle receptacle,
			ReceptacleOccupantAction action,
			GameObject explicitOccupant = null)
		{
			if (!IsSupportedReceptacle(receptacle))
				return null;

			var recId = receptacle.gameObject.AddOrGet<NetworkIdentity>();
			if (recId.NetId == 0)
				recId.RegisterIdentity();
			if (recId.NetId == 0)
				return null;

			var occupant = explicitOccupant ?? receptacle.Occupant;
			int occNetId = 0;
			string occPrefab = string.Empty;
			float mass = 0f;
			float temp = 0f;
			byte diseaseIdx = byte.MaxValue;
			int diseaseCount = 0;
			float incubation = -1f;
			bool hasSongBuff = false;

			if (occupant != null && !occupant.IsNullOrDestroyed()
				&& (action == ReceptacleOccupantAction.Deposit || action == ReceptacleOccupantAction.StoreBaby || action == ReceptacleOccupantAction.IncubatorState))
			{
				var occId = occupant.AddOrGet<NetworkIdentity>();
				if (occId.NetId == 0)
					occId.RegisterIdentity();
				occId.AnnouncedToClients = true;
				occId.RemovalBroadcastSent = false;
				occNetId = occId.NetId;

				if (occupant.TryGetComponent<KPrefabID>(out var kpid) && kpid != null)
					occPrefab = kpid.PrefabTag.Name ?? string.Empty;
				if (occupant.TryGetComponent<PrimaryElement>(out var pe) && pe != null)
				{
					mass = pe.Mass;
					temp = pe.Temperature;
					diseaseIdx = pe.DiseaseIdx;
					diseaseCount = pe.DiseaseCount;
				}
				var incSmi = occupant.GetSMI<IncubationMonitor.Instance>();
				if (incSmi != null)
				{
					if (incSmi.incubation != null)
						incubation = incSmi.incubation.value;
					hasSongBuff = incSmi.HasSongBuff();
				}
			}

			return new ReceptacleOccupantPacket
			{
				Action = action,
				ReceptacleNetId = recId.NetId,
				Cell = Grid.PosToCell(receptacle.gameObject),
				OccupantNetId = occNetId,
				OccupantPrefabName = occPrefab,
				Mass = mass,
				Temperature = temp,
				DiseaseIndex = diseaseIdx,
				DiseaseCount = diseaseCount,
				RequestedEntityTag = receptacle.requestedEntityTag.IsValid && receptacle.requestedEntityTag != GameTags.Empty
					? receptacle.requestedEntityTag.Name
					: string.Empty,
				RequestedFilterTag = receptacle.requestedEntityAdditionalFilterTag.IsValid && receptacle.requestedEntityAdditionalFilterTag != GameTags.Empty
					? receptacle.requestedEntityAdditionalFilterTag.Name
					: string.Empty,
				AutoReplaceEntity = receptacle.autoReplaceEntity,
				IncubationValue = incubation,
				HasSongBuff = hasSongBuff,
			};
		}

		internal static void BroadcastDeposit(SingleEntityReceptacle receptacle)
		{
			if (!MultiplayerSession.IsHostInSession || !IsSupportedReceptacle(receptacle))
				return;
			var occ = receptacle.Occupant;
			if (occ == null || occ.IsNullOrDestroyed())
				return;
			var action = (receptacle is EggIncubator && occ.HasTag(GameTags.Creature))
				? ReceptacleOccupantAction.StoreBaby
				: ReceptacleOccupantAction.Deposit;
			var packet = BuildSnapshotPacket(receptacle, action, occ);
			if (packet != null)
				PacketSender.SendToAllClients(packet);
		}

		internal static void BroadcastStoreBaby(EggIncubator incubator, GameObject baby)
		{
			if (!MultiplayerSession.IsHostInSession || incubator == null || baby == null || baby.IsNullOrDestroyed())
				return;
			var packet = BuildSnapshotPacket(incubator, ReceptacleOccupantAction.StoreBaby, baby);
			if (packet != null)
				PacketSender.SendToAllClients(packet);
		}

		internal static void BroadcastClear(SingleEntityReceptacle receptacle)
		{
			if (!MultiplayerSession.IsHostInSession || !IsSupportedReceptacle(receptacle))
				return;
			var packet = BuildSnapshotPacket(receptacle, ReceptacleOccupantAction.Clear);
			if (packet != null)
				PacketSender.SendToAllClients(packet);
		}

		internal static void BroadcastIncubatorState(EggIncubator incubator)
		{
			if (!MultiplayerSession.IsHostInSession || incubator == null || incubator.IsNullOrDestroyed())
				return;
			if (incubator.Occupant == null || incubator.Occupant.IsNullOrDestroyed())
				return;
			var packet = BuildSnapshotPacket(incubator, ReceptacleOccupantAction.IncubatorState, incubator.Occupant);
			if (packet != null)
				PacketSender.SendToAllClients(packet);
		}

		internal static void SendCurrentStateToPlayer(SingleEntityReceptacle receptacle, ulong playerId)
		{
			if (!MultiplayerSession.IsHostInSession || !IsSupportedReceptacle(receptacle))
				return;
			if (!MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var player) || player?.Connection == null)
				return;

			var occ = receptacle.Occupant;
			ReceptacleOccupantPacket packet;
			if (occ != null && !occ.IsNullOrDestroyed())
			{
				var action = (receptacle is EggIncubator && occ.HasTag(GameTags.Creature))
					? ReceptacleOccupantAction.StoreBaby
					: ReceptacleOccupantAction.Deposit;
				packet = BuildSnapshotPacket(receptacle, action, occ);
			}
			else
			{
				packet = BuildSnapshotPacket(receptacle, ReceptacleOccupantAction.Clear);
			}

			if (packet != null)
				PacketSender.SendToConnection(player.Connection, packet);
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!Utils.IsInGame())
				return;

			if (MultiplayerSession.IsHost)
			{
				HandleHostRequest();
				return;
			}

			if (GameClient.State != ClientState.InGame)
				return;

			HandleClientApply();
		}

		private void HandleHostRequest()
		{
			if (Action == ReceptacleOccupantAction.RequestSnapshot)
			{
				if (RequesterId == 0)
					return;
				if (!MultiplayerSession.ConnectedPlayers.TryGetValue(RequesterId, out var player) || player?.Connection == null)
					return;

				if (ReceptacleNetId != 0 || (Cell != Grid.InvalidCell && Grid.IsValidCell(Cell)))
				{
					var single = ResolveReceptacle();
					if (single != null)
						SendCurrentStateToPlayer(single, RequesterId);
					return;
				}

				foreach (var rec in UnityEngine.Object.FindObjectsByType<SingleEntityReceptacle>(FindObjectsSortMode.None))
				{
					if (!IsSupportedReceptacle(rec))
						continue;
					// Send snapshot for every occupied receptacle OR any receptacle with an active request/incubator setting.
					bool hasOccupant = rec.Occupant != null && !rec.Occupant.IsNullOrDestroyed();
					bool hasRequest = rec.requestedEntityTag.IsValid && rec.requestedEntityTag != GameTags.Empty;
					if (!hasOccupant && !hasRequest && rec is not EggIncubator)
						continue;
					SendCurrentStateToPlayer(rec, RequesterId);
				}
				return;
			}

			if (Action == ReceptacleOccupantAction.RequestRemove)
			{
				var rec = ResolveReceptacle(allowCargoBay: true);
				if (rec == null || (!IsSupportedReceptacle(rec) && rec is not SpecialCargoBayClusterReceptacle))
					return;
				if (rec.Occupant == null || rec.Occupant.IsNullOrDestroyed())
				{
					if (IsSupportedReceptacle(rec))
						BroadcastClear(rec);
					return;
				}
				rec.OrderRemoveOccupant();
			}
		}

		private void HandleClientApply()
		{
			var receptacle = ResolveReceptacle();
			if (receptacle == null || !IsSupportedReceptacle(receptacle))
				return;

			bool prevApplying = IsApplying;
			bool prevBuildingApplying = BuildingConfigPacket.IsApplyingPacket;
			bool prevStorageApplying = StorageItemPacket.IsApplying;
			IsApplying = true;
			BuildingConfigPacket.IsApplyingPacket = true;
			StorageItemPacket.IsApplying = true;
			try
			{
				ApplyMetadata(receptacle);

				switch (Action)
				{
					case ReceptacleOccupantAction.Deposit:
						ApplyDepositOrBaby(receptacle, isBaby: false);
						break;
					case ReceptacleOccupantAction.StoreBaby:
						ApplyDepositOrBaby(receptacle, isBaby: true);
						break;
					case ReceptacleOccupantAction.Clear:
						ApplyClear(receptacle);
						break;
					case ReceptacleOccupantAction.IncubatorState:
						ApplyIncubatorState(receptacle);
						break;
				}

				ReceptacleSideScreenSync.TryRefreshOpenSideScreen(receptacle.gameObject);
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ReceptacleOccupantPacket] Apply failed (Action={Action}, NetId={ReceptacleNetId}, Cell={Cell}): {ex}");
			}
			finally
			{
				StorageItemPacket.IsApplying = prevStorageApplying;
				BuildingConfigPacket.IsApplyingPacket = prevBuildingApplying;
				IsApplying = prevApplying;
			}
		}

		private SingleEntityReceptacle ResolveReceptacle(bool allowCargoBay = false)
		{
			if (ReceptacleNetId != 0
				&& NetworkIdentityRegistry.Exists(ReceptacleNetId)
				&& NetworkIdentityRegistry.TryGetComponent<SingleEntityReceptacle>(ReceptacleNetId, out var byId)
				&& byId != null)
			{
				return byId;
			}

			if (Cell != Grid.InvalidCell && Grid.IsValidCell(Cell))
			{
				for (int i = 0; i < FallbackLayers.Length; i++)
				{
					var go = Grid.Objects[Cell, (int)FallbackLayers[i]];
					if (go == null)
						continue;
					var rec = go.GetComponent<SingleEntityReceptacle>();
					if (rec != null && (IsSupportedReceptacle(rec) || (allowCargoBay && rec is SpecialCargoBayClusterReceptacle)))
					{
						if (ReceptacleNetId != 0 && !NetworkIdentityRegistry.Exists(ReceptacleNetId))
							go.AddOrGet<NetworkIdentity>().OverrideNetId(ReceptacleNetId);
						return rec;
					}
				}
			}
			return null;
		}

		private void ApplyMetadata(SingleEntityReceptacle receptacle)
		{
			receptacle.requestedEntityTag = string.IsNullOrEmpty(RequestedEntityTag)
				? Tag.Invalid
				: new Tag(RequestedEntityTag);
			receptacle.requestedEntityAdditionalFilterTag = string.IsNullOrEmpty(RequestedFilterTag)
				? Tag.Invalid
				: new Tag(RequestedFilterTag);
			receptacle.autoReplaceEntity = AutoReplaceEntity;
		}

		private void ApplyDepositOrBaby(SingleEntityReceptacle receptacle, bool isBaby)
		{
			var storage = StorageField?.GetValue(receptacle) as Storage ?? receptacle.GetComponent<Storage>();
			if (storage == null)
				return;

			var occupantGo = ResolveOrCreateOccupant(receptacle, storage, isBaby);
			if (occupantGo == null || occupantGo.IsNullOrDestroyed())
				return;

			var prevOccupant = receptacle.Occupant;
			if (prevOccupant != null && prevOccupant != occupantGo)
			{
				UnsubscribeSafely(receptacle);
				// When hatching egg -> baby, remove any leftover old egg in storage cleanly without duplicating.
				if (isBaby && storage.items.Contains(prevOccupant))
				{
					storage.Remove(prevOccupant, do_disease_transfer: false);
					if (prevOccupant.HasTag(GameTags.Egg))
						Util.KDestroyGameObject(prevOccupant);
				}
			}

			if (receptacle is EggIncubator)
				storage.allowItemRemoval = isBaby;

			if (!storage.items.Contains(occupantGo))
			{
				if (occupantGo.TryGetComponent<Pickupable>(out var p) && p.storage != null && p.storage != storage)
					p.storage.Remove(occupantGo, do_disease_transfer: false);

				Synchronization.StorageReconciler.Applying++;
				ClearablePatches.SuppressItemPackets++;
				try
				{
					storage.Store(occupantGo, hide_popups: true, block_events: false, do_disease_transfer: false);
				}
				finally
				{
					ClearablePatches.SuppressItemPackets--;
					Synchronization.StorageReconciler.Applying--;
				}
			}

			var animCtrl = occupantGo.GetComponent<KBatchedAnimController>();
			if (animCtrl != null)
				animCtrl.GetBatchInstanceData()?.ClearOverrideTransformMatrix();

			SetOccupyingObjectRef(receptacle, occupantGo);
			bool keepInactiveInFlight = receptacle is ArtifactModule artifactMod
				&& ArtifactModuleCraftField?.GetValue(artifactMod) is Clustercraft craft
				&& craft.Status == Clustercraft.CraftStatus.InFlight;
			if (!keepInactiveInFlight)
				occupantGo.SetActive(true);
			receptacle.SetPreview(Tag.Invalid);

			if (prevOccupant == occupantGo)
				UnsubscribeSafely(receptacle);

			PositionOccupyingObjectMethod?.Invoke(receptacle, null);
			SubscribeToOccupantMethod?.Invoke(receptacle, null);
			UpdateActiveMethod?.Invoke(receptacle, null);
			UpdateStatusItemNoArgMethod?.Invoke(receptacle, null);
			TriggerOperationalSignalMethod?.Invoke(receptacle, null);

			ApplyIncubationAndBuff(occupantGo, receptacle as EggIncubator);

			receptacle.Trigger(-731304873, occupantGo);
			if (receptacle is OrnamentReceptacle orn)
			{
				OrnamentRefreshDecorTagMethod?.Invoke(orn, null);
				int recCell = Grid.PosToCell(orn.gameObject);
				if (Grid.IsValidCell(recCell))
					Game.Instance?.roomProber?.TriggerBuildingChangedEvent(recCell, orn.GetComponent<KPrefabID>());
			}
			if (receptacle is EggIncubator inc)
			{
				// Re-notify EggIncubatorStates of current operational state so egg enters incubating vs unpowered immediately.
				if (inc.operational != null)
					inc.BoxingTrigger(-592767678, inc.operational.IsOperational);
				EggIncubatorUpdateProgressMethod?.Invoke(inc, null);
			}
		}

		private void ApplyClear(SingleEntityReceptacle receptacle)
		{
			var storage = StorageField?.GetValue(receptacle) as Storage ?? receptacle.GetComponent<Storage>();
			var prevOccupant = receptacle.Occupant;

			if (prevOccupant != null)
				UnsubscribeSafely(receptacle);

			SetOccupyingObjectRef(receptacle, null);

			if (storage != null)
			{
				if (receptacle is EggIncubator)
					storage.allowItemRemoval = false;

				if (prevOccupant != null && !prevOccupant.IsNullOrDestroyed() && storage.items.Contains(prevOccupant))
				{
					// Release occupant from storage so dropped eggs/items/babies are visible in world
					// (ItemAnnouncements / CreaturePositionSyncer will place them at host's exact position).
					storage.Drop(prevOccupant, do_disease_transfer: false);
				}
			}

			if (receptacle.requestedEntityTag.IsValid && receptacle.requestedEntityTag != GameTags.Empty)
				receptacle.SetPreview(receptacle.requestedEntityTag, solid: true);
			else
				receptacle.SetPreview(Tag.Invalid);

			UpdateActiveMethod?.Invoke(receptacle, null);
			UpdateStatusItemNoArgMethod?.Invoke(receptacle, null);
			receptacle.Trigger(-731304873, null);
			if (receptacle is OrnamentReceptacle ornClear)
			{
				OrnamentRefreshDecorTagMethod?.Invoke(ornClear, null);
				int recCell = Grid.PosToCell(ornClear.gameObject);
				if (Grid.IsValidCell(recCell))
					Game.Instance?.roomProber?.TriggerBuildingChangedEvent(recCell, ornClear.GetComponent<KPrefabID>());
			}
			if (receptacle is EggIncubator inc)
				EggIncubatorUpdateProgressMethod?.Invoke(inc, null);
		}

		private void ApplyIncubatorState(SingleEntityReceptacle receptacle)
		{
			if (receptacle is not EggIncubator inc)
				return;

			var occupant = inc.Occupant;
			if (occupant == null || occupant.IsNullOrDestroyed())
			{
				// Client missed the initial deposit — self-heal by binding occupant now!
				if (OccupantNetId != 0 && !string.IsNullOrEmpty(OccupantPrefabName))
					ApplyDepositOrBaby(inc, isBaby: false);
				return;
			}

			ApplyIncubationAndBuff(occupant, inc);
			EggIncubatorUpdateProgressMethod?.Invoke(inc, null);
		}

		private void ApplyIncubationAndBuff(GameObject occupantGo, EggIncubator incubator)
		{
			if (occupantGo == null || occupantGo.IsNullOrDestroyed())
				return;

			var smi = occupantGo.GetSMI<IncubationMonitor.Instance>();
			if (smi == null)
				return;

			smi.OnOperationalChanged();

			if (IncubationValue >= 0f && smi.incubation != null)
				smi.incubation.value = Mathf.Clamp(IncubationValue, smi.incubation.GetMin(), smi.incubation.GetMax());

			var effects = occupantGo.GetComponent<Effects>();
			if (effects != null)
			{
				bool currentlyHas = effects.HasEffect("EggSong");
				if (HasSongBuff && !currentlyHas)
					smi.ApplySongBuff();
				else if (!HasSongBuff && currentlyHas)
					effects.Remove("EggSong");
			}
		}

		private GameObject ResolveOrCreateOccupant(SingleEntityReceptacle receptacle, Storage storage, bool isBaby)
		{
			if (OccupantNetId != 0
				&& NetworkIdentityRegistry.Exists(OccupantNetId)
				&& NetworkIdentityRegistry.TryGetGameObject(OccupantNetId, out var existing)
				&& existing != null && !existing.IsNullOrDestroyed())
			{
				return existing;
			}

			// Check if StorageItemPacket or StorageReconciler already placed a matching prefab inside storage.
			if (!string.IsNullOrEmpty(OccupantPrefabName) && storage != null && storage.items != null)
			{
				var targetTag = new Tag(OccupantPrefabName);
				for (int i = 0; i < storage.items.Count; i++)
				{
					var item = storage.items[i];
					if (item == null || item.IsNullOrDestroyed())
						continue;
					if (item.TryGetComponent<KPrefabID>(out var kpid) && kpid.PrefabTag == targetTag)
					{
						if (OccupantNetId != 0)
							item.AddOrGet<NetworkIdentity>().OverrideNetId(OccupantNetId);
						return item;
					}
				}
			}

			if (string.IsNullOrEmpty(OccupantPrefabName))
				return null;

			var prefab = Assets.GetPrefab(new Tag(OccupantPrefabName)) ?? Assets.GetPrefab(OccupantPrefabName);
			if (prefab == null)
			{
				DebugConsole.LogWarning($"[ReceptacleOccupantPacket] Unknown occupant prefab '{OccupantPrefabName}' for receptacle NetId={ReceptacleNetId}");
				return null;
			}

			Vector3 pos = receptacle.transform.GetPosition();
			bool prevSpawn = SpawnPrefabPacket.ProcessingIncoming;
			SpawnPrefabPacket.ProcessingIncoming = true;
			ClearablePatches.SuppressItemPackets++;
			try
			{
				var spawned = Util.KInstantiate(prefab, pos);
				if (spawned == null)
					return null;
				var netIdComp = OccupantNetId != 0 ? spawned.AddOrGet<NetworkIdentity>() : null;
				if (netIdComp != null)
					netIdComp.NetId = OccupantNetId;
				spawned.SetActive(true);
				if (!isBaby && Mass > 0f && spawned.TryGetComponent<PrimaryElement>(out var pe))
				{
					pe.Mass = Mass;
					if (Temperature > 0f)
						pe.Temperature = Temperature;
					if (DiseaseIndex != byte.MaxValue && DiseaseCount > 0)
						pe.AddDisease(DiseaseIndex, DiseaseCount, "Multiplayer receptacle sync");
				}
				if (netIdComp != null)
				{
					netIdComp.OverrideNetId(OccupantNetId);
					StorageItemPacket.TryConsumePending(OccupantNetId);
					GroundItemPickedUpPacket.TryConsumePending(OccupantNetId);
				}
				if (isBaby || spawned.GetComponent<CreatureBrain>() != null || spawned.HasTag(GameTags.Creature))
				{
					spawned.AddOrGet<OxySyncEntityPositionHandler>();
					spawned.AddOrGet<AnimStateSyncer>();
					spawned.AddOrGet<ONI_Together.Networking.OxySync.Components.VitalStatsSyncer>();
					spawned.AddOrGet<CreatureMultiplayerInitializer>();
				}
				return spawned;
			}
			finally
			{
				ClearablePatches.SuppressItemPackets--;
				SpawnPrefabPacket.ProcessingIncoming = prevSpawn;
			}
		}

		private static void SetOccupyingObjectRef(SingleEntityReceptacle receptacle, GameObject occupantGo)
		{
			if (OccupyObjectRefField?.GetValue(receptacle) is Ref<KSelectable> occRef)
			{
				occRef.Set(occupantGo != null ? occupantGo.GetComponent<KSelectable>() : null);
			}
		}

		private static void UnsubscribeSafely(SingleEntityReceptacle receptacle)
		{
			UnsubscribeFromOccupantMethod?.Invoke(receptacle, null);
			if (receptacle is EggIncubator inc && EggIncubatorTrackerField != null)
			{
				var tracker = EggIncubatorTrackerField.GetValue(inc) as KBatchedAnimTracker;
				if (tracker != null)
				{
					UnityEngine.Object.Destroy(tracker);
					EggIncubatorTrackerField.SetValue(inc, null);
				}
			}
			if (receptacle is MovingOrnamentReceptacle mov)
			{
				if (MovingOrnamentTrackerField?.GetValue(mov) is KBatchedAnimTracker movTracker && movTracker != null)
				{
					UnityEngine.Object.Destroy(movTracker);
					MovingOrnamentTrackerField.SetValue(mov, null);
				}
				if (MovingOrnamentAnimLinkField?.GetValue(mov) is KAnimLink animLink && animLink != null)
				{
					animLink.Unregister();
					MovingOrnamentAnimLinkField.SetValue(mov, null);
				}
			}
		}

		internal static void TriggerOperationalOnClientReceptacle(SingleEntityReceptacle receptacle, bool isOperational)
		{
			if (receptacle == null || receptacle.IsNullOrDestroyed())
				return;
			UpdateActiveMethod?.Invoke(receptacle, null);
			TriggerOperationalSignalMethod?.Invoke(receptacle, null);
			if (receptacle is EggIncubator inc)
			{
				inc.BoxingTrigger(-592767678, isOperational);
				if (inc.Occupant != null && !inc.Occupant.IsNullOrDestroyed())
					inc.Occupant.GetSMI<IncubationMonitor.Instance>()?.OnOperationalChanged();
				EggIncubatorUpdateProgressMethod?.Invoke(inc, null);
			}
		}
	}
}
