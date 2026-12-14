using HarmonyLib;
using ONI_Together.DebugTools;
using Shared.Sync;
using System.Collections.Generic;
using System.Reflection;

namespace ONI_Together.Patches.World.Buildings
{
	/// <summary>
	/// ComplexFabricator.Sim1000ms warns "has material needs cached, but no open fetches" and sets queueDirty, but
	/// the queue is only refreshed while the fabricator is operational (RefreshAndStartNextOrder). A fabricator that
	/// is not operational and whose fetches were all delivered therefore keeps its cached needs and warns every game
	/// second: one Gourmet Cooking Station wrote 12,848 lines (1.8 MB) into the dedicated server's log on 2026-12-15
	/// (materialNeedCache=2, fetchListList=0) for as long as its world was simulated; the snapshot later that night
	/// shows the station on that world not operational, holding ColdWheatSeed and SpiceNut and no gas.
	/// Nothing is missing at that point, so the cached needs are dropped before the check; they are recomputed by
	/// UpdateOpenOrders as soon as the fabricator is operational again (OnOperationalChanged sets queueDirty).
	/// </summary>
	[HarmonyPatch(typeof(ComplexFabricator), nameof(ComplexFabricator.Sim1000ms), new[] { typeof(float) })]
	internal static class ComplexFabricator_StaleMaterialNeeds_Patch
	{
		private static readonly FieldInfo NeedCacheField = AccessTools.Field(typeof(ComplexFabricator), "materialNeedCache");
		private static readonly FieldInfo FetchListsField = AccessTools.Field(typeof(ComplexFabricator), "fetchListList");
		private static readonly MethodInfo ClearNeedsMethod = AccessTools.Method(typeof(ComplexFabricator), "ClearMaterialNeeds");
		private static bool _warned;

		internal static int Cleared;

		public static void Prefix(ComplexFabricator __instance)
		{
			try
			{
				if (__instance == null || NeedCacheField == null || FetchListsField == null || ClearNeedsMethod == null)
					return;
				if (!(NeedCacheField.GetValue(__instance) is Dictionary<Tag, float> needs) || needs.Count == 0)
					return;
				if (!(FetchListsField.GetValue(__instance) is List<FetchList2> fetches))
					return;
				if (!__instance.TryGetComponent<Operational>(out var operational) || operational == null)
					return;
				if (!FabricatorNeedsRules.ShouldClearStaleNeeds(operational.IsOperational, needs.Count, fetches.Count))
					return;
				ClearNeedsMethod.Invoke(__instance, null);
				Cleared++;
			}
			catch (System.Exception ex)
			{
				if (_warned)
					return;
				_warned = true;
				DebugConsole.LogWarning($"[ComplexFabricator] stale material needs check failed: {ex.Message}");
			}
		}
	}
}
