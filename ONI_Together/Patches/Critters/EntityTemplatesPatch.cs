using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Menus;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Scripts.Creatures;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.Critters
{
	internal class EntityTemplatesPatch
	{
		[HarmonyPatch(typeof(EntityTemplates), nameof(EntityTemplates.ExtendEntityToBasicCreature), new Type[] { typeof(EntityTemplates.ExtendEntityToBasicCreatureData) })]
		public static class ExtendEntityToBasicCreature_Patch
		{
			public static void Postfix(GameObject __result)
			{
				using var _ = Profiler.Scope();
				try
				{
					if (__result == null || __result.HasTag(GameTags.BaseMinion))
						return;

					var saveRoot = __result.GetComponent<SaveLoadRoot>();
					if (saveRoot != null)
						saveRoot.TryDeclareOptionalComponent<NetworkIdentity>();

					// NetworkIdentity MUST be added before OxySyncEntityPositionHandler so OnSpawn()
					// registers the NetId before OxySyncManager indexes the behaviour.
					__result.AddOrGet<NetworkIdentity>();
					__result.AddOrGet<OxySyncEntityPositionHandler>();
					__result.AddOrGet<AnimStateSyncer>();
					__result.AddOrGet<ONI_Together.Networking.OxySync.Components.VitalStatsSyncer>();
					__result.AddOrGet<CreatureMultiplayerInitializer>();
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[EntityTemplatesPatch.ExtendEntityToBasicCreature_Patch] {ex}");
				}
			}
		}

		// Covers non-basic-creature brain entities: BeeHive (BaseBeeHiveConfig), SweepBot (Sweepy), FetchDrone (DLC3 Flydo).
		[HarmonyPatch(typeof(EntityTemplates), nameof(EntityTemplates.AddCreatureBrain))]
		public static class AddCreatureBrain_Patch
		{
			public static void Postfix(GameObject prefab)
			{
				using var _ = Profiler.Scope();
				try
				{
					if (prefab == null || prefab.HasTag(GameTags.BaseMinion))
						return;

					var saveRoot = prefab.GetComponent<SaveLoadRoot>();
					if (saveRoot != null)
						saveRoot.TryDeclareOptionalComponent<NetworkIdentity>();

					prefab.AddOrGet<NetworkIdentity>();
					prefab.AddOrGet<OxySyncEntityPositionHandler>();
					prefab.AddOrGet<AnimStateSyncer>();
					prefab.AddOrGet<ONI_Together.Networking.OxySync.Components.VitalStatsSyncer>();
					prefab.AddOrGet<CreatureMultiplayerInitializer>();
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[EntityTemplatesPatch.AddCreatureBrain_Patch] {ex}");
				}
			}
		}

		// Covers DLC3 RemoteWorker (uses EntityTemplates.CreateEntity without CreatureBrain).
		[HarmonyPatch(typeof(RemoteWorkerConfig), nameof(RemoteWorkerConfig.CreatePrefab))]
		public static class RemoteWorkerConfig_CreatePrefab_Patch
		{
			public static void Postfix(GameObject __result)
			{
				using var _ = Profiler.Scope();
				try
				{
					if (__result == null)
						return;

					var saveRoot = __result.GetComponent<SaveLoadRoot>();
					if (saveRoot != null)
						saveRoot.TryDeclareOptionalComponent<NetworkIdentity>();

					__result.AddOrGet<NetworkIdentity>();
					__result.AddOrGet<OxySyncEntityPositionHandler>();
					__result.AddOrGet<AnimStateSyncer>();
					__result.AddOrGet<ONI_Together.Networking.OxySync.Components.VitalStatsSyncer>();
					__result.AddOrGet<CreatureMultiplayerInitializer>();
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[EntityTemplatesPatch.RemoteWorkerConfig_CreatePrefab_Patch] {ex}");
				}
			}
		}
	}
}
