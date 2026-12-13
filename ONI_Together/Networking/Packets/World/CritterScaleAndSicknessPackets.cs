using HarmonyLib;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.SharedUniverse;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	public enum CritterScaleKind : byte
	{
		ScaleGrowthMonitor = 0,
		WellFedShearable = 1,
		MilkProductionMonitor = 2,
	}

	public enum SicknessSyncAction : byte
	{
		Infect = 0,
		Cure = 1,
		Snapshot = 2,
	}

	public enum MinionResumeSyncOp : byte
	{
		UnmasterSkill = 0,
		ResetSkillLevels = 1,
		GrantSkill = 2,
		UngrantSkill = 3,
		ApplyTargetHat = 4,
	}

	/// <summary>
	/// Host -> Client sync of critter scale/fur/antler growth level and visual symbol visibility
	/// for both ScaleGrowthMonitor and WellFedShearable.
	/// </summary>
	public class CritterScaleSyncPacket : IPacket
	{
		public int NetId;
		public byte Kind;
		public int Level;
		public float Value;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Kind);
			writer.Write(Level);
			writer.Write(Value);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Kind = reader.ReadByte();
			Level = reader.ReadInt32();
			Value = reader.ReadSingle();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient || NetId == 0)
				return;

			if (!NetworkIdentityRegistry.TryGetGameObject(NetId, out var go) || go == null)
				return;

			try
			{
				var kind = (CritterScaleKind)Kind;
				if (kind == CritterScaleKind.ScaleGrowthMonitor)
				{
					var smi = go.GetSMI<ScaleGrowthMonitor.Instance>();
					if (smi == null || smi.def == null)
						return;

					if (smi.scaleGrowth != null)
						smi.scaleGrowth.value = Mathf.Max(0f, Value);

					int clampedLevel = Mathf.Clamp(Level, 0, Math.Max(0, smi.def.levelCount));
					var kbac = go.GetComponent<KBatchedAnimController>();
					if (kbac != null && smi.def.symbolNames != null)
					{
						for (int i = 0; i < smi.def.symbolNames.Length; i++)
							kbac.SetSymbolVisiblity((KAnimHashedString)smi.def.symbolNames[i], i <= clampedLevel - 1);
					}
					smi.currentScaleLevel = clampedLevel;
				}
				else if (kind == CritterScaleKind.WellFedShearable)
				{
					var smi = go.GetSMI<WellFedShearable.Instance>();
					if (smi == null || smi.def == null)
						return;

					if (smi.scaleGrowth != null)
						smi.scaleGrowth.value = Mathf.Max(0f, Value);

					int clampedLevel = Mathf.Clamp(Level, 0, Math.Max(0, smi.def.levelCount));
					if (smi.animController != null && smi.def.scaleGrowthSymbols != null)
					{
						for (int i = 0; i < smi.def.scaleGrowthSymbols.Length; i++)
							smi.animController.SetSymbolVisiblity(smi.def.scaleGrowthSymbols[i], i <= clampedLevel - 1);
					}
					smi.currentScaleLevel = clampedLevel;
				}
				else if (kind == CritterScaleKind.MilkProductionMonitor)
				{
					var smi = go.GetSMI<MilkProductionMonitor.Instance>();
					if (smi == null || smi.milkAmountInstance == null)
						return;

					float clamped = Mathf.Clamp(Value, smi.milkAmountInstance.GetMin(), smi.milkAmountInstance.GetMax());
					smi.milkAmountInstance.SetValue(clamped);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[CritterScaleSyncPacket] Apply failed for NetId={NetId}: {ex.Message}");
			}
		}
	}

	/// <summary>
	/// Host -> Client sync of Klei.AI.Sicknesses infection, cure, and join snapshot progress.
	/// </summary>
	public class SicknessSyncPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int NetId;
		public string SicknessId = string.Empty;
		public string SourceInfo = string.Empty;
		public byte Action;
		public float PercentCured;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(SicknessId ?? string.Empty);
			writer.Write(SourceInfo ?? string.Empty);
			writer.Write(Action);
			writer.Write(PercentCured);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			SicknessId = reader.ReadString() ?? string.Empty;
			SourceInfo = reader.ReadString() ?? string.Empty;
			Action = reader.ReadByte();
			PercentCured = reader.ReadSingle();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient || NetId == 0 || string.IsNullOrEmpty(SicknessId))
				return;

			if (!NetworkIdentityRegistry.TryGetGameObject(NetId, out var go) || go == null)
				return;

			var modifiers = go.GetComponent<Modifiers>();
			var sicknesses = modifiers != null ? modifiers.sicknesses : null;
			if (sicknesses == null)
				return;

			var dbSickness = Db.Get()?.Sicknesses?.TryGet(SicknessId);
			if (dbSickness == null)
				return;

			IsApplying = true;
			try
			{
				var action = (SicknessSyncAction)Action;
				if (action == SicknessSyncAction.Cure)
				{
					if (sicknesses.Has(dbSickness))
						sicknesses.Cure(SicknessId);
				}
				else
				{
					if (!sicknesses.Has(dbSickness))
						sicknesses.Infect(new SicknessExposureInfo(SicknessId, SourceInfo ?? string.Empty));

					var inst = sicknesses.Get(SicknessId);
					if (inst != null && PercentCured >= 0f && PercentCured <= 1f)
						inst.SetPercentCured(PercentCured);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[SicknessSyncPacket] Apply failed for NetId={NetId} Sickness={SicknessId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}
		}
	}

	/// <summary>
	/// Syncs MinionResume operations missed by SkillMasteryPacket:
	/// UnmasterSkill, ResetSkillLevels, GrantSkill, UngrantSkill, and ApplyTargetHat.
	/// </summary>
	public class MinionResumeSyncPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int NetId;
		public byte Op;
		public string SkillId = string.Empty;
		public string CurrentHat = string.Empty;
		public string TargetHat = string.Empty;
		public bool ReturnSkillPoints;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Op);
			writer.Write(SkillId ?? string.Empty);
			writer.Write(CurrentHat ?? string.Empty);
			writer.Write(TargetHat ?? string.Empty);
			writer.Write(ReturnSkillPoints);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Op = reader.ReadByte();
			SkillId = reader.ReadString() ?? string.Empty;
			CurrentHat = reader.ReadString() ?? string.Empty;
			TargetHat = reader.ReadString() ?? string.Empty;
			ReturnSkillPoints = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (NetId == 0)
				return;

			if (!NetworkIdentityRegistry.TryGetComponent<MinionResume>(NetId, out var resume) || resume == null)
				return;

			var op = (MinionResumeSyncOp)Op;

			// Host-authoritative operations (GrantSkill, UngrantSkill, ResetSkillLevels, ApplyTargetHat) are only accepted from host.
			if (MultiplayerSession.IsHost && op != MinionResumeSyncOp.UnmasterSkill)
				return;

			IsApplying = true;
			try
			{
				switch (op)
				{
					case MinionResumeSyncOp.UnmasterSkill:
						if (!string.IsNullOrEmpty(SkillId) && resume.HasMasteredSkill(SkillId))
							resume.UnmasterSkill(SkillId);
						break;

					case MinionResumeSyncOp.ResetSkillLevels:
						resume.ResetSkillLevels(ReturnSkillPoints);
						break;

					case MinionResumeSyncOp.GrantSkill:
						if (!string.IsNullOrEmpty(SkillId) && Db.Get()?.Skills?.TryGet(SkillId) != null && !resume.HasBeenGrantedSkill(SkillId))
							resume.GrantSkill(SkillId);
						break;

					case MinionResumeSyncOp.UngrantSkill:
						if (!string.IsNullOrEmpty(SkillId) && resume.HasBeenGrantedSkill(SkillId))
							resume.UngrantSkill(SkillId);
						break;

					case MinionResumeSyncOp.ApplyTargetHat:
						resume.SetHats(CurrentHat ?? string.Empty, TargetHat ?? string.Empty);
						resume.ApplyTargetHat();
						break;
				}

				if (TableOwnerUi.IsMinionVisible(resume.gameObject))
				{
					var skillScreen = ManagementMenu.Instance?.skillsScreen;
					if (skillScreen != null && skillScreen.gameObject.activeInHierarchy)
						skillScreen.RefreshAll();
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[MinionResumeSyncPacket] Apply op={op} failed for NetId={NetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}

			if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
				PacketSender.SendToAllClients(this);
		}
	}

	/// <summary>
	/// Host -> Client sync of ClusterTelescope active starmap TelescopeTarget markers
	/// (both tile-reveal and meteor-identification workables).
	/// </summary>
	public class TelescopeTargetPacket : IPacket
	{
		public int TelescopeNetId;
		public int TelescopeCell;
		public bool Active;
		public int TargetQ;
		public int TargetR;
		public int MeteorShowerNetId;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(TelescopeNetId);
			writer.Write(TelescopeCell);
			writer.Write(Active);
			writer.Write(TargetQ);
			writer.Write(TargetR);
			writer.Write(MeteorShowerNetId);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			TelescopeNetId = reader.ReadInt32();
			TelescopeCell = reader.ReadInt32();
			Active = reader.ReadBoolean();
			TargetQ = reader.ReadInt32();
			TargetR = reader.ReadInt32();
			MeteorShowerNetId = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			int key = TelescopeNetId != 0 ? TelescopeNetId : TelescopeCell;
			if (key == 0)
				return;

			CritterScaleAndSicknessSyncManager.ApplyClientTelescopeMarker(
				key,
				Active,
				new AxialI(TargetQ, TargetR),
				MeteorShowerNetId);
		}
	}

	/// <summary>
	/// Lifecycle hooks & client marker registry for Scales, Sicknesses, MinionResume, and ClusterTelescope.
	/// </summary>
	public static class CritterScaleAndSicknessSyncManager
	{
		private static readonly Dictionary<int, GameObject> _clientTelescopeMarkers = new Dictionary<int, GameObject>();

		private static readonly FieldInfo RevealMarkerField =
			AccessTools.Field(typeof(ClusterTelescope.ClusterTelescopeWorkable), "telescopeTargetMarker");
		private static readonly FieldInfo RevealTargetField =
			AccessTools.Field(typeof(ClusterTelescope.ClusterTelescopeWorkable), "currentTarget");
		private static readonly FieldInfo MeteorMarkerField =
			AccessTools.Field(typeof(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable), "telescopeTargetMarker");
		private static readonly FieldInfo MeteorTargetField =
			AccessTools.Field(typeof(ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable), "currentTarget");

		public static void ResetOnLevelLoad()
		{
			foreach (var kv in _clientTelescopeMarkers)
			{
				if (kv.Value != null && !kv.Value.IsNullOrDestroyed())
					Util.KDestroyGameObject(kv.Value);
			}
			_clientTelescopeMarkers.Clear();
		}

		internal static void ApplyClientTelescopeMarker(int key, bool active, AxialI targetHex, int meteorShowerNetId)
		{
			if (!active)
			{
				if (_clientTelescopeMarkers.TryGetValue(key, out var existing))
				{
					_clientTelescopeMarkers.Remove(key);
					if (existing != null && !existing.IsNullOrDestroyed())
						Util.KDestroyGameObject(existing);
				}
				return;
			}

			GameObject marker = null;
			if (_clientTelescopeMarkers.TryGetValue(key, out var cached) && cached != null && !cached.IsNullOrDestroyed())
				marker = cached;

			if (marker == null)
			{
				var prefab = Assets.GetPrefab(new Tag("TelescopeTarget"));
				if (prefab == null)
					return;
				marker = GameUtil.KInstantiate(prefab, Grid.SceneLayer.NoLayer);
				marker.SetActive(true);
				_clientTelescopeMarkers[key] = marker;
			}

			var tt = marker.GetComponent<TelescopeTarget>();
			if (tt != null)
			{
				tt.Init(targetHex);
				ClusterMapMeteorShower.Instance showerSmi = null;
				if (meteorShowerNetId != 0 && NetworkIdentityRegistry.TryGetGameObject(meteorShowerNetId, out var showerGo) && showerGo != null)
					showerSmi = showerGo.GetSMI<ClusterMapMeteorShower.Instance>();
				tt.SetTargetMeteorShower(showerSmi);
			}
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;

			try
			{
				// 1. Sicknesses & MinionResume hats/grants on live minions
				if (global::Components.LiveMinionIdentities != null)
				{
					foreach (var minion in global::Components.LiveMinionIdentities.Items)
					{
						if (minion == null || minion.gameObject == null)
							continue;
						var nid = minion.gameObject.GetComponent<NetworkIdentity>();
						if (nid == null || nid.NetId == 0)
							continue;

						var modifiers = minion.gameObject.GetComponent<Modifiers>();
						if (modifiers != null && modifiers.sicknesses != null && modifiers.sicknesses.ModifierList != null)
						{
							for (int i = 0; i < modifiers.sicknesses.ModifierList.Count; i++)
							{
								var sInst = modifiers.sicknesses.ModifierList[i];
								if (sInst == null || sInst.modifier == null)
									continue;
								PacketSender.SendToPlayer(clientId, new SicknessSyncPacket
								{
									NetId = nid.NetId,
									SicknessId = sInst.modifier.Id,
									SourceInfo = sInst.ExposureInfo.sourceInfo ?? string.Empty,
									Action = (byte)SicknessSyncAction.Snapshot,
									PercentCured = sInst.GetPercentCured(),
								});
							}
						}

						var resume = minion.gameObject.GetComponent<MinionResume>();
						if (resume != null)
						{
							if (resume.GrantedSkillIDs != null)
							{
								for (int i = 0; i < resume.GrantedSkillIDs.Count; i++)
								{
									string sid = resume.GrantedSkillIDs[i];
									if (!string.IsNullOrEmpty(sid))
									{
										PacketSender.SendToPlayer(clientId, new MinionResumeSyncPacket
										{
											NetId = nid.NetId,
											Op = (byte)MinionResumeSyncOp.GrantSkill,
											SkillId = sid,
										});
									}
								}
							}
							if (!string.IsNullOrEmpty(resume.CurrentHat) || !string.IsNullOrEmpty(resume.TargetHat))
							{
								PacketSender.SendToPlayer(clientId, new MinionResumeSyncPacket
								{
									NetId = nid.NetId,
									Op = (byte)MinionResumeSyncOp.ApplyTargetHat,
									CurrentHat = resume.CurrentHat ?? string.Empty,
									TargetHat = resume.TargetHat ?? string.Empty,
								});
							}
						}
					}
				}

				// 2. Critter scales & active ClusterTelescope markers
				foreach (var nid in NetworkIdentityRegistry.AllIdentities)
				{
					if (nid == null || nid.NetId == 0 || nid.gameObject == null)
						continue;

					var scaleSmi = nid.gameObject.GetSMI<ScaleGrowthMonitor.Instance>();
					if (scaleSmi != null)
					{
						PacketSender.SendToPlayer(clientId, new CritterScaleSyncPacket
						{
							NetId = nid.NetId,
							Kind = (byte)CritterScaleKind.ScaleGrowthMonitor,
							Level = scaleSmi.currentScaleLevel,
							Value = scaleSmi.scaleGrowth != null ? scaleSmi.scaleGrowth.value : 0f,
						});
					}

					var shearSmi = nid.gameObject.GetSMI<WellFedShearable.Instance>();
					if (shearSmi != null)
					{
						PacketSender.SendToPlayer(clientId, new CritterScaleSyncPacket
						{
							NetId = nid.NetId,
							Kind = (byte)CritterScaleKind.WellFedShearable,
							Level = shearSmi.currentScaleLevel,
							Value = shearSmi.scaleGrowth != null ? shearSmi.scaleGrowth.value : 0f,
						});
					}

					var milkSmi = nid.gameObject.GetSMI<MilkProductionMonitor.Instance>();
					if (milkSmi != null && milkSmi.milkAmountInstance != null)
					{
						PacketSender.SendToPlayer(clientId, new CritterScaleSyncPacket
						{
							NetId = nid.NetId,
							Kind = (byte)CritterScaleKind.MilkProductionMonitor,
							Level = milkSmi.IsFull ? 1 : 0,
							Value = milkSmi.milkAmountInstance.value,
						});
					}

					var revealWorkable = nid.gameObject.GetComponent<ClusterTelescope.ClusterTelescopeWorkable>();
					if (revealWorkable != null && RevealMarkerField?.GetValue(revealWorkable) is GameObject rm && rm != null && !rm.IsNullOrDestroyed())
					{
						AxialI hex = RevealTargetField != null ? (AxialI)RevealTargetField.GetValue(revealWorkable) : AxialI.ZERO;
						PacketSender.SendToPlayer(clientId, new TelescopeTargetPacket
						{
							TelescopeNetId = nid.NetId,
							TelescopeCell = Grid.PosToCell(nid.gameObject),
							Active = true,
							TargetQ = hex.Q,
							TargetR = hex.R,
							MeteorShowerNetId = 0,
						});
					}

					var meteorWorkable = nid.gameObject.GetComponent<ClusterTelescope.ClusterTelescopeIdentifyMeteorWorkable>();
					if (meteorWorkable != null && MeteorMarkerField?.GetValue(meteorWorkable) is GameObject mm && mm != null && !mm.IsNullOrDestroyed())
					{
						var targetShower = MeteorTargetField?.GetValue(meteorWorkable) as ClusterMapMeteorShower.Instance;
						AxialI hex = targetShower != null ? targetShower.ClusterGridPosition() : AxialI.ZERO;
						int showerNetId = 0;
						if (targetShower != null && targetShower.gameObject != null)
						{
							var snid = targetShower.gameObject.GetComponent<NetworkIdentity>();
							if (snid != null)
								showerNetId = snid.NetId;
						}
						PacketSender.SendToPlayer(clientId, new TelescopeTargetPacket
						{
							TelescopeNetId = nid.NetId,
							TelescopeCell = Grid.PosToCell(nid.gameObject),
							Active = true,
							TargetQ = hex.Q,
							TargetR = hex.R,
							MeteorShowerNetId = showerNetId,
						});
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[CritterScaleAndSicknessSyncManager] SendJoinSnapshot({clientId}) error: {ex.Message}");
			}
		}
	}
}
