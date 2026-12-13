using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Buildings;
using Shared.Profiling;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Patches.World.Buildings
{
	internal class ComplexFabricator_Patches
	{
		private const float SEND_INTERVAL = 0.15f;
		private static readonly Dictionary<int, float> _nextSendTime = new();

		public static void ResetOnLevelLoad()
		{
			_nextSendTime.Clear();
		}

		[HarmonyPatch(typeof(ComplexFabricatorWorkable), "OnStartWork")]
		public static class ComplexFabricatorWorkable_OnStartWork_Patch
		{
			public static bool Prefix(ComplexFabricatorWorkable __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
					return true;

				if (__instance == null || !__instance.TryGetComponent<ComplexFabricator>(out var fabricator) ||
					fabricator == null || fabricator.CurrentWorkingOrder == null)
					return false;

				return true;
			}
		}

		[HarmonyPatch(typeof(ComplexFabricatorWorkable), nameof(ComplexFabricatorWorkable.UpdateOrderProgress))]
		public class ComplexFabricatorWorkable_UpdateOrderProgress_Patch
		{
			public static void Postfix(ComplexFabricatorWorkable __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || __instance.IsNullOrDestroyed())
					return;

				if (!__instance.TryGetComponent<ComplexFabricator>(out var fabricator) || fabricator == null || fabricator.IsNullOrDestroyed())
					return;

				int netId = fabricator.GetNetId();
				if (netId == 0)
					return;

				float now = Time.time;
				if (_nextSendTime.TryGetValue(netId, out float next) && now < next)
					return;

				_nextSendTime[netId] = now + SEND_INTERVAL;
				PacketSender.SendToAllClients(WorkableProgressPacket.CreateComplexFabricator(fabricator, showProgressBar: true), PacketSendMode.Unreliable);
			}
		}

		[HarmonyPatch(typeof(ComplexFabricator), nameof(ComplexFabricator.CancelWorkingOrder))]
		public class ComplexFabricator_CancelWorkingOrder_Patch
		{
			public static void Postfix(ComplexFabricator __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || __instance.IsNullOrDestroyed())
					return;

				PacketSender.SendToAllClients(WorkableProgressPacket.CreateComplexFabricator(__instance, showProgressBar: false), PacketSendMode.ReliableImmediate);
			}
		}

		[HarmonyPatch(typeof(ComplexFabricator), nameof(ComplexFabricator.SpawnOrderProduct))]
		public class ComplexFabricator_SpawnOrderProduct_Patch
		{
			public static void Postfix(ComplexFabricator __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
					return;

				PacketSender.SendToAllClients(WorkableProgressPacket.CreateComplexFabricator(__instance, showProgressBar: false), PacketSendMode.ReliableImmediate);
			}
		}

		[HarmonyPatch(typeof(ComplexFabricator), "CompleteWorkingOrder")]
		public class ComplexFabricator_CompleteWorkingOrder_Patch
		{
			public static bool Prefix(ComplexFabricator __instance, out int __state)
			{
				__state = -1;
				if (!MultiplayerSession.InActiveSession)
					return true;
				// Client: unoperated fabricators (Kiln/Smoker/Dehydrator/etc.) must not decrement queues or
				// transfer buildStorage back to inStorage locally while host owns completion & StorageReconciler.
				if (MultiplayerSession.IsClient)
					return !ONI_Together.Networking.Synchronization.StorageReconciler.BlockLocalCreation;
				if (__instance != null)
					__state = __instance.CurrentOrderIdx;
				return true;
			}

			public static void Postfix(ComplexFabricator __instance, int __state)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost || __instance == null || __instance.IsNullOrDestroyed())
					return;

				int completedIdx = __state;
				int remainingCount = -1;
				var recipes = __instance.GetRecipes();
				if (completedIdx >= 0 && recipes != null && completedIdx < recipes.Length)
					remainingCount = __instance.GetRecipeQueueCount(recipes[completedIdx]);

				PacketSender.SendToAllClients(WorkableProgressPacket.CreateComplexFabricator(__instance, showProgressBar: false), PacketSendMode.ReliableImmediate);
				PacketSender.SendToAllClients(new ComplexFabricatorSpawnProductPacket(__instance, completedIdx, remainingCount));
			}
		}

		[HarmonyPatch(typeof(DataMiner), nameof(DataMiner.CompleteWorkingOrder))]
		public static class DataMiner_CompleteWorkingOrder_ClientPatch
		{
			public static bool Prefix()
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
					return true;
				return !ONI_Together.Networking.Synchronization.StorageReconciler.BlockLocalCreation;
			}
		}

		[HarmonyPatch(typeof(ComplexFabricator), "StartWorkingOrder", new[] { typeof(int) })]
		public static class ComplexFabricator_StartWorkingOrder_ClientPatch
		{
			public static bool Prefix()
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
					return true;
				return !ONI_Together.Networking.Synchronization.StorageReconciler.BlockLocalCreation;
			}
		}

		[HarmonyPatch(typeof(ComplexFabricator), "TransferCurrentRecipeIngredientsForBuild")]
		public static class ComplexFabricator_TransferIngredients_ClientPatch
		{
			public static bool Prefix()
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
					return true;
				return !ONI_Together.Networking.Synchronization.StorageReconciler.BlockLocalCreation;
			}
		}

		[HarmonyPatch(typeof(LiquidCooledRefinery), "TransferCurrentRecipeIngredientsForBuild")]
		public static class LiquidCooledRefinery_TransferIngredients_ClientPatch
		{
			public static bool Prefix()
			{
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
					return true;
				return !ONI_Together.Networking.Synchronization.StorageReconciler.BlockLocalCreation;
			}
		}

		[HarmonyPatch(typeof(ComplexFabricatorSideScreen), nameof(ComplexFabricatorSideScreen.HasAllRecipeRequirements))]
		public static class ComplexFabricatorSideScreen_HasAllRecipeRequirements_Patch
		{
			public static bool Prefix(ComplexFabricatorSideScreen __instance, ComplexRecipe recipe, ref bool __result)
			{
				using var _ = Profiler.Scope();

				var fabricator = __instance?.targetFab;
				if (recipe != null && fabricator != null && !fabricator.IsNullOrDestroyed() &&
					fabricator.inStorage != null && fabricator.buildStorage != null && fabricator.GetMyWorld() != null)
					return true;

				__result = false;
				return false;
			}
		}

		[HarmonyPatch(typeof(ComplexFabricatorSideScreen), nameof(ComplexFabricatorSideScreen.RefreshIngredientAvailabilityVis))]
		public static class ComplexFabricatorSideScreen_RefreshIngredientAvailabilityVis_Patch
		{
			public static bool Prefix(ComplexFabricatorSideScreen __instance)
			{
				using var _ = Profiler.Scope();
				return __instance != null && __instance.targetFab != null &&
					!__instance.targetFab.IsNullOrDestroyed() && __instance.recipeCategoryToggleMap != null;
			}
		}
	}
}
