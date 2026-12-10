using Database;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// Synchronization patches for:
	/// - LoreBearer.OnClickRead (host-authoritative databank drop)
	/// - PixelPack 8 Color32 settings (edit + OnCopySettings)
	/// - MonumentPart.SetState + rotation
	/// - PajamaDispenser (OnOrderDispense / OnCancelDispense)
	/// - CopyCosmeticsTool (BuildingFacade, ExteriorWall orientation, WearableAccessorizer)
	/// - Story Traits (GravitasCreatureManipulator, MegaBrainTank, LonelyMinionHouse, MorbRoverMaker,
	///   FossilDigSite, GeothermalController, MinnowImperativePOIStates)
	/// - All 11 remaining UserMenu handlers
	/// </summary>
	internal static class CosmeticsAndUserMenuPatches
	{
		[ThreadStatic] private static int _monumentLoadDepth;
		[ThreadStatic] private static int _facadeSpawnDepth;
		[ThreadStatic] private static int _copyCosmeticsFacadeDepth;
		[ThreadStatic] private static int _wearableLoadDepth;
		[ThreadStatic] private static int _fabricatorLoadDepth;

		private static int EnsureNetId(GameObject go)
		{
			if (go == null)
				return 0;
			var nid = go.AddOrGet<NetworkIdentity>();
			if (nid.NetId == 0)
				nid.RegisterIdentity();
			return nid.NetId;
		}

		private static void SendBidirectional(Networking.Packets.Architecture.IPacket packet)
		{
			if (MultiplayerSession.IsHost)
			{
				if (MultiplayerSession.SessionHasPlayers)
					PacketSender.SendToAllClients(packet);
			}
			else
			{
				PacketSender.SendToHost(packet);
			}
		}

		// =========================================================================
		// 1. LoreBearer.OnClickRead
		// =========================================================================

		private static readonly FieldInfo LoreBeenClickedField = AccessTools.Field(typeof(LoreBearer), "BeenClicked");
		private static readonly FieldInfo LoreDisplayActionField = AccessTools.Field(typeof(LoreBearer), "displayContentAction");

		[HarmonyPatch(typeof(LoreBearer), "OnClickRead")]
		public static class LoreBearer_OnClickRead_Patch
		{
			static bool Prefix(LoreBearer __instance, out bool __state)
			{
				__state = false;
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return true;

				bool alreadyClicked = LoreBeenClickedField != null && (bool)LoreBeenClickedField.GetValue(__instance);
				__state = !alreadyClicked;

				if (!MultiplayerSession.IsClient || alreadyClicked)
					return true;

				// Client requests host to drop OrbitalResearchDatabank authoritatively, while still showing
				// the local lore popup dialog and journal unlock without spawning a local ghost databank.
				PacketSender.SendToHost(new LoreReadPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					MarkBeenClickedOnly = false,
				});

				LoreBeenClickedField?.SetValue(__instance, true);
				var dialog = LoreBearer.ShowPopupDialog()
					.SetHeader(__instance.gameObject.GetComponent<KSelectable>()?.GetProperName() ?? string.Empty)
					.AddDefaultOK(true);

				var action = LoreDisplayActionField?.GetValue(__instance) as LoreBearerAction;
				if (action != null)
					action.Invoke(dialog);
				else if (__instance.useDefaultLore)
					LoreBearerUtil.UnlockNextJournalEntry(dialog);

				return false;
			}

			static void Postfix(LoreBearer __instance, bool __state)
			{
				using var _ = Profiler.Scope();
				if (!__state || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.gameObject == null)
					return;

				PacketSender.SendToAllClients(new LoreReadPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					MarkBeenClickedOnly = true,
				});
			}
		}

		// =========================================================================
		// 2. PixelPack 8 Color32 Settings (UI edits + OnCopySettings)
		// =========================================================================

		[HarmonyPatch(typeof(PixelPack), "OnSpawn")]
		public static class PixelPack_OnSpawn_Patch
		{
			static void Postfix(PixelPack __instance)
			{
				if (__instance != null)
					CosmeticsAndUserMenuSyncManager.RecordPixelPackColors(__instance, CosmeticsAndUserMenuSyncManager.ExtractPixelPackBytes(__instance));
			}
		}

		[HarmonyPatch(typeof(PixelPack), nameof(PixelPack.UpdateColors))]
		public static class PixelPack_UpdateColors_Patch
		{
			static void Postfix(PixelPack __instance)
			{
				using var _ = Profiler.Scope();
				if (PixelPackColorsPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				var bytes = CosmeticsAndUserMenuSyncManager.ExtractPixelPackBytes(__instance);
				if (!CosmeticsAndUserMenuSyncManager.PixelPackColorsChanged(__instance, bytes))
					return;

				CosmeticsAndUserMenuSyncManager.RecordPixelPackColors(__instance, bytes);
				SendBidirectional(new PixelPackColorsPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					RgbaBytes = bytes,
				});
			}
		}

		// =========================================================================
		// 3. MonumentPart (SetState + Rotation)
		// =========================================================================

		[HarmonyPatch(typeof(MonumentPart), "OnSpawn")]
		public static class MonumentPart_OnSpawn_Patch
		{
			static void Prefix() => _monumentLoadDepth++;
			static void Finalizer() { if (_monumentLoadDepth > 0) _monumentLoadDepth--; }
		}

		[HarmonyPatch(typeof(MonumentPart), "OnDeserializedMethod")]
		public static class MonumentPart_OnDeserialized_Patch
		{
			static void Prefix() => _monumentLoadDepth++;
			static void Finalizer() { if (_monumentLoadDepth > 0) _monumentLoadDepth--; }
		}

		[HarmonyPatch(typeof(MonumentPart), nameof(MonumentPart.SetState))]
		public static class MonumentPart_SetState_Patch
		{
			static void Postfix(MonumentPart __instance, string state)
			{
				using var _ = Profiler.Scope();
				if (_monumentLoadDepth > 0 || MonumentConfigPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SendBidirectional(new MonumentConfigPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Op = (byte)MonumentConfigOp.SetState,
					State = state ?? string.Empty,
				});
			}
		}

		[HarmonyPatch(typeof(Rotatable), nameof(Rotatable.Rotate))]
		public static class Rotatable_Rotate_Monument_Patch
		{
			static void Postfix(Rotatable __instance)
			{
				using var _ = Profiler.Scope();
				if (MonumentConfigPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				if (__instance.GetComponent<MonumentPart>() == null)
					return;

				SendBidirectional(new MonumentConfigPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Op = (byte)MonumentConfigOp.SetOrientation,
					Orientation = (int)__instance.GetOrientation(),
				});
			}
		}

		// =========================================================================
		// 4. PajamaDispenser (OnOrderDispense / OnCancelDispense / OnStopWork / OnCompleteWork)
		// =========================================================================

		[HarmonyPatch(typeof(PajamaDispenser), nameof(PajamaDispenser.OnOrderDispense))]
		public static class PajamaDispenser_OnOrderDispense_Patch
		{
			static bool Prefix(PajamaDispenser __instance)
			{
				using var _ = Profiler.Scope();
				if (PajamaDispenserPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new PajamaDispenserPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						OrderDispense = true,
					});
					return false;
				}
				return true;
			}

			static void Postfix(PajamaDispenser __instance)
			{
				using var _ = Profiler.Scope();
				if (PajamaDispenserPacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null)
					return;

				PacketSender.SendToAllClients(new PajamaDispenserPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					OrderDispense = __instance.HasOpenChore(),
				});
			}
		}

		[HarmonyPatch(typeof(PajamaDispenser), nameof(PajamaDispenser.OnCancelDispense))]
		public static class PajamaDispenser_OnCancelDispense_Patch
		{
			static bool Prefix(PajamaDispenser __instance)
			{
				using var _ = Profiler.Scope();
				if (PajamaDispenserPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new PajamaDispenserPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						OrderDispense = false,
					});
					return false;
				}
				return true;
			}

			static void Postfix(PajamaDispenser __instance)
			{
				using var _ = Profiler.Scope();
				if (PajamaDispenserPacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null)
					return;

				PacketSender.SendToAllClients(new PajamaDispenserPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					OrderDispense = __instance.HasOpenChore(),
				});
			}
		}

		[HarmonyPatch(typeof(PajamaDispenser), "OnCompleteWork")]
		public static class PajamaDispenser_OnCompleteWork_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(PajamaDispenser), "OnStopWork")]
		public static class PajamaDispenser_OnStopWork_Patch
		{
			static void Postfix(PajamaDispenser __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null)
					return;

				PacketSender.SendToAllClients(new PajamaDispenserPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					OrderDispense = __instance.HasOpenChore(),
				});
			}
		}

		// =========================================================================
		// 5. CopyCosmeticsTool, BuildingFacade, ExteriorWall Orientation & WearableAccessorizer
		// =========================================================================

		private static void SendBuildingFacadeSync(GameObject go, string facadeId)
		{
			if (go == null)
				return;

			int layerInt = (int)ObjectLayer.Building;
			if (go.TryGetComponent<Building>(out var b) && b != null && b.Def != null)
				layerInt = (int)b.Def.ObjectLayer;

			int orientation = -1;
			if (go.TryGetComponent<Rotatable>(out var rot) && rot != null)
				orientation = (int)rot.GetOrientation();

			SendBidirectional(new BuildingFacadePacket
			{
				NetId = EnsureNetId(go),
				Cell = Grid.PosToCell(go),
				ObjectLayerInt = layerInt,
				FacadeId = facadeId ?? string.Empty,
				Orientation = orientation,
			});
		}

		[HarmonyPatch(typeof(BuildingFacade), "OnSpawn")]
		public static class BuildingFacade_OnSpawn_Patch
		{
			static void Prefix() => _facadeSpawnDepth++;
			static void Finalizer() { if (_facadeSpawnDepth > 0) _facadeSpawnDepth--; }
		}

		[HarmonyPatch(typeof(BuildingFacade), nameof(BuildingFacade.ApplyDefaultFacade))]
		public static class BuildingFacade_ApplyDefaultFacade_Patch
		{
			static void Postfix(BuildingFacade __instance)
			{
				using var _ = Profiler.Scope();
				if (_facadeSpawnDepth > 0 || BuildingFacadePacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				SendBuildingFacadeSync(__instance.gameObject, string.Empty);
			}
		}

		[HarmonyPatch(typeof(BuildingFacade), nameof(BuildingFacade.ApplyBuildingFacade))]
		public static class BuildingFacade_ApplyBuildingFacade_Patch
		{
			static void Postfix(BuildingFacade __instance, BuildingFacadeResource facade)
			{
				using var _ = Profiler.Scope();
				if (_facadeSpawnDepth > 0 || BuildingFacadePacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				SendBuildingFacadeSync(__instance.gameObject, facade != null ? facade.Id : string.Empty);
			}
		}

		[HarmonyPatch(typeof(CopyCosmeticsTool), "CopyFacadeToTargets")]
		public static class CopyCosmeticsTool_CopyFacadeToTargets_Patch
		{
			static void Prefix() => _copyCosmeticsFacadeDepth++;
			static void Finalizer() { if (_copyCosmeticsFacadeDepth > 0) _copyCosmeticsFacadeDepth--; }
		}

		[HarmonyPatch(typeof(Rotatable), nameof(Rotatable.SetOrientation))]
		public static class Rotatable_SetOrientation_CopyCosmetics_Patch
		{
			static void Postfix(Rotatable __instance)
			{
				using var _ = Profiler.Scope();
				if (_copyCosmeticsFacadeDepth <= 0 || BuildingFacadePacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;
				if (__instance.TryGetComponent<Building>(out var b) && b != null && b.Def != null && b.Def.PrefabID == "ExteriorWall")
				{
					var facade = __instance.GetComponent<BuildingFacade>();
					SendBuildingFacadeSync(__instance.gameObject, facade != null ? facade.CurrentFacade : string.Empty);
				}
			}
		}

		[HarmonyPatch(typeof(WearableAccessorizer), "OnSpawn")]
		public static class WearableAccessorizer_OnSpawn_Patch
		{
			static void Prefix() => _wearableLoadDepth++;
			static void Finalizer() { if (_wearableLoadDepth > 0) _wearableLoadDepth--; }
		}

		[HarmonyPatch(typeof(WearableAccessorizer), "OnDeserialized")]
		public static class WearableAccessorizer_OnDeserialized_Patch
		{
			static void Prefix() => _wearableLoadDepth++;
			static void Finalizer() { if (_wearableLoadDepth > 0) _wearableLoadDepth--; }
		}

		[HarmonyPatch(typeof(WearableAccessorizer), nameof(WearableAccessorizer.RestoreWearables))]
		public static class WearableAccessorizer_RestoreWearables_Patch
		{
			static void Prefix() => _wearableLoadDepth++;
			static void Finalizer() { if (_wearableLoadDepth > 0) _wearableLoadDepth--; }
		}

		[HarmonyPatch(typeof(WearableAccessorizer), nameof(WearableAccessorizer.ApplyClothingItems))]
		public static class WearableAccessorizer_ApplyClothingItems_Patch
		{
			static void Postfix(WearableAccessorizer __instance, ClothingOutfitUtility.OutfitType outfitType, IEnumerable<ClothingItemResource> items)
			{
				using var _ = Profiler.Scope();
				if (_wearableLoadDepth > 0 || MinionOutfitPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				// Skip preview/character-selection duplicants without world NetIds
				if (__instance.TryGetComponent<MinionIdentity>(out var mi) && !mi.addToIdentityList)
					return;

				var nid = __instance.GetComponent<NetworkIdentity>();
				if (nid == null || nid.NetId == 0)
					return;

				var ids = new List<string>();
				if (items != null)
				{
					foreach (var item in items)
					{
						if (ids.Count >= MinionOutfitPacket.MaxClothingItems)
							break;
						if (item != null && !string.IsNullOrEmpty(item.Id))
							ids.Add(item.Id);
					}
				}

				SendBidirectional(new MinionOutfitPacket
				{
					MinionNetId = nid.NetId,
					OutfitType = (byte)outfitType,
					ClothingItemIds = ids.ToArray(),
				});
			}
		}

		// =========================================================================
		// 6. Story Trait Client Guards & Host Sync
		// =========================================================================

		// --- GravitasCreatureManipulator ---
		[HarmonyPatch(typeof(GravitasCreatureManipulator.Instance), nameof(GravitasCreatureManipulator.Instance.DropCritter))]
		public static class GravitasCreatureManipulator_DropCritter_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GravitasCreatureManipulator.Instance), nameof(GravitasCreatureManipulator.Instance.SpawnMorph))]
		public static class GravitasCreatureManipulator_SpawnMorph_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GravitasCreatureManipulator.Instance), nameof(GravitasCreatureManipulator.Instance.StoreCreature))]
		public static class GravitasCreatureManipulator_StoreCreature_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GravitasCreatureManipulator.Instance), "Scan")]
		public static class GravitasCreatureManipulator_Scan_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(GravitasCreatureManipulator.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.gameObject == null)
					return;
				PacketSender.SendToAllClients(CosmeticsAndUserMenuSyncManager.BuildManipulatorPacket(
					EnsureNetId(__instance.gameObject),
					Grid.PosToCell(__instance.gameObject),
					__instance));
			}
		}

		[HarmonyPatch(typeof(GravitasCreatureManipulator.Instance), nameof(GravitasCreatureManipulator.Instance.UnlockMorphMode))]
		public static class GravitasCreatureManipulator_UnlockMorphMode_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(GravitasCreatureManipulator.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.gameObject == null)
					return;
				PacketSender.SendToAllClients(CosmeticsAndUserMenuSyncManager.BuildManipulatorPacket(
					EnsureNetId(__instance.gameObject),
					Grid.PosToCell(__instance.gameObject),
					__instance));
			}
		}

		// --- MegaBrainTank & ClinicDreamable ---
		[HarmonyPatch(typeof(ClinicDreamable), "OnWorkTick")]
		public static class ClinicDreamable_OnWorkTick_Patch
		{
			static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient)
					return true;
				__result = false;
				return false;
			}
		}

		// DO NOT put [HarmonyPatch(typeof(MegaBrainTank.StatesInstance), ...)] on these classes!
		// MegaBrainTank.StatesInstance.CleanTank references MegaBrainTankConfig whose .cctor calls Db.Get().
		// Under Vanilla Mono, Harmony.PatchAll() in UserMod2.OnLoad JIT-triggers MegaBrainTankConfig..cctor()
		// before AsyncLoadManager has registered PersonalityLoader, poisoning Db.Initialize and disabling the mod.
		// Patched instead from Db_Patches.Db_Initialize_Patch.Postfix via ExecuteMegaBrainTankPatches().
		private static bool _megaBrainTankPatched;

		internal static void ExecuteMegaBrainTankPatches()
		{
			if (_megaBrainTankPatched || MultiplayerMod.Harmony == null)
				return;
			_megaBrainTankPatched = true;

			try
			{
				var targetType = typeof(MegaBrainTank.StatesInstance);
				var harmony = MultiplayerMod.Harmony;

				void PatchMethod(string methodName, Type patchType, bool hasPrefix, bool hasPostfix)
				{
					var original = AccessTools.Method(targetType, methodName);
					if (original == null)
						return;
					var prefix = hasPrefix ? new HarmonyMethod(AccessTools.Method(patchType, "Prefix")) : null;
					var postfix = hasPostfix ? new HarmonyMethod(AccessTools.Method(patchType, "Postfix")) : null;
					harmony.Patch(original, prefix, postfix);
				}

				PatchMethod(nameof(MegaBrainTank.StatesInstance.CleanTank), typeof(MegaBrainTank_CleanTank_Patch), true, false);
				PatchMethod(nameof(MegaBrainTank.StatesInstance.Digest), typeof(MegaBrainTank_Digest_Patch), true, false);
				PatchMethod(nameof(MegaBrainTank.StatesInstance.StoreJournals), typeof(MegaBrainTank_StoreJournals_Patch), true, false);
				PatchMethod(nameof(MegaBrainTank.StatesInstance.CompleteBrainActivation), typeof(MegaBrainTank_CompleteBrainActivation_Patch), true, true);
				PatchMethod(nameof(MegaBrainTank.StatesInstance.SetBonusActive), typeof(MegaBrainTank_SetBonusActive_Patch), false, true);
			}
			catch (Exception ex)
			{
				Debug.LogError($"[ONI_Together] Failed to apply deferred MegaBrainTank patches: {ex}");
			}
		}

		public static class MegaBrainTank_CleanTank_Patch
		{
			internal static bool Prefix() => !MultiplayerSession.IsClient;
		}

		public static class MegaBrainTank_Digest_Patch
		{
			internal static bool Prefix() => !MultiplayerSession.IsClient;
		}

		public static class MegaBrainTank_StoreJournals_Patch
		{
			internal static bool Prefix() => !MultiplayerSession.IsClient;
		}

		public static class MegaBrainTank_CompleteBrainActivation_Patch
		{
			internal static bool Prefix() => !MultiplayerSession.IsClient;

			internal static void Postfix(MegaBrainTank.StatesInstance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.gameObject == null)
					return;
				PacketSender.SendToAllClients(CosmeticsAndUserMenuSyncManager.BuildBrainTankPacket(
					EnsureNetId(__instance.gameObject),
					Grid.PosToCell(__instance.gameObject),
					__instance));
			}
		}

		public static class MegaBrainTank_SetBonusActive_Patch
		{
			internal static void Postfix(MegaBrainTank.StatesInstance __instance)
			{
				using var _ = Profiler.Scope();
				if (StoryTraitStatePacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.gameObject == null)
					return;
				PacketSender.SendToAllClients(CosmeticsAndUserMenuSyncManager.BuildBrainTankPacket(
					EnsureNetId(__instance.gameObject),
					Grid.PosToCell(__instance.gameObject),
					__instance));
			}
		}

		// --- LonelyMinionHouse & LonelyMinion ---
		[HarmonyPatch(typeof(LonelyMinionHouse.Instance), "SpawnMinion")]
		public static class LonelyMinionHouse_SpawnMinion_Patch
		{
			static bool Prefix()
			{
				if (!MultiplayerSession.IsClient)
					return true;
				// StartSM() calls SpawnMinion() on every save load to create the NPC LonelyMinion
				// inside the shipping container (which is not serialized in .sav files). Allow that
				// branch on clients and only suppress the post-completion recruitable duplicant spawn
				// in OnCompleteStorySequence(), which the host spawns and replicates.
				return StoryManager.Instance == null
					|| !StoryManager.Instance.IsStoryComplete(Db.Get().Stories.LonelyMinion);
			}
		}

		[HarmonyPatch(typeof(LonelyMinion.Instance), nameof(LonelyMinion.Instance.Drop))]
		public static class LonelyMinion_Drop_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(LonelyMinionHouse.Instance), "OnQuestProgressChanged")]
		public static class LonelyMinionHouse_OnQuestProgressChanged_Patch
		{
			static void Postfix(LonelyMinionHouse.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.sm == null || __instance.gameObject == null)
					return;
				PacketSender.SendToAllClients(new StoryTraitStatePacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Kind = (byte)StoryTraitSyncKind.LonelyMinionHouse,
					FloatVal = __instance.sm.QuestProgress.Get(__instance),
				});
			}
		}

		// --- MorbRoverMaker (germ intake, crafting materials & progress; SpawnRover is in RoverPatches.cs) ---
		[HarmonyPatch(typeof(MorbRoverMaker.Instance), nameof(MorbRoverMaker.Instance.ConsumeRoverBodyCraftingMaterials))]
		public static class MorbRoverMaker_ConsumeMaterials_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MorbRoverMaker.Instance), "Flow")]
		public static class MorbRoverMaker_Flow_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MorbRoverMaker), nameof(MorbRoverMaker.CraftingUpdate))]
		public static class MorbRoverMaker_CraftingUpdate_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		private static void BroadcastMorbProgress(MorbRoverMaker.Instance smi, bool force = false)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.sm == null || smi.gameObject == null)
				return;

			long germs = smi.sm.Germs.Get(smi);
			float prog = smi.sm.CraftProgress.Get(smi);
			if (!CosmeticsAndUserMenuSyncManager.ShouldBroadcastMorbMaker(smi.gameObject.GetInstanceID(), germs, prog, force))
				return;

			PacketSender.SendToAllClients(new StoryTraitStatePacket
			{
				NetId = EnsureNetId(smi.gameObject),
				Cell = Grid.PosToCell(smi.gameObject),
				Kind = (byte)StoryTraitSyncKind.MorbRoverMaker,
				LongVal = germs,
				FloatVal = prog,
			});
		}

		[HarmonyPatch(typeof(MorbRoverMaker.Instance), nameof(MorbRoverMaker.Instance.AddGerms))]
		public static class MorbRoverMaker_AddGerms_Patch
		{
			static void Postfix(MorbRoverMaker.Instance __instance)
			{
				using var _ = Profiler.Scope();
				BroadcastMorbProgress(__instance);
			}
		}

		[HarmonyPatch(typeof(MorbRoverMaker.Instance), nameof(MorbRoverMaker.Instance.SetRoverDevelopmentProgress))]
		public static class MorbRoverMaker_SetProgress_Patch
		{
			static void Postfix(MorbRoverMaker.Instance __instance)
			{
				using var _ = Profiler.Scope();
				BroadcastMorbProgress(__instance);
			}
		}

		// --- FossilDigSite (Major, Minor, FossilBits, FossilHuntInitializer) ---
		[HarmonyPatch(typeof(MinorFossilDigSite), nameof(MinorFossilDigSite.DropLoot))]
		public static class MinorFossilDigSite_DropLoot_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(FossilBits), "DropLoot")]
		public static class FossilBits_DropLoot_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MinorFossilDigSite), nameof(MinorFossilDigSite.Reveal))]
		public static class MinorFossilDigSite_Reveal_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient || StoryTraitStatePacket.IsApplying;

			static void Postfix(MinorFossilDigSite.Instance smi)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.sm == null || smi.gameObject == null)
					return;
				PacketSender.SendToAllClients(new StoryTraitStatePacket
				{
					NetId = EnsureNetId(smi.gameObject),
					Cell = Grid.PosToCell(smi.gameObject),
					Kind = (byte)StoryTraitSyncKind.MinorFossilDigSite,
					FlagA = smi.sm.IsRevealed.Get(smi),
					FlagB = smi.sm.IsQuestCompleted.Get(smi),
				});
			}
		}

		[HarmonyPatch(typeof(MajorFossilDigSite), nameof(MajorFossilDigSite.Reveal))]
		public static class MajorFossilDigSite_Reveal_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient || StoryTraitStatePacket.IsApplying;

			static void Postfix(MajorFossilDigSite.Instance smi)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.sm == null || smi.gameObject == null)
					return;
				PacketSender.SendToAllClients(new StoryTraitStatePacket
				{
					NetId = EnsureNetId(smi.gameObject),
					Cell = Grid.PosToCell(smi.gameObject),
					Kind = (byte)StoryTraitSyncKind.MajorFossilDigSite,
					FlagA = smi.sm.IsRevealed.Get(smi),
					FlagB = smi.sm.IsQuestCompleted.Get(smi),
				});
			}
		}

		[HarmonyPatch(typeof(MajorFossilDigSite), nameof(MajorFossilDigSite.CompleteStory))]
		public static class MajorFossilDigSite_CompleteStory_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient || StoryTraitStatePacket.IsApplying;

			static void Postfix(MajorFossilDigSite.Instance smi)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.sm == null || smi.gameObject == null)
					return;
				PacketSender.SendToAllClients(new StoryTraitStatePacket
				{
					NetId = EnsureNetId(smi.gameObject),
					Cell = Grid.PosToCell(smi.gameObject),
					Kind = (byte)StoryTraitSyncKind.MajorFossilDigSite,
					FlagA = smi.sm.IsRevealed.Get(smi),
					FlagB = true,
				});
			}
		}

		[HarmonyPatch(typeof(FossilHuntInitializer), nameof(FossilHuntInitializer.CompleteStoryTrait))]
		public static class FossilHuntInitializer_CompleteStoryTrait_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient || StoryTraitStatePacket.IsApplying;
		}

		// --- GeothermalController & GeothermalVent ---
		[HarmonyPatch(typeof(GeothermalController), nameof(GeothermalController.PushToVents), new Type[0])]
		public static class GeothermalController_PushToVents0_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GeothermalController), nameof(GeothermalController.PushToVents), new[] { typeof(GeothermalVent.ElementInfo) })]
		public static class GeothermalController_PushToVents1_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GeothermalController), nameof(GeothermalController.State), MethodType.Setter)]
		public static class GeothermalController_SetState_Patch
		{
			static void Postfix(GeothermalController __instance, GeothermalController.ProgressState value)
			{
				using var _ = Profiler.Scope();
				if (StoryTraitStatePacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || !__instance.isSpawned)
					return;
				PacketSender.SendToAllClients(new StoryTraitStatePacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Kind = (byte)StoryTraitSyncKind.GeothermalController,
					IntVal = (int)value,
				});
			}
		}

		[HarmonyPatch(typeof(GeothermalVent), nameof(GeothermalVent.EmitSolidChunk))]
		public static class GeothermalVent_EmitSolidChunk_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GeothermalVent), nameof(GeothermalVent.SpawnKeepsake))]
		public static class GeothermalVent_SpawnKeepsake_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(GeothermalVent), nameof(GeothermalVent.SetQuestComplete))]
		public static class GeothermalVent_SetQuestComplete_Patch
		{
			static void Postfix(GeothermalVent __instance)
			{
				using var _ = Profiler.Scope();
				if (StoryTraitStatePacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || !__instance.isSpawned)
					return;
				PacketSender.SendToAllClients(new StoryTraitStatePacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Kind = (byte)StoryTraitSyncKind.GeothermalVent,
					FlagA = true,
				});
			}
		}

		// --- DLC5 MinnowImperativePOIStates ---
		[HarmonyPatch(typeof(MinnowImperativePOIStates), "SpawnReward")]
		public static class MinnowImperativePOIStates_SpawnReward_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;

			static void Postfix(MinnowImperativePOIStates.Instance smi)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.gameObject == null)
					return;
				PacketSender.SendToAllClients(new StoryTraitStatePacket
				{
					NetId = EnsureNetId(smi.gameObject),
					Cell = Grid.PosToCell(smi.gameObject),
					Kind = (byte)StoryTraitSyncKind.MinnowImperativePOI,
					FlagA = true,
				});
			}
		}

		[HarmonyPatch(typeof(MinnowImperativePOIStates.Instance), "SpawnMinnow")]
		public static class MinnowImperativePOIStates_SpawnMinnow_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MinnowImperativePOIStates.Instance), "SpawnMerpip")]
		public static class MinnowImperativePOIStates_SpawnMerpip_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MinnowImperativePOIStates.Instance), "SpawnKeepsake")]
		public static class MinnowImperativePOIStates_SpawnKeepsake_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		// =========================================================================
		// 7. All 11 Remaining UserMenu Handlers
		// =========================================================================

		// (1) CargoBayCluster empty & (2) CargoBay empty
		[HarmonyPatch(typeof(CargoBayCluster), "<OnRefreshUserMenu>b__23_0")]
		public static class CargoBayCluster_EmptyUserMenu_Patch
		{
			static bool Prefix(CargoBayCluster __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null)
					return true;
				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new UserMenuActionPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						Action = (byte)UserMenuActionKind.CargoBayClusterEmpty,
					});
					return false;
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(CargoBay), "<OnRefreshUserMenu>b__11_0")]
		public static class CargoBay_EmptyUserMenu_Patch
		{
			static bool Prefix(CargoBay __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null)
					return true;
				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new UserMenuActionPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						Action = (byte)UserMenuActionKind.CargoBayEmpty,
					});
					return false;
				}
				return true;
			}
		}

		// (3) ComplexFabricator ForbidMutantSeeds
		[HarmonyPatch(typeof(ComplexFabricator), "OnSpawn")]
		public static class ComplexFabricator_OnSpawn_LoadGuard_Patch
		{
			static void Prefix() => _fabricatorLoadDepth++;
			static void Finalizer() { if (_fabricatorLoadDepth > 0) _fabricatorLoadDepth--; }
		}

		[HarmonyPatch(typeof(ComplexFabricator), nameof(ComplexFabricator.ForbidMutantSeeds), MethodType.Setter)]
		public static class ComplexFabricator_SetForbidMutantSeeds_Patch
		{
			static void Postfix(ComplexFabricator __instance, bool value)
			{
				using var _ = Profiler.Scope();
				if (_fabricatorLoadDepth > 0 || UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SendBidirectional(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.ComplexFabricatorForbidMutant,
					BoolValue = value,
				});
			}
		}

		// (4) SpiceGrinder AllowMutantSeeds (client intercepts so no local Storage.Drop!)
		[HarmonyPatch(typeof(SpiceGrinder.StatesInstance), nameof(SpiceGrinder.StatesInstance.AllowMutantSeeds), MethodType.Setter)]
		public static class SpiceGrinder_SetAllowMutantSeeds_Patch
		{
			static bool Prefix(SpiceGrinder.StatesInstance __instance, bool value)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new UserMenuActionPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						Action = (byte)UserMenuActionKind.SpiceGrinderAllowMutant,
						BoolValue = value,
					});
					return false;
				}
				return true;
			}

			static void Postfix(SpiceGrinder.StatesInstance __instance, bool value)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null || __instance.gameObject == null)
					return;

				PacketSender.SendToAllClients(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.SpiceGrinderAllowMutant,
					BoolValue = value,
				});
			}
		}

		// (5) HiveHarvestMonitor harvest toggle
		[HarmonyPatch(typeof(HiveHarvestMonitor.Instance), "<OnRefreshUserMenu>b__3_0")]
		public static class HiveHarvestMonitor_DisableHarvest_Patch
		{
			static void Postfix(HiveHarvestMonitor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				SendBidirectional(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.HiveHarvestToggle,
					BoolValue = false,
				});
			}
		}

		[HarmonyPatch(typeof(HiveHarvestMonitor.Instance), "<OnRefreshUserMenu>b__3_1")]
		public static class HiveHarvestMonitor_EnableHarvest_Patch
		{
			static void Postfix(HiveHarvestMonitor.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				SendBidirectional(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.HiveHarvestToggle,
					BoolValue = true,
				});
			}
		}

		// (6) Toilet Empty Outhouse
		[HarmonyPatch(typeof(Toilet), "<OnRefreshUserMenu>b__28_0")]
		public static class Toilet_EmptyOuthouse_Patch
		{
			static bool Prefix(Toilet __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new UserMenuActionPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						Action = (byte)UserMenuActionKind.ToiletEmptyOuthouse,
					});
					return false;
				}
				return true;
			}

			static void Postfix(Toilet __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null)
					return;

				PacketSender.SendToAllClients(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.ToiletEmptyOuthouse,
				});
			}
		}

		// (7) RocketUsageRestriction.OnChange
		[HarmonyPatch(typeof(RocketUsageRestriction.StatesInstance), "OnChange")]
		public static class RocketUsageRestriction_OnChange_Patch
		{
			static void Postfix(RocketUsageRestriction.StatesInstance __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return;

				SendBidirectional(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.RocketUsageRestriction,
					BoolValue = __instance.isControlled,
				});
			}
		}

		// (8) AutoDisinfectable Enable / Disable
		[HarmonyPatch(typeof(AutoDisinfectable), "EnableAutoDisinfect")]
		public static class AutoDisinfectable_Enable_Patch
		{
			static void Postfix(AutoDisinfectable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SendBidirectional(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.AutoDisinfectToggle,
					BoolValue = true,
				});
			}
		}

		[HarmonyPatch(typeof(AutoDisinfectable), "DisableAutoDisinfect")]
		public static class AutoDisinfectable_Disable_Patch
		{
			static void Postfix(AutoDisinfectable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SendBidirectional(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.AutoDisinfectToggle,
					BoolValue = false,
				});
			}
		}

		// (9) Movable.OnClickCancel
		[HarmonyPatch(typeof(Movable), nameof(Movable.OnClickCancel))]
		public static class Movable_OnClickCancel_Patch
		{
			static bool Prefix(Movable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new UserMenuActionPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						Action = (byte)UserMenuActionKind.MovableCancel,
					});
					return false;
				}
				return true;
			}

			static void Postfix(Movable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null)
					return;

				PacketSender.SendToAllClients(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.MovableCancel,
				});
			}
		}

		// (10) Butcherable OnClickButcher / OnClickCancel
		[HarmonyPatch(typeof(Butcherable), "OnClickButcher")]
		public static class Butcherable_OnClickButcher_Patch
		{
			static bool Prefix(Butcherable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new UserMenuActionPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						Action = (byte)UserMenuActionKind.ButcherableToggle,
						BoolValue = true,
					});
					return false;
				}
				return true;
			}

			static void Postfix(Butcherable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null)
					return;

				PacketSender.SendToAllClients(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.ButcherableToggle,
					BoolValue = true,
				});
			}
		}

		[HarmonyPatch(typeof(Butcherable), "OnClickCancel")]
		public static class Butcherable_OnClickCancel_Patch
		{
			static bool Prefix(Butcherable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (MultiplayerSession.IsClient)
				{
					PacketSender.SendToHost(new UserMenuActionPacket
					{
						NetId = EnsureNetId(__instance.gameObject),
						Cell = Grid.PosToCell(__instance.gameObject),
						Action = (byte)UserMenuActionKind.ButcherableToggle,
						BoolValue = false,
					});
					return false;
				}
				return true;
			}

			static void Postfix(Butcherable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || __instance == null)
					return;

				PacketSender.SendToAllClients(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.ButcherableToggle,
					BoolValue = false,
				});
			}
		}

		// (11a) ManualDeliveryKG OnPause / OnResume
		private static int GetManualDeliveryIndex(ManualDeliveryKG target)
		{
			if (target == null || target.gameObject == null)
				return 0;
			var all = target.gameObject.GetComponents<ManualDeliveryKG>();
			for (int i = 0; i < all.Length; i++)
			{
				if (ReferenceEquals(all[i], target))
					return i;
			}
			return 0;
		}

		[HarmonyPatch(typeof(ManualDeliveryKG), "OnPause")]
		public static class ManualDeliveryKG_OnPause_Patch
		{
			static void Postfix(ManualDeliveryKG __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SendBidirectional(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.ManualDeliveryPause,
					BoolValue = true,
					ExtraInt = GetManualDeliveryIndex(__instance),
				});
			}
		}

		[HarmonyPatch(typeof(ManualDeliveryKG), "OnResume")]
		public static class ManualDeliveryKG_OnResume_Patch
		{
			static void Postfix(ManualDeliveryKG __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || !__instance.isSpawned)
					return;

				SendBidirectional(new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = Grid.PosToCell(__instance.gameObject),
					Action = (byte)UserMenuActionKind.ManualDeliveryPause,
					BoolValue = false,
					ExtraInt = GetManualDeliveryIndex(__instance),
				});
			}
		}

		// (11b) Diggable.OnCancel & Moppable.OnCancel
		[HarmonyPatch(typeof(Diggable), "OnCancel")]
		public static class Diggable_OnCancel_Patch
		{
			static bool Prefix(Diggable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return true;

				int cell = __instance.GetCell();
				if (!Grid.IsValidCell(cell))
					cell = Grid.PosToCell(__instance.gameObject);

				var pkt = new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = cell,
					Action = (byte)UserMenuActionKind.DiggableCancel,
				};

				if (MultiplayerSession.IsClient)
				{
					if (DetailsScreen.Instance != null)
						DetailsScreen.Instance.Show(false);
					PacketSender.SendToHost(pkt);
					return false;
				}

				if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
					PacketSender.SendToAllClients(pkt);
				return true;
			}
		}

		[HarmonyPatch(typeof(Moppable), "OnCancel")]
		public static class Moppable_OnCancel_Patch
		{
			static bool Prefix(Moppable __instance)
			{
				using var _ = Profiler.Scope();
				if (UserMenuActionPacket.IsApplying || !MultiplayerSession.InActiveSession || __instance == null || __instance.gameObject == null)
					return true;

				int cell = Grid.PosToCell(__instance.gameObject);
				var pkt = new UserMenuActionPacket
				{
					NetId = EnsureNetId(__instance.gameObject),
					Cell = cell,
					Action = (byte)UserMenuActionKind.MoppableCancel,
				};

				if (MultiplayerSession.IsClient)
				{
					if (DetailsScreen.Instance != null)
						DetailsScreen.Instance.Show(false);
					PacketSender.SendToHost(pkt);
					return false;
				}

				if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
					PacketSender.SendToAllClients(pkt);
				return true;
			}
		}
	}
}
