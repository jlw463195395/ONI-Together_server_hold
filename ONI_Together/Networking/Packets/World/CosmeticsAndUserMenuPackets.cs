using Database;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	// =========================================================================
	// 1. LoreBearer (Inspect / Databank drop)
	// =========================================================================

	public class LoreReadPacket : IPacket
	{
		public int NetId;
		public int Cell;
		public bool MarkBeenClickedOnly;

		private static readonly FieldInfo BeenClickedField = AccessTools.Field(typeof(LoreBearer), "BeenClicked");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(MarkBeenClickedOnly);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			MarkBeenClickedOnly = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			var lore = ResolveLoreBearer(NetId, Cell);
			if (lore == null)
				return;

			bool alreadyClicked = BeenClickedField != null && (bool)BeenClickedField.GetValue(lore);

			if (MultiplayerSession.IsHostInSession)
			{
				if (MarkBeenClickedOnly || alreadyClicked)
					return;

				BeenClickedField?.SetValue(lore, true);

				// Spawn OrbitalResearchDatabank authoritatively on host without popping up a blocking dialog on host UI.
				// ScenarioSpawnPrefabPatch automatically broadcasts the spawned databank with NetId to all clients.
				if (DlcManager.IsExpansion1Active())
				{
					int dropCell = Grid.PosToCell(lore.gameObject);
					if (Grid.IsValidCell(dropCell))
					{
						var go = Scenario.SpawnPrefab(dropCell, 0, 1, "OrbitalResearchDatabank", Grid.SceneLayer.Ore);
						if (go != null)
							go.SetActive(true);
					}
				}

				if (MultiplayerSession.SessionHasPlayers)
				{
					PacketSender.SendToAllClients(new LoreReadPacket
					{
						NetId = NetId,
						Cell = Cell,
						MarkBeenClickedOnly = true,
					});
				}
			}
			else if (MultiplayerSession.IsClient && MarkBeenClickedOnly)
			{
				BeenClickedField?.SetValue(lore, true);
			}
		}

		private static LoreBearer ResolveLoreBearer(int netId, int cell)
		{
			if (netId != 0 && NetworkIdentityRegistry.TryGetComponent<LoreBearer>(netId, out var byNetId) && byNetId != null)
				return byNetId;

			if (Grid.IsValidCell(cell))
			{
				var layers = CosmeticsAndUserMenuSyncManager.BuildingLookupLayers;
				for (int i = 0; i < layers.Length; i++)
				{
					var go = Grid.Objects[cell, (int)layers[i]];
					if (go != null && go.TryGetComponent<LoreBearer>(out var comp))
						return comp;
				}
			}
			return null;
		}
	}

	// =========================================================================
	// 2. PixelPack (8 Color32s: 4 active + 4 standby)
	// =========================================================================

	public class PixelPackColorsPacket : IPacket
	{
		public const int ExpectedByteLength = 32; // 8 Color32s * 4 bytes
		public static bool IsApplying { get; private set; }

		public int NetId;
		public int Cell;
		public byte[] RgbaBytes = new byte[ExpectedByteLength];

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			if (RgbaBytes == null || RgbaBytes.Length != ExpectedByteLength)
			{
				for (int i = 0; i < ExpectedByteLength; i++)
					writer.Write((byte)0);
			}
			else
			{
				writer.Write(RgbaBytes, 0, ExpectedByteLength);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			RgbaBytes = reader.ReadBytes(ExpectedByteLength);
			if (RgbaBytes == null || RgbaBytes.Length != ExpectedByteLength)
				RgbaBytes = new byte[ExpectedByteLength];
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			var pack = CosmeticsAndUserMenuSyncManager.ResolveComponent<PixelPack>(NetId, Cell);
			if (pack == null || RgbaBytes == null || RgbaBytes.Length != ExpectedByteLength)
				return;

			IsApplying = true;
			try
			{
				if (pack.colorSettings == null)
					pack.colorSettings = new List<PixelPack.ColorPair>(4);
				while (pack.colorSettings.Count < 4)
					pack.colorSettings.Add(default);

				for (int i = 0; i < 4; i++)
				{
					int a = i * 8;
					int s = a + 4;
					var active = new Color32(RgbaBytes[a], RgbaBytes[a + 1], RgbaBytes[a + 2], RgbaBytes[a + 3]);
					var standby = new Color32(RgbaBytes[s], RgbaBytes[s + 1], RgbaBytes[s + 2], RgbaBytes[s + 3]);
					pack.colorSettings[i] = new PixelPack.ColorPair
					{
						activeColor = active,
						standbyColor = standby,
					};
				}

				CosmeticsAndUserMenuSyncManager.RecordPixelPackColors(pack, RgbaBytes);
				pack.UpdateColors();
			}
			finally
			{
				IsApplying = false;
			}

			if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
				PacketSender.SendToAllClients(this);
		}
	}

	// =========================================================================
	// 3. MonumentPart (SetState + Orientation)
	// =========================================================================

	public enum MonumentConfigOp : byte
	{
		SetState = 0,
		SetOrientation = 1,
	}

	public class MonumentConfigPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int NetId;
		public int Cell;
		public byte Op;
		public string State = string.Empty;
		public int Orientation;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(Op);
			writer.Write(State ?? string.Empty);
			writer.Write(Orientation);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			Op = reader.ReadByte();
			State = reader.ReadString() ?? string.Empty;
			Orientation = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			var part = CosmeticsAndUserMenuSyncManager.ResolveComponent<MonumentPart>(NetId, Cell);
			if (part == null)
				return;

			IsApplying = true;
			try
			{
				if ((MonumentConfigOp)Op == MonumentConfigOp.SetState)
				{
					if (!string.IsNullOrEmpty(State))
						part.SetState(State);
				}
				else
				{
					var rot = part.GetComponent<Rotatable>();
					if (rot != null && Enum.IsDefined(typeof(Orientation), Orientation))
						rot.SetOrientation((Orientation)Orientation);
				}
			}
			finally
			{
				IsApplying = false;
			}

			if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
				PacketSender.SendToAllClients(this);
		}
	}

	// =========================================================================
	// 4. PajamaDispenser (OnOrderDispense / OnCancelDispense)
	// =========================================================================

	public class PajamaDispenserPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int NetId;
		public int Cell;
		public bool OrderDispense;

		private static readonly FieldInfo HasDispenseChoreField =
			AccessTools.Field(typeof(PajamaDispenser), "hasDispenseChore");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(OrderDispense);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			OrderDispense = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			var dispenser = CosmeticsAndUserMenuSyncManager.ResolveComponent<PajamaDispenser>(NetId, Cell);
			if (dispenser == null)
				return;

			IsApplying = true;
			try
			{
				if (MultiplayerSession.IsHostInSession)
				{
					if (OrderDispense)
						dispenser.OnOrderDispense();
					else
						dispenser.OnCancelDispense();

					if (MultiplayerSession.SessionHasPlayers)
					{
						PacketSender.SendToAllClients(new PajamaDispenserPacket
						{
							NetId = NetId,
							Cell = Cell,
							OrderDispense = dispenser.HasOpenChore(),
						});
					}
				}
				else if (MultiplayerSession.IsClient)
				{
					// Update client UI state without creating a local WorkChore.
					HasDispenseChoreField?.SetValue(dispenser, OrderDispense);
				}
			}
			finally
			{
				IsApplying = false;
			}
		}
	}

	// =========================================================================
	// 5. CopyCosmeticsTool / BuildingFacade / ExteriorWall / WearableAccessorizer
	// =========================================================================

	public class BuildingFacadePacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int NetId;
		public int Cell;
		public int ObjectLayerInt;
		public string FacadeId = string.Empty;
		public int Orientation = -1;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(ObjectLayerInt);
			writer.Write(FacadeId ?? string.Empty);
			writer.Write(Orientation);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			ObjectLayerInt = reader.ReadInt32();
			FacadeId = reader.ReadString() ?? string.Empty;
			Orientation = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			GameObject go = null;
			if (NetId != 0)
				NetworkIdentityRegistry.TryGetGameObject(NetId, out go);
			if (go == null && Grid.IsValidCell(Cell))
			{
				if (ObjectLayerInt >= 0 && ObjectLayerInt < (int)ObjectLayer.NumLayers)
					go = Grid.Objects[Cell, ObjectLayerInt];
				if (go == null)
				{
					var layers = CosmeticsAndUserMenuSyncManager.BuildingLookupLayers;
					for (int i = 0; i < layers.Length; i++)
					{
						var candidate = Grid.Objects[Cell, (int)layers[i]];
						if (candidate != null && candidate.GetComponent<BuildingFacade>() != null)
						{
							go = candidate;
							break;
						}
					}
				}
			}

			if (go == null)
				return;

			IsApplying = true;
			try
			{
				if (Orientation >= 0 && Enum.IsDefined(typeof(Orientation), Orientation)
					&& go.TryGetComponent<Rotatable>(out var rot) && rot != null)
				{
					rot.SetOrientation((Orientation)Orientation);
				}

				if (go.TryGetComponent<BuildingFacade>(out var facadeComp) && facadeComp != null)
				{
					if (string.IsNullOrEmpty(FacadeId) || FacadeId == "DEFAULT_FACADE")
					{
						facadeComp.ApplyDefaultFacade(shouldTryAnimate: true);
					}
					else
					{
						var res = Db.GetBuildingFacades()?.TryGet(FacadeId);
						if (res != null)
							facadeComp.ApplyBuildingFacade(res, shouldTryAnimate: true);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BuildingFacadePacket] Apply failed for NetId={NetId} Facade={FacadeId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}

			if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
				PacketSender.SendToAllClients(this);
		}
	}

	public class MinionOutfitPacket : IPacket
	{
		public const int MaxClothingItems = 64;
		public static bool IsApplying { get; private set; }

		public int MinionNetId;
		public byte OutfitType;
		public string[] ClothingItemIds;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(MinionNetId);
			writer.Write(OutfitType);
			int count = ClothingItemIds != null ? Math.Min(ClothingItemIds.Length, MaxClothingItems) : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
				writer.Write(ClothingItemIds[i] ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			MinionNetId = reader.ReadInt32();
			OutfitType = reader.ReadByte();
			int count = reader.ReadInt32();
			if (count < 0 || count > MaxClothingItems)
			{
				DebugConsole.LogWarning($"[MinionOutfitPacket] Invalid clothing count {count}; clamping.");
				ClothingItemIds = Array.Empty<string>();
				return;
			}
			ClothingItemIds = new string[count];
			for (int i = 0; i < count; i++)
				ClothingItemIds[i] = reader.ReadString() ?? string.Empty;
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (MinionNetId == 0)
				return;
			if (!Enum.IsDefined(typeof(ClothingOutfitUtility.OutfitType), (int)OutfitType))
				return;

			if (!NetworkIdentityRegistry.TryGetComponent<WearableAccessorizer>(MinionNetId, out var acc) || acc == null)
				return;

			var catalog = Db.Get()?.Permits?.ClothingItems;
			if (catalog == null)
				return;

			var items = new List<ClothingItemResource>();
			if (ClothingItemIds != null)
			{
				for (int i = 0; i < ClothingItemIds.Length; i++)
				{
					string id = ClothingItemIds[i];
					if (string.IsNullOrEmpty(id))
						continue;
					var res = catalog.TryGet(id);
					if (res != null)
						items.Add(res);
				}
			}

			IsApplying = true;
			try
			{
				acc.ApplyClothingItems((ClothingOutfitUtility.OutfitType)OutfitType, items);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[MinionOutfitPacket] Apply failed for NetId={MinionNetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}

			if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
				PacketSender.SendToAllClients(this);
		}
	}

	// =========================================================================
	// 6. Story Traits State Sync Packet
	// =========================================================================

	public enum StoryTraitSyncKind : byte
	{
		GravitasCreatureManipulator = 0,
		MegaBrainTank = 1,
		LonelyMinionHouse = 2,
		MorbRoverMaker = 3,
		MajorFossilDigSite = 4,
		MinorFossilDigSite = 5,
		GeothermalController = 6,
		GeothermalVent = 7,
		MinnowImperativePOI = 8,
	}

	public class StoryTraitStatePacket : IPacket
	{
		public const int MaxTags = 128;
		public static bool IsApplying { get; private set; }

		public int NetId;
		public int Cell;
		public byte Kind;
		public bool FlagA;
		public bool FlagB;
		public int IntVal;
		public long LongVal;
		public float FloatVal;
		public string[] Tags;

		private static readonly FieldInfo MorphUnlockedField =
			AccessTools.Field(typeof(GravitasCreatureManipulator.Instance), "m_morphModeUnlocked");
		private static readonly MethodInfo ManipulatorUpdateStatusMethod =
			AccessTools.Method(typeof(GravitasCreatureManipulator.Instance), "UpdateStatusItems");
		private static readonly FieldInfo BrainActivatedJournalsField =
			AccessTools.Field(typeof(MegaBrainTank.StatesInstance), "activatedJournals");
		private static readonly MethodInfo GeothermalSetStateMethod =
			AccessTools.Method(typeof(GeothermalController), "set_State");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(Kind);
			writer.Write(FlagA);
			writer.Write(FlagB);
			writer.Write(IntVal);
			writer.Write(LongVal);
			writer.Write(FloatVal);

			int count = Tags != null ? Math.Min(Tags.Length, MaxTags) : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
				writer.Write(Tags[i] ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			Kind = reader.ReadByte();
			FlagA = reader.ReadBoolean();
			FlagB = reader.ReadBoolean();
			IntVal = reader.ReadInt32();
			LongVal = reader.ReadInt64();
			FloatVal = reader.ReadSingle();

			int count = reader.ReadInt32();
			if (count < 0 || count > MaxTags)
			{
				DebugConsole.LogWarning($"[StoryTraitStatePacket] Invalid tag count {count}; clamping.");
				Tags = Array.Empty<string>();
				return;
			}
			Tags = new string[count];
			for (int i = 0; i < count; i++)
				Tags[i] = reader.ReadString() ?? string.Empty;
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			var go = CosmeticsAndUserMenuSyncManager.ResolveGameObject(NetId, Cell);
			if (go == null)
				return;

			IsApplying = true;
			try
			{
				switch ((StoryTraitSyncKind)Kind)
				{
					case StoryTraitSyncKind.GravitasCreatureManipulator:
					{
						var smi = go.GetSMI<GravitasCreatureManipulator.Instance>();
						if (smi == null) return;
						if (smi.ScannedSpecies == null)
							smi.ScannedSpecies = new HashSet<Tag>();
						if (Tags != null)
						{
							for (int i = 0; i < Tags.Length; i++)
							{
								if (!string.IsNullOrEmpty(Tags[i]))
									smi.ScannedSpecies.Add(new Tag(Tags[i]));
							}
						}
						MorphUnlockedField?.SetValue(smi, FlagA);
						smi.UpdateMeter();
						ManipulatorUpdateStatusMethod?.Invoke(smi, null);
						break;
					}

					case StoryTraitSyncKind.MegaBrainTank:
					{
						var smi = go.GetSMI<MegaBrainTank.StatesInstance>();
						if (smi == null) return;
						BrainActivatedJournalsField?.SetValue(smi, (byte)Mathf.Clamp(IntVal, 0, 255));
						smi.SetBonusActive(FlagA);
						break;
					}

					case StoryTraitSyncKind.LonelyMinionHouse:
					{
						var smi = go.GetSMI<LonelyMinionHouse.Instance>();
						if (smi != null && smi.sm != null)
							smi.sm.QuestProgress.Set(FloatVal, smi, false);
						break;
					}

					case StoryTraitSyncKind.MorbRoverMaker:
					{
						var smi = go.GetSMI<MorbRoverMaker.Instance>();
						if (smi == null || smi.sm == null) return;
						smi.sm.Germs.Set(Math.Max(0L, LongVal), smi, false);
						smi.sm.CraftProgress.Set(Mathf.Clamp01(FloatVal), smi, false);
						smi.UpdateMeters();
						break;
					}

					case StoryTraitSyncKind.MajorFossilDigSite:
					{
						var smi = go.GetSMI<MajorFossilDigSite.Instance>();
						if (smi == null || smi.sm == null) return;
						smi.sm.IsRevealed.Set(FlagA, smi, false);
						smi.sm.IsQuestCompleted.Set(FlagB, smi, false);
						if (FlagB)
							smi.UnlockFossilMine();
						smi.RefreshUI();
						break;
					}

					case StoryTraitSyncKind.MinorFossilDigSite:
					{
						var smi = go.GetSMI<MinorFossilDigSite.Instance>();
						if (smi == null || smi.sm == null) return;
						smi.sm.IsRevealed.Set(FlagA, smi, false);
						smi.sm.IsQuestCompleted.Set(FlagB, smi, false);
						smi.RefreshUI();
						break;
					}

					case StoryTraitSyncKind.GeothermalController:
					{
						var ctrl = go.GetComponent<GeothermalController>();
						if (ctrl != null && Enum.IsDefined(typeof(GeothermalController.ProgressState), IntVal))
							GeothermalSetStateMethod?.Invoke(ctrl, new object[] { (GeothermalController.ProgressState)IntVal });
						break;
					}

					case StoryTraitSyncKind.GeothermalVent:
					{
						var vent = go.GetComponent<GeothermalVent>();
						if (vent != null && FlagA)
							vent.SetQuestComplete();
						break;
					}

					case StoryTraitSyncKind.MinnowImperativePOI:
					{
						var smi = go.GetSMI<MinnowImperativePOIStates.Instance>();
						if (smi != null && smi.sm != null)
							smi.sm.isCompleted.Set(FlagA, smi, false);
						break;
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[StoryTraitStatePacket] Apply kind={Kind} failed for NetId={NetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}
		}
	}

	// =========================================================================
	// 7. All 11 Remaining UserMenu Actions Packet
	// =========================================================================

	public enum UserMenuActionKind : byte
	{
		CargoBayClusterEmpty = 0,
		CargoBayEmpty = 1,
		ComplexFabricatorForbidMutant = 2,
		SpiceGrinderAllowMutant = 3,
		HiveHarvestToggle = 4,
		ToiletEmptyOuthouse = 5,
		RocketUsageRestriction = 6,
		AutoDisinfectToggle = 7,
		MovableCancel = 8,
		ButcherableToggle = 9,
		ManualDeliveryPause = 10,
		DiggableCancel = 11,
		MoppableCancel = 12,
	}

	public class UserMenuActionPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int NetId;
		public int Cell;
		public byte Action;
		public bool BoolValue;
		public int ExtraInt;

		private static readonly MethodInfo AutoDisinfectEnableMethod =
			AccessTools.Method(typeof(AutoDisinfectable), "EnableAutoDisinfect");
		private static readonly MethodInfo AutoDisinfectDisableMethod =
			AccessTools.Method(typeof(AutoDisinfectable), "DisableAutoDisinfect");
		private static readonly MethodInfo ButcherClickMethod =
			AccessTools.Method(typeof(Butcherable), "OnClickButcher");
		private static readonly MethodInfo ButcherCancelMethod =
			AccessTools.Method(typeof(Butcherable), "OnClickCancel");
		private static readonly MethodInfo ManualPauseMethod =
			AccessTools.Method(typeof(ManualDeliveryKG), "OnPause");
		private static readonly MethodInfo ManualResumeMethod =
			AccessTools.Method(typeof(ManualDeliveryKG), "OnResume");
		private static readonly FieldInfo SpiceAllowMutantField =
			AccessTools.Field(typeof(SpiceGrinder.StatesInstance), "allowMutantSeeds");
		private static readonly FieldInfo SpiceSeedStorageField =
			AccessTools.Field(typeof(SpiceGrinder.StatesInstance), "seedStorage");
		private static readonly FieldInfo SpiceMutantStatusField =
			AccessTools.Field(typeof(SpiceGrinder.StatesInstance), "mutantSeedStatusItem");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(Action);
			writer.Write(BoolValue);
			writer.Write(ExtraInt);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			Action = reader.ReadByte();
			BoolValue = reader.ReadBoolean();
			ExtraInt = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			var action = (UserMenuActionKind)Action;

			IsApplying = true;
			bool shouldRelayToClients = false;
			try
			{
				switch (action)
				{
					case UserMenuActionKind.CargoBayClusterEmpty:
					{
						if (!MultiplayerSession.IsHostInSession) return;
						var bay = CosmeticsAndUserMenuSyncManager.ResolveComponent<CargoBayCluster>(NetId, Cell);
						if (bay != null && bay.storage != null)
							bay.storage.DropAll(false, false, default(Vector3), true, null);
						return; // Host drop syncs items via ItemAnnouncementPatches/StorageReconciler
					}

					case UserMenuActionKind.CargoBayEmpty:
					{
						if (!MultiplayerSession.IsHostInSession) return;
						var bay = CosmeticsAndUserMenuSyncManager.ResolveComponent<CargoBay>(NetId, Cell);
						if (bay != null && bay.storage != null)
							bay.storage.DropAll(false, false, default(Vector3), true, null);
						return;
					}

					case UserMenuActionKind.ComplexFabricatorForbidMutant:
					{
						var fab = CosmeticsAndUserMenuSyncManager.ResolveComponent<ComplexFabricator>(NetId, Cell);
						if (fab == null) return;
						fab.ForbidMutantSeeds = BoolValue;
						shouldRelayToClients = true;
						break;
					}

					case UserMenuActionKind.SpiceGrinderAllowMutant:
					{
						var go = CosmeticsAndUserMenuSyncManager.ResolveGameObject(NetId, Cell);
						var smi = go != null ? go.GetSMI<SpiceGrinder.StatesInstance>() : null;
						if (smi == null) return;

						if (MultiplayerSession.IsHostInSession)
						{
							smi.AllowMutantSeeds = BoolValue;
							shouldRelayToClients = true;
						}
						else if (MultiplayerSession.IsClient)
						{
							// Mirror flag, filter, and status item on client WITHOUT running local Storage.Drop!
							SpiceAllowMutantField?.SetValue(smi, BoolValue);
							var seedStorage = SpiceSeedStorageField?.GetValue(smi) as Storage;
							if (seedStorage != null && seedStorage.storageFilters != null)
							{
								if (BoolValue)
								{
									if (!seedStorage.storageFilters.Contains(GameTags.MutatedSeed))
										seedStorage.storageFilters.Add(GameTags.MutatedSeed);
								}
								else
								{
									seedStorage.storageFilters.Remove(GameTags.MutatedSeed);
								}
							}
							var selectable = smi.GetComponent<KSelectable>();
							var status = SpiceMutantStatusField?.GetValue(smi) as StatusItem;
							if (selectable != null && status != null)
							{
								if (BoolValue)
									selectable.AddStatusItem(status, null);
								else
									selectable.RemoveStatusItem(status, false);
							}
						}
						break;
					}

					case UserMenuActionKind.HiveHarvestToggle:
					{
						var go = CosmeticsAndUserMenuSyncManager.ResolveGameObject(NetId, Cell);
						var smi = go != null ? go.GetSMI<HiveHarvestMonitor.Instance>() : null;
						if (smi == null || smi.sm == null) return;
						smi.sm.shouldHarvest.Set(BoolValue, smi, false);
						shouldRelayToClients = true;
						break;
					}

					case UserMenuActionKind.ToiletEmptyOuthouse:
					{
						var toilet = CosmeticsAndUserMenuSyncManager.ResolveComponent<Toilet>(NetId, Cell);
						if (toilet == null || toilet.smi == null || toilet.smi.sm == null) return;
						toilet.smi.GoTo(toilet.smi.sm.earlyclean);
						shouldRelayToClients = true;
						break;
					}

					case UserMenuActionKind.RocketUsageRestriction:
					{
						var go = CosmeticsAndUserMenuSyncManager.ResolveGameObject(NetId, Cell);
						var smi = go != null ? go.GetSMI<RocketUsageRestriction.StatesInstance>() : null;
						if (smi == null) return;
						smi.isControlled = BoolValue;
						smi.GoToRestrictionState();
						shouldRelayToClients = true;
						break;
					}

					case UserMenuActionKind.AutoDisinfectToggle:
					{
						var autoDis = CosmeticsAndUserMenuSyncManager.ResolveComponent<AutoDisinfectable>(NetId, Cell);
						if (autoDis == null) return;
						if (BoolValue)
							AutoDisinfectEnableMethod?.Invoke(autoDis, null);
						else
							AutoDisinfectDisableMethod?.Invoke(autoDis, null);
						shouldRelayToClients = true;
						break;
					}

					case UserMenuActionKind.MovableCancel:
					{
						var movable = CosmeticsAndUserMenuSyncManager.ResolveComponent<Movable>(NetId, Cell);
						if (movable == null) return;
						movable.OnClickCancel();
						shouldRelayToClients = true;
						break;
					}

					case UserMenuActionKind.ButcherableToggle:
					{
						var butcher = CosmeticsAndUserMenuSyncManager.ResolveComponent<Butcherable>(NetId, Cell);
						if (butcher == null) return;
						if (MultiplayerSession.IsHostInSession)
						{
							if (BoolValue)
								ButcherClickMethod?.Invoke(butcher, null);
							else
								ButcherCancelMethod?.Invoke(butcher, null);
							shouldRelayToClients = true;
						}
						else if (MultiplayerSession.IsClient)
						{
							if (BoolValue)
								butcher.ActivateChore(null);
							else
								butcher.CancelChore(null);
						}
						break;
					}

					case UserMenuActionKind.ManualDeliveryPause:
					{
						var go = CosmeticsAndUserMenuSyncManager.ResolveGameObject(NetId, Cell);
						if (go == null) return;
						var deliveries = go.GetComponents<ManualDeliveryKG>();
						if (deliveries == null || deliveries.Length == 0) return;
						int idx = ExtraInt >= 0 && ExtraInt < deliveries.Length ? ExtraInt : 0;
						var target = deliveries[idx];
						if (target == null) return;
						if (BoolValue)
							ManualPauseMethod?.Invoke(target, null);
						else
							ManualResumeMethod?.Invoke(target, null);
						shouldRelayToClients = true;
						break;
					}

					case UserMenuActionKind.DiggableCancel:
					{
						Diggable diggable = null;
						if (NetId != 0)
							NetworkIdentityRegistry.TryGetComponent<Diggable>(NetId, out diggable);
						if (diggable == null && Grid.IsValidCell(Cell))
							diggable = Diggable.GetDiggable(Cell);
						if (diggable == null || diggable.gameObject == null) return;
						diggable.gameObject.Trigger((int)GameHashes.Cancel, null);
						shouldRelayToClients = true;
						break;
					}

					case UserMenuActionKind.MoppableCancel:
					{
						Moppable moppable = null;
						if (NetId != 0)
							NetworkIdentityRegistry.TryGetComponent<Moppable>(NetId, out moppable);
						if (moppable == null && Grid.IsValidCell(Cell))
						{
							var mopGo = Grid.Objects[Cell, (int)ObjectLayer.MopPlacer];
							if (mopGo != null)
								moppable = mopGo.GetComponent<Moppable>();
						}
						if (moppable == null || moppable.gameObject == null) return;
						moppable.gameObject.Trigger((int)GameHashes.Cancel, null);
						shouldRelayToClients = true;
						break;
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[UserMenuActionPacket] Action {action} failed for NetId={NetId} Cell={Cell}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}

			if (shouldRelayToClients && MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
				PacketSender.SendToAllClients(this);
		}
	}

	// =========================================================================
	// Lifecycle Manager & Helpers
	// =========================================================================

	public static class CosmeticsAndUserMenuSyncManager
	{
		internal static readonly ObjectLayer[] BuildingLookupLayers =
		{
			ObjectLayer.Building,
			ObjectLayer.FoundationTile,
			ObjectLayer.Backwall,
			ObjectLayer.AttachableBuilding,
			ObjectLayer.Gantry,
			ObjectLayer.LogicGate,
			ObjectLayer.Pickupables,
		};

		private static readonly Dictionary<int, byte[]> _pixelPackLastSent = new Dictionary<int, byte[]>();
		private static readonly Dictionary<int, (long Germs, float Progress, float LastTime)> _morbMakerLastSent = new Dictionary<int, (long, float, float)>();

		private static readonly FieldInfo MorphUnlockedField =
			AccessTools.Field(typeof(GravitasCreatureManipulator.Instance), "m_morphModeUnlocked");
		private static readonly FieldInfo BrainActivatedJournalsField =
			AccessTools.Field(typeof(MegaBrainTank.StatesInstance), "activatedJournals");

		public static void ResetOnLevelLoad()
		{
			_pixelPackLastSent.Clear();
			_morbMakerLastSent.Clear();
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;

			try
			{
				foreach (var nid in NetworkIdentityRegistry.AllIdentities)
				{
					if (nid == null || nid.NetId == 0 || nid.gameObject == null)
						continue;

					var go = nid.gameObject;
					int cell = Grid.PosToCell(go);

					var manip = go.GetSMI<GravitasCreatureManipulator.Instance>();
					if (manip != null)
						PacketSender.SendToPlayer(clientId, BuildManipulatorPacket(nid.NetId, cell, manip));

					var brain = go.GetSMI<MegaBrainTank.StatesInstance>();
					if (brain != null)
						PacketSender.SendToPlayer(clientId, BuildBrainTankPacket(nid.NetId, cell, brain));

					var morb = go.GetSMI<MorbRoverMaker.Instance>();
					if (morb != null && morb.sm != null)
					{
						PacketSender.SendToPlayer(clientId, new StoryTraitStatePacket
						{
							NetId = nid.NetId,
							Cell = cell,
							Kind = (byte)StoryTraitSyncKind.MorbRoverMaker,
							LongVal = morb.sm.Germs.Get(morb),
							FloatVal = morb.sm.CraftProgress.Get(morb),
						});
					}

					if (go.TryGetComponent<PajamaDispenser>(out var dispenser) && dispenser != null && dispenser.HasOpenChore())
					{
						PacketSender.SendToPlayer(clientId, new PajamaDispenserPacket
						{
							NetId = nid.NetId,
							Cell = cell,
							OrderDispense = true,
						});
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[CosmeticsAndUserMenuSyncManager] SendJoinSnapshot({clientId}) error: {ex.Message}");
			}
		}

		internal static StoryTraitStatePacket BuildManipulatorPacket(int netId, int cell, GravitasCreatureManipulator.Instance smi)
		{
			var tags = new List<string>();
			if (smi.ScannedSpecies != null)
			{
				foreach (var tag in smi.ScannedSpecies)
				{
					if (tags.Count >= StoryTraitStatePacket.MaxTags)
						break;
					if (tag.IsValid)
						tags.Add(tag.Name);
				}
			}
			bool unlocked = MorphUnlockedField != null && (bool)MorphUnlockedField.GetValue(smi);
			return new StoryTraitStatePacket
			{
				NetId = netId,
				Cell = cell,
				Kind = (byte)StoryTraitSyncKind.GravitasCreatureManipulator,
				FlagA = unlocked,
				Tags = tags.ToArray(),
			};
		}

		internal static StoryTraitStatePacket BuildBrainTankPacket(int netId, int cell, MegaBrainTank.StatesInstance smi)
		{
			byte activated = BrainActivatedJournalsField != null ? (byte)BrainActivatedJournalsField.GetValue(smi) : (byte)0;
			bool active = smi.IsInsideState(smi.sm.common.active);
			return new StoryTraitStatePacket
			{
				NetId = netId,
				Cell = cell,
				Kind = (byte)StoryTraitSyncKind.MegaBrainTank,
				FlagA = active,
				IntVal = activated,
			};
		}

		internal static bool ShouldBroadcastMorbMaker(int instanceId, long germs, float progress, bool force = false)
		{
			float now = Time.unscaledTime;
			if (!force && _morbMakerLastSent.TryGetValue(instanceId, out var prev))
			{
				bool germDelta = Math.Abs(germs - prev.Germs) >= 50000L;
				bool progDelta = Math.Abs(progress - prev.Progress) >= 0.05f || (progress <= 0f && prev.Progress > 0f) || (progress >= 1f && prev.Progress < 1f);
				if ((!germDelta && !progDelta) || now - prev.LastTime < 0.5f)
					return false;
			}
			_morbMakerLastSent[instanceId] = (germs, progress, now);
			return true;
		}

		internal static byte[] ExtractPixelPackBytes(PixelPack pack)
		{
			var bytes = new byte[PixelPackColorsPacket.ExpectedByteLength];
			if (pack == null || pack.colorSettings == null)
				return bytes;

			int pairs = Math.Min(4, pack.colorSettings.Count);
			for (int i = 0; i < pairs; i++)
			{
				Color32 active = pack.colorSettings[i].activeColor;
				Color32 standby = pack.colorSettings[i].standbyColor;
				int a = i * 8;
				bytes[a] = active.r;
				bytes[a + 1] = active.g;
				bytes[a + 2] = active.b;
				bytes[a + 3] = active.a;
				bytes[a + 4] = standby.r;
				bytes[a + 5] = standby.g;
				bytes[a + 6] = standby.b;
				bytes[a + 7] = standby.a;
			}
			return bytes;
		}

		internal static void RecordPixelPackColors(PixelPack pack, byte[] bytes)
		{
			if (pack == null || bytes == null || bytes.Length != PixelPackColorsPacket.ExpectedByteLength)
				return;
			var copy = new byte[PixelPackColorsPacket.ExpectedByteLength];
			Buffer.BlockCopy(bytes, 0, copy, 0, PixelPackColorsPacket.ExpectedByteLength);
			_pixelPackLastSent[pack.GetInstanceID()] = copy;
		}

		internal static bool PixelPackColorsChanged(PixelPack pack, byte[] current)
		{
			if (pack == null || current == null || current.Length != PixelPackColorsPacket.ExpectedByteLength)
				return false;
			if (!_pixelPackLastSent.TryGetValue(pack.GetInstanceID(), out var prev) || prev == null || prev.Length != PixelPackColorsPacket.ExpectedByteLength)
				return true;
			for (int i = 0; i < PixelPackColorsPacket.ExpectedByteLength; i++)
			{
				if (prev[i] != current[i])
					return true;
			}
			return false;
		}

		internal static GameObject ResolveGameObject(int netId, int cell)
		{
			if (netId != 0 && NetworkIdentityRegistry.TryGetGameObject(netId, out var go) && go != null)
				return go;

			if (Grid.IsValidCell(cell))
			{
				for (int i = 0; i < BuildingLookupLayers.Length; i++)
				{
					var candidate = Grid.Objects[cell, (int)BuildingLookupLayers[i]];
					if (candidate != null)
						return candidate;
				}
			}
			return null;
		}

		internal static T ResolveComponent<T>(int netId, int cell) where T : Component
		{
			if (netId != 0 && NetworkIdentityRegistry.TryGetComponent<T>(netId, out var comp) && comp != null)
				return comp;

			if (Grid.IsValidCell(cell))
			{
				for (int i = 0; i < BuildingLookupLayers.Length; i++)
				{
					var candidate = Grid.Objects[cell, (int)BuildingLookupLayers[i]];
					if (candidate != null && candidate.TryGetComponent<T>(out var found))
						return found;
				}
			}
			return null;
		}
	}
}
