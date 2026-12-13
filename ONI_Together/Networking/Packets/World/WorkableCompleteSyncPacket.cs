using System;
using System.IO;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	public enum WorkableCompleteKind : byte
	{
		Disinfectable = 1,
		AutoDisinfectable = 2,
		DropAllWorkable = 3,
		Dumpable = 4,
		ArtableStage = 5,
		ValveFlow = 6,
		Activatable = 7,
		Unsealable = 8,
		Capturable = 9,
		Repairable = 10,
		Tinkerable = 11,
		POITechUnlock = 12,
		FossilBitsComplete = 13,
		FossilDigSiteComplete = 14,
		SetLocker = 15,
		GravitasLocker = 16,
		CryoTank = 17,
		WarpReceiver = 18,
		BuildingInternalConstructor = 19,
		ClamHarvestable = 20,
		SandboxStage = 21,
		ArtifactAnalysisStation = 22,
		DesalinatorEmpty = 23,
		Carvable = 24,
		ArmTrapWorkable = 25,
		StorageTileSwitchItem = 26,
		MissionControl = 27,
		MissionControlCluster = 28,
		FossilBitsMarked = 29,
	}

	/// <summary>
	/// Protocol 30 unified authoritative completion packet for persistent <see cref="Workable"/> interactions
	/// (the entire family of workables whose completion mutates persistent flags, visuals, stages, status items,
	/// or chores on the host without being replicated by generic WorkableProgress/StopWork packets).
	/// </summary>
	public class WorkableCompleteSyncPacket : IPacket
	{
		public static bool IsApplying;

		public WorkableCompleteKind Kind;
		public int NetId;
		public int Cell;
		public bool Flag;
		public int IntVal;
		public float FloatVal;
		public string StrVal = string.Empty;

		private const int MaxStringLen = 256;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write((byte)Kind);
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(Flag);
			writer.Write(IntVal);
			writer.Write(FloatVal);
			string s = StrVal ?? string.Empty;
			if (s.Length > MaxStringLen)
				s = s.Substring(0, MaxStringLen);
			writer.Write(s);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			Kind = (WorkableCompleteKind)reader.ReadByte();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			Flag = reader.ReadBoolean();
			IntVal = reader.ReadInt32();
			FloatVal = reader.ReadSingle();
			StrVal = reader.ReadString() ?? string.Empty;
			if (StrVal.Length > MaxStringLen)
				StrVal = StrVal.Substring(0, MaxStringLen);
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (MultiplayerSession.IsHost || !ONI_Together.Misc.Utils.IsInGame())
				return;

			var go = ResolveTarget(NetId, Cell, Kind);
			if (go == null || go.IsNullOrDestroyed())
				return;

			bool prev = IsApplying;
			IsApplying = true;
			try
			{
				ApplyToTarget(go);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorkableCompleteSyncPacket] Failed applying {Kind} on {go.name} (NetId={NetId}, Cell={Cell}): {ex.Message}");
			}
			finally
			{
				IsApplying = prev;
			}
		}

		private static GameObject ResolveTarget(int netId, int cell, WorkableCompleteKind kind)
		{
			if (netId != 0 && NetworkIdentityRegistry.TryGetGameObject(netId, out var byId) && byId != null && !byId.IsNullOrDestroyed())
				return byId;

			if (!Grid.IsValidCell(cell))
				return null;

			for (int i = 0; i < BuildingConfigPacket.CellFallbackLayers.Length; i++)
			{
				var cand = Grid.Objects[cell, (int)BuildingConfigPacket.CellFallbackLayers[i]];
				if (cand != null && !cand.IsNullOrDestroyed() && MatchesKind(cand, kind))
					return cand;
			}

			for (int i = 0; i < BuildingConfigPacket.UtilityFallbackLayers.Length; i++)
			{
				var cand = Grid.Objects[cell, (int)BuildingConfigPacket.UtilityFallbackLayers[i]];
				if (cand != null && !cand.IsNullOrDestroyed() && MatchesKind(cand, kind))
					return cand;
			}

			var pickupGo = Grid.Objects[cell, (int)ObjectLayer.Pickupables];
			if (pickupGo != null && !pickupGo.IsNullOrDestroyed() && pickupGo.TryGetComponent<Pickupable>(out var head) && head != null)
			{
				var item = head.objectLayerListItem;
				int guard = 0;
				while (item != null && guard++ < 512)
				{
					var cand = item.gameObject;
					item = item.nextItem;
					if (cand != null && !cand.IsNullOrDestroyed() && MatchesKind(cand, kind))
						return cand;
				}
			}

			return null;
		}

		private static bool MatchesKind(GameObject go, WorkableCompleteKind kind)
		{
			switch (kind)
			{
				case WorkableCompleteKind.Disinfectable: return go.GetComponent<Disinfectable>() != null;
				case WorkableCompleteKind.AutoDisinfectable: return go.GetComponent<AutoDisinfectable>() != null;
				case WorkableCompleteKind.DropAllWorkable: return go.GetComponent<DropAllWorkable>() != null;
				case WorkableCompleteKind.Dumpable: return go.GetComponent<Dumpable>() != null;
				case WorkableCompleteKind.ArtableStage: return go.GetComponent<Artable>() != null;
				case WorkableCompleteKind.ValveFlow: return go.GetComponent<Valve>() != null;
				case WorkableCompleteKind.Activatable: return go.GetComponent<Activatable>() != null;
				case WorkableCompleteKind.Unsealable: return go.GetComponent<Unsealable>() != null;
				case WorkableCompleteKind.Capturable: return go.GetComponent<Capturable>() != null;
				case WorkableCompleteKind.Repairable: return go.GetComponent<Repairable>() != null;
				case WorkableCompleteKind.Tinkerable: return go.GetComponent<Tinkerable>() != null;
				case WorkableCompleteKind.POITechUnlock: return go.GetSMI<POITechItemUnlocks.Instance>() != null;
				case WorkableCompleteKind.FossilBitsMarked:
				case WorkableCompleteKind.FossilBitsComplete: return go.GetComponent<FossilBits>() != null;
				case WorkableCompleteKind.FossilDigSiteComplete:
					return go.GetSMI<MajorFossilDigSite.Instance>() != null || go.GetSMI<MinorFossilDigSite.Instance>() != null;
				case WorkableCompleteKind.SetLocker: return go.GetComponent<SetLocker>() != null;
				case WorkableCompleteKind.GravitasLocker: return go.GetSMI<GravitasLocker.Instance>() != null;
				case WorkableCompleteKind.CryoTank: return go.GetComponent<CryoTank>() != null;
				case WorkableCompleteKind.WarpReceiver: return go.GetComponent<WarpReceiver>() != null;
				case WorkableCompleteKind.BuildingInternalConstructor: return go.GetSMI<BuildingInternalConstructor.Instance>() != null;
				case WorkableCompleteKind.ClamHarvestable: return go.GetComponent<ClamHarvestable>() != null;
				case WorkableCompleteKind.SandboxStage: return go.GetComponent<SandboxWorkable>() != null;
				case WorkableCompleteKind.ArtifactAnalysisStation: return go.GetComponent<ArtifactAnalysisStationWorkable>() != null;
				case WorkableCompleteKind.DesalinatorEmpty: return go.GetComponent<DesalinatorWorkableEmpty>() != null;
				case WorkableCompleteKind.Carvable: return go.GetComponent<Carvable>() != null;
				case WorkableCompleteKind.ArmTrapWorkable: return go.GetComponent<ArmTrapWorkable>() != null;
				case WorkableCompleteKind.StorageTileSwitchItem: return go.GetComponent<StorageTileSwitchItemWorkable>() != null;
				case WorkableCompleteKind.MissionControl: return go.GetComponent<MissionControlWorkable>() != null;
				case WorkableCompleteKind.MissionControlCluster: return go.GetComponent<MissionControlClusterWorkable>() != null;
				default: return false;
			}
		}

		private static void SafeRemovePrioritizableRef(GameObject go, bool hadMatchingRef)
		{
			// Prioritizable.RemoveRef blindly decrements refCount without clamping at 0;
			// only decrement when this client actually held a matching pending chore/mark ref
			// and Prioritizable currently reports a positive refCount.
			if (!hadMatchingRef || go == null || go.IsNullOrDestroyed())
				return;
			if (go.TryGetComponent<Prioritizable>(out var prio) && prio != null && prio.IsPrioritizable())
				Prioritizable.RemoveRef(go);
		}

		private void ApplyToTarget(GameObject go)
		{
			switch (Kind)
			{
				case WorkableCompleteKind.Disinfectable:
					if (go.TryGetComponent<Disinfectable>(out var dis) && dis != null)
					{
						bool hadRef = dis.isMarkedForDisinfect || dis.chore != null;
						if (go.TryGetComponent<PrimaryElement>(out var pe) && pe != null && pe.DiseaseCount > 0)
							pe.ModifyDiseaseCount(-pe.DiseaseCount, "Disinfectable.OnCompleteWork");
						if (go.TryGetComponent<KSelectable>(out var sel) && sel != null)
							sel.RemoveStatusItem(Db.Get().MiscStatusItems.MarkedForDisinfection);
						dis.isMarkedForDisinfect = false;
						if (dis.chore != null)
						{
							dis.chore.Cancel("SyncedDisinfectComplete");
							dis.chore = null;
						}
						dis.ShowProgressBar(false);
						SafeRemovePrioritizableRef(go, hadRef);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.AutoDisinfectable:
					if (go.TryGetComponent<AutoDisinfectable>(out var autoDis) && autoDis != null)
					{
						if (go.TryGetComponent<PrimaryElement>(out var pe) && pe != null && pe.DiseaseCount > 0)
							pe.ModifyDiseaseCount(-pe.DiseaseCount, "AutoDisinfectable.OnCompleteWork");
						if (go.TryGetComponent<KSelectable>(out var sel) && sel != null)
							sel.RemoveStatusItem(Db.Get().MiscStatusItems.MarkedForDisinfection);
						if (autoDis.chore != null)
						{
							autoDis.chore.Cancel("SyncedAutoDisinfectComplete");
							autoDis.chore = null;
						}
						autoDis.ShowProgressBar(false);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.DropAllWorkable:
					if (go.TryGetComponent<DropAllWorkable>(out var dropAll) && dropAll != null)
					{
						if (dropAll.Chore != null)
						{
							dropAll.Chore.Cancel("SyncedDropAllComplete");
							dropAll.Chore = null;
						}
						dropAll.ShowProgressBar(false);
						dropAll.RefreshStatusItem();
						go.Trigger(-1957399615, null);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.Dumpable:
					if (go.TryGetComponent<Dumpable>(out var dumpable) && dumpable != null)
					{
						bool hadRef = dumpable.isMarkedForDumping || dumpable.chore != null;
						dumpable.isMarkedForDumping = false;
						if (dumpable.chore != null)
						{
							dumpable.chore.Cancel("SyncedDumpComplete");
							dumpable.chore = null;
						}
						dumpable.ShowProgressBar(false);
						SafeRemovePrioritizableRef(go, hadRef);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.ArtableStage:
					if (go.TryGetComponent<Artable>(out var artable) && artable != null && !string.IsNullOrEmpty(StrVal))
					{
						bool hadRef = string.Equals(artable.CurrentStage, "Default", StringComparison.Ordinal)
							|| !string.IsNullOrEmpty(artable.userChosenTargetStage)
							|| artable.chore != null;
						bool prevCfg = BuildingConfigPacket.IsApplyingPacket;
						BuildingConfigPacket.IsApplyingPacket = true;
						try
						{
							if (string.Equals(StrVal, "Default", StringComparison.Ordinal))
							{
								artable.SetDefault();
							}
							else if (Db.GetArtableStages().TryGet(StrVal) != null)
							{
								artable.SetStage(StrVal, skip_effect: Flag);
								artable.userChosenTargetStage = null;
								if (artable.chore != null)
								{
									artable.chore.Cancel("SyncedArtableComplete");
									artable.chore = null;
								}
								artable.ShowProgressBar(false);
								artable.shouldShowSkillPerkStatusItem = false;
								artable.UpdateStatusItem();
								SafeRemovePrioritizableRef(go, hadRef);
							}
						}
						finally
						{
							BuildingConfigPacket.IsApplyingPacket = prevCfg;
						}
					}
					break;

				case WorkableCompleteKind.ValveFlow:
					if (go.TryGetComponent<Valve>(out var valve) && valve != null)
					{
						valve.desiredFlow = FloatVal;
						if (valve.valveBase != null)
						{
							valve.valveBase.CurrentFlow = FloatVal;
							valve.valveBase.UpdateAnim();
						}
						if (valve.chore != null)
						{
							valve.chore.Cancel("SyncedValveFlow");
							valve.chore = null;
						}
						valve.ShowProgressBar(false);
					}
					break;

				case WorkableCompleteKind.Activatable:
					if (go.TryGetComponent<Activatable>(out var activatable) && activatable != null)
					{
						bool hadRef = Flag && (activatable.awaitingActivation || activatable.activateChore != null);
						activatable.activated = Flag;
						activatable.awaitingActivation = false;
						if (activatable.activateChore != null)
						{
							activatable.activateChore.Cancel("SyncedActivateComplete");
							activatable.activateChore = null;
						}
						activatable.ShowProgressBar(false);
						activatable.UpdateFlag();
						SafeRemovePrioritizableRef(go, hadRef);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.Unsealable:
					if (go.TryGetComponent<Unsealable>(out var unsealable) && unsealable != null)
					{
						unsealable.unsealed = Flag;
						unsealable.ShowProgressBar(false);
						if (Flag && go.TryGetComponent<Deconstructable>(out var dec) && dec != null)
							dec.allowDeconstruction = true;
						if (Flag)
							Game.Instance?.Trigger(1980521255, go);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.Capturable:
					if (go.TryGetComponent<Capturable>(out var capturable) && capturable != null)
					{
						capturable.MarkForCapture(false);
						capturable.ShowProgressBar(false);
						if (go.TryGetComponent<Baggable>(out var baggable) && baggable != null)
							baggable.SetWrangled();
					}
					break;

				case WorkableCompleteKind.Repairable:
					if (go.TryGetComponent<Repairable>(out var repairable) && repairable != null)
					{
						repairable.ShowProgressBar(false);
						if (go.TryGetComponent<Operational>(out var op) && op != null && op.Flags != null)
							op.Flags[Repairable.repairedFlag] = true;
						var smi = go.GetSMI<Repairable.SMInstance>();
						if (smi != null && smi.sm != null && !smi.IsInsideState(smi.sm.repaired))
							smi.GoTo(smi.sm.repaired);
					}
					break;

				case WorkableCompleteKind.Tinkerable:
					if (go.TryGetComponent<Tinkerable>(out var tinkerable) && tinkerable != null)
					{
						if (tinkerable.effects != null && !string.IsNullOrEmpty(StrVal))
						{
							var inst = tinkerable.effects.Add(StrVal, should_save: true);
							if (inst != null && FloatVal > 0f)
								inst.timeRemaining = FloatVal;
						}
						tinkerable.UpdateVisual();
						tinkerable.UpdateMaterialReservation(false);
						if (tinkerable.chore != null)
						{
							tinkerable.chore.Cancel("SyncedTinkerComplete");
							tinkerable.chore = null;
						}
						tinkerable.ShowProgressBar(false);
					}
					break;

				case WorkableCompleteKind.POITechUnlock:
					{
						var poiSmi = go.GetSMI<POITechItemUnlocks.Instance>();
						bool hadRef = poiSmi != null && poiSmi.sm != null && poiSmi.sm.pendingChore.Get(poiSmi);
						if (poiSmi != null)
						{
							poiSmi.UnlockTechItems();
							poiSmi.sm.pendingChore.Set(false, poiSmi);
						}
						go.Trigger(1980521255, null);
						SafeRemovePrioritizableRef(go, hadRef);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.FossilBitsMarked:
					if (go.TryGetComponent<FossilBits>(out var fbMark) && fbMark != null)
					{
						fbMark.MarkedForDig = Flag;
						fbMark.SetEntombStatusItemVisibility(false);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.FossilBitsComplete:
					Util.KDestroyGameObject(go);
					break;

				case WorkableCompleteKind.FossilDigSiteComplete:
					{
						if (go.TryGetComponent<FossilExcavationWorkable>(out var digWork) && digWork != null)
							digWork.ShowProgressBar(false);
						var major = go.GetSMI<MajorFossilDigSite.Instance>();
						if (major != null && major.sm != null)
						{
							major.sm.IsRevealed.Set(true, major);
							if (Flag) major.sm.IsQuestCompleted.Set(true, major);
						}
						var minor = go.GetSMI<MinorFossilDigSite.Instance>();
						if (minor != null && minor.sm != null)
							minor.sm.IsRevealed.Set(true, minor);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.SetLocker:
					if (go.TryGetComponent<SetLocker>(out var locker) && locker != null)
					{
						bool hadRef = Flag && (locker.pendingRummage || locker.chore != null);
						locker.used = Flag;
						locker.pendingRummage = false;
						if (locker.chore != null)
						{
							locker.chore.Cancel("SyncedSetLockerComplete");
							locker.chore = null;
						}
						if (locker.smi != null && locker.smi.sm != null)
							locker.smi.GoTo(locker.skipAnim ? locker.smi.sm.off : locker.smi.sm.open);
						SafeRemovePrioritizableRef(go, hadRef);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.GravitasLocker:
					{
						var glSmi = go.GetSMI<GravitasLocker.Instance>();
						if (glSmi != null && glSmi.sm != null)
							glSmi.sm.IsOpen.Set(Flag, glSmi);
					}
					break;

				case WorkableCompleteKind.CryoTank:
					if (go.TryGetComponent<CryoTank>(out var cryo) && cryo != null)
					{
						if (cryo.chore != null)
						{
							cryo.chore.Cancel("SyncedCryoTankComplete");
							cryo.chore = null;
						}
						if (cryo.smi != null && cryo.smi.sm != null)
							cryo.smi.GoTo(cryo.smi.sm.off);
						Game.Instance?.userMenu?.Refresh(go);
					}
					break;

				case WorkableCompleteKind.WarpReceiver:
					if (go.TryGetComponent<WarpReceiver>(out var warp) && warp != null)
					{
						warp.Used = Flag;
						if (warp.chore != null)
						{
							warp.chore.Cancel("SyncedWarpReceiverComplete");
							warp.chore = null;
						}
						warp.ShowProgressBar(false);
						if (warp.warpReceiverSMI != null && warp.warpReceiverSMI.sm != null)
							warp.warpReceiverSMI.GoTo(warp.warpReceiverSMI.sm.idle);
					}
					break;

				case WorkableCompleteKind.BuildingInternalConstructor:
					{
						if (go.TryGetComponent<BuildingInternalConstructorWorkable>(out var bicW) && bicW != null)
							bicW.ShowProgressBar(false);
						var bicSmi = go.GetSMI<BuildingInternalConstructor.Instance>();
						if (bicSmi != null && bicSmi.sm != null)
						{
							bicSmi.sm.constructionRequested.Set(false, bicSmi);
							bicSmi.constructionElapsed = 0f;
							bicSmi.GoTo(bicSmi.sm.inoperational);
						}
					}
					break;

				case WorkableCompleteKind.ClamHarvestable:
					if (go.TryGetComponent<ClamHarvestable>(out var clam) && clam != null)
					{
						clam.hasBeenOpened = Flag;
						if (clam.chore != null)
						{
							clam.chore.Cancel("SyncedClamComplete");
							clam.chore = null;
						}
						clam.ShowProgressBar(false);
						clam.UpdateHarvestReadyAnimations(false);
						clam.SetupWorkable();
					}
					break;

				case WorkableCompleteKind.SandboxStage:
					if (go.TryGetComponent<SandboxWorkable>(out var sandbox) && sandbox != null && !string.IsNullOrEmpty(StrVal))
					{
						bool hadRef = !string.Equals(sandbox.CurrentStageId, StrVal, StringComparison.Ordinal);
						sandbox.SetStage(StrVal);
						sandbox.ShowProgressBar(false);
						SafeRemovePrioritizableRef(go, hadRef);
					}
					break;

				case WorkableCompleteKind.ArtifactAnalysisStation:
					if (go.TryGetComponent<ArtifactAnalysisStationWorkable>(out var aasW) && aasW != null)
					{
						aasW.ShowProgressBar(false);
						var smi = go.GetSMI<ArtifactAnalysisStation.StatesInstance>();
						if (smi != null && smi.sm != null)
							smi.GoTo(smi.sm.inoperational);
					}
					break;

				case WorkableCompleteKind.DesalinatorEmpty:
					if (go.TryGetComponent<DesalinatorWorkableEmpty>(out var desW) && desW != null)
					{
						desW.timesCleaned = IntVal;
						desW.ShowProgressBar(false);
						if (go.TryGetComponent<Desalinator>(out var des) && des != null && des.smi != null && des.smi.sm != null)
							des.smi.GoTo(des.smi.sm.off);
					}
					break;

				case WorkableCompleteKind.Carvable:
					if (go.TryGetComponent<Carvable>(out var carvable) && carvable != null)
					{
						carvable.isMarkedForCarve = false;
						if (carvable.chore != null)
						{
							carvable.chore.Cancel("SyncedCarveComplete");
							carvable.chore = null;
						}
						if (go.TryGetComponent<KSelectable>(out var sel) && sel != null)
						{
							sel.RemoveStatusItem(carvable.pendingStatusItem);
							sel.RemoveStatusItem(carvable.workerStatusItem);
						}
						Game.Instance?.userMenu?.Refresh(go);
						Util.KDestroyGameObject(go);
					}
					break;

				case WorkableCompleteKind.ArmTrapWorkable:
					if (go.TryGetComponent<ArmTrapWorkable>(out var trap) && trap != null)
					{
						trap.WorkInPstAnimation = Flag;
						trap.ShowProgressBar(false);
					}
					break;

				case WorkableCompleteKind.StorageTileSwitchItem:
					if (go.TryGetComponent<StorageTileSwitchItemWorkable>(out var stw) && stw != null)
					{
						stw.LastCellWorkerUsed = IntVal;
						stw.ShowProgressBar(false);
					}
					break;

				case WorkableCompleteKind.MissionControl:
					if (go.TryGetComponent<MissionControlWorkable>(out var mc) && mc != null)
					{
						mc.ShowProgressBar(false);
						var smi = go.GetSMI<MissionControl.Instance>();
						if (smi != null && SpacecraftManager.instance != null)
						{
							Spacecraft craft = null;
							var list = SpacecraftManager.instance.GetSpacecraft();
							if (list != null)
							{
								for (int i = 0; i < list.Count; i++)
								{
									if (list[i] != null && list[i].id == IntVal)
									{
										craft = list[i];
										break;
									}
								}
							}
							if (craft != null)
								smi.ApplyEffect(craft);
						}
					}
					break;

				case WorkableCompleteKind.MissionControlCluster:
					if (go.TryGetComponent<MissionControlClusterWorkable>(out var mcc) && mcc != null)
					{
						mcc.ShowProgressBar(false);
						var smi = go.GetSMI<MissionControlCluster.Instance>();
						if (smi != null && IntVal != 0 && NetworkIdentityRegistry.TryGetComponent<Clustercraft>(IntVal, out var craft) && craft != null)
							smi.ApplyEffect(craft);
					}
					break;
			}
		}

		internal static void Broadcast(GameObject go, WorkableCompleteKind kind, bool flag = false, int intVal = 0, float floatVal = 0f, string strVal = null)
		{
			if (!MultiplayerSession.IsHostInSession || IsApplying || go == null || go.IsNullOrDestroyed())
				return;

			var identity = go.GetExistingNetIdentity() ?? go.AddOrGet<NetworkIdentity>();
			if (identity != null && identity.NetId == 0)
				identity.RegisterIdentity();

			PacketSender.SendToAllClients(new WorkableCompleteSyncPacket
			{
				Kind = kind,
				NetId = identity != null ? identity.NetId : 0,
				Cell = Grid.PosToCell(go),
				Flag = flag,
				IntVal = intVal,
				FloatVal = floatVal,
				StrVal = strVal ?? string.Empty
			}, PacketSendMode.Reliable);
		}
	}
}
